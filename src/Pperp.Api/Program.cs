// =====================================================================
// PPERP API 入口
// 用 ASP.NET Core Minimal API：每支 API 就是一行 MapPost，
// 真正的業務邏輯放在 Features 資料夾裡的 Service。
// =====================================================================
using System.Text.Json;
using System.Threading.RateLimiting;
using Dapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Npgsql;
using Pperp.Api.Errors;
using Pperp.Api.Features.Login;
using Pperp.Api.Features.Inspections;
using Pperp.Api.Features.Lots;
using Pperp.Api.Features.Receiving;
using Pperp.Api.Features.Reservations;
using Pperp.Api.Features.Returns;
using Pperp.Api.Features.Shipping;
using Pperp.Api.Shared;

var builder = WebApplication.CreateBuilder(args);

// 1. 資料庫連線：從 appsettings.json 的 ConnectionStrings:Pperp 讀
//    NpgsqlDataSource 像「連線的總機」，要用時跟它拿一條線，用完自動還回去。
var connectionString = builder.Configuration.GetConnectionString("Pperp")
    ?? throw new InvalidOperationException("appsettings.json 裡沒有設定 ConnectionStrings:Pperp");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

// 2. 讓 Dapper 把資料庫的 snake_case 欄位（qty_base）自動對到 C# 的 QtyBase
DefaultTypeMap.MatchNamesWithUnderscores = true;

// 3. 各功能的 Service，每次請求建一個新的
builder.Services.AddScoped<ReceivingService>();
builder.Services.AddScoped<ReservationService>();
builder.Services.AddScoped<ShippingService>();
builder.Services.AddScoped<InspectionService>();
builder.Services.AddScoped<LotService>();
builder.Services.AddScoped<ReturnService>();
builder.Services.AddScoped<CustomerReturnService>();

// 3b. 簽門禁卡的金鑰：正式環境不能用 appsettings.json 裡的示範金鑰
Auth.EnsureSigningKeyIsSafe(builder.Configuration, builder.Environment);

// 4. 登入：每個請求都要帶門禁卡（Authorization: Bearer token），卡由 /api/auth/login 發
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;   // 卡上寫 sub、name、role，就照原樣讀
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = Auth.SigningKey(builder.Configuration),
            NameClaimType = "name",
            RoleClaimType = "role",
        };
        // 沒登入、角色不對時，也回 { code, message } 這種格式
        options.Events = new JwtBearerEvents
        {
            // 卡是真的，還要確認人還在職：帳號停用後，手上的卡馬上失效，不用等 8 小時過期
            OnTokenValidated = async context =>
            {
                var id = context.Principal?.FindFirst("sub")?.Value;
                var db = context.HttpContext.RequestServices.GetRequiredService<NpgsqlDataSource>();
                await using var conn = await db.OpenConnectionAsync();
                var active = long.TryParse(id, out var userId) && await conn.ExecuteScalarAsync<bool?>(
                    "SELECT is_active FROM users WHERE id = @userId", new { userId }) == true;
                if (!active)
                {
                    context.HttpContext.Items["auth.disabled"] = true;
                    context.Fail("帳號已停用");
                }
            },
            OnChallenge = async context =>
            {
                context.HandleResponse();
                if (context.HttpContext.Items.ContainsKey("auth.disabled"))
                    await WriteErrorAsync(context.Response, StatusCodes.Status401Unauthorized,
                        "ACCOUNT_DISABLED", "這個帳號已停用，請找管理員");
                else
                    await WriteErrorAsync(context.Response, StatusCodes.Status401Unauthorized,
                        "UNAUTHORIZED", "請先登入：在 Authorization 標頭帶上 Bearer token");
            },
            OnForbidden = context => WriteErrorAsync(context.Response, StatusCodes.Status403Forbidden,
                "FORBIDDEN", "你的角色不能做這件事"),
        };
    });

// 5. 權限：哪些角色可以按哪一組按鈕（Shared/Auth.cs 裡的對照表）
builder.Services.AddAuthorization(options =>
{
    foreach (var (policy, roles) in Auth.PolicyRoles)
        options.AddPolicy(policy, p => p.RequireRole(roles));
});

// 5b. 登入次數限制：同一個來源每分鐘最多試幾次密碼（預設 10 次），擋住一直猜密碼
//     次數從設定 Login:MaxAttemptsPerMinute 讀
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy(LoginEndpoints.RateLimitPolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = context.RequestServices.GetRequiredService<IConfiguration>().GetValue("Login:MaxAttemptsPerMinute", 10),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
    options.OnRejected = (context, _) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        return new ValueTask(WriteErrorAsync(context.HttpContext.Response, StatusCodes.Status429TooManyRequests,
            "TOO_MANY_ATTEMPTS", "一分鐘內登入太多次，請等一分鐘再試"));
    };
});

// 6. Swagger：開 http://localhost:5080/swagger 就能在瀏覽器裡直接打 API
//    先打 /api/auth/login 拿 token，再按右上角 Authorize 貼上
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "貼上 /api/auth/login 回傳的 token",
    });
    c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });
});

var app = builder.Build();

// 7. 統一錯誤處理：業務規則被擋下時，回傳 { code, message, details }
app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();   // 瀏覽器端的基本防護（不准被別的網站嵌入、只載入自己的程式）
app.UseDefaultFiles();   // 首頁給 wwwroot/index.html
app.UseStaticFiles();    // 前端打包出來的 js、css
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// Swagger 只在開發環境打開；正式環境要用的話，設定 Swagger:Enabled = true
if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// 前端畫面：web 資料夾 npm run build 之後放進 wwwroot，打開 http://localhost:5080 就是登入頁。
// 還沒打包前端的話，首頁先轉到 Swagger。
if (!File.Exists(Path.Combine(app.Environment.WebRootPath ?? "", "index.html")))
    app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();

// 8. 各組 API
app.MapLoginEndpoints();
app.MapReceivingEndpoints();
app.MapReservationEndpoints();
app.MapShippingEndpoints();
app.MapInspectionEndpoints();
app.MapLotEndpoints();
app.MapReturnEndpoints();
app.MapCustomerReturnEndpoints();

app.Run();

static Task WriteErrorAsync(HttpResponse response, int status, string code, string message)
{
    response.StatusCode = status;
    response.ContentType = "application/json; charset=utf-8";
    return response.WriteAsync(JsonSerializer.Serialize(new { code, message, details = (object?)null },
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
}

// 讓整合測試（WebApplicationFactory）找得到 Program
public partial class Program { }
