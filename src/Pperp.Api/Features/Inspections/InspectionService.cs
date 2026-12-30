using System.Text.Json;
using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Inspections;

/// <summary>
/// 檢驗判定：待檢區的貨，驗完決定能不能賣。
///
/// 同一筆交易裡依序做：
///   1. 鎖住這筆檢驗、那一批貨，確認還沒判定過
///   2. 檢查人：驗的人要有品檢或主管角色，而且不能是收這批貨的人
///   3. 檢查表：產業設定要求的項目都要填；判合格的話每一項都要打勾
///   4. 不合格、部分合格要主管簽核，簽的人不能是驗的人（寫一筆 approvals）
///   5. 依結果處理這一批：
///        合格     → 批改「可用」，留在待檢區等上架
///        要烘烤   → 批改「需烘烤」
///        不合格   → 批改「隔離」，寫 quarantine 流水搬到隔離區
///        部分合格 → 拆批：不合格的數量拆成新的子批、搬到隔離區；母批改「可用」
///      每一次狀態變化都寫一筆 lot_events，每一次搬動都寫一筆 stock_moves
///   6. 選「退回供應商」就開一張退貨單草稿
///   7. 把判定結果寫回檢驗記錄，收貨單如果全部處理完就結案
/// </summary>
public class InspectionService(NpgsqlDataSource db)
{
    private static readonly string[] Results = ["pass", "fail", "partial", "bake"];

