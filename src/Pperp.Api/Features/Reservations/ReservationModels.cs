using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Reservations;

/// <summary>POST /api/reservations：替一行訂單保留庫存</summary>
/// <param name="SoLineId">哪一行訂單</param>
/// <param name="UserId">誰操作的</param>
/// <param name="LotId">指定要哪一批；不填就自動挑「最舊、而且符合客戶要求」的批</param>
/// <param name="AllowPartial">庫存不夠時，要不要先保留有的部分（訂單會變成缺貨）</param>
/// <param name="AllowSplitLots">可不可以用拆零過的小包（要求原廠完整包裝的客戶不行）</param>
public record ReserveRequest(
    long SoLineId,
    [property: JsonIgnore] long UserId,
    long? LotId = null,
    bool AllowPartial = false,
    bool AllowSplitLots = false);

public record ReserveResult(
    long SoId,
    string SoCode,
    string SoStatus,
    decimal QtyNeededBase,
    decimal QtyReservedBase,
    decimal QtyShortBase,
    List<ReservationLine> Reservations);

public record ReservationLine(
    long ReservationId,
    long LotId,
    string LotCode,
    DateTime TrackDate,
    string LocationCode,
    decimal QtyBase);

/// <summary>POST /api/reservations/{id}/release：放掉預留（訂單取消、換批）</summary>
public record ReleaseRequest([property: JsonIgnore] long UserId, string Reason);

public record ReleaseResult(long ReservationId, string Status, string SoStatus);
