using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Shipping;

public static class ShippingEndpoints
{
    public static void MapShippingEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/shipments").WithTags("出貨");

        // 照預留揀貨、拆零、包裝檢查、扣庫存、產生應收
        group.MapPost("/", async (ShipRequest req, ClaimsPrincipal user, ShippingService service) =>
        {
            var result = await service.ShipAsync(req with { UserId = user.UserId() });
            return Results.Created($"/api/shipments/{result.ShipmentId}", result);
        })
        .RequireAuthorization(Auth.Warehouse)
        .WithSummary("出貨")
        .Produces<ShipResult>(StatusCodes.Status201Created);
    }
}
