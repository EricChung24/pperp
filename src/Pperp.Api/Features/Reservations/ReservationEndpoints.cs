using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Reservations;

public static class ReservationEndpoints
{
    public static void MapReservationEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/reservations").WithTags("預留");

        // 替一行訂單保留庫存；不指定批就自動挑最舊、符合客戶要求的
        group.MapPost("/", async (ReserveRequest req, ClaimsPrincipal user, ReservationService service) =>
            Results.Ok(await service.ReserveAsync(req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Sales)
        .WithSummary("預留")
        .Produces<ReserveResult>();

        // 放掉預留（訂單取消、要換批）
        group.MapPost("/{id:long}/release", async (long id, ReleaseRequest req, ClaimsPrincipal user, ReservationService service) =>
            Results.Ok(await service.ReleaseAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Sales)
        .WithSummary("放掉預留")
        .Produces<ReleaseResult>();
    }
}
