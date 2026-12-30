using System.Security.Claims;
using Dapper;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Shared;

namespace Pperp.Api.Features.Login;

/// <summary>POST /api/auth/login：用 email 和密碼換一張門禁卡（token）</summary>
public record LoginRequest(string Email, string Password);

public record LoginResult(string Token, DateTime ExpiresAt, MeResult User);

/// <summary>GET /api/auth/me：我是誰、有哪些角色</summary>
public record MeResult(long Id, string Name, string Email, string[] Roles);

/// <summary>GET /api/users/approvers：可以簽核的主管（判定畫面選簽核人用，不含自己）</summary>
public record Approver(long Id, string Name);

public static class LoginEndpoints
{
    /// <summary>登入次數限制的名字（Program.cs 設定每分鐘幾次）</summary>
    public const string RateLimitPolicy = "login";

    public static void MapLoginEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/auth").WithTags("登入");

        group.MapPost("/login", async (LoginRequest req, NpgsqlDataSource db, IConfiguration config) =>
        {
            await using var conn = await db.OpenConnectionAsync();
            var user = await conn.QuerySingleOrDefaultAsync<(long Id, string Name, string Email, string PasswordHash, bool IsActive)>(
                "SELECT id, name, email, password_hash, is_active FROM users WHERE lower(email) = lower(@Email)",
                new { req.Email });

            // 帳號不存在、停用、密碼錯，都回同一句話，不讓人猜出哪個帳號存在；
            // 帳號不存在時也照樣算一次密碼，花的時間一樣
            var passwordOk = Auth.VerifyPassword(req.Password ?? "", user.Id == 0 ? Auth.DummyHash : user.PasswordHash);
            if (user.Id == 0 || !user.IsActive || !passwordOk)
                throw new ApiException(StatusCodes.Status401Unauthorized, "LOGIN_FAILED", "帳號或密碼錯誤");

            var roles = (await conn.QueryAsync<string>(
                "SELECT r.code FROM user_roles ur JOIN roles r ON r.id = ur.role_id WHERE ur.user_id = @Id ORDER BY r.code",
                new { user.Id })).ToArray();

            var (token, expires) = Auth.CreateToken(config, user.Id, user.Name, roles);
            return Results.Ok(new LoginResult(token, expires, new MeResult(user.Id, user.Name, user.Email, roles)));
        })
        .AllowAnonymous()
        .RequireRateLimiting(RateLimitPolicy)
        .WithSummary("登入")
        .Produces<LoginResult>();

        group.MapGet("/me", async (ClaimsPrincipal user, NpgsqlDataSource db) =>
        {
            await using var conn = await db.OpenConnectionAsync();
            var me = await conn.QuerySingleAsync<(long Id, string Name, string Email)>(
                "SELECT id, name, email FROM users WHERE id = @Id", new { Id = user.UserId() });
            return Results.Ok(new MeResult(me.Id, me.Name, me.Email, user.FindAll("role").Select(c => c.Value).ToArray()));
        })
        .RequireAuthorization()
        .WithSummary("我是誰")
        .Produces<MeResult>();

        app.MapGet("/api/users/approvers", async (ClaimsPrincipal user, NpgsqlDataSource db) =>
        {
            await using var conn = await db.OpenConnectionAsync();
            var list = await conn.QueryAsync<Approver>(
                """
                SELECT DISTINCT u.id, u.name FROM users u
                JOIN user_roles ur ON ur.user_id = u.id JOIN roles r ON r.id = ur.role_id
                WHERE r.code = 'manager' AND u.is_active AND u.id <> @me
                ORDER BY u.id
                """, new { me = user.UserId() });
            return Results.Ok(list);
        })
        .RequireAuthorization()
        .WithTags("登入")
        .WithSummary("可以簽核的主管")
        .Produces<IEnumerable<Approver>>();
    }
}
