using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Lots;

public static class LotEndpoints
{
    public static void MapLotEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/lots").WithTags("批的處理");

        // 烘烤完成：批回到待檢，開一筆新的檢驗
        group.MapPost("/{id:long}/bake", async (long id, BakeRequest req, ClaimsPrincipal user, LotService service) =>
            Results.Ok(await service.BakeAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.WarehouseOrQuality)
        .WithSummary("烘烤完成，送回重新檢驗")
        .Produces<BakeResult>();

        // 報廢：隔離中的貨，主管簽核後扣庫存
        group.MapPost("/{id:long}/scrap", async (long id, ScrapRequest req, ClaimsPrincipal user, LotService service) =>
            Results.Ok(await service.ScrapAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.WarehouseOrQuality)
        .WithSummary("報廢隔離中的貨")
        .Produces<ScrapResult>();

        // 放行：隔離中的貨，主管簽核後放回儲位
        group.MapPost("/{id:long}/release", async (long id, ReleaseRequest req, ClaimsPrincipal user, LotService service) =>
            Results.Ok(await service.ReleaseAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Quality)
        .WithSummary("放行隔離中的貨")
        .Produces<ReleaseResult>();
    }
}
