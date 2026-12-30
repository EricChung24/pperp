using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Returns;

public static class ReturnEndpoints
{
    public static void MapReturnEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/returns").WithTags("退貨");

        // 退給供應商：從隔離區出貨，可以分好幾次退
        group.MapPost("/{id:long}/ship", async (long id, ReturnShipRequest req, ClaimsPrincipal user, ReturnService service) =>
            Results.Ok(await service.ShipToSupplierAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Warehouse)
        .WithSummary("退貨給供應商（出貨）")
        .Produces<ReturnShipResult>();
    }
}
