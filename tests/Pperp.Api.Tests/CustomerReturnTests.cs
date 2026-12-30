using System.Net;
using System.Text.Json;

namespace Pperp.Api.Tests;

/// <summary>
/// 客戶退貨：開單（客服 5）→ 收回（倉管 3）→ 判定（品檢 4，報廢要主管 6 簽）。
///
/// 範例資料裡現成的出貨：
///   出貨 1 第 1 行：R-0102-1 已拆封的拆零小包 300 顆 MCU，每顆 60 元（星河電子）
///   出貨 2 第 2 行：行動電源 1 個 590 元；第 3 行：手機殼 2 個，每個 199 元
///   出貨 3 第 4 行：L 白 1 件，已經整件退過了
/// 儲位：RCV 收貨區 1、QRT 隔離區 3、A-01-01 防潮 11、B-01-01 一般 13、B-01-02 電池 14。
/// </summary>
public class CustomerReturnTests(ApiFactory factory) : ApiTestBase(factory)
{
    private async Task<(long ReturnId, long[] LineIds)> CreateAsync(long shipmentId, string reason, params (long ShipmentLineId, decimal Qty)[] lines)
    {
        var r = await PostAsync("/api/customer-returns", new
        {
            userId = 5, shipmentId, reasonCode = reason,
            lines = lines.Select(l => new { shipmentLineId = l.ShipmentLineId, qtyBase = l.Qty }).ToArray()
        });
        Assert.Equal(HttpStatusCode.Created, r.Status);
        return (r.Body.GetProperty("returnId").GetInt64(),
                r.Body.GetProperty("lines").EnumerateArray().Select(e => e.GetProperty("returnLineId").GetInt64()).ToArray());
    }

    private async Task<JsonElement> ReceiveAllAsync(long returnId)
    {
        var r = await PostAsync($"/api/customer-returns/{returnId}/receive", new { userId = 3 });
        Assert.Equal(HttpStatusCode.OK, r.Status);
        return r.Body;
    }

    private static Task<decimal> QtyAsync(long lotId, long locationId) =>
        TestDatabase.ScalarAsync<decimal>(
            $"SELECT COALESCE(SUM(qty_on_hand_base), 0) FROM stock_balances WHERE lot_id = {lotId} AND location_id = {locationId}");

