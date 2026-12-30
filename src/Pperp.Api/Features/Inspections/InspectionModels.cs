using System.Text.Json.Serialization;

namespace Pperp.Api.Features.Inspections;

/// <summary>POST /api/inspections/{id}/judge：判定一筆待檢的貨</summary>
/// <param name="InspectorId">誰驗的（要有品檢或主管角色，而且不能是收這批貨的人）</param>
/// <param name="Result">
///   pass 合格：可以上架
///   fail 不合格：整批隔離，可以順便開退給供應商的退貨單
///   partial 部分合格：拆成兩批，合格的可以上架、不合格的隔離
///   bake 要先烘烤：濕度卡變色的濕敏件，烘完再驗
/// </param>
/// <param name="Checklist">每個檢查項目打勾的結果，例如 {"label": true, "vacuum": false}</param>
/// <param name="Reason">判定原因；不是合格時一定要寫</param>
/// <param name="PassQtyBase">部分合格時，合格的數量（基本單位）</param>
/// <param name="RejectAction">不合格的處理：quarantine 只隔離、return_to_supplier 隔離並開退貨單草稿</param>
/// <param name="ApproverId">不合格、部分合格要主管簽核；簽的人不能是驗的人</param>
public record JudgeRequest(
    [property: JsonIgnore] long InspectorId,
    string Result,
    Dictionary<string, bool>? Checklist,
    string? Reason = null,
    decimal? PassQtyBase = null,
    string? RejectAction = "quarantine",
    long? ApproverId = null);

public record JudgeResult(
    long InspectionId,
    string Result,
    string LotCode,
    string LotStatus,
    string LotLocation,
    decimal QtyPassedBase,
    decimal QtyFailedBase,
    string? RejectedLotCode,
    string? ReturnCode,
    long? ApprovalId,
    string NextStep);

/// <summary>GET /api/inspections/pending：待檢清單</summary>
public record PendingInspection(
    long InspectionId,
    string LotCode,
    string ItemCode,
    string ItemName,
    string SupplierName,
    string? SupplierLotNo,
    string? TrackDateLabel,
    decimal QtyBase,
    string UomName,
    string ReceiptCode,
    DateTime ReceivedAt,
    string LotStatus);

/// <summary>GET /api/inspections/{id}：判定畫面要的明細</summary>
public record InspectionDetail(
    long InspectionId,
    string Status,
    string? Result,
    string? Reason,
    string LotCode,
    string LotStatus,
    string ItemCode,
    string ItemName,
    string SupplierName,
    string? SupplierLotNo,
    string? TrackDateLabel,
    decimal QtyBase,
    string UomName,
    string ReceiptCode,
    DateTime ReceivedAt,
    string? ReceivedByName,
    string? InspectorName)
{
    /// <summary>這次要檢查的項目，跟著產業模板走</summary>
    public List<ChecklistItem> Checklist { get; init; } = [];
}

public record ChecklistItem(string Code, string Name);
