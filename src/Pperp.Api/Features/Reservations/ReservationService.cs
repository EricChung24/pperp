using System.Text.Json;
using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Reservations;

/// <summary>
/// 預留：接單後先保留貨，避免一貨兩賣。
///
/// 同一筆交易裡依序做：
///   1. 鎖住訂單那一行，算還差多少要保留
///   2. 讀客戶對日期的要求（訂單那一行有寫就用它，沒寫用客戶主檔的）
///   3. 找候選的批：可用、在一般儲位、還有沒被保留的量、符合日期要求，最舊的排前面
///      並且用 FOR UPDATE 鎖住這些餘額，兩張訂單同時搶最後一捲只會有一張成功
///   4. 一批不夠就往下一批拿，直到夠為止
///   5. 寫 reservations（觸發器會自動把餘額的「已預留」加上去）
///   6. 更新訂單狀態：全部保留到 → reserved，不夠 → short
/// </summary>
public class ReservationService(NpgsqlDataSource db)
{
    public async Task<ReserveResult> ReserveAsync(ReserveRequest req)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // ---- 1. 鎖住訂單那一行 ----
        var line = await conn.QuerySingleOrDefaultAsync<SoLineRow>(
            """
            SELECT sol.id, sol.so_id, sol.item_id, sol.qty_base, sol.qty_shipped_base, sol.date_requirement,
                   so.code AS so_code, so.status AS so_status, p.date_requirement AS customer_requirement,
                   i.code AS item_code
            FROM sales_order_lines sol
            JOIN sales_orders so ON so.id = sol.so_id
            JOIN partners p ON p.id = so.customer_id
            JOIN items i ON i.id = sol.item_id
            WHERE sol.id = @SoLineId
            FOR UPDATE OF sol
            """, new { req.SoLineId }, tx)
            ?? throw ApiException.NotFound($"訂單明細 {req.SoLineId}");

        if (line.SoStatus is "cancelled" or "shipped" or "closed")
            throw ApiException.Conflict("SO_NOT_RESERVABLE", $"訂單 {line.SoCode} 目前是 {line.SoStatus}，不能再預留");

        // ---- 2. 客戶對日期的要求 ----
        var rule = DateRule.Parse(line.DateRequirement ?? line.CustomerRequirement);

        // ---- 2b. 有指定批的話，先把為什麼不能用講清楚 ----
        if (req.LotId is not null)
            await CheckChosenLotAsync(conn, tx, req.LotId.Value, line, rule, req.AllowSplitLots);

        var alreadyReserved = await conn.QuerySingleAsync<decimal>(
            "SELECT COALESCE(SUM(qty_base), 0) FROM reservations WHERE so_line_id = @Id AND status = 'active'",
            new { line.Id }, tx);
        // ---- 2c. 還差多少要保留 ----
        var needed = line.QtyBase - line.QtyShippedBase - alreadyReserved;
        if (needed <= 0)
            throw ApiException.Conflict("ALREADY_RESERVED", $"訂單 {line.SoCode} 這一行已經全部保留或出貨了");

        // ---- 3. 找候選的批，並鎖住這些餘額 ----
        var candidates = (await conn.QueryAsync<CandidateRow>(
            """
            SELECT b.id AS balance_id, b.lot_id, t.code AS lot_code, t.track_date, b.location_id,
                   l.code AS location_code, b.qty_on_hand_base - b.qty_reserved_base AS free_qty
            FROM stock_balances b
            JOIN lots t ON t.id = b.lot_id
            JOIN locations l ON l.id = b.location_id
            WHERE b.item_id = @ItemId
              AND t.status = 'available'
              AND l.zone_type = 'storage' AND l.is_pickable AND l.is_active
              AND b.qty_on_hand_base > b.qty_reserved_base
              AND (@AllowSplit OR NOT t.is_split)
              AND (@LotId::bigint IS NULL OR t.id = @LotId)
              AND (@OldestAllowed::date IS NULL OR t.track_date >= @OldestAllowed)
              AND (@EarliestAllowed::date IS NULL OR t.track_date >= @EarliestAllowed)
            ORDER BY t.track_date, t.id, b.id
            FOR UPDATE OF b
            """,
            new
            {
                line.ItemId, AllowSplit = req.AllowSplitLots, req.LotId,
                OldestAllowed = rule.OldestAllowed, EarliestAllowed = rule.EarliestAllowed
            }, tx)).ToList();

