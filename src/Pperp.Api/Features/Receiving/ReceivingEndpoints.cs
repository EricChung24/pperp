using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Receiving;

/// <summary>收貨相關的網址。這裡只負責「接請求、交給 Service、回結果」。</summary>
public static class ReceivingEndpoints
{
    public static void MapReceivingEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/receipts").WithTags("收貨");

        // 照採購單收貨：建批、寫 receive 流水、產生應付
        group.MapPost("/", async (ReceiveRequest req, ClaimsPrincipal user, ReceivingService service) =>
        {
            var result = await service.ReceiveAsync(req with { UserId = user.UserId() });
            return Results.Created($"/api/receipts/{result.ReceiptId}", result);
        })
        .RequireAuthorization(Auth.Warehouse)
        .WithSummary("收貨")
        .Produces<ReceiveResult>(StatusCodes.Status201Created);

        // 上架：從收貨區搬到儲位，全部上架完收貨單才算完成
        group.MapPost("/{id:long}/putaway", async (long id, PutawayRequest req, ClaimsPrincipal user, ReceivingService service) =>
            Results.Ok(await service.PutawayAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Warehouse)
        .WithSummary("上架")
        .Produces<PutawayResult>();
    }
}
