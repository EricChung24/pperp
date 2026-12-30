using System.Net;

namespace Pperp.Api.Tests;

/// <summary>
/// 隔離後放行：判錯隔離的貨，經主管簽核放回儲位、恢復可用。
/// 人：陳倉管 3、黃品檢 4、李主管 6。儲位：QRT 隔離區 3、A-01-01 防潮 11、B-01-01 一般 13。
/// </summary>
public class ReleaseTests(ApiFactory factory) : ApiTestBase(factory)
{
    private static Dictionary<string, bool> AllChecked() => new()
    {
        ["label"] = true, ["appearance"] = true, ["vacuum"] = true, ["humidity_card"] = true
    };

    /// <summary>向現貨商買 1 捲 MCU（2,500 顆），收貨後判不合格、只隔離。回傳批的 id。</summary>
    private async Task<long> QuarantinedLotAsync()
    {
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-88", trackDateLabel = "2540" } }
        });
        var lot = r.Body.GetProperty("lots")[0];
        var j = await PostAsync($"/api/inspections/{lot.GetProperty("inspectionId").GetInt64()}/judge", new
        {
            inspectorId = 4, result = "fail", checklist = AllChecked(), reason = "標籤看起來怪怪的", approverId = 6
        });
        Assert.Equal(HttpStatusCode.OK, j.Status);
        return lot.GetProperty("lotId").GetInt64();
    }

    private static Task<decimal> QtyAsync(long lotId, long locationId) =>
        TestDatabase.ScalarAsync<decimal>(
            $"SELECT COALESCE(SUM(qty_on_hand_base), 0) FROM stock_balances WHERE lot_id = {lotId} AND location_id = {locationId}");

    private static Task<string> LotStatusAsync(long lotId) =>
        TestDatabase.ScalarAsync<string>($"SELECT status FROM lots WHERE id = {lotId}");

    [Fact]
    public async Task 整批放行_主管簽核_放回防潮儲位_批恢復可用()
    {
        var lotId = await QuarantinedLotAsync();

        var r = await PostAsync($"/api/lots/{lotId}/release", new
        {
            userId = 4, approverId = 6, reason = "原廠回覆標籤改版，確認是正品", toLocationId = 11
        });

        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal(2500m, r.Body.GetProperty("qtyBase").GetDecimal());
        Assert.Equal("A-01-01", r.Body.GetProperty("toLocation").GetString());
        Assert.Equal("available", await LotStatusAsync(lotId));
        Assert.Equal(0m, await QtyAsync(lotId, 3));
        Assert.Equal(2500m, await QtyAsync(lotId, 11));

        var approvalId = r.Body.GetProperty("approvalId").GetInt64();
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM approvals WHERE id = {approvalId} AND doc_type = 'lot_release' AND doc_id = {lotId} AND requested_by = 4 AND approver_id = 6"));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM stock_moves WHERE move_type = 'release' AND doc_type = 'approval' AND doc_id = {approvalId} AND from_location_id = 3 AND to_location_id = 11"));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM lot_events WHERE lot_id = {lotId} AND from_status = 'quarantined' AND to_status = 'available' AND note LIKE '%確認是正品%'"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 部分放行_放行的量拆成子批_母批仍在隔離()
    {
        var lotId = await QuarantinedLotAsync();

        var r = await PostAsync($"/api/lots/{lotId}/release", new
        {
            userId = 4, approverId = 6, reason = "複驗其中兩盤沒問題", toLocationId = 11, qtyBase = 1000
        });

        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal("quarantined", r.Body.GetProperty("lotStatus").GetString());
        Assert.Equal(1500m, r.Body.GetProperty("remainingInQuarantine").GetDecimal());
        var childCode = r.Body.GetProperty("releasedLotCode").GetString();
        var childId = await TestDatabase.ScalarAsync<long>($"SELECT id FROM lots WHERE code = '{childCode}'");

        Assert.Equal("available", await LotStatusAsync(childId));
        Assert.Equal(1000m, await QtyAsync(childId, 11));
        Assert.Equal("quarantined", await LotStatusAsync(lotId));
        Assert.Equal(1500m, await QtyAsync(lotId, 3));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 不能自己簽自己的放行()
    {
        var lotId = await QuarantinedLotAsync();
        var r = await PostAsync($"/api/lots/{lotId}/release", new
        {
            userId = 6, approverId = 6, reason = "誤判", toLocationId = 11
        });
        AssertError(r, HttpStatusCode.Conflict, "SELF_APPROVAL");
        Assert.Equal("quarantined", await LotStatusAsync(lotId));
    }

    [Fact]
    public async Task 放到沒有防潮的儲位_擋下()
    {
        var lotId = await QuarantinedLotAsync();
        var r = await PostAsync($"/api/lots/{lotId}/release", new
        {
            userId = 4, approverId = 6, reason = "誤判", toLocationId = 13
        });
        var message = AssertError(r, HttpStatusCode.Conflict, "STORAGE_MISMATCH");
        Assert.Contains("防潮", message);
    }

    [Fact]
    public async Task 排在退貨單上的貨不能放行()
    {
        // R-0103 的 2,500 顆都在退貨單 RT-20261006-001 上
        var r = await PostAsync("/api/lots/3/release", new
        {
            userId = 4, approverId = 6, reason = "想放回來", toLocationId = 11
        });
        var message = AssertError(r, HttpStatusCode.Conflict, "NOTHING_TO_RELEASE");
        Assert.Contains("退貨單", message);
    }

    [Fact]
    public async Task 倉管不能提出放行()
    {
        var lotId = await QuarantinedLotAsync();
        var r = await PostAsync($"/api/lots/{lotId}/release", new
        {
            userId = 3, approverId = 6, reason = "誤判", toLocationId = 11
        });
        Assert.Equal(HttpStatusCode.Forbidden, r.Status);
    }
}
