using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Returns;

/// <summary>
/// 客戶退貨，分三步，每一步都是一筆交易：
///
///   1. 開單（客服）：對到原本的出貨，退的量不能超過「出貨量 − 已經退過的」
///   2. 收回（倉管）：貨放進收貨區，寫 return_in 流水；這時還不能賣
///   3. 判定（品檢）：每一行選一種處理
///        restock 可再賣 → 從收貨區上架到儲位（已拆封的拆零小包不能選）
///        bake    要烘烤 → 拆成子批、狀態「需烘烤」、搬到隔離區；烘完由主管放行
///        scrap   報廢   → 從收貨區扣掉，要主管簽核
///      全部判完：應收帳款扣回（一筆負的應收），退貨單結案
/// </summary>
public class CustomerReturnService(NpgsqlDataSource db)
{
    private static readonly string[] Reasons = ["wrong_order", "quality", "damaged"];
    private static readonly string[] Dispositions = ["restock", "bake", "scrap"];

    // =================================================================
    // 1. 開單
    // =================================================================
    public async Task<CustomerReturnCreated> CreateAsync(CreateCustomerReturnRequest req)
    {
        if (!Reasons.Contains(req.ReasonCode))
            throw ApiException.BadRequest("BAD_REASON", "退貨原因只能是 wrong_order（下錯單）、quality（品質問題）、damaged（運送損壞）");
        if (req.Lines is null || req.Lines.Count == 0)
            throw ApiException.BadRequest("NO_LINES", "至少要退一行");
        if (req.Lines.Select(l => l.ShipmentLineId).Distinct().Count() != req.Lines.Count)
            throw ApiException.BadRequest("DUPLICATE_LINE", "同一行出貨明細不能寫兩次");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, ["sales", "manager"], "NOT_ALLOWED", "只有客服或主管可以開客戶退貨單");

        var shipment = await conn.QuerySingleOrDefaultAsync<(long Id, string Code, string Status, long CustomerId)>(
            """
            SELECT s.id, s.code, s.status, so.customer_id
            FROM shipments s JOIN sales_orders so ON so.id = s.so_id
            WHERE s.id = @ShipmentId FOR UPDATE OF s
            """, new { req.ShipmentId }, tx);
        if (shipment.Id == 0) throw ApiException.NotFound($"出貨單 {req.ShipmentId}");
        if (shipment.Status != "shipped")
            throw ApiException.Conflict("SHIPMENT_NOT_SHIPPED", $"出貨單 {shipment.Code} 還沒出貨，不能退貨");

        var ret = await conn.QuerySingleAsync<(long Id, string Code)>(
            """
            INSERT INTO returns (code, status, direction, partner_id, shipment_id, reason_code, note, created_by)
            VALUES (next_doc_code('customer_return', 'RMA'), 'requested', 'in', @CustomerId, @ShipmentId, @ReasonCode, @Note, @UserId)
            RETURNING id, code
            """, new { shipment.CustomerId, req.ShipmentId, req.ReasonCode, req.Note, req.UserId }, tx);

        var infos = new List<CustomerReturnLineInfo>();
        short lineNo = 0;
        foreach (var want in req.Lines)
        {
            if (want.QtyBase <= 0)
                throw ApiException.BadRequest("BAD_QTY", "退貨數量要大於 0");

            var sl = await conn.QuerySingleOrDefaultAsync<ShipmentLineRow>(
                """
                SELECT sl.id, sl.item_id, sl.lot_id, sl.qty_base, t.code AS lot_code, i.base_uom_id,
                       (SELECT COALESCE(SUM(rl.qty_base), 0)
                          FROM return_lines rl JOIN returns r ON r.id = rl.return_id
                         WHERE rl.shipment_line_id = sl.id AND r.direction = 'in'
                           AND r.voided_at IS NULL AND r.status <> 'rejected') AS returned_base
                FROM shipment_lines sl
                JOIN lots t ON t.id = sl.lot_id
                JOIN items i ON i.id = sl.item_id
                WHERE sl.id = @ShipmentLineId AND sl.shipment_id = @ShipmentId
                """, new { want.ShipmentLineId, req.ShipmentId }, tx)
                ?? throw ApiException.NotFound($"出貨單 {shipment.Code} 的明細 {want.ShipmentLineId}");

            var canReturn = sl.QtyBase - sl.ReturnedBase;
            if (want.QtyBase > canReturn)
                throw ApiException.Conflict("OVER_RETURN",
                    $"{sl.LotCode} 出貨 {sl.QtyBase:0.####}、已經退過 {sl.ReturnedBase:0.####}，這次最多只能退 {canReturn:0.####}",
                    new { shipped = sl.QtyBase, returned = sl.ReturnedBase, canReturn });

            var lineId = await conn.QuerySingleAsync<long>(
                """
                INSERT INTO return_lines (return_id, line_no, item_id, uom_id, qty, qty_base, lot_id, shipment_line_id, created_by)
                VALUES (@ReturnId, @lineNo, @ItemId, @BaseUomId, @Qty, @Qty, @LotId, @ShipmentLineId, @UserId)
                RETURNING id
                """, new { ReturnId = ret.Id, lineNo = ++lineNo, sl.ItemId, sl.BaseUomId, Qty = want.QtyBase, sl.LotId,
                           want.ShipmentLineId, req.UserId }, tx);
            infos.Add(new CustomerReturnLineInfo(lineId, sl.Id, sl.LotCode, want.QtyBase));
        }

