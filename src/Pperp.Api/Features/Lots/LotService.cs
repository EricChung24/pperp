using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Lots;

/// <summary>
/// 一批貨在檢驗之後的處理：
///   烘烤完成 → 進料檢驗來的：送回待檢，開一筆新的檢驗等人重驗
///              客戶退回來的：放回隔離，等主管放行
///   報廢     → 隔離中的貨經主管簽核後扣掉
///   放行     → 隔離中的貨經主管簽核後放回儲位、恢復可用
/// </summary>
public class LotService(NpgsqlDataSource db)
{
    private static readonly string[] Handlers = ["warehouse", "qc", "manager"];

    // =================================================================
    // 烘烤完成
    // =================================================================
    public async Task<BakeResult> BakeAsync(long lotId, BakeRequest req)
    {
        if (req.Hours <= 0 || req.TemperatureC <= 0)
            throw ApiException.BadRequest("BAD_BAKE", "烘烤時數和溫度都要大於 0");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var lot = await LockLotAsync(conn, tx, lotId);
        if (lot.Status != "needs_bake")
            throw ApiException.Conflict("LOT_NOT_NEEDS_BAKE",
                $"{lot.Code} 目前是「{Words.LotStatus(lot.Status)}」，不是需烘烤的狀態", new { lot.Status });

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, Handlers, "NOT_ALLOWED", "只有倉管、品檢或主管可以登記烘烤");

        // 進料檢驗來的：重驗要接在原本的檢驗後面，用同一行收貨
        // 沒有檢驗紀錄的（例如客戶退回判要烘烤）：烘完放回隔離，等主管放行
        var receiptLineId = await conn.QuerySingleOrDefaultAsync<long?>(
            "SELECT receipt_line_id FROM inspections WHERE lot_id = @lotId ORDER BY id DESC LIMIT 1", new { lotId }, tx);

        // 1. 烘烤紀錄
        var note = $"烘烤 {req.TemperatureC:0.#}°C {req.Hours:0.#} 小時" + (string.IsNullOrWhiteSpace(req.Note) ? "" : $"，{req.Note}");
        await conn.ExecuteAsync(
            """
            INSERT INTO lot_events (lot_id, event_type, doc_type, doc_id, note, user_id)
            VALUES (@lotId, 'baked', 'lot', @lotId, @note, @UserId)
            """, new { lotId, note, req.UserId }, tx);

        // 2. 烘完等於重新密封：拆封時間、在空氣中的期限歸零
        await conn.ExecuteAsync(
            "UPDATE lots SET opened_at = NULL, exposure_deadline = NULL WHERE id = @lotId", new { lotId }, tx);

        if (receiptLineId is null)
        {
            await LotOps.SetLotStatusAsync(conn, tx, lotId, "needs_bake", "quarantined", "lot", lotId,
                $"{note}，放回隔離等放行", req.UserId);
            await tx.CommitAsync();
            return new BakeResult(lot.Code, "quarantined", null,
                $"烘完了，請品檢確認後用放行 API 放回儲位：POST /api/lots/{lotId}/release");
        }

        // 3. 開一筆新的檢驗，批回到待檢
        var inspectionId = await conn.QuerySingleAsync<long>(
            """
            INSERT INTO inspections (receipt_line_id, lot_id, status, created_by)
            VALUES (@receiptLineId, @lotId, 'pending', @UserId)
            RETURNING id
            """, new { receiptLineId, lotId, req.UserId }, tx);

        await LotOps.SetLotStatusAsync(conn, tx, lotId, "needs_bake", "pending_inspection", "inspection", inspectionId,
            $"{note}，送回重新檢驗", req.UserId);

