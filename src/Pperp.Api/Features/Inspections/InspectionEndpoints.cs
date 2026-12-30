using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Inspections;

public static class InspectionEndpoints
{
    public static void MapInspectionEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/inspections").WithTags("檢驗");

        // 待檢清單：品檢一進來先看這個
        group.MapGet("/pending", async (InspectionService service) =>
            Results.Ok(await service.ListPendingAsync()))
        .RequireAuthorization(Auth.WarehouseOrQuality)
        .WithSummary("待檢清單")
        .Produces<IEnumerable<PendingInspection>>();

        // 一筆檢驗的明細和檢查項目：判定畫面用
        group.MapGet("/{id:long}", async (long id, InspectionService service) =>
            Results.Ok(await service.GetAsync(id)))
        .RequireAuthorization(Auth.WarehouseOrQuality)
        .WithSummary("檢驗明細")
        .Produces<InspectionDetail>();

        // 判定：合格、不合格、部分合格、要先烘烤
        group.MapPost("/{id:long}/judge", async (long id, JudgeRequest req, ClaimsPrincipal user, InspectionService service) =>
            Results.Ok(await service.JudgeAsync(id, req with { InspectorId = user.UserId() })))
        .RequireAuthorization(Auth.Quality)
        .WithSummary("檢驗判定")
        .Produces<JudgeResult>();
    }
}
