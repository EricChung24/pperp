using System.Text.Json;
using Dapper;
using Npgsql;
using Pperp.Api.Errors;

namespace Pperp.Api.Features.Shipping;

/// <summary>
/// 出貨：照預留揀貨、拆零、包裝檢查、扣庫存、產生應收。
///
/// 同一筆交易裡依序做：
///   1. 鎖住訂單和這次要出的每一筆預留
///   2. 掃到的批號要和預留的一樣，不一樣就擋下（防拿錯捲）
///   3. 包裝檢查：產業設定說要打勾的項目都要打勾
///   4. 每一筆預留：
///      a. 先把預留改成「已揀」（觸發器把已預留扣回去）
///      b. 整捲只出一部分 → 拆零：從母批扣、建子批、子批加回同一格
///      c. 寫出貨明細和 ship 流水（餘額扣掉）
///      ※ 順序很重要：要先放掉預留再扣庫存，不然會變成「已預留大於在庫」被資料庫擋下
///   5. 更新訂單已出數量與狀態，出完的批標成「已用完」
///   6. 產生應收帳款
/// </summary>
public class ShippingService(NpgsqlDataSource db)
{
    public async Task<ShipResult> ShipAsync(ShipRequest req)
    {
        if (req.Lines is null || req.Lines.Count == 0)
            throw ApiException.BadRequest("NO_LINES", "出貨至少要有一行");
        if (req.Lines.Select(l => l.ReservationId).Distinct().Count() != req.Lines.Count)
            throw ApiException.BadRequest("DUPLICATE_RESERVATION", "同一筆預留只能出現一次");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // ---- 1. 鎖住訂單 ----
        var so = await conn.QuerySingleOrDefaultAsync<SoRow>(
            """
            SELECT so.id, so.code, so.status, so.customer_id, p.payment_terms_days
            FROM sales_orders so JOIN partners p ON p.id = so.customer_id
            WHERE so.id = @SoId FOR UPDATE OF so
            """, new { req.SoId }, tx)
            ?? throw ApiException.NotFound($"訂單 {req.SoId}");

        if (so.Status is not ("reserved" or "short" or "partially_shipped"))
            throw ApiException.Conflict("SO_NOT_SHIPPABLE", $"訂單 {so.Code} 目前是 {so.Status}，要先預留才能出貨");

        // ---- 1b. 鎖住這次要出的預留，順便帶出批和品項資料 ----
        var picks = new List<PickRow>();
        foreach (var line in req.Lines)
        {
            var pick = await conn.QuerySingleOrDefaultAsync<PickRow>(
                """
                SELECT r.id AS reservation_id, r.status, r.qty_base, r.location_id, r.so_line_id,
                       sol.so_id, sol.unit_price, sol.qty AS line_qty, sol.qty_base AS line_qty_base,
                       t.id AS lot_id, t.code AS lot_code, t.is_split, t.supplier_lot_no, t.track_date_label,
                       t.track_date, t.supplier_id,
                       i.id AS item_id, i.code AS item_code, i.base_uom_id, i.lot_input, i.extra AS item_extra,
                       l.code AS location_code, l.warehouse_id
                FROM reservations r
                JOIN sales_order_lines sol ON sol.id = r.so_line_id
                JOIN lots t ON t.id = r.lot_id
                JOIN items i ON i.id = r.item_id
                JOIN locations l ON l.id = r.location_id
                WHERE r.id = @ReservationId
                FOR UPDATE OF r
                """, new { line.ReservationId }, tx)
                ?? throw ApiException.NotFound($"預留 {line.ReservationId}");

            if (pick.SoId != so.Id)
                throw ApiException.BadRequest("WRONG_ORDER", $"預留 {line.ReservationId} 不屬於訂單 {so.Code}");
            if (pick.Status != "active")
                throw ApiException.Conflict("RESERVATION_NOT_ACTIVE", $"預留 {line.ReservationId} 目前是 {pick.Status}，不能出貨");

            // ---- 2. 掃到的要和預留的是同一批 ----
            var scannedLotCode = await ResolveScannedLotAsync(conn, tx, line.ScannedCode);
            if (scannedLotCode != pick.LotCode)
                throw ApiException.Conflict("WRONG_LOT",
                    $"掃到的是 {scannedLotCode ?? line.ScannedCode}，這張單指定的是 {pick.LotCode}（{pick.LocationCode}）",
                    new { scanned = line.ScannedCode, expected = pick.LotCode, location = pick.LocationCode });

            picks.Add(pick);
        }

        // ---- 3. 包裝檢查 ----
        var profile = await conn.QuerySingleOrDefaultAsync<ProfileRow>(
            "SELECT pack_checklist, rules FROM industry_profile WHERE is_active", transaction: tx);
        var requiredChecks = RequiredPackChecks(profile?.PackChecklist, picks.Select(p => p.ItemExtra));
        var checks = req.PackChecks ?? new Dictionary<string, bool>();
        var missing = requiredChecks.Where(c => !checks.TryGetValue(c, out var ok) || !ok).ToList();
        if (missing.Count > 0)
            throw ApiException.Unprocessable("PACK_CHECK_MISSING",
                $"包裝檢查還沒做完：{string.Join("、", missing.Select(PackCheckName))}", new { missing });

        // ---- 建出貨單表頭（先是「揀貨中」，全部寫完才改「已出貨」）----
        var warehouseId = picks[0].WarehouseId;
        var shipment = await conn.QuerySingleAsync<(long Id, string Code)>(
            """
            INSERT INTO shipments (code, status, so_id, warehouse_id, carrier, tracking_no, created_by)
            VALUES (next_doc_code('shipment', 'SH'), 'picking', @SoId, @warehouseId, @Carrier, @TrackingNo, @UserId)
            RETURNING id, code
            """, new { req.SoId, warehouseId, req.Carrier, req.TrackingNo, req.UserId }, tx);

        var shipped = new List<ShippedLine>();
        var touchedLotIds = new List<long>();
        decimal receivable = 0;
        short lineNo = 0;

        foreach (var p in picks)
        {
            lineNo++;

            // 鎖住這一格的餘額，看這捲現在有多少
            var onHand = await conn.QuerySingleAsync<decimal>(
                """
                SELECT qty_on_hand_base FROM stock_balances
                WHERE item_id = @ItemId AND lot_id = @LotId AND location_id = @LocationId
                FOR UPDATE
                """, new { p.ItemId, p.LotId, p.LocationId }, tx);

            // ---- 4a. 預留改成已揀（觸發器把「已預留」扣回去）----
            await conn.ExecuteAsync(
                "UPDATE reservations SET status = 'picked', updated_by = @UserId WHERE id = @ReservationId",
                new { req.UserId, p.ReservationId }, tx);

            // ---- 4b. 要不要拆零：掃原廠標籤的整捲，只出一部分時才拆 ----
            var shipLotId = p.LotId;
            var shipLotCode = p.LotCode;
            string? splitFrom = null;
            if (p.LotInput == "scan" && !p.IsSplit && p.QtyBase < onHand)
            {
                (shipLotId, shipLotCode) = await SplitAsync(conn, tx, p, shipment.Id, req.UserId, profile?.Rules);
                splitFrom = p.LotCode;
            }

            touchedLotIds.Add(p.LotId);
            touchedLotIds.Add(shipLotId);

            // ---- 4c. 出貨明細 + ship 流水（餘額扣掉）----
            var shipmentLineId = await conn.QuerySingleAsync<long>(
                """
                INSERT INTO shipment_lines (shipment_id, line_no, item_id, uom_id, qty, qty_base, so_line_id,
                                            reservation_id, lot_id, from_location_id, is_split, created_by)
                VALUES (@ShipmentId, @LineNo, @ItemId, @BaseUomId, @QtyBase, @QtyBase, @SoLineId,
                        @ReservationId, @ShipLotId, @LocationId, @IsSplit, @UserId)
                RETURNING id
                """,
                new
                {
                    ShipmentId = shipment.Id, LineNo = lineNo, p.ItemId, p.BaseUomId, p.QtyBase, p.SoLineId,
                    p.ReservationId, ShipLotId = shipLotId, p.LocationId, IsSplit = splitFrom is not null || p.IsSplit, req.UserId
                }, tx);

            await conn.ExecuteAsync(
                """
                INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                                         doc_type, doc_id, doc_line_id, user_id)
                VALUES ('ship', @ItemId, @ShipLotId, @LocationId, NULL, @QtyBase, 'shipment', @ShipmentId, @shipmentLineId, @UserId)
                """,
                new { p.ItemId, ShipLotId = shipLotId, p.LocationId, p.QtyBase, ShipmentId = shipment.Id, shipmentLineId, req.UserId }, tx);

            // ---- 5a. 訂單已出數量 ----
            await conn.ExecuteAsync(
                "UPDATE sales_order_lines SET qty_shipped_base = qty_shipped_base + @QtyBase WHERE id = @SoLineId",
                new { p.QtyBase, p.SoLineId }, tx);

            // 單價是訂單那一行的單位價（例如每盒），換成每個基本單位再乘
            receivable += Math.Round(p.QtyBase * p.UnitPrice * p.LineQty / p.LineQtyBase, 2);

            shipped.Add(new ShippedLine(shipmentLineId, p.ItemCode, shipLotCode, splitFrom is not null || p.IsSplit,
                splitFrom, p.LocationCode, p.QtyBase));
        }

        // ---- 5b. 全部出完的批（母批和拆出來的子批）標成「已用完」----
        await conn.ExecuteAsync(
            """
            UPDATE lots t SET status = 'depleted'
            WHERE t.id = ANY(@LotIds) AND t.status = 'available'
              AND NOT EXISTS (SELECT 1 FROM stock_balances b WHERE b.lot_id = t.id AND b.qty_on_hand_base > 0)
            """, new { LotIds = touchedLotIds.ToArray() }, tx);

        // 出貨單改成已出貨
        await conn.ExecuteAsync(
            """
            UPDATE shipments SET status = 'shipped', shipped_at = now(), pack_checks = @PackChecks::jsonb
            WHERE id = @Id
            """, new { PackChecks = JsonSerializer.Serialize(checks), shipment.Id }, tx);

        // ---- 5c. 訂單狀態 ----
        var soStatus = await conn.QuerySingleAsync<string>(
            """
            UPDATE sales_orders SET status = CASE
                WHEN (SELECT bool_and(qty_shipped_base >= qty_base) FROM sales_order_lines WHERE so_id = @Id)
                THEN 'shipped' ELSE 'partially_shipped' END
            WHERE id = @Id RETURNING status
            """, new { so.Id }, tx);

        // ---- 6. 應收帳款 ----
        await conn.ExecuteAsync(
            """
            INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, status, created_by)
            VALUES ('receivable', @CustomerId, 'shipment', @ShipmentId, @Amount, current_date + @Days,
                    CASE WHEN @Days = 0 THEN 'settled' ELSE 'open' END, @UserId)
            """,
            new { so.CustomerId, ShipmentId = shipment.Id, Amount = receivable, Days = so.PaymentTermsDays ?? 0, req.UserId }, tx);

        await tx.CommitAsync();
        return new ShipResult(shipment.Id, shipment.Code, soStatus, receivable, shipped);
    }

