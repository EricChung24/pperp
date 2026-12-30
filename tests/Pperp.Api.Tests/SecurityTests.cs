using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Pperp.Api.Shared;

namespace Pperp.Api.Tests;

/// <summary>2026-12-23 巡檢補上的防護：停用帳號、登入次數、金鑰、瀏覽器標頭、信箱大小寫。</summary>
public class SecurityTests(ApiFactory factory) : ApiTestBase(factory)
{
    private readonly ApiFactory _factory = factory;

    [Fact]
    public async Task 帳號停用後_手上的token馬上不能用()
    {
        var login = await PostAsAsync("/api/auth/login", new { email = "accountant@example.com", password = "demo1234" }, null);
        var token = login.Body.GetProperty("token").GetString()!;

        await TestDatabase.ExecAsync("UPDATE users SET is_active = false WHERE id = 7");

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ACCOUNT_DISABLED", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task 一分鐘內登入太多次_先擋下來()
    {
        using var strict = _factory.WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) =>
                c.AddInMemoryCollection(new Dictionary<string, string?> { ["Login:MaxAttemptsPerMinute"] = "3" })));
        var client = strict.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            var r = await client.PostAsJsonAsync("/api/auth/login", new { email = "qc@example.com", password = "wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }
        var blocked = await client.PostAsJsonAsync("/api/auth/login", new { email = "qc@example.com", password = "demo1234" });
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        var body = await blocked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("TOO_MANY_ATTEMPTS", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task 信箱大小寫不同也能登入()
    {
        var r = await PostAsAsync("/api/auth/login", new { email = "QC@Example.com", password = "demo1234" }, null);
        Assert.Equal(HttpStatusCode.OK, r.Status);
    }

    [Fact]
    public async Task 信箱只差大小寫_不能建第二個帳號()
    {
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => TestDatabase.ExecAsync(
            "INSERT INTO users (email, name, password_hash) VALUES ('QC@example.com', '重複', 'x')"));
        Assert.Equal("23505", ex.SqlState);
    }

    [Fact]
    public async Task 每個回應都帶瀏覽器防護標頭()
    {
        var res = await Client.GetAsync("/api/inspections/pending");   // 沒登入也一樣要帶
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", res.Headers.GetValues("Content-Security-Policy").Single());

        // Swagger 頁面自己有內嵌程式，不加內容安全政策
        var swagger = await Client.GetAsync("/swagger/index.html");
        Assert.Equal(HttpStatusCode.OK, swagger.StatusCode);
        Assert.False(swagger.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("Production", "DEV-ONLY-UV5naGMu9dc0F11v6LACpMeXJEGsVdpf0bTffcgwuXE", "示範金鑰")]
    [InlineData("Development", "short", "太短")]
    public void 金鑰不安全_程式不讓你啟動(string env, string key, string message)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Auth.EnsureSigningKeyIsSafe(Config(key), Env(env)));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void 正式環境用自己的長金鑰_可以啟動()
    {
        Auth.EnsureSigningKeyIsSafe(Config("a-real-production-key-with-more-than-32-chars"), Env("Production"));
    }

    private static IConfiguration Config(string key) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = key }).Build();

    private static IHostEnvironment Env(string name) => new HostingEnvironment { EnvironmentName = name };
}
