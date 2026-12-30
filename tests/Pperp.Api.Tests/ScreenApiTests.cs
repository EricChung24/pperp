using System.Net;

namespace Pperp.Api.Tests;

/// <summary>前端畫面用到的查詢：待檢清單、檢驗明細、可以簽核的主管。</summary>
public class ScreenApiTests(ApiFactory factory) : ApiTestBase(factory)
{
    private async Task<long> ReceiveFromBrokerAsync()
    {
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-55", trackDateLabel = "2540" } }
        });
        return r.Body.GetProperty("lots")[0].GetProperty("inspectionId").GetInt64();
    }

    [Fact]
    public async Task 檢驗明細_帶品名數量和這次要檢查的項目()
    {
        var id = await ReceiveFromBrokerAsync();
        var (status, d) = await GetAsync($"/api/inspections/{id}", 4);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("pending", d.GetProperty("status").GetString());
        Assert.Equal("STM32F103C8T6", d.GetProperty("itemCode").GetString());
        Assert.Equal("32 位元微控制器", d.GetProperty("itemName").GetString());
        Assert.Equal(2500m, d.GetProperty("qtyBase").GetDecimal());
        Assert.Equal("顆", d.GetProperty("uomName").GetString());
        Assert.Equal("陳倉管", d.GetProperty("receivedByName").GetString());
        var checklist = d.GetProperty("checklist").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Equal(["標籤", "外觀", "真空包裝", "濕度卡"], checklist);
    }

    [Fact]
    public async Task 找不到檢驗_回404()
    {
        var (status, body) = await GetAsync("/api/inspections/999", 4);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("NOT_FOUND", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task 待檢清單有品名和單位()
    {
        await ReceiveFromBrokerAsync();
        var (status, list) = await GetAsync("/api/inspections/pending", 3);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("32 位元微控制器", list[0].GetProperty("itemName").GetString());
        Assert.Equal("顆", list[0].GetProperty("uomName").GetString());
    }

    [Fact]
    public async Task 簽核主管名單_不含自己()
    {
        var (status, list) = await GetAsync("/api/users/approvers", 4);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("李主管", list[0].GetProperty("name").GetString());

        var (_, forManager) = await GetAsync("/api/users/approvers", 6);
        Assert.Equal(0, forManager.GetArrayLength());
    }

    [Fact]
    public async Task 客服看不到待檢清單()
    {
        var (status, _) = await GetAsync("/api/inspections/pending", 5);
        Assert.Equal(HttpStatusCode.Forbidden, status);
    }

    private static Dictionary<string, bool> AllChecked() => new()
    {
        ["label"] = true, ["appearance"] = true, ["vacuum"] = true, ["humidity_card"] = true
    };

    [Fact]
    public async Task 烘烤後重驗_明細的收貨人還是原本收貨的人()
    {
        var id = await ReceiveFromBrokerAsync();
        await PostAsync($"/api/inspections/{id}/judge", new { inspectorId = 4, result = "bake", checklist = AllChecked(), reason = "濕度卡變色" });
        var lotId = await TestDatabase.ScalarAsync<long>($"SELECT lot_id FROM inspections WHERE id = {id}");
        var b = await PostAsync($"/api/lots/{lotId}/bake", new { userId = 4, hours = 24, temperatureC = 125 });
        var again = b.Body.GetProperty("newInspectionId").GetInt64();

        var (_, d) = await GetAsync($"/api/inspections/{again}", 6);
        Assert.Equal("陳倉管", d.GetProperty("receivedByName").GetString());   // 原本會顯示送烘烤的黃品檢
    }

    [Fact]
    public async Task 判合格時不合格的處理寫null_也可以送出()
    {
        var id = await ReceiveFromBrokerAsync();
        var r = await PostAsync($"/api/inspections/{id}/judge", new { inspectorId = 4, result = "pass", checklist = AllChecked(), rejectAction = (string?)null });
        Assert.Equal(HttpStatusCode.OK, r.Status);
    }

    [Fact]
    public async Task 檢查表有打錯字的項目_擋下來()
    {
        var id = await ReceiveFromBrokerAsync();
        var checklist = AllChecked();
        checklist["lable"] = true;
        var r = await PostAsync($"/api/inspections/{id}/judge", new { inspectorId = 4, result = "pass", checklist });
        var message = AssertError(r, HttpStatusCode.UnprocessableEntity, "CHECKLIST_UNKNOWN");
        Assert.Contains("lable", message);
    }
}

/// <summary>前端畫面由 API 一起提供：打開首頁就是登入頁。</summary>
public class WebPageTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task 首頁是前端畫面()
    {
        var response = await factory.CreateClient().GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<title>PPERP 檢驗</title>", html);
    }

}
