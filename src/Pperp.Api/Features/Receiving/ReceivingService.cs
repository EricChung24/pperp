using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Receiving;

/// <summary>
/// 收貨與上架。
///
/// 收貨（ReceiveAsync）在同一筆交易裡依序做：
///   1. 鎖住採購單，確認可以收貨
///   2. 每一行：檢查不超收 → 建批 → 建收貨明細 → 寫 receive 流水（餘額由觸發器自動加）
///   3. 需要檢驗的建一筆待檢紀錄
///   4. 更新採購單已收數量與狀態、品項平均成本
///   5. 產生應付帳款
/// 任何一步出錯，整筆撤銷，資料庫不會留下收一半的單。
///
/// 上架（PutawayAsync）：從收貨區搬到儲位，檢查保管條件，全部上架完收貨單才算完成。
/// </summary>
public class ReceivingService(NpgsqlDataSource db)
{
    public async Task<ReceiveResult> ReceiveAsync(ReceiveRequest req)
    {
        if (req.Lines is null || req.Lines.Count == 0)
            throw ApiException.BadRequest("NO_LINES", "收貨單至少要有一行");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // ---- 1. 鎖住採購單（FOR UPDATE：別人同時收同一張單要排隊）----
        var po = await conn.QuerySingleOrDefaultAsync<PoRow>(
            """
            SELECT po.id, po.code, po.status, po.supplier_id, p.source_type, p.payment_terms_days
            FROM purchase_orders po
            JOIN partners p ON p.id = po.supplier_id
            WHERE po.id = @PoId
            FOR UPDATE OF po
            """, new { req.PoId }, tx)
            ?? throw ApiException.NotFound($"採購單 {req.PoId}");

        if (po.Status is not ("approved" or "partially_received"))
            throw ApiException.Conflict("PO_NOT_RECEIVABLE",
                $"採購單 {po.Code} 目前是 {po.Status}，要核准後才能收貨", new { po.Status });

        // 收貨區或待檢區：從這個倉庫找
        var receivingLoc = await FindZoneAsync(conn, tx, req.WarehouseId, "receiving");
        var inspectionLoc = await FindZoneAsync(conn, tx, req.WarehouseId, "inspection");

        // ---- 2. 建收貨單表頭 ----
        var anyInspection = req.Lines.Any(l => l.NeedsInspection ?? po.SourceType == "broker");
        var receipt = await conn.QuerySingleAsync<(long Id, string Code)>(
            """
            INSERT INTO receipts (code, status, po_id, warehouse_id, flow_mode, note, created_by)
            VALUES (next_doc_code('receipt', 'RC'), 'receiving', @PoId, @WarehouseId, @FlowMode, @Note, @UserId)
            RETURNING id, code
            """,
            new { req.PoId, req.WarehouseId, FlowMode = anyInspection ? "inspect" : "direct", req.Note, req.UserId }, tx);

        var lots = new List<ReceivedLot>();
        decimal payable = 0;
        short lineNo = 0;

        foreach (var line in req.Lines)
        {
            lineNo++;
            if (line.Qty <= 0)
                throw ApiException.BadRequest("BAD_QTY", $"第 {lineNo} 行的數量要大於 0");

            // ---- 2a. 讀採購單那一行（也鎖住，避免兩個人同時收超過）----
            var pl = await conn.QuerySingleOrDefaultAsync<PoLineRow>(
                """
                SELECT pl.id, pl.line_no, pl.item_id, pl.uom_id, pl.qty, pl.qty_base, pl.unit_price,
                       pl.qty_received_base, i.code AS item_code, i.tracking_mode, i.lot_input,
                       i.avg_cost
                FROM purchase_order_lines pl
                JOIN items i ON i.id = pl.item_id
                WHERE pl.id = @PoLineId AND pl.po_id = @PoId
                FOR UPDATE OF pl
                """, new { line.PoLineId, req.PoId }, tx)
                ?? throw ApiException.NotFound($"採購單 {po.Code} 的明細 {line.PoLineId}");

            // 採購單那一行的單位換算：例如 2 捲 = 5000 顆，換算率就是 2500
            var factor = pl.QtyBase / pl.Qty;
            var qtyBase = line.Qty * factor;

            // ---- 2b. 不能超收 ----
            if (pl.QtyReceivedBase + qtyBase > pl.QtyBase)
                throw ApiException.Conflict("OVER_RECEIVE",
                    $"{pl.ItemCode} 訂了 {pl.QtyBase:0.####}，已收 {pl.QtyReceivedBase:0.####}，這次再收 {qtyBase:0.####} 就超過了",
                    new { ordered = pl.QtyBase, received = pl.QtyReceivedBase, thisTime = qtyBase });

            // ---- 2c. 依品項設定檢查必填 ----
            if (pl.TrackingMode == "serial")
            {
                if (qtyBase != 1)
                    throw ApiException.BadRequest("SERIAL_QTY", $"{pl.ItemCode} 是序號品，一行只能收 1 台");
                if (string.IsNullOrWhiteSpace(line.SerialNo))
                    throw ApiException.BadRequest("SERIAL_REQUIRED", $"{pl.ItemCode} 是序號品，請掃序號");
            }
            if (pl.LotInput == "scan" && pl.TrackingMode == "lot" && string.IsNullOrWhiteSpace(line.SupplierLotNo))
                throw ApiException.BadRequest("LOT_NO_REQUIRED", $"{pl.ItemCode} 要掃原廠標籤，請帶原廠批號");

            // ---- 2d. 算追蹤日期 ----
            var (trackDate, trackLabel) = await ResolveTrackDateAsync(conn, tx, pl, line);

            var needsInspection = line.NeedsInspection ?? po.SourceType == "broker";
            var location = needsInspection ? inspectionLoc : receivingLoc;

            // ---- 2e. 建批（序號品用序號當批號）----
            var lot = await conn.QuerySingleAsync<(long Id, string Code)>(
                """
                INSERT INTO lots (code, item_id, supplier_lot_no, serial_no, track_date_label, track_date,
                                  supplier_id, status, created_by)
                VALUES (CASE WHEN @SerialNo IS NOT NULL THEN 'S-' || @SerialNo ELSE next_doc_code('lot', 'LOT') END,
                        @ItemId, @SupplierLotNo, @SerialNo, @TrackLabel, @TrackDate::date,
                        @SupplierId, @Status, @UserId)
                RETURNING id, code
                """,
                new
                {
                    line.SerialNo, pl.ItemId, line.SupplierLotNo, TrackLabel = trackLabel, TrackDate = trackDate,
                    po.SupplierId, Status = needsInspection ? "pending_inspection" : "available", req.UserId
                }, tx);

            // ---- 2f. 收貨明細，然後把批指回這一行 ----
            var receiptLineId = await conn.QuerySingleAsync<long>(
                """
                INSERT INTO receipt_lines (receipt_id, line_no, item_id, uom_id, qty, qty_base, po_line_id, lot_id,
                                           received_location_id, needs_inspection, created_by)
                VALUES (@ReceiptId, @LineNo, @ItemId, @UomId, @Qty, @QtyBase, @PoLineId, @LotId,
                        @LocationId, @NeedsInspection, @UserId)
                RETURNING id
                """,
                new
                {
                    ReceiptId = receipt.Id, LineNo = lineNo, pl.ItemId, pl.UomId, line.Qty, QtyBase = qtyBase,
                    line.PoLineId, LotId = lot.Id, LocationId = location.Id, NeedsInspection = needsInspection, req.UserId
                }, tx);

            await conn.ExecuteAsync("UPDATE lots SET receipt_line_id = @receiptLineId WHERE id = @Id",
                new { receiptLineId, lot.Id }, tx);

            // ---- 2g. 寫流水：從「無」到收貨區（或待檢區）。餘額由觸發器自動加 ----
            var unitCost = pl.UnitPrice / factor; // 每個基本單位的成本
            await conn.ExecuteAsync(
                """
                INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                                         unit_cost, doc_type, doc_id, doc_line_id, user_id)
                VALUES ('receive', @ItemId, @LotId, NULL, @LocationId, @QtyBase,
                        @UnitCost, 'receipt', @ReceiptId, @ReceiptLineId, @UserId)
                """,
                new { pl.ItemId, LotId = lot.Id, LocationId = location.Id, QtyBase = qtyBase, UnitCost = unitCost,
                      ReceiptId = receipt.Id, ReceiptLineId = receiptLineId, req.UserId }, tx);

            // ---- 2h. 內部條碼 ----
            var barcode = $"PP:LOT:{lot.Id}";
            await conn.ExecuteAsync(
                "INSERT INTO barcodes (code, source, target_type, target_id, format, created_by) VALUES (@barcode, 'internal', 'lot', @Id, 'qr', @UserId)",
                new { barcode, lot.Id, req.UserId }, tx);

            // ---- 3. 要檢驗的，建一筆待檢紀錄 ----
            long? inspectionId = null;
            if (needsInspection)
                inspectionId = await conn.QuerySingleAsync<long>(
                    "INSERT INTO inspections (receipt_line_id, lot_id, status, created_by) VALUES (@receiptLineId, @Id, 'pending', @UserId) RETURNING id",
                    new { receiptLineId, lot.Id, req.UserId }, tx);

            // ---- 4a. 採購單已收數量、品項平均成本（移動平均）----
            await conn.ExecuteAsync(
                "UPDATE purchase_order_lines SET qty_received_base = qty_received_base + @QtyBase WHERE id = @Id",
                new { QtyBase = qtyBase, pl.Id }, tx);

            await conn.ExecuteAsync(
                """
                UPDATE items i
                SET avg_cost = CASE
                    WHEN COALESCE(s.on_hand, 0) - @QtyBase <= 0 OR i.avg_cost IS NULL THEN @UnitCost
                    ELSE ((i.avg_cost * (s.on_hand - @QtyBase)) + (@UnitCost * @QtyBase)) / s.on_hand END
                FROM (SELECT SUM(qty_on_hand_base) AS on_hand FROM stock_balances WHERE item_id = @ItemId) s
                WHERE i.id = @ItemId
                """, new { pl.ItemId, QtyBase = qtyBase, UnitCost = unitCost }, tx);

            payable += line.Qty * pl.UnitPrice;

            lots.Add(new ReceivedLot(receiptLineId, lot.Id, lot.Code, barcode,
                needsInspection ? "pending_inspection" : "available", trackDate, qtyBase, location.Code, needsInspection,
                inspectionId));
        }

        // ---- 4b. 採購單狀態：全部收齊 → received，否則 partially_received ----
        var poStatus = await conn.QuerySingleAsync<string>(
            """
            UPDATE purchase_orders
            SET status = CASE WHEN (SELECT bool_and(qty_received_base >= qty_base)
                                    FROM purchase_order_lines WHERE po_id = @PoId)
                              THEN 'received' ELSE 'partially_received' END
            WHERE id = @PoId
            RETURNING status
            """, new { req.PoId }, tx);

        // ---- 5. 應付帳款：照實收數量 ----
        await conn.ExecuteAsync(
            """
            INSERT INTO account_entries (kind, partner_id, doc_type, doc_id, amount, due_date, created_by)
            VALUES ('payable', @SupplierId, 'receipt', @ReceiptId, @Amount, current_date + @Days, @UserId)
            """,
            new { po.SupplierId, ReceiptId = receipt.Id, Amount = payable, Days = po.PaymentTermsDays ?? 0, req.UserId }, tx);

        // 收完了，等上架
        await conn.ExecuteAsync("UPDATE receipts SET status = 'putaway' WHERE id = @Id", new { receipt.Id }, tx);

        await tx.CommitAsync();
        return new ReceiveResult(receipt.Id, receipt.Code, "putaway", poStatus, payable, lots);
    }

