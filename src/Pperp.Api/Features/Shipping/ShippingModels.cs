using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Shipping;

/// <summary>POST /api/shipments：揀貨、包裝、出貨一次完成</summary>
/// <param name="SoId">哪一張訂單</param>
/// <param name="UserId">誰操作的</param>
/// <param name="Lines">照預留揀貨，每一筆預留一行，帶上實際掃到的批號</param>
/// <param name="PackChecks">包裝檢查打勾的結果，例如 {"desiccant": true}</param>
public record ShipRequest(
    long SoId,
    [property: JsonIgnore] long UserId,
    List<ShipLineRequest> Lines,
    Dictionary<string, bool>? PackChecks = null,
    string? Carrier = null,
    string? TrackingNo = null);

/// <param name="ReservationId">照哪一筆預留揀</param>
/// <param name="ScannedCode">倉管實際掃到的條碼或批號，用來擋「拿錯捲」</param>
public record ShipLineRequest(long ReservationId, string ScannedCode);

public record ShipResult(
    long ShipmentId,
    string ShipmentCode,
    string SoStatus,
    decimal ReceivableAmount,
    List<ShippedLine> Lines);

public record ShippedLine(
    long ShipmentLineId,
    string ItemCode,
    string LotCode,
    bool IsSplit,
    string? SplitFromLotCode,
    string FromLocation,
    decimal QtyBase);
