using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

// 測試會重建同一個資料庫，所以不能同時跑
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Pperp.Api.Tests;

/// <summary>
/// 每個測試類別都繼承這個：測試開始前重建資料庫，並提供打 API 的小工具。
/// xUnit 每跑一個測試就會建一個新的類別實體，所以 InitializeAsync 每個測試都會跑一次。
/// </summary>
public abstract class ApiTestBase : IAsyncLifetime, IClassFixture<ApiFactory>
{
    protected readonly HttpClient Client;

    protected ApiTestBase(ApiFactory factory) => Client = factory.CreateClient();

    public Task InitializeAsync() => TestDatabase.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    // 範例帳號：id → email，密碼都是 demo1234
    private static readonly Dictionary<long, string> Emails = new()
    {
        [1] = "admin@example.com", [2] = "purchaser@example.com", [3] = "warehouse@example.com",
        [4] = "qc@example.com", [5] = "sales@example.com", [6] = "manager@example.com", [7] = "accountant@example.com",
    };
    private static readonly Dictionary<long, string> Tokens = new();

    /// <summary>用範例帳號登入，拿 token（同一個人只登入一次）。</summary>
    protected async Task<string> LoginAsync(long userId)
    {
        if (Tokens.TryGetValue(userId, out var cached)) return cached;
        var response = await Client.PostAsJsonAsync("/api/auth/login", new { email = Emails[userId], password = "demo1234" });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        Tokens[userId] = token;
        return token;
    }

    /// <summary>
    /// POST 一個 JSON，回傳狀態碼和 JSON 內容。
    /// 為了讓舊測試照寫：請求裡有 inspectorId 或 userId，就先用那個人登入、帶他的 token 送出。
    /// （API 本身已經不看請求裡的 id，操作人一律以 token 為準。）
    /// </summary>
    protected Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string url, object body) =>
        PostAsAsync(url, body, ActorOf(body));

    /// <summary>明確指定用誰的身分送出；asUser 是 null 就不帶 token。</summary>
    protected async Task<(HttpStatusCode Status, JsonElement Body)> PostAsAsync(string url, object body, long? asUser)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (asUser is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(asUser.Value));
        var response = await Client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, json);
    }

    /// <summary>GET，用 asUser 的身分；asUser 是 null 就不帶 token。</summary>
    protected async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string url, long? asUser)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (asUser is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(asUser.Value));
        var response = await Client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, json);
    }

    private static long? ActorOf(object body)
    {
        var type = body.GetType();
        var value = (type.GetProperty("inspectorId") ?? type.GetProperty("userId"))?.GetValue(body);
        return value is null ? null : Convert.ToInt64(value);
    }

    /// <summary>確認是某種錯誤，並回傳錯誤訊息方便再檢查文字。</summary>
    protected static string AssertError((HttpStatusCode Status, JsonElement Body) r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.Status);
        Assert.Equal(code, r.Body.GetProperty("code").GetString());
        return r.Body.GetProperty("message").GetString()!;
    }

    /// <summary>
    /// 測試要用的新訂單：直接用 SQL 建一張只有一行的訂單，回傳訂單明細 id。
    /// </summary>
    protected static async Task<long> CreateSalesOrderAsync(long customerId, long itemId, decimal qtyBase, decimal unitPrice = 60)
    {
        var soId = await TestDatabase.ScalarAsync<long>(
            $"""
            INSERT INTO sales_orders (code, customer_id, channel_id, total_amount, created_by)
            VALUES (next_doc_code('sales_order', 'SO'), {customerId}, 3, {qtyBase * unitPrice}, 5)
            RETURNING id
            """);
        var uomId = await TestDatabase.ScalarAsync<long>($"SELECT base_uom_id FROM items WHERE id = {itemId}");
        return await TestDatabase.ScalarAsync<long>(
            $"""
            INSERT INTO sales_order_lines (so_id, line_no, item_id, uom_id, qty, qty_base, unit_price)
            VALUES ({soId}, 1, {itemId}, {uomId}, {qtyBase}, {qtyBase}, {unitPrice})
            RETURNING id
            """);
    }

    /// <summary>測試要用的新採購單（已核准），回傳 (採購單 id, 採購明細 id)。</summary>
    protected static async Task<(long PoId, long PoLineId)> CreatePurchaseOrderAsync(
        long supplierId, long itemId, long uomId, decimal qty, decimal qtyBase, decimal unitPrice)
    {
        var poId = await TestDatabase.ScalarAsync<long>(
            $"""
            INSERT INTO purchase_orders (code, status, supplier_id, total_amount, created_by)
            VALUES (next_doc_code('purchase_order', 'PO'), 'approved', {supplierId}, {qty * unitPrice}, 2)
            RETURNING id
            """);
        var lineId = await TestDatabase.ScalarAsync<long>(
            $"""
            INSERT INTO purchase_order_lines (po_id, line_no, item_id, uom_id, qty, qty_base, unit_price)
            VALUES ({poId}, 1, {itemId}, {uomId}, {qty}, {qtyBase}, {unitPrice})
            RETURNING id
            """);
        return (poId, lineId);
    }
}
