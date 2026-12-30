using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Lots;

/// <summary>POST /api/lots/{id}/bake：烘烤完成，送回待檢區重新判定</summary>
/// <param name="UserId">誰烘的（要有倉管、品檢或主管角色）；這個人之後不能自己判定</param>
/// <param name="Hours">烘了幾小時</param>
/// <param name="TemperatureC">烘烤溫度（°C）</param>
/// <param name="Note">備註，例如烤箱編號</param>
public record BakeRequest([property: JsonIgnore] long UserId, decimal Hours, decimal TemperatureC, string? Note = null);

public record BakeResult(
    string LotCode,
    string LotStatus,
    long? NewInspectionId,
    string NextStep);

/// <summary>POST /api/lots/{id}/scrap：報廢隔離中的貨</summary>
/// <param name="UserId">誰提出報廢（要有倉管、品檢或主管角色）</param>
/// <param name="ApproverId">簽核的主管，不能是提出的人</param>
/// <param name="Reason">為什麼報廢，一定要寫</param>
/// <param name="QtyBase">報廢多少（基本單位）；不填就是「隔離區裡沒排進退貨單的全部」</param>
public record ScrapRequest([property: JsonIgnore] long UserId, long? ApproverId, string? Reason, decimal? QtyBase = null);

public record ScrapResult(
    long ScrapId,
    string ScrapCode,
    string LotCode,
    decimal QtyBase,
    List<string> FromLocations,
    string LotStatus,
    decimal RemainingInQuarantine,
    long ApprovalId);

/// <summary>POST /api/lots/{id}/release：隔離中的貨經主管簽核，放回一般儲位、恢復可用</summary>
/// <param name="UserId">誰提出放行（要有品檢或主管角色）</param>
/// <param name="ApproverId">簽核的主管，不能是提出的人</param>
/// <param name="Reason">為什麼放行，例如「複驗後確認是誤判」</param>
/// <param name="ToLocationId">放回哪個儲位（保管條件要對得上）</param>
/// <param name="QtyBase">放行多少；不填就是「隔離區裡沒排進退貨單的全部」。只放一部分時，放行的量會拆成新的子批</param>
public record ReleaseRequest([property: JsonIgnore] long UserId, long? ApproverId, string? Reason, long ToLocationId, decimal? QtyBase = null);

public record ReleaseResult(
    string LotCode,
    string ReleasedLotCode,
    decimal QtyBase,
    string ToLocation,
    string LotStatus,
    decimal RemainingInQuarantine,
    long ApprovalId);
