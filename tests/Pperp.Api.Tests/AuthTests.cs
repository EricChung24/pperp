using System.Net;

namespace Pperp.Api.Tests;

/// <summary>登入與權限：操作人以登入為準，角色決定能按哪些按鈕。</summary>
public class AuthTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task 登入成功_拿到token和角色()
    {
        var r = await PostAsAsync("/api/auth/login", new { email = "qc@example.com", password = "demo1234" }, null);

        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.False(string.IsNullOrEmpty(r.Body.GetProperty("token").GetString()));
        Assert.Equal("黃品檢", r.Body.GetProperty("user").GetProperty("name").GetString());
        Assert.Equal("qc", r.Body.GetProperty("user").GetProperty("roles")[0].GetString());
    }

    [Fact]
    public async Task 密碼錯_登入失敗()
    {
        var r = await PostAsAsync("/api/auth/login", new { email = "qc@example.com", password = "wrong" }, null);
        var message = AssertError(r, HttpStatusCode.Unauthorized, "LOGIN_FAILED");
        Assert.Contains("帳號或密碼錯誤", message);
    }

    [Fact]
    public async Task 停用的帳號不能登入()
    {
        await TestDatabase.ExecAsync("UPDATE users SET is_active = false WHERE id = 7");
        var r = await PostAsAsync("/api/auth/login", new { email = "accountant@example.com", password = "demo1234" }, null);
        AssertError(r, HttpStatusCode.Unauthorized, "LOGIN_FAILED");
    }

    [Fact]
    public async Task 沒登入_打API會被擋()
    {
        var r = await PostAsAsync("/api/reservations", new { soLineId = 5 }, null);
        var message = AssertError(r, HttpStatusCode.Unauthorized, "UNAUTHORIZED");
        Assert.Contains("登入", message);
    }

    [Fact]
    public async Task 角色不對_按鈕按不下去()
    {
        // 張客服（sales）想收貨
        var r = await PostAsAsync("/api/receipts", new
        {
            poId = 8, warehouseId = 1,
            lines = new[] { new { poLineId = 11, qty = 1, supplierLotNo = "M2551B", trackDateLabel = "2551" } }
        }, 5);
        AssertError(r, HttpStatusCode.Forbidden, "FORBIDDEN");
        Assert.Equal(0L, await TestDatabase.ScalarAsync<long>("SELECT count(*) FROM receipts WHERE po_id = 8"));
    }

    [Fact]
    public async Task 操作人以登入為準_請求裡寫別人的id沒用()
    {
        // 陳倉管（3）登入收貨，請求裡卻寫 userId = 6
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 6,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-11", trackDateLabel = "2540" } }
        }, 3);
        Assert.Equal(HttpStatusCode.Created, r.Status);
        var receiptId = r.Body.GetProperty("receiptId").GetInt64();
        Assert.Equal(3L, await TestDatabase.ScalarAsync<long>($"SELECT created_by FROM receipts WHERE id = {receiptId}"));

        // 陳倉管想用黃品檢（4）的身分判定：請求裡寫 inspectorId = 4，但 token 是他自己的 → 倉管不能判定
        var inspectionId = r.Body.GetProperty("lots")[0].GetProperty("inspectionId").GetInt64();
        var j = await PostAsAsync($"/api/inspections/{inspectionId}/judge", new
        {
            inspectorId = 4, result = "pass",
            checklist = new { label = true, appearance = true, vacuum = true, humidity_card = true }
        }, 3);
        AssertError(j, HttpStatusCode.Forbidden, "FORBIDDEN");   // 倉管根本不能判定

        // 李主管（6）可以判定，但請求裡寫 inspectorId = 4 也沒用：紀錄上是李主管
        var ok = await PostAsAsync($"/api/inspections/{inspectionId}/judge", new
        {
            inspectorId = 4, result = "pass",
            checklist = new { label = true, appearance = true, vacuum = true, humidity_card = true }
        }, 6);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal(6L, await TestDatabase.ScalarAsync<long>($"SELECT inspector_id FROM inspections WHERE id = {inspectionId}"));
    }

    [Fact]
    public async Task 我是誰()
    {
        var (status, body) = await GetAsync("/api/auth/me", 6);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("李主管", body.GetProperty("name").GetString());
        Assert.Equal("manager@example.com", body.GetProperty("email").GetString());
    }
}