        var available = candidates.Sum(c => c.FreeQty);
        if (available < needed && !req.AllowPartial)
            throw ApiException.Conflict("INSUFFICIENT_STOCK",
                $"可賣量不足：{line.ItemCode} 這一行還要 {needed:0.####}，符合條件的可賣量只有 {available:0.####}",
                new { needed, available, requirement = rule.Description });

        if (available == 0)
            throw ApiException.Conflict("INSUFFICIENT_STOCK",
                $"{line.ItemCode} 目前沒有符合條件的可賣量", new { needed, available, requirement = rule.Description });

        // ---- 4、5. 一批一批拿，寫預留 ----
        var made = new List<ReservationLine>();
        var remaining = needed;
        foreach (var c in candidates)
        {
            if (remaining <= 0) break;
            var take = Math.Min(remaining, c.FreeQty);

            var id = await conn.QuerySingleAsync<long>(
                """
                INSERT INTO reservations (so_line_id, item_id, lot_id, location_id, qty_base, created_by)
                VALUES (@SoLineId, @ItemId, @LotId, @LocationId, @Qty, @UserId)
                RETURNING id
                """,
                new { req.SoLineId, line.ItemId, c.LotId, c.LocationId, Qty = take, req.UserId }, tx);

            made.Add(new ReservationLine(id, c.LotId, c.LotCode, c.TrackDate, c.LocationCode, take));
            remaining -= take;
        }

        // ---- 6. 訂單狀態 ----
        var soStatus = await RefreshSoStatusAsync(conn, tx, line.SoId);

