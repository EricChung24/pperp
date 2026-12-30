using Dapper;
using Npgsql;
using Pperp.Api.Errors;

namespace Pperp.Api.Shared;

/// <summary>
/// 檢驗、烘烤、報廢、退貨都會用到的小工具：
/// 查角色、改批的狀態（同時留紀錄）、寫庫存流水、找隔離區的庫存。
/// 都要在呼叫端的交易裡用，出錯就整筆撤銷。
/// </summary>
public static class LotOps
{
    /// <summary>這個人要有其中一個角色，沒有就丟 403。</summary>
    public static async Task RequireRoleAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long userId,
        string[] roles, string code, string message)
    {
        var ok = await conn.QuerySingleAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM user_roles ur JOIN roles r ON r.id = ur.role_id
                           JOIN users u ON u.id = ur.user_id
                           WHERE ur.user_id = @userId AND u.is_active AND r.code = ANY(@roles))
            """, new { userId, roles }, tx);
        if (!ok) throw new ApiException(StatusCodes.Status403Forbidden, code, message);
    }

    /// <summary>
    /// 簽核三步檢查：要帶主管、不能自己簽自己、簽的人要是主管。
    /// 通過就寫一筆已核准的 approvals，回傳它的 id。
    /// </summary>
    public static async Task<long> ApproveAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        string docType, long docId, long requestedBy, long? approverId, string comment, string what)
    {
        if (approverId is null)
            throw ApiException.BadRequest("APPROVAL_REQUIRED", $"{what}要主管一起簽核（請帶 approverId）");
        if (approverId == requestedBy)
            throw ApiException.Conflict("SELF_APPROVAL", $"不能自己簽自己的{what}，請找另一位主管簽核");
        await RequireRoleAsync(conn, tx, approverId.Value, ["manager"], "NOT_APPROVER", "簽核要由主管來簽");

        return await conn.QuerySingleAsync<long>(
            """
            INSERT INTO approvals (doc_type, doc_id, requested_by, approver_id, status, decided_at, comment)
            VALUES (@docType, @docId, @requestedBy, @approverId, 'approved', now(), @comment)
            RETURNING id
            """, new { docType, docId, requestedBy, approverId, comment }, tx);
    }

    /// <summary>改批的狀態，並在 lot_events 留一筆「從什麼改成什麼、為什麼」。</summary>
    public static async Task SetLotStatusAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long lotId,
        string from, string to, string docType, long docId, string note, long userId)
    {
        await conn.ExecuteAsync("UPDATE lots SET status = @to, updated_by = @userId WHERE id = @lotId",
            new { to, userId, lotId }, tx);
        await conn.ExecuteAsync(
            """
            INSERT INTO lot_events (lot_id, event_type, from_status, to_status, doc_type, doc_id, note, user_id)
            VALUES (@lotId, 'status_changed', @from, @to, @docType, @docId, @note, @userId)
            """, new { lotId, from, to, docType, docId, note, userId }, tx);
    }

    /// <summary>寫一筆庫存流水；觸發器會自動更新各儲位的餘額。</summary>
    public static Task MoveAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string moveType, long itemId, long lotId,
        long? from, long? to, decimal qty, string docType, long docId, long userId, string? note, long? docLineId = null) =>
        conn.ExecuteAsync(
            """
            INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                                     doc_type, doc_id, doc_line_id, user_id, note)
            VALUES (@moveType, @itemId, @lotId, @from, @to, @qty, @docType, @docId, @docLineId, @userId, @note)
            """, new { moveType, itemId, lotId, from, to, qty, docType, docId, docLineId, userId, note }, tx);

    /// <summary>這一批在隔離區有哪些儲位、各有多少（鎖住，避免同時被別人扣）。</summary>
    public static async Task<List<StockAt>> QuarantineStockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long lotId) =>
        (await conn.QueryAsync<StockAt>(
            """
            SELECT b.location_id, l.code AS location_code, b.qty_on_hand_base AS qty_base
            FROM stock_balances b JOIN locations l ON l.id = b.location_id
            WHERE b.lot_id = @lotId AND l.zone_type = 'quarantine' AND b.qty_on_hand_base > 0
            ORDER BY b.location_id
            FOR UPDATE OF b
            """, new { lotId }, tx)).ToList();

    /// <summary>這一批全部儲位加起來還有多少。</summary>
    public static Task<decimal> TotalOnHandAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long lotId) =>
        conn.QuerySingleAsync<decimal>(
            "SELECT COALESCE(SUM(qty_on_hand_base), 0) FROM stock_balances WHERE lot_id = @lotId", new { lotId }, tx);

    /// <summary>
    /// 從隔離區扣掉 qty：一個儲位不夠就接著扣下一個。
    /// 回傳扣了哪些儲位，例如「QRT」。
    /// </summary>
    public static async Task<List<string>> TakeFromQuarantineAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        List<StockAt> stock, string moveType, long itemId, long lotId, decimal qty,
        string docType, long docId, long userId, string? note, long? docLineId = null)
    {
        var used = new List<string>();
        var left = qty;
        foreach (var s in stock)
        {
            if (left <= 0) break;
            var take = Math.Min(left, s.QtyBase);
            if (take <= 0) continue;
            await MoveAsync(conn, tx, moveType, itemId, lotId, s.LocationId, null, take, docType, docId, userId, note, docLineId);
            s.QtyBase -= take;
            left -= take;
            used.Add(s.LocationCode);
        }
        return used;
    }

    /// <summary>
    /// 確認是可以放貨的一般儲位：在同一個倉庫、啟用中、保管條件對得上（例如濕敏件要防潮）。
    /// </summary>
    public static async Task<(long Id, string Code)> CheckStorageLocationAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        long locationId, long warehouseId, long itemId)
    {
        var loc = await conn.QuerySingleOrDefaultAsync<(long Id, string Code, long WarehouseId, string ZoneType, string[] StorageTags, bool IsActive)>(
            "SELECT id, code, warehouse_id, zone_type, storage_tags, is_active FROM locations WHERE id = @locationId",
            new { locationId }, tx);
        if (loc.Id == 0) throw ApiException.NotFound($"儲位 {locationId}");
        if (loc.WarehouseId != warehouseId || loc.ZoneType != "storage" || !loc.IsActive)
            throw ApiException.Conflict("BAD_LOCATION", $"{loc.Code} 不是這個倉庫可以放貨的一般儲位");

        var item = await conn.QuerySingleAsync<(string Code, string? StorageTag)>(
            "SELECT code, storage_tag FROM items WHERE id = @itemId", new { itemId }, tx);
        if (item.StorageTag is not null && !loc.StorageTags.Contains(item.StorageTag))
            throw ApiException.Conflict("STORAGE_MISMATCH",
                $"{item.Code} 要放「{Words.StorageTag(item.StorageTag)}」儲位，{loc.Code} 沒有這個條件",
                new { required = item.StorageTag, location = loc.Code, locationTags = loc.StorageTags });
        return (loc.Id, loc.Code);
    }

    /// <summary>
    /// 從母批拆出一個子批：寫 split_out（母批扣）＋ split_in（子批加），兩筆都在同一個儲位。
    /// 子批編號是「母批-序號」，追溯日期、供應商都照抄母批。回傳子批的 id 和編號。
    /// </summary>
    public static async Task<(long Id, string Code)> SplitLotAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        long parentLotId, long locationId, decimal qty, string childStatus,
        string docType, long docId, long userId, string note)
    {
        var parent = await conn.QuerySingleAsync<(string Code, long ItemId)>(
            "SELECT code, item_id FROM lots WHERE id = @parentLotId", new { parentLotId }, tx);
        var n = await conn.QuerySingleAsync<int>(
            "SELECT COUNT(*) + 1 FROM lots WHERE parent_lot_id = @parentLotId", new { parentLotId }, tx);
        var code = $"{parent.Code}-{n}";
        var id = await conn.QuerySingleAsync<long>(
            """
            INSERT INTO lots (code, item_id, parent_lot_id, supplier_lot_no, track_date_label, track_date,
                              supplier_id, status, is_split, opened_at, exposure_deadline, created_by)
            SELECT @code, item_id, id, supplier_lot_no, track_date_label, track_date,
                   supplier_id, @childStatus, true, opened_at, exposure_deadline, @userId
            FROM lots WHERE id = @parentLotId
            RETURNING id
            """, new { code, childStatus, userId, parentLotId }, tx);

        await MoveAsync(conn, tx, "split_out", parent.ItemId, parentLotId, locationId, null, qty, docType, docId, userId, note);
        await MoveAsync(conn, tx, "split_in", parent.ItemId, id, null, locationId, qty, docType, docId, userId, note);
        await conn.ExecuteAsync(
            """
            INSERT INTO lot_events (lot_id, event_type, to_status, doc_type, doc_id, note, user_id)
            VALUES (@id, 'status_changed', @childStatus, @docType, @docId, @note2, @userId)
            """, new { id, childStatus, docType, docId, note2 = $"從 {parent.Code} 拆出：{note}", userId }, tx);
        return (id, code);
    }

    /// <summary>這批在隔離區、還沒排進「退給供應商」退貨單的量。</summary>
    public static Task<decimal> WaitingSupplierReturnAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long lotId) =>
        conn.QuerySingleAsync<decimal>(
            """
            SELECT COALESCE(SUM(rl.qty_base - rl.qty_done_base), 0)
            FROM return_lines rl JOIN returns r ON r.id = rl.return_id
            WHERE rl.lot_id = @lotId AND r.direction = 'out' AND r.voided_at IS NULL
              AND r.status IN ('requested', 'partially_shipped')
            """, new { lotId }, tx);

    public sealed class StockAt
    {
        public long LocationId { get; init; }
        public string LocationCode { get; init; } = "";
        public decimal QtyBase { get; set; }
    }
}
