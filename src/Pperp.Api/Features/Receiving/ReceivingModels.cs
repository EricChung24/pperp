using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Receiving;

// =====================================================================
// 收貨 API 的請求與回應格式
// record 是 C# 的「只裝資料的小盒子」，寫一行就有建構式和屬性
// =====================================================================

/// <summary>POST /api/receipts：照採購單收貨</summary>
/// <param name="PoId">哪一張採購單</param>
/// <param name="WarehouseId">收進哪一個倉庫</param>
/// <param name="UserId">誰收的（第一版先由前端帶，之後改成登入的人）</param>
/// <param name="Lines">一捲、一箱或一次進貨一行</param>
public record ReceiveRequest(
    long PoId,
    long WarehouseId,
    [property: JsonIgnore] long UserId,
    List<ReceiveLineRequest> Lines,
    string? Note = null);

/// <param name="PoLineId">對應採購單的哪一行</param>
/// <param name="Qty">這一行收多少，單位和採購單那一行一樣（例如 1 捲）</param>
/// <param name="SupplierLotNo">原廠批號；掃原廠標籤的品項必填</param>
/// <param name="TrackDateLabel">標籤上印的日期，例如 Date Code 2532、效期 2028-06-30</param>
/// <param name="SerialNo">序號品的序號，一行一台</param>
/// <param name="NeedsInspection">要不要檢驗；不填時，現貨商來的貨一律要驗</param>
public record ReceiveLineRequest(
    long PoLineId,
    decimal Qty,
    string? SupplierLotNo = null,
    string? TrackDateLabel = null,
    string? SerialNo = null,
    bool? NeedsInspection = null);

public record ReceiveResult(
    long ReceiptId,
    string ReceiptCode,
    string Status,
    string PurchaseOrderStatus,
    decimal PayableAmount,
    List<ReceivedLot> Lots);

public record ReceivedLot(
    long ReceiptLineId,
    long LotId,
    string LotCode,
    string Barcode,
    string LotStatus,
    DateTime TrackDate,
    decimal QtyBase,
    string LocationCode,
    bool NeedsInspection,
    long? InspectionId);

/// <summary>POST /api/receipts/{id}/putaway：上架，掃到儲位才算可賣</summary>
public record PutawayRequest([property: JsonIgnore] long UserId, List<PutawayLineRequest> Lines);

public record PutawayLineRequest(long ReceiptLineId, long LocationId);

public record PutawayResult(long ReceiptId, string ReceiptStatus, List<PutawayLineResult> Lines);

public record PutawayLineResult(long ReceiptLineId, string LotCode, string FromLocation, string ToLocation, decimal QtyBase);