        await tx.CommitAsync();
        return new ReserveResult(line.SoId, line.SoCode, soStatus, needed, needed - remaining, remaining, made);
    }

    public async Task<ReleaseResult> ReleaseAsync(long reservationId, ReleaseRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Reason))
            throw ApiException.BadRequest("REASON_REQUIRED", "放掉預留要寫原因");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var r = await conn.QuerySingleOrDefaultAsync<(long Id, string Status, long SoId)>(
            """
            SELECT r.id, r.status, sol.so_id
            FROM reservations r JOIN sales_order_lines sol ON sol.id = r.so_line_id
            WHERE r.id = @reservationId FOR UPDATE OF r
            """, new { reservationId }, tx);
        if (r.Id == 0) throw ApiException.NotFound($"預留 {reservationId}");
        if (r.Status != "active")
            throw ApiException.Conflict("RESERVATION_NOT_ACTIVE", $"這筆預留目前是 {r.Status}，不能再放掉");

        // 觸發器會自動把餘額的「已預留」扣回去
        await conn.ExecuteAsync(
            "UPDATE reservations SET status = 'released', released_reason = @Reason, updated_by = @UserId WHERE id = @reservationId",
            new { req.Reason, req.UserId, reservationId }, tx);

        var soStatus = await RefreshSoStatusAsync(conn, tx, r.SoId);
        await tx.CommitAsync();
        return new ReleaseResult(reservationId, "released", soStatus);
    }

    // -----------------------------------------------------------------
    // 小工具
    // -----------------------------------------------------------------

    /// <summary>指定的批不能用時，講清楚是哪個原因。</summary>
    private static async Task CheckChosenLotAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, long lotId, SoLineRow line, DateRule rule, bool allowSplit)
    {
        var lot = await conn.QuerySingleOrDefaultAsync<(long Id, string Code, long ItemId, string Status, DateTime TrackDate, bool IsSplit)>(
            "SELECT id, code, item_id, status, track_date, is_split FROM lots WHERE id = @lotId",
            new { lotId }, tx);
        if (lot.Id == 0) throw ApiException.NotFound($"批 {lotId}");

        if (lot.ItemId != line.ItemId)
            throw ApiException.Conflict("WRONG_ITEM", $"批 {lot.Code} 不是 {line.ItemCode}");

        if (lot.Status != "available")
            throw ApiException.Conflict("LOT_NOT_AVAILABLE",
                $"批 {lot.Code} 目前是「{Words.LotStatus(lot.Status)}」，不能預留", new { lot.Status });

        if (lot.IsSplit && !allowSplit)
            throw ApiException.Conflict("SPLIT_LOT_NOT_ALLOWED", $"批 {lot.Code} 是拆零過的小包，這張訂單不收拆零料");

        if (!rule.Accepts(lot.TrackDate))
            throw ApiException.Conflict("DATE_REQUIREMENT_NOT_MET",
                $"批 {lot.Code} 的日期是 {lot.TrackDate:yyyy-MM-dd}，不符合客戶要求：{rule.Description}",
                new { trackDate = lot.TrackDate, requirement = rule.Description });
    }

    /// <summary>依每一行的保留與出貨情況，算出訂單狀態。</summary>
    private static Task<string> RefreshSoStatusAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long soId) =>
        conn.QuerySingleAsync<string>(
            """
            WITH x AS (
              SELECT sol.qty_base, sol.qty_shipped_base,
                     COALESCE((SELECT SUM(r.qty_base) FROM reservations r
                               WHERE r.so_line_id = sol.id AND r.status = 'active'), 0) AS reserved
              FROM sales_order_lines sol WHERE sol.so_id = @soId
            )
            UPDATE sales_orders SET status = CASE
                WHEN (SELECT bool_and(qty_shipped_base >= qty_base) FROM x) THEN 'shipped'
                WHEN (SELECT bool_and(qty_shipped_base + reserved >= qty_base) FROM x)
                     THEN CASE WHEN (SELECT SUM(qty_shipped_base) FROM x) > 0 THEN 'partially_shipped' ELSE 'reserved' END
                WHEN (SELECT SUM(reserved) + SUM(qty_shipped_base) FROM x) > 0 THEN 'short'
                ELSE 'new' END
            WHERE id = @soId
            RETURNING status
            """, new { soId }, tx);

    private sealed class SoLineRow
    {
        public long Id { get; init; }
        public long SoId { get; init; }
        public long ItemId { get; init; }
        public decimal QtyBase { get; init; }
        public decimal QtyShippedBase { get; init; }
        public string? DateRequirement { get; init; }
        public string SoCode { get; init; } = "";
        public string SoStatus { get; init; } = "";
        public string? CustomerRequirement { get; init; }
        public string ItemCode { get; init; } = "";
    }

    private sealed class CandidateRow
    {
        public long BalanceId { get; init; }
        public long LotId { get; init; }
        public string LotCode { get; init; } = "";
        public DateTime TrackDate { get; init; }
        public long LocationId { get; init; }
        public string LocationCode { get; init; } = "";
        public decimal FreeQty { get; init; }
    }
}

/// <summary>
/// 客戶對日期的要求，例如：
///   {"max_age_months": 24}      → Date Code 不能比兩年前更舊（半導體）
///   {"min_remaining_days": 180} → 效期至少還要 180 天（美妝）
/// </summary>
public record DateRule(DateTime? OldestAllowed, DateTime? EarliestAllowed, string Description)
{
    public bool Accepts(DateTime trackDate) =>
        (OldestAllowed is null || trackDate >= OldestAllowed) &&
        (EarliestAllowed is null || trackDate >= EarliestAllowed);

    public static DateRule Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new DateRule(null, null, "沒有要求");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var today = DateTime.Today;

        if (root.TryGetProperty("max_age_months", out var months))
            return new DateRule(today.AddMonths(-months.GetInt32()), null, $"日期在 {months.GetInt32()} 個月內");

        if (root.TryGetProperty("min_remaining_days", out var days))
            return new DateRule(null, today.AddDays(days.GetInt32()), $"效期至少還剩 {days.GetInt32()} 天");

        return new DateRule(null, null, "沒有要求");
    }
}