    // -----------------------------------------------------------------
    // 拆零：從母批拆出這次要出的數量，變成一個新的子批
    // -----------------------------------------------------------------
    private static async Task<(long Id, string Code)> SplitAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PickRow p, long shipmentId, long userId, string? rulesJson)
    {
        // 子批編號：母批號 + 流水號，例如 R-0102-2
        var n = await conn.QuerySingleAsync<int>(
            "SELECT COUNT(*) + 1 FROM lots WHERE parent_lot_id = @LotId", new { p.LotId }, tx);
        var childCode = $"{p.LotCode}-{n}";

        // 濕敏件：拆封後能放多久，依產業設定的規則算
        var floorHours = FloorLifeHours(rulesJson, p.ItemExtra);

        var child = await conn.QuerySingleAsync<(long Id, string Code)>(
            """
            INSERT INTO lots (code, item_id, parent_lot_id, supplier_lot_no, track_date_label, track_date,
                              supplier_id, status, is_split, opened_at, exposure_deadline, created_by)
            VALUES (@childCode, @ItemId, @LotId, @SupplierLotNo, @TrackDateLabel, @TrackDate,
                    @SupplierId, 'available', true, now(),
                    CASE WHEN @floorHours::int IS NULL THEN NULL ELSE now() + make_interval(hours => @floorHours::int) END,
                    @userId)
            RETURNING id, code
            """,
            new { childCode, p.ItemId, p.LotId, p.SupplierLotNo, p.TrackDateLabel, p.TrackDate, p.SupplierId, floorHours, userId }, tx);

        // 兩筆流水：母批從這一格扣掉，子批加回同一格
        await conn.ExecuteAsync(
            """
            INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                                     doc_type, doc_id, user_id)
            VALUES ('split_out', @ItemId, @LotId, @LocationId, NULL, @QtyBase, 'shipment', @shipmentId, @userId),
                   ('split_in',  @ItemId, @ChildId, NULL, @LocationId, @QtyBase, 'shipment', @shipmentId, @userId)
            """, new { p.ItemId, p.LotId, p.LocationId, p.QtyBase, ChildId = child.Id, shipmentId, userId }, tx);

        await conn.ExecuteAsync(
            """
            INSERT INTO lot_events (lot_id, event_type, doc_type, doc_id, note, user_id)
            VALUES (@Id, 'opened', 'shipment', @shipmentId, '揀貨拆零，母批 ' || @ParentCode, @userId)
            """, new { child.Id, shipmentId, ParentCode = p.LotCode, userId }, tx);

        return child;
    }

    /// <summary>
    /// 包裝檢查要哪些項目。產業設定寫法：
    /// [{"when": {"extra.msl": ["2","3"]}, "checks": ["desiccant","humidity_card","vacuum_seal"]}]
    /// 意思是「品項的 extra.msl 是 2 或 3 時，要檢查這三項」。
    /// </summary>
    public static HashSet<string> RequiredPackChecks(string? checklistJson, IEnumerable<string?> itemExtras)
    {
        var required = new HashSet<string>();
        if (string.IsNullOrWhiteSpace(checklistJson)) return required;

        using var checklist = JsonDocument.Parse(checklistJson);
        foreach (var itemExtraJson in itemExtras)
        {
            using var extra = JsonDocument.Parse(string.IsNullOrWhiteSpace(itemExtraJson) ? "{}" : itemExtraJson);
            foreach (var rule in checklist.RootElement.EnumerateArray())
            {
                var matches = rule.GetProperty("when").EnumerateObject().All(cond =>
                {
                    var key = cond.Name.StartsWith("extra.") ? cond.Name["extra.".Length..] : cond.Name;
                    if (!extra.RootElement.TryGetProperty(key, out var actual)) return false;
                    return cond.Value.EnumerateArray().Any(allowed => allowed.ToString() == actual.ToString());
                });
                if (matches)
                    foreach (var c in rule.GetProperty("checks").EnumerateArray())
                        required.Add(c.GetString()!);
            }
        }
        return required;
    }

    /// <summary>濕敏等級對應的拆封後可放時數，例如 MSL 3 = 168 小時。</summary>
    private static int? FloorLifeHours(string? rulesJson, string? itemExtraJson)
    {
        if (string.IsNullOrWhiteSpace(rulesJson) || string.IsNullOrWhiteSpace(itemExtraJson)) return null;
        using var rules = JsonDocument.Parse(rulesJson);
        using var extra = JsonDocument.Parse(itemExtraJson);
        if (!extra.RootElement.TryGetProperty("msl", out var msl)) return null;
        if (!rules.RootElement.TryGetProperty("msl_floor_life_hours", out var table)) return null;
        return table.TryGetProperty(msl.ToString(), out var hours) ? hours.GetInt32() : null;
    }

    /// <summary>掃到的可能是內部條碼（PP:LOT:14）、外部條碼或直接打批號，一律換成批號。</summary>
    private static async Task<string?> ResolveScannedLotAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string scanned) =>
        await conn.QuerySingleOrDefaultAsync<string?>(
            """
            SELECT t.code FROM barcodes b JOIN lots t ON t.id = b.target_id
            WHERE b.code = @scanned AND b.target_type = 'lot' AND b.is_active
            UNION ALL
            SELECT code FROM lots WHERE code = @scanned
            LIMIT 1
            """, new { scanned = scanned?.Trim() ?? "" }, tx);

    private static string PackCheckName(string code) => code switch
    {
        "desiccant" => "乾燥包",
        "humidity_card" => "濕度卡",
        "vacuum_seal" => "真空封口",
        "battery_separate" => "電池分開包",
        "battery_label" => "電池標示",
        _ => code
    };

    private sealed class SoRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Status { get; init; } = "";
        public long CustomerId { get; init; }
        public int? PaymentTermsDays { get; init; }
    }

    private sealed class ProfileRow
    {
        public string? PackChecklist { get; init; }
        public string? Rules { get; init; }
    }

    private sealed class PickRow
    {
        public long ReservationId { get; init; }
        public string Status { get; init; } = "";
        public decimal QtyBase { get; init; }
        public long LocationId { get; init; }
        public long SoLineId { get; init; }
        public long SoId { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal LineQty { get; init; }
        public decimal LineQtyBase { get; init; }
        public long LotId { get; init; }
        public string LotCode { get; init; } = "";
        public bool IsSplit { get; init; }
        public string? SupplierLotNo { get; init; }
        public string? TrackDateLabel { get; init; }
        public DateTime TrackDate { get; init; }
        public long SupplierId { get; init; }
        public long ItemId { get; init; }
        public string ItemCode { get; init; } = "";
        public long BaseUomId { get; init; }
        public string LotInput { get; init; } = "";
        public string? ItemExtra { get; init; }
        public string LocationCode { get; init; } = "";
        public long WarehouseId { get; init; }
    }
}