    public async Task<PutawayResult> PutawayAsync(long receiptId, PutawayRequest req)
    {
        if (req.Lines is null || req.Lines.Count == 0)
            throw ApiException.BadRequest("NO_LINES", "上架至少要有一行");

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var receipt = await conn.QuerySingleOrDefaultAsync<(long Id, string Code, string Status, long WarehouseId)>(
            "SELECT id, code, status, warehouse_id FROM receipts WHERE id = @receiptId FOR UPDATE",
            new { receiptId }, tx);
        if (receipt.Id == 0) throw ApiException.NotFound($"收貨單 {receiptId}");
        if (receipt.Status != "putaway")
            throw ApiException.Conflict("RECEIPT_NOT_PUTAWAY", $"收貨單 {receipt.Code} 目前是 {receipt.Status}，不能上架");

        var results = new List<PutawayLineResult>();

        foreach (var line in req.Lines)
        {
            var rl = await conn.QuerySingleOrDefaultAsync<ReceiptLineRow>(
                """
                SELECT rl.id, rl.item_id, rl.lot_id, rl.qty_base, rl.received_location_id, rl.putaway_location_id,
                       t.code AS lot_code, t.status AS lot_status, i.code AS item_code, i.storage_tag,
                       fl.code AS from_code
                FROM receipt_lines rl
                JOIN lots t ON t.id = rl.lot_id
                JOIN items i ON i.id = rl.item_id
                JOIN locations fl ON fl.id = rl.received_location_id
                WHERE rl.id = @ReceiptLineId AND rl.receipt_id = @receiptId
                """, new { line.ReceiptLineId, receiptId }, tx)
                ?? throw ApiException.NotFound($"收貨單 {receipt.Code} 的明細 {line.ReceiptLineId}");

            if (rl.PutawayLocationId is not null)
                throw ApiException.Conflict("ALREADY_PUTAWAY", $"{rl.LotCode} 已經上架過了");

            // 還沒檢驗合格的不能上架
            if (rl.LotStatus != "available")
                throw ApiException.Conflict("LOT_NOT_AVAILABLE",
                    $"{rl.LotCode} 目前是「{Words.LotStatus(rl.LotStatus)}」，檢驗合格後才能上架", new { rl.LotStatus });

            var loc = await conn.QuerySingleOrDefaultAsync<LocationRow>(
                "SELECT id, code, warehouse_id, zone_type, storage_tags, is_active FROM locations WHERE id = @LocationId",
                new { line.LocationId }, tx)
                ?? throw ApiException.NotFound($"儲位 {line.LocationId}");

            if (loc.WarehouseId != receipt.WarehouseId || loc.ZoneType != "storage" || !loc.IsActive)
                throw ApiException.Conflict("BAD_LOCATION", $"{loc.Code} 不是這個倉庫可以上架的一般儲位");

            // 保管條件要對得上：濕敏件只能放防潮儲位
            if (rl.StorageTag is not null && !loc.StorageTags.Contains(rl.StorageTag))
                throw ApiException.Conflict("STORAGE_MISMATCH",
                    $"{rl.ItemCode} 要放「{Words.StorageTag(rl.StorageTag)}」儲位，{loc.Code} 沒有這個條件",
                    new { required = rl.StorageTag, location = loc.Code, locationTags = loc.StorageTags });

            // 搬的是「現在還在收貨區／待檢區的量」：部分合格時，不合格的已經拆走了
            var onHand = await conn.QuerySingleOrDefaultAsync<decimal?>(
                """
                SELECT qty_on_hand_base FROM stock_balances
                WHERE item_id = @ItemId AND lot_id = @LotId AND location_id = @ReceivedLocationId
                FOR UPDATE
                """, new { rl.ItemId, rl.LotId, rl.ReceivedLocationId }, tx) ?? 0;
            if (onHand <= 0)
                throw ApiException.Conflict("NOTHING_TO_PUTAWAY", $"{rl.LotCode} 在 {rl.FromCode} 已經沒有數量可以上架");

            // 寫 putaway 流水：從收貨區搬到儲位
            await conn.ExecuteAsync(
                """
                INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base,
                                         doc_type, doc_id, doc_line_id, user_id)
                VALUES ('putaway', @ItemId, @LotId, @From, @To, @QtyBase, 'receipt', @receiptId, @Id, @UserId)
                """,
                new { rl.ItemId, rl.LotId, From = rl.ReceivedLocationId, To = loc.Id, QtyBase = onHand, receiptId, rl.Id, req.UserId }, tx);

            await conn.ExecuteAsync(
                "UPDATE receipt_lines SET putaway_location_id = @To, putaway_at = now(), putaway_by = @UserId WHERE id = @Id",
                new { To = loc.Id, req.UserId, rl.Id }, tx);

            results.Add(new PutawayLineResult(rl.Id, rl.LotCode, rl.FromCode, loc.Code, onHand));
        }

        // 每一行都上架了，或是剩下的已經被隔離、報廢 → 收貨單完成
        var status = await conn.QuerySingleAsync<string>(
            """
            UPDATE receipts SET status = CASE WHEN NOT EXISTS (
                SELECT 1 FROM receipt_lines rl JOIN lots t ON t.id = rl.lot_id
                WHERE rl.receipt_id = @receiptId AND rl.putaway_location_id IS NULL
                  AND t.status NOT IN ('quarantined', 'scrapped'))
              THEN 'done' ELSE 'putaway' END
            WHERE id = @receiptId
            RETURNING status
            """, new { receiptId }, tx);

        await tx.CommitAsync();
        return new PutawayResult(receiptId, status, results);
    }