        await tx.CommitAsync();
        return new CustomerReturnCreated(ret.Id, ret.Code, "requested", infos);
    }

    // =================================================================
    // 2. 收回
    // =================================================================
    public async Task<CustomerReturnReceived> ReceiveAsync(long returnId, ReceiveCustomerReturnRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var ret = await LockCustomerReturnAsync(conn, tx, returnId);
        if (ret.Status != "requested")
            throw ApiException.Conflict("BAD_STATUS", $"退貨單 {ret.Code} 目前是 {ret.Status}，已經收過了", new { ret.Status });

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, ["warehouse", "manager"], "NOT_ALLOWED", "只有倉管或主管可以收客戶退回的貨");

        // 放進出貨倉庫的收貨區：還沒判定前，不能被預留、不能被揀
        var rcv = await conn.QuerySingleOrDefaultAsync<(long Id, string Code)>(
            """
            SELECT l.id, l.code FROM locations l JOIN shipments s ON s.warehouse_id = l.warehouse_id
            WHERE s.id = @ShipmentId AND l.zone_type = 'receiving' AND l.is_active
            ORDER BY l.id LIMIT 1
            """, new { ret.ShipmentId }, tx);
        if (rcv.Id == 0) throw ApiException.Conflict("NO_ZONE", "這個倉庫沒有設定收貨區的儲位");

        var lines = await LoadLinesAsync(conn, tx, returnId);
        var plan = new Dictionary<long, decimal>();
        if (req.Lines is null || req.Lines.Count == 0)
        {
            foreach (var l in lines) plan[l.Id] = l.QtyBase;
        }
        else
        {
            foreach (var got in req.Lines)
            {
                var line = lines.FirstOrDefault(l => l.Id == got.ReturnLineId)
                    ?? throw ApiException.NotFound($"退貨單 {ret.Code} 的明細 {got.ReturnLineId}");
                if (got.QtyBase < 0)
                    throw ApiException.BadRequest("BAD_QTY", "收到的數量不能是負的");
                if (got.QtyBase > line.QtyBase)
                    throw ApiException.Conflict("OVER_RECEIVE",
                        $"{line.LotCode} 退貨單上只有 {line.QtyBase:0.####}，不能收 {got.QtyBase:0.####}");
                plan[line.Id] = got.QtyBase;
            }
        }
        if (plan.Values.Sum() <= 0)
            throw ApiException.BadRequest("NOTHING_RECEIVED", "一件都沒收到，不用呼叫收回");

        var infos = new List<CustomerReturnLineInfo>();
        foreach (var line in lines)
        {
            var qty = plan.GetValueOrDefault(line.Id);
            if (qty <= 0) continue;
            await LotOps.MoveAsync(conn, tx, "return_in", line.ItemId, line.LotId, null, rcv.Id, qty,
                "return", returnId, req.UserId, $"客戶退回（{ret.Code}）", line.Id);
            await conn.ExecuteAsync(
                "UPDATE return_lines SET qty_done_base = @qty, updated_by = @UserId WHERE id = @Id",
                new { qty, req.UserId, line.Id }, tx);
            infos.Add(new CustomerReturnLineInfo(line.Id, line.ShipmentLineId, line.LotCode, qty));
        }

        await conn.ExecuteAsync("UPDATE returns SET status = 'received', updated_by = @UserId WHERE id = @returnId",
            new { req.UserId, returnId }, tx);

        await tx.CommitAsync();
        return new CustomerReturnReceived(returnId, ret.Code, "received", rcv.Code, infos);
    }

    // =================================================================
    // 3. 判定
    // =================================================================
    public async Task<CustomerReturnJudged> JudgeAsync(long returnId, JudgeCustomerReturnRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var ret = await LockCustomerReturnAsync(conn, tx, returnId);
        if (ret.Status != "received")
            throw ApiException.Conflict("BAD_STATUS", $"退貨單 {ret.Code} 目前是 {ret.Status}；要先收回才能判定", new { ret.Status });

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, ["qc", "manager"], "NOT_ALLOWED", "只有品檢或主管可以判定退回的貨");

        var lines = (await LoadLinesAsync(conn, tx, returnId)).Where(l => l.QtyDoneBase > 0).ToList();
        var given = req.Lines ?? [];
        foreach (var g in given)
        {
            if (!Dispositions.Contains(g.Disposition))
                throw ApiException.BadRequest("BAD_DISPOSITION", "處理方式只能是 restock（可再賣）、bake（要烘烤）、scrap（報廢）");
            if (lines.All(l => l.Id != g.ReturnLineId))
                throw ApiException.NotFound($"退貨單 {ret.Code} 有收到貨的明細 {g.ReturnLineId}");
        }
        var missing = lines.Where(l => given.All(g => g.ReturnLineId != l.Id)).Select(l => l.LotCode).ToList();
        if (missing.Count > 0)
            throw ApiException.BadRequest("JUDGE_INCOMPLETE", $"還有沒判定的：{string.Join("、", missing)}，要一次全部判完", new { missing });

        // 有報廢就要主管簽核（不能自己簽自己）
        long? approvalId = null;
        if (given.Any(g => g.Disposition == "scrap"))
            approvalId = await LotOps.ApproveAsync(conn, tx, "customer_return", returnId, req.UserId, req.ApproverId,
                $"客戶退貨 {ret.Code} 報廢", "報廢");

        var results = new List<ReturnJudgedLine>();
        decimal credit = 0;
        foreach (var line in lines)
        {
            var g = given.First(x => x.ReturnLineId == line.Id);
            var qty = line.QtyDoneBase;
            var from = await conn.QuerySingleAsync<(long Id, string Code, long WarehouseId)>(
                """
                SELECT l.id, l.code, l.warehouse_id FROM stock_moves m JOIN locations l ON l.id = m.to_location_id
                WHERE m.doc_type = 'return' AND m.doc_id = @returnId AND m.doc_line_id = @Id AND m.move_type = 'return_in'
                ORDER BY m.id LIMIT 1
                """, new { returnId, line.Id }, tx);
            var note = $"客戶退貨 {ret.Code}";
            string toCode, lotCode = line.LotCode, lotStatus = line.LotStatus;
            long? toId;

            switch (g.Disposition)
            {
                case "restock":
                    if (g.ToLocationId is null)
                        throw ApiException.BadRequest("LOCATION_REQUIRED", $"{line.LotCode} 判可再賣，要指定放回哪個儲位（toLocationId）");
                    if (line.IsSplit && line.Opened)
                        throw ApiException.Conflict("OPENED_SPLIT",
                            $"{line.LotCode} 是已拆封的拆零小包，不能再賣，請判 bake（烘烤）或 scrap（報廢）");
                    if (line.LotStatus is not ("available" or "depleted"))
                        throw ApiException.Conflict("LOT_NOT_RESTOCKABLE",
                            $"{line.LotCode} 目前是「{Words.LotStatus(line.LotStatus)}」，退回的貨不能直接上架");

                    var to = await LotOps.CheckStorageLocationAsync(conn, tx, g.ToLocationId.Value, from.WarehouseId, line.ItemId);
                    await LotOps.MoveAsync(conn, tx, "putaway", line.ItemId, line.LotId, from.Id, to.Id, qty,
                        "return", returnId, req.UserId, note, line.Id);
                    if (line.LotStatus == "depleted")
                    {
                        await LotOps.SetLotStatusAsync(conn, tx, line.LotId, "depleted", "available", "return", returnId,
                            $"{note}：退回可再賣", req.UserId);
                        lotStatus = "available";
                    }
                    toId = to.Id; toCode = to.Code;
                    break;

                case "bake":
                    // 一批只能有一個狀態：退回的量拆成子批，狀態「需烘烤」，搬到隔離區
                    var qrt = await conn.QuerySingleOrDefaultAsync<(long Id, string Code)>(
                        """
                        SELECT id, code FROM locations
                        WHERE warehouse_id = @WarehouseId AND zone_type = 'quarantine' AND is_active ORDER BY id LIMIT 1
                        """, new { from.WarehouseId }, tx);
                    if (qrt.Id == 0) throw ApiException.Conflict("NO_ZONE", "這個倉庫沒有設定隔離區的儲位");
                    var child = await LotOps.SplitLotAsync(conn, tx, line.LotId, from.Id, qty, "needs_bake",
                        "return", returnId, req.UserId, $"{note}：要烘烤");
                    await LotOps.MoveAsync(conn, tx, "quarantine", line.ItemId, child.Id, from.Id, qrt.Id, qty,
                        "return", returnId, req.UserId, $"{note}：等烘烤", line.Id);
                    toId = qrt.Id; toCode = qrt.Code; lotCode = child.Code; lotStatus = "needs_bake";
                    break;

                default: // scrap
                    await LotOps.MoveAsync(conn, tx, "scrap", line.ItemId, line.LotId, from.Id, null, qty,
                        "return", returnId, req.UserId, $"{note}：報廢", line.Id);
                    toId = null; toCode = "（報廢）";
                    break;
            }

            await conn.ExecuteAsync(
                "UPDATE return_lines SET disposition = @Disposition, to_location_id = @toId, updated_by = @UserId WHERE id = @Id",
                new { g.Disposition, toId, req.UserId, line.Id }, tx);

            credit += Math.Round(qty * line.UnitPrice, 2);
            results.Add(new ReturnJudgedLine(line.Id, g.Disposition, lotCode, qty, toCode, lotStatus));
        }

        // 應收帳款扣回：退回多少就少收多少
        if (credit > 0)
            await conn.ExecuteAsync(
                """
                INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, created_by)
                VALUES ('receivable', @PartnerId, 'return', @returnId, @amount, current_date, @UserId)
                """, new { ret.PartnerId, returnId, amount = -credit, req.UserId }, tx);

        await conn.ExecuteAsync("UPDATE returns SET status = 'closed', updated_by = @UserId WHERE id = @returnId",
            new { req.UserId, returnId }, tx);

        await tx.CommitAsync();
        return new CustomerReturnJudged(returnId, ret.Code, "closed", credit, approvalId, results);
    }

    // -----------------------------------------------------------------

    private static async Task<ReturnRow> LockCustomerReturnAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long returnId)
    {
        var ret = await conn.QuerySingleOrDefaultAsync<ReturnRow>(
            "SELECT id, code, status, direction, partner_id, shipment_id, voided_at FROM returns WHERE id = @returnId FOR UPDATE",
            new { returnId }, tx)
            ?? throw ApiException.NotFound($"退貨單 {returnId}");
        if (ret.Direction != "in")
            throw ApiException.Conflict("NOT_CUSTOMER_RETURN", $"{ret.Code} 是退給供應商的單，不是客戶退貨");
        if (ret.VoidedAt is not null)
            throw ApiException.Conflict("RETURN_VOIDED", $"退貨單 {ret.Code} 已經作廢");
        return ret;
    }

    private static async Task<List<LineRow>> LoadLinesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long returnId) =>
        (await conn.QueryAsync<LineRow>(
            """
            SELECT rl.id, rl.item_id, rl.lot_id, rl.qty_base, rl.qty_done_base, rl.shipment_line_id,
                   t.code AS lot_code, t.status AS lot_status, t.is_split, (t.opened_at IS NOT NULL) AS opened,
                   COALESCE(sol.unit_price * sol.qty / sol.qty_base, 0) AS unit_price
            FROM return_lines rl
            JOIN lots t ON t.id = rl.lot_id
            JOIN shipment_lines sl ON sl.id = rl.shipment_line_id
            JOIN sales_order_lines sol ON sol.id = sl.so_line_id
            WHERE rl.return_id = @returnId
            ORDER BY rl.line_no
            FOR UPDATE OF rl
            """, new { returnId }, tx)).ToList();

    private sealed class ReturnRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Status { get; init; } = "";
        public string Direction { get; init; } = "";
        public long PartnerId { get; init; }
        public long? ShipmentId { get; init; }
        public DateTime? VoidedAt { get; init; }
    }

    private sealed class ShipmentLineRow
    {
        public long Id { get; init; }
        public long ItemId { get; init; }
        public long LotId { get; init; }
        public decimal QtyBase { get; init; }
        public string LotCode { get; init; } = "";
        public long BaseUomId { get; init; }
        public decimal ReturnedBase { get; init; }
    }

    private sealed class LineRow
    {
        public long Id { get; init; }
        public long ItemId { get; init; }
        public long LotId { get; init; }
        public decimal QtyBase { get; init; }
        public decimal QtyDoneBase { get; init; }
        public long ShipmentLineId { get; init; }
        public string LotCode { get; init; } = "";
        public string LotStatus { get; init; } = "";
        public bool IsSplit { get; init; }
        public bool Opened { get; init; }
        public decimal UnitPrice { get; init; }
    }
}
