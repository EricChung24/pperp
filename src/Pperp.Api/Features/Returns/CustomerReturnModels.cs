using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Returns;

// =====================================================================
// 客戶退貨：開單 → 收回 → 判定（再賣、烘烤、報廢）→ 扣回應收、結案
// =====================================================================

/// <summary>POST /api/customer-returns：客服開退貨單，一定要對到原本的出貨</summary>
/// <param name="UserId">誰開的單（要有客服或主管角色）</param>
/// <param name="ShipmentId">原本的出貨單</param>
/// <param name="ReasonCode">wrong_order 下錯單、quality 品質問題、damaged 運送損壞</param>
public record CreateCustomerReturnRequest(
    [property: JsonIgnore] long UserId, long ShipmentId, string ReasonCode, List<CustomerReturnLineRequest> Lines, string? Note = null);

/// <param name="ShipmentLineId">原本出貨的哪一行</param>
/// <param name="QtyBase">要退多少（基本單位），不能超過那一行出貨量減掉已經退過的</param>
public record CustomerReturnLineRequest(long ShipmentLineId, decimal QtyBase);

public record CustomerReturnCreated(long ReturnId, string ReturnCode, string Status, List<CustomerReturnLineInfo> Lines);

public record CustomerReturnLineInfo(long ReturnLineId, long ShipmentLineId, string LotCode, decimal QtyBase);

/// <summary>POST /api/customer-returns/{id}/receive：倉管收到客戶寄回的貨，先放收貨區</summary>
/// <param name="Lines">每一行實際收到多少；不帶就是「照退貨單的量全收」</param>
public record ReceiveCustomerReturnRequest([property: JsonIgnore] long UserId, List<ReturnShipLine>? Lines = null);

public record CustomerReturnReceived(long ReturnId, string ReturnCode, string Status, string Location, List<CustomerReturnLineInfo> Lines);

/// <summary>POST /api/customer-returns/{id}/judge：品檢判定每一行怎麼處理，完成後扣回應收、結案</summary>
/// <param name="UserId">誰判定（要有品檢或主管角色）</param>
/// <param name="Lines">每一行的處理，收到的每一行都要判</param>
/// <param name="ApproverId">有任何一行判報廢，就要主管簽核</param>
public record JudgeCustomerReturnRequest([property: JsonIgnore] long UserId, List<ReturnJudgeLine> Lines, long? ApproverId = null);

/// <param name="Disposition">restock 可再賣（放回儲位）、bake 要烘烤（拆成子批放隔離區）、scrap 報廢</param>
/// <param name="ToLocationId">restock 時放回哪個儲位</param>
public record ReturnJudgeLine(long ReturnLineId, string Disposition, long? ToLocationId = null);

public record CustomerReturnJudged(
    long ReturnId,
    string ReturnCode,
    string Status,
    decimal ReceivableCredit,
    long? ApprovalId,
    List<ReturnJudgedLine> Lines);

public record ReturnJudgedLine(
    long ReturnLineId,
    string Disposition,
    string LotCode,
    decimal QtyBase,
    string ToLocation,
    string LotStatus);