    [Fact]
    public async Task 退貨全流程_可再賣放回儲位_扣回應收_結案()
    {
        var before = await QtyAsync(5, 14);
        var (returnId, lineIds) = await CreateAsync(2, "wrong_order", (2, 1));

        var received = await ReceiveAllAsync(returnId);
        Assert.Equal("received", received.GetProperty("status").GetString());
        Assert.Equal("RCV", received.GetProperty("location").GetString());
        Assert.Equal(1m, await QtyAsync(5, 1));

        var j = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "restock", toLocationId = 14 } }
        });

        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal("closed", j.Body.GetProperty("status").GetString());
        Assert.Equal(590m, j.Body.GetProperty("receivableCredit").GetDecimal());
        Assert.Equal(0m, await QtyAsync(5, 1));
        Assert.Equal(before + 1, await QtyAsync(5, 14));
        Assert.Equal(-590m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT amount FROM account_entries WHERE kind = 'receivable' AND doc_type = 'return' AND doc_id = {returnId} AND partner_id = 502"));
        Assert.Equal("restock", await TestDatabase.ScalarAsync<string>($"SELECT disposition FROM return_lines WHERE id = {lineIds[0]}"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 已拆封的拆零小包不能再賣_判烘烤_烘完由主管放行()
    {
        var (returnId, lineIds) = await CreateAsync(1, "quality", (1, 300));
        await ReceiveAllAsync(returnId);

        // 已拆封的拆零小包，選可再賣會被擋
        var restock = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "restock", toLocationId = 11 } }
        });
        AssertError(restock, HttpStatusCode.Conflict, "OPENED_SPLIT");

        // 判烘烤：拆成子批、狀態需烘烤、搬到隔離區
        var bake = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "bake" } }
        });
        Assert.Equal(HttpStatusCode.OK, bake.Status);
        Assert.Equal(18000m, bake.Body.GetProperty("receivableCredit").GetDecimal());
        var line = bake.Body.GetProperty("lines")[0];
        Assert.Equal("needs_bake", line.GetProperty("lotStatus").GetString());
        Assert.Equal("QRT", line.GetProperty("toLocation").GetString());
        var childCode = line.GetProperty("lotCode").GetString();
        var childId = await TestDatabase.ScalarAsync<long>($"SELECT id FROM lots WHERE code = '{childCode}'");
        Assert.Equal(300m, await QtyAsync(childId, 3));

        // 烘完：沒有進料檢驗紀錄，放回隔離等放行
        var b = await PostAsync($"/api/lots/{childId}/bake", new { userId = 3, hours = 24, temperatureC = 125 });
        Assert.Equal(HttpStatusCode.OK, b.Status);
        Assert.Equal("quarantined", b.Body.GetProperty("lotStatus").GetString());

        // 品檢提出、主管簽核放行到防潮儲位
        var rel = await PostAsync($"/api/lots/{childId}/release", new
        {
            userId = 4, approverId = 6, reason = "烘烤後外觀與濕度卡正常", toLocationId = 11
        });
        Assert.Equal(HttpStatusCode.OK, rel.Status);
        Assert.Equal("available", await TestDatabase.ScalarAsync<string>($"SELECT status FROM lots WHERE id = {childId}"));
        Assert.Equal(300m, await QtyAsync(childId, 11));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 退回的貨報廢要主管簽核()
    {
        var (returnId, lineIds) = await CreateAsync(2, "damaged", (3, 2));
        await ReceiveAllAsync(returnId);

        var noApprover = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "scrap" } }
        });
        AssertError(noApprover, HttpStatusCode.BadRequest, "APPROVAL_REQUIRED");

        var j = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, approverId = 6, lines = new[] { new { returnLineId = lineIds[0], disposition = "scrap" } }
        });
        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal(398m, j.Body.GetProperty("receivableCredit").GetDecimal());
        Assert.Equal(0m, await QtyAsync(6, 1));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM stock_moves WHERE move_type = 'scrap' AND doc_type = 'return' AND doc_id = {returnId} AND from_location_id = 1"));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM approvals WHERE doc_type = 'customer_return' AND doc_id = {returnId} AND approver_id = 6"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 只收到一部分_只扣回收到的量()
    {
        var (returnId, lineIds) = await CreateAsync(2, "wrong_order", (3, 2));
        var r = await PostAsync($"/api/customer-returns/{returnId}/receive", new
        {
            userId = 3, lines = new[] { new { returnLineId = lineIds[0], qtyBase = 1 } }
        });
        Assert.Equal(HttpStatusCode.OK, r.Status);

        var j = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "restock", toLocationId = 13 } }
        });
        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal(199m, j.Body.GetProperty("receivableCredit").GetDecimal());
    }

    [Fact]
    public async Task 退超過出貨量_擋下()
    {
        // 出貨 3 的 L 白只出 1 件，而且已經退過了
        var r = await PostAsync("/api/customer-returns", new
        {
            userId = 5, shipmentId = 3, reasonCode = "wrong_order", lines = new[] { new { shipmentLineId = 4, qtyBase = 1 } }
        });
        var message = AssertError(r, HttpStatusCode.Conflict, "OVER_RETURN");
        Assert.Contains("已經退過", message);
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>("SELECT count(*) FROM returns WHERE direction = 'in'"));
    }

    [Fact]
    public async Task 每一行都要判完才能結案()
    {
        var (returnId, lineIds) = await CreateAsync(2, "wrong_order", (2, 1), (3, 2));
        await ReceiveAllAsync(returnId);

        var j = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "restock", toLocationId = 14 } }
        });
        var message = AssertError(j, HttpStatusCode.BadRequest, "JUDGE_INCOMPLETE");
        Assert.Contains("L-1202", message);
    }

    [Fact]
    public async Task 還沒收回不能判定()
    {
        var (returnId, lineIds) = await CreateAsync(2, "wrong_order", (2, 1));
        var j = await PostAsync($"/api/customer-returns/{returnId}/judge", new
        {
            userId = 4, lines = new[] { new { returnLineId = lineIds[0], disposition = "restock", toLocationId = 14 } }
        });
        AssertError(j, HttpStatusCode.Conflict, "BAD_STATUS");
    }

    [Fact]
    public async Task 倉管不能開客戶退貨單()
    {
        var r = await PostAsync("/api/customer-returns", new
        {
            userId = 3, shipmentId = 2, reasonCode = "wrong_order", lines = new[] { new { shipmentLineId = 2, qtyBase = 1 } }
        });
        Assert.Equal(HttpStatusCode.Forbidden, r.Status);
    }
}