        await tx.CommitAsync();
        return new BakeResult(lot.Code, "pending_inspection", inspectionId,
            $"請另一位品檢重新判定：POST /api/inspections/{inspectionId}/judge");
    }

    // =================================================================
    // 報廢
    // =================================================================
    public async Task<ScrapResult> ScrapAsync(long lotId, ScrapRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Reason))
            throw ApiException.BadRequest("REASON_REQUIRED", "報廢一定要寫原因");
        if (req.QtyBase is <= 0)
            throw ApiException.BadRequest("BAD_QTY", "報廢數量要大於 0");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var lot = await LockLotAsync(conn, tx, lotId);
        if (lot.Status != "quarantined")
            throw ApiException.Conflict("LOT_NOT_QUARANTINED",
                $"{lot.Code} 目前是「{Words.LotStatus(lot.Status)}」；只有隔離中的貨可以報廢", new { lot.Status });

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, Handlers, "NOT_ALLOWED", "只有倉管、品檢或主管可以提出報廢");

        // 先看隔離區有多少、有多少已經排進退貨單等著退回供應商
        var stock = await LotOps.QuarantineStockAsync(conn, tx, lotId);
        var inQuarantine = stock.Sum(s => s.QtyBase);
        var waitingReturn = await conn.QuerySingleAsync<decimal>(
            """
            SELECT COALESCE(SUM(rl.qty_base - rl.qty_done_base), 0)
            FROM return_lines rl JOIN returns r ON r.id = rl.return_id
            WHERE rl.lot_id = @lotId AND r.direction = 'out' AND r.voided_at IS NULL
              AND r.status IN ('requested', 'partially_shipped')
            """, new { lotId }, tx);
        var canScrap = inQuarantine - waitingReturn;

        if (canScrap <= 0)
            throw ApiException.Conflict("NOTHING_TO_SCRAP",
                waitingReturn > 0
                    ? $"{lot.Code} 隔離中的 {inQuarantine:0.####} 都排在退貨單上等著退回供應商，請先處理退貨單"
                    : $"{lot.Code} 在隔離區已經沒有數量了",
                new { inQuarantine, waitingReturn });

        var qty = req.QtyBase ?? canScrap;
        if (qty > canScrap)
            throw ApiException.Conflict("OVER_SCRAP",
                $"最多只能報廢 {canScrap:0.####}（隔離區 {inQuarantine:0.####}，其中 {waitingReturn:0.####} 等著退回供應商）",
                new { inQuarantine, waitingReturn, canScrap });

        // 先檢查簽核的人，再開報廢單
        if (req.ApproverId is null)
            throw ApiException.BadRequest("APPROVAL_REQUIRED", "報廢要主管一起簽核（請帶 approverId）");
        if (req.ApproverId == req.UserId)
            throw ApiException.Conflict("SELF_APPROVAL", "不能自己簽自己的報廢，請找另一位主管簽核");

        var scrap = await conn.QuerySingleAsync<(long Id, string Code)>(
            """
            INSERT INTO scraps (code, lot_id, item_id, qty_base, reason, approver_id, created_by)
            VALUES (next_doc_code('scrap', 'SC'), @lotId, @ItemId, @qty, @Reason, @ApproverId, @UserId)
            RETURNING id, code
            """, new { lotId, lot.ItemId, qty, req.Reason, req.ApproverId, req.UserId }, tx);

        var approvalId = await LotOps.ApproveAsync(conn, tx, "scrap", scrap.Id, req.UserId, req.ApproverId,
            req.Reason!, "報廢");

        // 從隔離區扣掉，寫 scrap 流水
        var used = await LotOps.TakeFromQuarantineAsync(conn, tx, stock, "scrap", lot.ItemId, lotId, qty,
            "scrap", scrap.Id, req.UserId, req.Reason);

        // 這批一顆都不剩了 → 改成「報廢」
        var status = lot.Status;
        if (await LotOps.TotalOnHandAsync(conn, tx, lotId) == 0)
        {
            await LotOps.SetLotStatusAsync(conn, tx, lotId, "quarantined", "scrapped", "scrap", scrap.Id,
                $"報廢單 {scrap.Code}：{req.Reason}", req.UserId);
            status = "scrapped";
        }

        await tx.CommitAsync();
        return new ScrapResult(scrap.Id, scrap.Code, lot.Code, qty, used, status, inQuarantine - qty, approvalId);
    }

    // =================================================================
    // 放行
    // =================================================================
    public async Task<ReleaseResult> ReleaseAsync(long lotId, ReleaseRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Reason))
            throw ApiException.BadRequest("REASON_REQUIRED", "放行一定要寫原因");
        if (req.QtyBase is <= 0)
            throw ApiException.BadRequest("BAD_QTY", "放行數量要大於 0");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var lot = await LockLotAsync(conn, tx, lotId);
        if (lot.Status != "quarantined")
            throw ApiException.Conflict("LOT_NOT_QUARANTINED",
                $"{lot.Code} 目前是「{Words.LotStatus(lot.Status)}」；只有隔離中的貨需要放行", new { lot.Status });

        await LotOps.RequireRoleAsync(conn, tx, req.UserId, ["qc", "manager"], "NOT_ALLOWED", "只有品檢或主管可以提出放行");

        // 1. 主管簽核（不能自己簽自己）
        var approvalId = await LotOps.ApproveAsync(conn, tx, "lot_release", lotId, req.UserId, req.ApproverId,
            req.Reason!, "放行");

        // 2. 能放多少：隔離區的量，扣掉排在退貨單上等著退回供應商的
        var stock = await LotOps.QuarantineStockAsync(conn, tx, lotId);
        var inQuarantine = stock.Sum(s => s.QtyBase);
        var waitingReturn = await LotOps.WaitingSupplierReturnAsync(conn, tx, lotId);
        var canRelease = inQuarantine - waitingReturn;
        if (canRelease <= 0)
            throw ApiException.Conflict("NOTHING_TO_RELEASE",
                waitingReturn > 0
                    ? $"{lot.Code} 隔離中的 {inQuarantine:0.####} 都排在退貨單上，要放行請先調整退貨單"
                    : $"{lot.Code} 在隔離區已經沒有數量了",
                new { inQuarantine, waitingReturn });

        var qty = req.QtyBase ?? canRelease;
        if (qty > canRelease)
            throw ApiException.Conflict("OVER_RELEASE",
                $"最多只能放行 {canRelease:0.####}（隔離區 {inQuarantine:0.####}，其中 {waitingReturn:0.####} 等著退回供應商）",
                new { inQuarantine, waitingReturn, canRelease });

        // 3. 放回的儲位要對：同一個倉庫的一般儲位，保管條件對得上
        var warehouseId = await conn.QuerySingleAsync<long>(
            "SELECT warehouse_id FROM locations WHERE id = @Id", new { Id = stock[0].LocationId }, tx);
        var to = await LotOps.CheckStorageLocationAsync(conn, tx, req.ToLocationId, warehouseId, lot.ItemId);

        string releasedCode;
        string parentStatus;
        if (qty == inQuarantine)
        {
            // 整批放行：從隔離區搬到儲位，批改回可用
            foreach (var s in stock)
                await LotOps.MoveAsync(conn, tx, "release", lot.ItemId, lotId, s.LocationId, to.Id, s.QtyBase,
                    "approval", approvalId, req.UserId, req.Reason);
            await LotOps.SetLotStatusAsync(conn, tx, lotId, "quarantined", "available", "approval", approvalId,
                $"主管簽核放行：{req.Reason}", req.UserId);
            releasedCode = lot.Code;
            parentStatus = "available";
        }
        else
        {
            // 只放一部分：一批只能有一個狀態，所以把放行的量拆成新的子批
            var from = stock.FirstOrDefault(s => s.QtyBase >= qty)
                ?? throw ApiException.Conflict("SPLIT_ACROSS_LOCATIONS",
                    $"{lot.Code} 分散在好幾個隔離儲位，部分放行請一次只放一個儲位裡的量");
            var child = await LotOps.SplitLotAsync(conn, tx, lotId, from.LocationId, qty, "available",
                "approval", approvalId, req.UserId, $"主管簽核放行：{req.Reason}");
            await LotOps.MoveAsync(conn, tx, "release", lot.ItemId, child.Id, from.LocationId, to.Id, qty,
                "approval", approvalId, req.UserId, req.Reason);
            releasedCode = child.Code;
            parentStatus = "quarantined";
        }

        await tx.CommitAsync();
        return new ReleaseResult(lot.Code, releasedCode, qty, to.Code, parentStatus, inQuarantine - qty, approvalId);
    }

    // -----------------------------------------------------------------

    private static async Task<LotRow> LockLotAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long lotId) =>
        await conn.QuerySingleOrDefaultAsync<LotRow>(
            "SELECT id, code, item_id, status FROM lots WHERE id = @lotId FOR UPDATE", new { lotId }, tx)
        ?? throw ApiException.NotFound($"批 {lotId}");

    private sealed class LotRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public long ItemId { get; init; }
        public string Status { get; init; } = "";
    }
}
