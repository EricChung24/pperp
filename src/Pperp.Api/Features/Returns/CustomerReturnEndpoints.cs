using System.Security.Claims;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Returns;

public static class CustomerReturnEndpoints
{
    public static void MapCustomerReturnEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/customer-returns").WithTags("客戶退貨");

        // 1. 客服開單：對到原本的出貨
        group.MapPost("/", async (CreateCustomerReturnRequest req, ClaimsPrincipal user, CustomerReturnService service) =>
        {
            var result = await service.CreateAsync(req with { UserId = user.UserId() });
            return Results.Created($"/api/customer-returns/{result.ReturnId}", result);
        })
        .RequireAuthorization(Auth.Sales)
        .WithSummary("開客戶退貨單")
        .Produces<CustomerReturnCreated>(StatusCodes.Status201Created);

        // 2. 倉管收回：放進收貨區
        group.MapPost("/{id:long}/receive", async (long id, ReceiveCustomerReturnRequest req, ClaimsPrincipal user, CustomerReturnService service) =>
            Results.Ok(await service.ReceiveAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Warehouse)
        .WithSummary("收回客戶退回的貨")
        .Produces<CustomerReturnReceived>();

        // 3. 品檢判定：可再賣、要烘烤、報廢；完成後扣回應收、結案
        group.MapPost("/{id:long}/judge", async (long id, JudgeCustomerReturnRequest req, ClaimsPrincipal user, CustomerReturnService service) =>
            Results.Ok(await service.JudgeAsync(id, req with { UserId = user.UserId() })))
        .RequireAuthorization(Auth.Quality)
        .WithSummary("判定客戶退回的貨")
        .Produces<CustomerReturnJudged>();
    }
}