    // -----------------------------------------------------------------
    // 小工具
    // -----------------------------------------------------------------

    private static async Task<LocationRow> FindZoneAsync(NpgsqlConnection conn, NpgsqlTransaction tx, long warehouseId, string zone) =>
        await conn.QueryFirstOrDefaultAsync<LocationRow>(
            """
            SELECT id, code, warehouse_id, zone_type, storage_tags, is_active
            FROM locations WHERE warehouse_id = @warehouseId AND zone_type = @zone AND is_active
            ORDER BY id LIMIT 1
            """, new { warehouseId, zone }, tx)
        ?? throw ApiException.Conflict("NO_ZONE", $"倉庫 {warehouseId} 沒有設定「{zone}」區的儲位");

    /// <summary>
    /// 追蹤日期：標籤有印就照標籤（Date Code、效期）；
    /// 服飾用品項的季別；其他自動建批的用收貨那週的星期一。
    /// </summary>
    private static async Task<(DateTime Date, string Label)> ResolveTrackDateAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PoLineRow pl, ReceiveLineRequest line)
    {
        var fromLabel = TrackDates.FromLabel(line.TrackDateLabel);
        if (fromLabel is not null) return (fromLabel.Value, line.TrackDateLabel!.Trim());

        if (!string.IsNullOrWhiteSpace(line.TrackDateLabel))
            throw ApiException.BadRequest("BAD_TRACK_DATE",
                $"看不懂日期「{line.TrackDateLabel}」，請用 Date Code（例如 2532）、日期（2028-06-30）或季別（2026SS）");

        // 掃原廠標籤的品項一定要有日期（Date Code 或效期）
        if (pl.LotInput == "scan" && pl.TrackingMode == "lot")
            throw ApiException.BadRequest("TRACK_DATE_REQUIRED", $"{pl.ItemCode} 要帶標籤上的 Date Code 或效期");

        var season = await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT extra->>'season' FROM items WHERE id = @ItemId", new { pl.ItemId }, tx);
        var seasonDate = TrackDates.FromLabel(season);
        if (seasonDate is not null) return (seasonDate.Value, season!);

        var today = DateTime.Today;
        return (TrackDates.WeekMonday(today), TrackDates.WeekLabel(today));
    }

    // Dapper 讀資料用的小類別（欄位名稱自動從 snake_case 對過來）
    private sealed class PoRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public string Status { get; init; } = "";
        public long SupplierId { get; init; }
        public string? SourceType { get; init; }
        public int? PaymentTermsDays { get; init; }
    }

    private sealed class PoLineRow
    {
        public long Id { get; init; }
        public short LineNo { get; init; }
        public long ItemId { get; init; }
        public long UomId { get; init; }
        public decimal Qty { get; init; }
        public decimal QtyBase { get; init; }
        public decimal UnitPrice { get; init; }
        public decimal QtyReceivedBase { get; init; }
        public string ItemCode { get; init; } = "";
        public string TrackingMode { get; init; } = "";
        public string LotInput { get; init; } = "";
        public decimal? AvgCost { get; init; }
    }

    private sealed class ReceiptLineRow
    {
        public long Id { get; init; }
        public long ItemId { get; init; }
        public long LotId { get; init; }
        public decimal QtyBase { get; init; }
        public long ReceivedLocationId { get; init; }
        public long? PutawayLocationId { get; init; }
        public string LotCode { get; init; } = "";
        public string LotStatus { get; init; } = "";
        public string ItemCode { get; init; } = "";
        public string? StorageTag { get; init; }
        public string FromCode { get; init; } = "";
    }

    private sealed class LocationRow
    {
        public long Id { get; init; }
        public string Code { get; init; } = "";
        public long WarehouseId { get; init; }
        public string ZoneType { get; init; } = "";
        public string[] StorageTags { get; init; } = [];
        public bool IsActive { get; init; }
    }
}
