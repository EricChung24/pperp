using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Returns;

/// <summary>POST /api/returns/{id}/ship：把退貨單上的貨從隔離區出貨退給供應商</summary>
/// <param name="UserId">誰出的貨（要有倉管或主管角色）</param>
/// <param name="Lines">這次退哪些、各退多少；不帶就是「每一行剩下的全部」</param>
/// <param name="Note">備註，例如物流和單號</param>
public record ReturnShipRequest([property: JsonIgnore] long UserId, List<ReturnShipLine>? Lines = null, string? Note = null);

public record ReturnShipLine(long ReturnLineId, decimal QtyBase);

public record ReturnShipResult(
    long ReturnId,
    string ReturnCode,
    string Status,
    decimal PayableCredit,
    List<ReturnShippedLine> Lines,
    string NextStep);

public record ReturnShippedLine(
    long ReturnLineId,
    string LotCode,
    List<string> FromLocations,
    decimal QtyBase,
    decimal RemainingBase,
    string LotStatus);