    public async Task<JudgeResult> JudgeAsync(long inspectionId, JudgeRequest req)
    {
        var result = req.Result?.Trim().ToLowerInvariant() ?? "";
        if (!Results.Contains(result))
            throw ApiException.BadRequest("BAD_RESULT", "判定結果只能是 pass（合格）、fail（不合格）、partial（部分合格）、bake（要先烘烤）");
        // 不合格的處理只有判不合格、部分合格時才看；沒寫就是只隔離
        var rejectAction = string.IsNullOrWhiteSpace(req.RejectAction) ? "quarantine" : req.RejectAction.Trim();
        if (rejectAction is not ("quarantine" or "return_to_supplier"))
            throw ApiException.BadRequest("BAD_REJECT_ACTION", "不合格的處理只能是 quarantine（隔離）或 return_to_supplier（隔離並退回供應商）");
        if (result != "pass" && string.IsNullOrWhiteSpace(req.Reason))
            throw ApiException.BadRequest("REASON_REQUIRED", "不是合格的話，一定要寫判定原因");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // ---- 1. 鎖住檢驗記錄和那一批貨 ----
        var x = await conn.QuerySingleOrDefaultAsync<InspectionRow>(
            """
            SELECT i.id, i.status, i.receipt_line_id, i.lot_id, i.created_by AS inspection_created_by,
                   t.code AS lot_code, t.status AS lot_status, t.item_id, t.supplier_id,
                   t.supplier_lot_no, t.track_date_label, t.track_date,
                   rl.received_location_id AS location_id, rl.receipt_id,
                   r.code AS receipt_code, r.created_by AS received_by,
                   it.code AS item_code, it.base_uom_id
            FROM inspections i
            JOIN lots t ON t.id = i.lot_id
            JOIN receipt_lines rl ON rl.id = i.receipt_line_id
            JOIN receipts r ON r.id = rl.receipt_id
            JOIN items it ON it.id = t.item_id
            WHERE i.id = @inspectionId
            FOR UPDATE OF i, t
            """, new { inspectionId }, tx)
            ?? throw ApiException.NotFound($"檢驗記錄 {inspectionId}");

        if (x.Status != "pending")
            throw ApiException.Conflict("ALREADY_JUDGED", $"{x.LotCode} 已經判定過了，不能再判一次");
        if (x.LotStatus != "pending_inspection")
            throw ApiException.Conflict("LOT_NOT_PENDING", $"{x.LotCode} 目前不是待檢狀態，不能判定");

        // ---- 2. 檢查人 ----
        // 收這批貨的人、送去烘烤後重驗的人，都不能自己驗
        if (x.ReceivedBy == req.InspectorId || x.InspectionCreatedBy == req.InspectorId)
            throw ApiException.Conflict("SAME_PERSON", "收這批貨或送烘烤的人不能自己驗，請換另一位品檢判定");
        await RequireRoleAsync(conn, tx, req.InspectorId, ["qc", "manager"], "NOT_INSPECTOR", "只有品檢或主管可以判定檢驗");

        // ---- 3. 檢查表 ----
        var checklist = req.Checklist ?? new Dictionary<string, bool>();
        var requiredItems = await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT inspection_checklist::text FROM industry_profile WHERE is_active", transaction: tx);
        var required = string.IsNullOrWhiteSpace(requiredItems)
            ? []
            : JsonSerializer.Deserialize<List<string>>(requiredItems!) ?? [];

        // 只收產業設定裡有的項目，打錯字的項目不會悄悄存進去
        var unknown = checklist.Keys.Where(k => !required.Contains(k)).ToList();
        if (required.Count > 0 && unknown.Count > 0)
            throw ApiException.Unprocessable("CHECKLIST_UNKNOWN",
                $"檢查表裡有不認得的項目：{string.Join("、", unknown)}", new { unknown, allowed = required });

        var missing = required.Where(k => !checklist.ContainsKey(k)).ToList();
        if (missing.Count > 0)
            throw ApiException.Unprocessable("CHECKLIST_INCOMPLETE",
                $"檢查表還沒填完：{string.Join("、", missing.Select(CheckName))}", new { missing });

        var failedItems = checklist.Where(c => !c.Value).Select(c => c.Key).ToList();
        if (result == "pass" && failedItems.Count > 0)
            throw ApiException.Unprocessable("CHECKLIST_FAILED",
                $"有項目沒通過，不能判合格：{string.Join("、", failedItems.Select(CheckName))}", new { failedItems });

        // ---- 4. 不合格、部分合格要主管簽核 ----
        long? approvalId = null;
        if (result is "fail" or "partial")
            approvalId = await LotOps.ApproveAsync(conn, tx, "inspection", inspectionId, req.InspectorId, req.ApproverId,
                req.Reason!, "判定");

        // ---- 5. 這一批現在在待檢區有多少 ----
        var qty = await conn.QuerySingleOrDefaultAsync<decimal?>(
            """
            SELECT qty_on_hand_base FROM stock_balances
            WHERE item_id = @ItemId AND lot_id = @LotId AND location_id = @LocationId
            FOR UPDATE
            """, new { x.ItemId, x.LotId, x.LocationId }, tx) ?? 0;
        if (qty <= 0)
            throw ApiException.Conflict("NOTHING_TO_INSPECT", $"{x.LotCode} 在待檢區已經沒有數量了");

        decimal passed = 0, failed = 0;
        string? rejectedLotCode = null;
        long rejectedLotId = 0;
        var quarantine = await QuarantineLocationAsync(conn, tx, x.LocationId);

        switch (result)
        {
            case "pass":
                passed = qty;
                await SetLotStatusAsync(conn, tx, x.LotId, "pending_inspection", "available", inspectionId, "進料檢驗合格", req.InspectorId);
                break;

            case "bake":
                await SetLotStatusAsync(conn, tx, x.LotId, "pending_inspection", "needs_bake", inspectionId, req.Reason!, req.InspectorId);
                break;

            case "fail":
                failed = qty;
                await SetLotStatusAsync(conn, tx, x.LotId, "pending_inspection", "quarantined", inspectionId, req.Reason!, req.InspectorId);
                await MoveAsync(conn, tx, "quarantine", x.ItemId, x.LotId, x.LocationId, quarantine, qty, inspectionId, req.InspectorId, req.Reason);
                rejectedLotId = x.LotId;
                rejectedLotCode = x.LotCode;
                break;

            case "partial":
                if (req.PassQtyBase is null || req.PassQtyBase <= 0 || req.PassQtyBase >= qty)
                    throw ApiException.BadRequest("BAD_PASS_QTY",
                        $"部分合格要寫合格的數量，而且要大於 0、小於這一批的 {qty:0.####}", new { total = qty });

                passed = req.PassQtyBase.Value;
                failed = qty - passed;

                // 不合格的數量拆成新的子批（例如 LOT-20261219-001-1，共用工具會寫 split_out、split_in 兩筆流水），
                // 再把子批搬到隔離區
                (rejectedLotId, rejectedLotCode) = await LotOps.SplitLotAsync(conn, tx, x.LotId, x.LocationId, failed,
                    "quarantined", "inspection", inspectionId, req.InspectorId, $"部分合格，不合格的部分：{req.Reason}");
                await MoveAsync(conn, tx, "quarantine", x.ItemId, rejectedLotId, x.LocationId, quarantine, failed, inspectionId, req.InspectorId, req.Reason);

                await SetLotStatusAsync(conn, tx, x.LotId, "pending_inspection", "available", inspectionId,
                    $"部分合格，合格 {passed:0.####}、不合格 {failed:0.####} 拆到 {rejectedLotCode}", req.InspectorId);
                break;
        }

        // ---- 6. 退回供應商：開退貨單草稿 ----
        string? returnCode = null;
        if (failed > 0 && rejectAction == "return_to_supplier")
        {
            var ret = await conn.QuerySingleAsync<(long Id, string Code)>(
                """
                INSERT INTO returns (code, status, direction, partner_id, receipt_id, reason_code, note, created_by)
                VALUES (next_doc_code('return', 'RT'), 'requested', 'out', @SupplierId, @ReceiptId, 'quality', @Reason, @InspectorId)
                RETURNING id, code
                """, new { x.SupplierId, x.ReceiptId, req.Reason, req.InspectorId }, tx);

            await conn.ExecuteAsync(
                """
                INSERT INTO return_lines (return_id, line_no, item_id, uom_id, qty, qty_base, lot_id, receipt_line_id, created_by)
                VALUES (@Id, 1, @ItemId, @BaseUomId, @failed, @failed, @rejectedLotId, @ReceiptLineId, @InspectorId)
                """, new { ret.Id, x.ItemId, x.BaseUomId, failed, rejectedLotId, x.ReceiptLineId, req.InspectorId }, tx);
            returnCode = ret.Code;
        }

        // ---- 7. 寫回檢驗記錄 ----
        await conn.ExecuteAsync(
            """
            UPDATE inspections
            SET status = 'done', result = @result, checklist = @Checklist::jsonb, reason = @Reason,
                qty_passed_base = @passed, qty_failed_base = @failed,
                inspector_id = @InspectorId, inspected_at = now(), updated_by = @InspectorId
            WHERE id = @inspectionId
            """,
            new { result, Checklist = JsonSerializer.Serialize(checklist), req.Reason, passed, failed, req.InspectorId, inspectionId }, tx);

        // 收貨單：每一行都上架了，或剩下的已經隔離、報廢 → 結案
        await conn.ExecuteAsync(
            """
            UPDATE receipts SET status = 'done'
            WHERE id = @ReceiptId AND status = 'putaway' AND NOT EXISTS (
                SELECT 1 FROM receipt_lines rl JOIN lots t ON t.id = rl.lot_id
                WHERE rl.receipt_id = @ReceiptId AND rl.putaway_location_id IS NULL
                  AND t.status NOT IN ('quarantined', 'scrapped'))
            """, new { x.ReceiptId }, tx);

        await tx.CommitAsync();

        var (lotStatus, lotLocation, nextStep) = result switch
        {
            "pass" => ("available", "待檢區", "可以上架了：POST /api/receipts/{id}/putaway"),
            "partial" => ("available", "待檢區", $"合格的 {passed:0.####} 可以上架；不合格的 {failed:0.####} 已拆到 {rejectedLotCode} 放隔離區"),
            "bake" => ("needs_bake", "待檢區", "送去烘烤，烘完再重新檢驗"),
            _ => ("quarantined", "隔離區", returnCode is null ? "已隔離，等主管決定退回或報廢" : $"已隔離，退貨單 {returnCode} 等出貨給供應商")
        };

        return new JudgeResult(inspectionId, result, x.LotCode, lotStatus, lotLocation, passed, failed,
            result == "partial" ? rejectedLotCode : null, returnCode, approvalId, nextStep);
    }

