using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Returns;

/// <summary>
/// 退貨給供應商：檢驗不合格時開的退貨單，倉管真的把貨寄出去時呼叫。
///
/// 同一筆交易裡依序做：
///   1. 鎖住退貨單，確認是「退給供應商」而且還沒退完
///   2. 決定這次每一行退多少（可以只退一部分，下次再退剩下的）
///   3. 從隔離區扣庫存，寫 return_out 流水
///   4. 記下每一行已退多少，供應商那邊的應付帳款扣回來（一筆負的應付）
///   5. 一批退光了 → 批改成「已用完」
///   6. 退貨單狀態：全部退完 → shipped（已退出），還有剩 → partially_shipped（部分已退出）
/// </summary>
public class ReturnService(NpgsqlDataSource db)
{
    public async Task<ReturnShipResult> ShipToSupplierAsync(long returnId, ReturnShipRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // ---- 1. 退貨單 ----
        var ret = await conn.QuerySingleOrDefaultAsync<ReturnRow>(
            """
            SELECT id, code, status, direction, partner_id, voided_at
            FROM returns WHERE id = @returnId FOR UPDATE
            """, new { returnId }, tx)
            ?? throw ApiException.NotFound($"退貨單 {returnId}");

        if (ret.Direction != "out")
            throw ApiException.Conflict("NOT_SUPPLIER_RETURN", $"{ret.Code} 是客戶退回的單，不是退給供應商的單");
        if (ret.VoidedAt is not null)
            throw ApiException.Conflict("RETURN_VOIDED", $"退貨單 {ret.Code} 已經作廢");
        if (ret.Status is not ("requested" or "partially_shipped"))
            throw ApiException.Conflict("RETURN_CLOSED", $"退貨單 {ret.Code} 目前是 {ret.Status}，不能再出貨", new { ret.Status });

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, ["warehouse", "manager"], "NOT_ALLOWED", "只有倉管或主管可以出貨退回供應商");

        var lines = (await conn.QueryAsync<LineRow>(
            """
            SELECT rl.id, rl.item_id, rl.lot_id, rl.qty_base, rl.qty_done_base, t.code AS lot_code, t.status AS lot_status,
                   COALESCE(pl.unit_price * pl.qty / pl.qty_base, 0) AS unit_cost
            FROM return_lines rl
            JOIN lots t ON t.id = rl.lot_id
            LEFT JOIN receipt_lines rcl ON rcl.id = rl.receipt_line_id
            LEFT JOIN purchase_order_lines pl ON pl.id = rcl.po_line_id
            WHERE rl.return_id = @returnId
            ORDER BY rl.line_no
            FOR UPDATE OF rl
            """, new { returnId }, tx)).ToList();

        // ---- 2. 這次退多少 ----
        List<(LineRow Line, decimal Qty)> plan;
        if (req.Lines is null || req.Lines.Count == 0)
        {
            plan = lines.Where(l => l.Remaining > 0).Select(l => (l, l.Remaining)).ToList();
        }
        else
        {
            if (req.Lines.Select(l => l.ReturnLineId).Distinct().Count() != req.Lines.Count)
                throw ApiException.BadRequest("DUPLICATE_LINE", "同一行退貨明細不能寫兩次");

            plan = [];
            foreach (var want in req.Lines)
            {
                var line = lines.FirstOrDefault(l => l.Id == want.ReturnLineId)
                    ?? throw ApiException.NotFound($"退貨單 {ret.Code} 的明細 {want.ReturnLineId}");
                if (want.QtyBase <= 0)
                    throw ApiException.BadRequest("BAD_QTY", "退貨數量要大於 0");
                if (want.QtyBase > line.Remaining)
                    throw ApiException.Conflict("OVER_RETURN",
                        $"{line.LotCode} 這一行只剩 {line.Remaining:0.####} 還沒退，不能退 {want.QtyBase:0.####}",
                        new { remaining = line.Remaining });
                plan.Add((line, want.QtyBase));
            }
        }
        if (plan.Count == 0)
            throw ApiException.Conflict("NOTHING_TO_RETURN", $"退貨單 {ret.Code} 已經沒有要退的了");

        // ---- 3～5. 一行一行扣 ----
        var results = new List<ReturnShippedLine>();
        decimal credit = 0;
        foreach (var (line, qty) in plan)
        {
            // 退給供應商的貨一定從隔離區出：合格的貨不能拿去退
            var stock = await LotOps.QuarantineStockAsync(conn, tx, line.LotId);
            var inQuarantine = stock.Sum(s => s.QtyBase);
            if (inQuarantine < qty)
                throw ApiException.Conflict("NOT_IN_QUARANTINE",
                    $"退給供應商的貨要從隔離區出；{line.LotCode} 在隔離區只有 {inQuarantine:0.####}，不夠退 {qty:0.####}",
                    new { inQuarantine, needed = qty });

            var used = await LotOps.TakeFromQuarantineAsync(conn, tx, stock, "return_out", line.ItemId, line.LotId, qty,
                "return", returnId, req.UserId, req.Note ?? $"退回供應商（{ret.Code}）", line.Id);

            await conn.ExecuteAsync(
                "UPDATE return_lines SET qty_done_base = qty_done_base + @qty, updated_by = @UserId WHERE id = @Id",
                new { qty, req.UserId, line.Id }, tx);

            credit += Math.Round(qty * line.UnitCost, 2);

            var lotStatus = line.LotStatus;
            if (await LotOps.TotalOnHandAsync(conn, tx, line.LotId) == 0)
            {
                await LotOps.SetLotStatusAsync(conn, tx, line.LotId, line.LotStatus, "depleted", "return", returnId,
                    $"已全部退回供應商（{ret.Code}）", req.UserId);
                lotStatus = "depleted";
            }

            results.Add(new ReturnShippedLine(line.Id, line.LotCode, used, qty, line.Remaining - qty, lotStatus));
        }

        // 應付帳款扣回來：退掉的貨不用付錢
        if (credit > 0)
            await conn.ExecuteAsync(
                """
                INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, created_by)
                VALUES ('payable', @PartnerId, 'return', @returnId, @amount, current_date, @UserId)
                """, new { ret.PartnerId, returnId, amount = -credit, req.UserId }, tx);

        // ---- 6. 退貨單狀態 ----
        var status = await conn.QuerySingleAsync<string>(
            """
            UPDATE returns
            SET status = CASE WHEN EXISTS (SELECT 1 FROM return_lines WHERE return_id = @returnId AND qty_done_base < qty_base)
                              THEN 'partially_shipped' ELSE 'shipped' END,
                updated_by = @UserId
            WHERE id = @returnId
            RETURNING status
            """, new { returnId, req.UserId }, tx);

        await tx.CommitAsync();

        var next = status == "shipped"
            ? "全部退出了，等供應商確認扣款後結案"
            : "還有沒退完的，下次再呼叫一次這支 API 退剩下的";
        return new ReturnShipResult(returnId, ret.Code, status, credit, results, next);
    }

    private sealed class ReturnRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Status { get; init; } = "";
        public string Direction { get; init; } = "";
        public long PartnerId { get; init; }
        public DateTime? VoidedAt { get; init; }
    }

    private sealed class LineRow
    {
        public long Id { get; init; }
        public long ItemId { get; init; }
        public long LotId { get; init; }
        public decimal QtyBase { get; init; }
        public decimal QtyDoneBase { get; init; }
        public string LotCode { get; init; } = "";
        public string LotStatus { get; init; } = "";
        public decimal UnitCost { get; init; }
        public decimal Remaining => QtyBase - QtyDoneBase;
    }
}