    /// <summary>一筆檢驗的明細，加上這次要檢查的項目（判定畫面用）。</summary>
    public async Task<InspectionDetail> GetAsync(long inspectionId)
    {
        await using var conn = await db.OpenConnectionAsync();
        var d = await conn.QuerySingleOrDefaultAsync<InspectionDetail>(
            """
            SELECT i.id AS inspection_id, i.status, i.result, i.reason,
                   t.code AS lot_code, t.status AS lot_status, it.code AS item_code, it.name AS item_name,
                   p.name AS supplier_name, t.supplier_lot_no, t.track_date_label,
                   COALESCE(b.qty_on_hand_base, rl.qty_base) AS qty_base, u.name AS uom_name,
                   r.code AS receipt_code, r.created_at AS received_at, ru.name AS received_by_name,
                   iu.name AS inspector_name
            FROM inspections i
            JOIN lots t ON t.id = i.lot_id
            JOIN items it ON it.id = t.item_id
            JOIN uoms u ON u.id = it.base_uom_id
            JOIN partners p ON p.id = t.supplier_id
            JOIN receipt_lines rl ON rl.id = i.receipt_line_id
            JOIN receipts r ON r.id = rl.receipt_id
            LEFT JOIN users ru ON ru.id = r.created_by
            LEFT JOIN users iu ON iu.id = i.inspector_id
            LEFT JOIN LATERAL (
                SELECT SUM(sb.qty_on_hand_base) AS qty_on_hand_base
                FROM stock_balances sb JOIN locations l ON l.id = sb.location_id
                WHERE sb.lot_id = t.id AND l.zone_type = 'inspection'
                HAVING SUM(sb.qty_on_hand_base) > 0) b ON true
            WHERE i.id = @inspectionId
            """, new { inspectionId })
            ?? throw ApiException.NotFound($"檢驗記錄 {inspectionId}");

        var items = await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT inspection_checklist::text FROM industry_profile WHERE is_active");
        var codes = string.IsNullOrWhiteSpace(items) ? [] : JsonSerializer.Deserialize<List<string>>(items!) ?? [];
        return d with { Checklist = codes.Select(c => new ChecklistItem(c, Words.CheckItem(c))).ToList() };
    }

    public async Task<IEnumerable<PendingInspection>> ListPendingAsync()
    {
        await using var conn = await db.OpenConnectionAsync();
        return await conn.QueryAsync<PendingInspection>(
            """
            SELECT i.id AS inspection_id, t.code AS lot_code, it.code AS item_code, it.name AS item_name,
                   p.name AS supplier_name, t.supplier_lot_no, t.track_date_label, rl.qty_base, u.name AS uom_name,
                   r.code AS receipt_code, r.created_at AS received_at, t.status AS lot_status
            FROM inspections i
            JOIN lots t ON t.id = i.lot_id
            JOIN items it ON it.id = t.item_id
            JOIN uoms u ON u.id = it.base_uom_id
            JOIN partners p ON p.id = t.supplier_id
            JOIN receipt_lines rl ON rl.id = i.receipt_line_id
            JOIN receipts r ON r.id = rl.receipt_id
            WHERE i.status = 'pending'
            ORDER BY r.created_at, i.id
            """);
    }

    // -----------------------------------------------------------------
    // 小工具
    // -----------------------------------------------------------------

    private static Task RequireRoleAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long userId,
        string[] roles, string code, string message) =>
        LotOps.RequireRoleAsync(conn, tx, userId, roles, code, message);

    private static async Task<long> QuarantineLocationAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long nearLocationId) =>
        await conn.QueryFirstOrDefaultAsync<long?>(
            """
            SELECT q.id FROM locations q
            JOIN locations near ON near.warehouse_id = q.warehouse_id
            WHERE near.id = @nearLocationId AND q.zone_type = 'quarantine' AND q.is_active
            ORDER BY q.id LIMIT 1
            """, new { nearLocationId }, tx)
        ?? throw ApiException.Conflict("NO_ZONE", "這個倉庫沒有設定隔離區的儲位");

    private static Task SetLotStatusAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long lotId,
        string from, string to, long inspectionId, string note, long userId) =>
        LotOps.SetLotStatusAsync(conn, tx, lotId, from, to, "inspection", inspectionId, note, userId);

    private static Task MoveAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string moveType, long itemId, long lotId,
        long? from, long? to, decimal qty, long inspectionId, long userId, string? note) =>
        LotOps.MoveAsync(conn, tx, moveType, itemId, lotId, from, to, qty, "inspection", inspectionId, userId, note);

    private static string CheckName(string code) => Words.CheckItem(code);

    private sealed class InspectionRow
    {
        public long Id { get; init; }
        public string Status { get; init; } = "";
        public long ReceiptLineId { get; init; }
        public long LotId { get; init; }
        public string LotCode { get; init; } = "";
        public string LotStatus { get; init; } = "";
        public long ItemId { get; init; }
        public long SupplierId { get; init; }
        public string? SupplierLotNo { get; init; }
        public string? TrackDateLabel { get; init; }
        public DateTime TrackDate { get; init; }
        public long LocationId { get; init; }
        public long ReceiptId { get; init; }
        public string ReceiptCode { get; init; } = "";
        public long? ReceivedBy { get; init; }
        public long? InspectionCreatedBy { get; init; }
        public string ItemCode { get; init; } = "";
        public long BaseUomId { get; init; }
    }
}
