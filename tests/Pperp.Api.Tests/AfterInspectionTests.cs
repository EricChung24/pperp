using System.Net;

namespace Pperp.Api.Tests;

/// <summary>
/// 檢驗之後的三件事：烘烤完成重驗、隔離品報廢、退貨給供應商。
///
/// 範例資料裡現成的：R-0103（lotId 3）是現貨商的 2,500 顆 MCU，檢驗不合格放在隔離區 QRT，
/// 退貨單 RT-20261006-001（returnId 2，明細 id 1）等著把這 2,500 顆退回去。
/// 人：陳倉管 3、黃品檢 4、張客服 5、李主管 6。
/// </summary>
public class AfterInspectionTests(ApiFactory factory) : ApiTestBase(factory)
{
    private static Dictionary<string, bool> AllChecked() => new()
    {
        ["label"] = true, ["appearance"] = true, ["vacuum"] = true, ["humidity_card"] = true
    };

    private record Received(long ReceiptId, long ReceiptLineId, long LotId, string LotCode, long InspectionId);

    /// <summary>向現貨商買 1 捲 MCU（2,500 顆），陳倉管收貨，貨進待檢區。</summary>
    private async Task<Received> ReceiveFromBrokerAsync()
    {
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-77", trackDateLabel = "2540" } }
        });
        Assert.Equal(HttpStatusCode.Created, r.Status);
        var lot = r.Body.GetProperty("lots")[0];
        return new Received(
            r.Body.GetProperty("receiptId").GetInt64(),
            lot.GetProperty("receiptLineId").GetInt64(),
            lot.GetProperty("lotId").GetInt64(),
            lot.GetProperty("lotCode").GetString()!,
            lot.GetProperty("inspectionId").GetInt64());
    }

    /// <summary>收貨後直接判不合格、只隔離（不開退貨單）。</summary>
    private async Task<Received> ReceiveAndQuarantineAsync()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "fail", checklist = AllChecked(), reason = "外箱壓傷", approverId = 6
        });
        Assert.Equal(HttpStatusCode.OK, j.Status);
        return x;
    }

    private static Task<decimal> QtyAsync(long lotId, long locationId) =>
        TestDatabase.ScalarAsync<decimal>(
            $"SELECT COALESCE(SUM(qty_on_hand_base), 0) FROM stock_balances WHERE lot_id = {lotId} AND location_id = {locationId}");

    private static Task<string> LotStatusAsync(long lotId) =>
        TestDatabase.ScalarAsync<string>($"SELECT status FROM lots WHERE id = {lotId}");

    // =================================================================
    // 烘烤
    // =================================================================

    [Fact]
    public async Task 烘烤完成_回到待檢_換人重驗合格後可以上架()
    {
        var x = await ReceiveFromBrokerAsync();
        var bakeJudge = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "bake", checklist = AllChecked(), reason = "濕度卡變色"
        });
        Assert.Equal(HttpStatusCode.OK, bakeJudge.Status);

        // 黃品檢登記烘烤完成
        var b = await PostAsync($"/api/lots/{x.LotId}/bake", new { userId = 4, hours = 24, temperatureC = 125 });
        Assert.Equal(HttpStatusCode.OK, b.Status);
        Assert.Equal("pending_inspection", b.Body.GetProperty("lotStatus").GetString());
        var newInspectionId = b.Body.GetProperty("newInspectionId").GetInt64();
        Assert.NotEqual(x.InspectionId, newInspectionId);
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM lot_events WHERE lot_id = {x.LotId} AND event_type = 'baked' AND note LIKE '%125°C 24 小時%'"));

        // 送烘烤的人不能自己重驗
        var self = await PostAsync($"/api/inspections/{newInspectionId}/judge", new
        {
            inspectorId = 4, result = "pass", checklist = AllChecked()
        });
        AssertError(self, HttpStatusCode.Conflict, "SAME_PERSON");

        // 李主管重驗合格
        var pass = await PostAsync($"/api/inspections/{newInspectionId}/judge", new
        {
            inspectorId = 6, result = "pass", checklist = AllChecked()
        });
        Assert.Equal(HttpStatusCode.OK, pass.Status);
        Assert.Equal("available", await LotStatusAsync(x.LotId));

        var p = await PostAsync($"/api/receipts/{x.ReceiptId}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = x.ReceiptLineId, locationId = 11 } }
        });
        Assert.Equal(HttpStatusCode.OK, p.Status);
        Assert.Equal(2500m, await QtyAsync(x.LotId, 11));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 烘烤後重驗還是不合格_隔離_再報廢()
    {
        var x = await ReceiveFromBrokerAsync();
        await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "bake", checklist = AllChecked(), reason = "濕度卡變色"
        });
        // 這次由陳倉管登記烘烤
        var b = await PostAsync($"/api/lots/{x.LotId}/bake", new { userId = 3, hours = 48, temperatureC = 40, note = "低溫烘，烤箱 2 號" });
        var newInspectionId = b.Body.GetProperty("newInspectionId").GetInt64();

        var fail = await PostAsync($"/api/inspections/{newInspectionId}/judge", new
        {
            inspectorId = 4, result = "fail", checklist = AllChecked(), reason = "烘完腳位氧化", approverId = 6
        });
        Assert.Equal(HttpStatusCode.OK, fail.Status);
        Assert.Equal(2500m, await QtyAsync(x.LotId, 3));

        var s = await PostAsync($"/api/lots/{x.LotId}/scrap", new { userId = 3, approverId = 6, reason = "腳位氧化，無法使用" });
        Assert.Equal(HttpStatusCode.OK, s.Status);
        Assert.Equal("scrapped", await LotStatusAsync(x.LotId));
        Assert.Equal(0m, await QtyAsync(x.LotId, 3));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 不是需烘烤的批不能登記烘烤()
    {
        var b = await PostAsync("/api/lots/2/bake", new { userId = 3, hours = 24, temperatureC = 125 });  // R-0102 可用
        var message = AssertError(b, HttpStatusCode.Conflict, "LOT_NOT_NEEDS_BAKE");
        Assert.Contains("可用", message);
    }

    [Fact]
    public async Task 烘烤時數或溫度不對_擋下()
    {
        var b = await PostAsync("/api/lots/2/bake", new { userId = 3, hours = 0, temperatureC = 125 });
        AssertError(b, HttpStatusCode.BadRequest, "BAD_BAKE");
    }

    // =================================================================
    // 報廢
    // =================================================================

    [Fact]
    public async Task 報廢整批_主管簽核_寫報廢單和流水_批改報廢()
    {
        var x = await ReceiveAndQuarantineAsync();

        var s = await PostAsync($"/api/lots/{x.LotId}/scrap", new { userId = 4, approverId = 6, reason = "外箱壓傷，腳位變形" });

        Assert.Equal(HttpStatusCode.OK, s.Status);
        Assert.Equal(2500m, s.Body.GetProperty("qtyBase").GetDecimal());
        Assert.Equal("scrapped", s.Body.GetProperty("lotStatus").GetString());
        Assert.StartsWith("SC-", s.Body.GetProperty("scrapCode").GetString());
        var scrapId = s.Body.GetProperty("scrapId").GetInt64();

        Assert.Equal(0m, await QtyAsync(x.LotId, 3));
        Assert.Equal("scrapped", await LotStatusAsync(x.LotId));
        Assert.Equal(2500m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT qty_base FROM stock_moves WHERE move_type = 'scrap' AND doc_type = 'scrap' AND doc_id = {scrapId} AND from_location_id = 3"));
        Assert.Equal("外箱壓傷，腳位變形", await TestDatabase.ScalarAsync<string>($"SELECT reason FROM scraps WHERE id = {scrapId}"));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM approvals WHERE doc_type = 'scrap' AND doc_id = {scrapId} AND requested_by = 4 AND approver_id = 6"));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM lot_events WHERE lot_id = {x.LotId} AND from_status = 'quarantined' AND to_status = 'scrapped'"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 報廢一部分_剩下的還在隔離()
    {
        var x = await ReceiveAndQuarantineAsync();
        var s = await PostAsync($"/api/lots/{x.LotId}/scrap", new { userId = 4, approverId = 6, reason = "兩盤受潮", qtyBase = 1000 });

        Assert.Equal(HttpStatusCode.OK, s.Status);
        Assert.Equal("quarantined", s.Body.GetProperty("lotStatus").GetString());
        Assert.Equal(1500m, s.Body.GetProperty("remainingInQuarantine").GetDecimal());
        Assert.Equal(1500m, await QtyAsync(x.LotId, 3));
    }

    [Fact]
    public async Task 報廢超過隔離區的量_擋下()
    {
        var x = await ReceiveAndQuarantineAsync();
        var s = await PostAsync($"/api/lots/{x.LotId}/scrap", new { userId = 4, approverId = 6, reason = "受潮", qtyBase = 3000 });
        AssertError(s, HttpStatusCode.Conflict, "OVER_SCRAP");
    }

    [Fact]
    public async Task 排在退貨單上的貨不能報廢()
    {
        // R-0103 的 2,500 顆全部排在退貨單 RT-20261006-001 上
        var s = await PostAsync("/api/lots/3/scrap", new { userId = 4, approverId = 6, reason = "疑似仿冒" });
        var message = AssertError(s, HttpStatusCode.Conflict, "NOTHING_TO_SCRAP");
        Assert.Contains("退貨單", message);
    }

    [Fact]
    public async Task 不能自己簽自己的報廢()
    {
        var x = await ReceiveAndQuarantineAsync();
        var s = await PostAsync($"/api/lots/{x.LotId}/scrap", new { userId = 6, approverId = 6, reason = "受潮" });
        var message = AssertError(s, HttpStatusCode.Conflict, "SELF_APPROVAL");
        Assert.Contains("自己簽自己", message);
        Assert.Equal(0L, await TestDatabase.ScalarAsync<long>("SELECT count(*) FROM scraps"));
    }

    [Fact]
    public async Task 報廢沒寫原因_擋下()
    {
        var x = await ReceiveAndQuarantineAsync();
        var s = await PostAsync($"/api/lots/{x.LotId}/scrap", new { userId = 4, approverId = 6, reason = " " });
        AssertError(s, HttpStatusCode.BadRequest, "REASON_REQUIRED");
    }

    [Fact]
    public async Task 可用的批不能直接報廢()
    {
        var s = await PostAsync("/api/lots/2/scrap", new { userId = 4, approverId = 6, reason = "不要了" });
        AssertError(s, HttpStatusCode.Conflict, "LOT_NOT_QUARANTINED");
    }

    // =================================================================
    // 退貨給供應商
    // =================================================================

    [Fact]
    public async Task 退貨分兩次出_狀態從部分已退到已退出_應付扣回_批退光變已用完()
    {
        // 第一次只退 1,000 顆
        var first = await PostAsync("/api/returns/2/ship", new
        {
            userId = 3, lines = new[] { new { returnLineId = 1, qtyBase = 1000 } }, note = "宅配 T0001"
        });
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal("partially_shipped", first.Body.GetProperty("status").GetString());
        Assert.Equal(30000m, first.Body.GetProperty("payableCredit").GetDecimal());   // 每顆 30 元
        Assert.Equal(1500m, first.Body.GetProperty("lines")[0].GetProperty("remainingBase").GetDecimal());
        Assert.Equal(1500m, await QtyAsync(3, 3));
        Assert.Equal("quarantined", await LotStatusAsync(3));

        // 第二次不帶明細：退剩下的全部
        var second = await PostAsync("/api/returns/2/ship", new { userId = 3 });
        Assert.Equal(HttpStatusCode.OK, second.Status);
        Assert.Equal("shipped", second.Body.GetProperty("status").GetString());
        Assert.Equal(1500m, second.Body.GetProperty("lines")[0].GetProperty("qtyBase").GetDecimal());
        Assert.Equal("depleted", second.Body.GetProperty("lines")[0].GetProperty("lotStatus").GetString());

        Assert.Equal(0m, await QtyAsync(3, 3));
        Assert.Equal(2500m, await TestDatabase.ScalarAsync<decimal>("SELECT qty_done_base FROM return_lines WHERE id = 1"));
        Assert.Equal(2L, await TestDatabase.ScalarAsync<long>(
            "SELECT count(*) FROM stock_moves WHERE move_type = 'return_out' AND doc_type = 'return' AND doc_id = 2 AND doc_line_id = 1"));
        Assert.Equal(-75000m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT SUM(amount) FROM account_entries WHERE kind = 'payable' AND doc_type = 'return' AND doc_id = 2 AND partner_id = 603"));
        await TestDatabase.AssertLedgerBalancedAsync();

        // 退完了不能再出
        var third = await PostAsync("/api/returns/2/ship", new { userId = 3 });
        AssertError(third, HttpStatusCode.Conflict, "RETURN_CLOSED");
    }

    [Fact]
    public async Task 退貨超過剩下的量_擋下()
    {
        var r = await PostAsync("/api/returns/2/ship", new
        {
            userId = 3, lines = new[] { new { returnLineId = 1, qtyBase = 3000 } }
        });
        var message = AssertError(r, HttpStatusCode.Conflict, "OVER_RETURN");
        Assert.Contains("2500", message);
        Assert.Equal(2500m, await QtyAsync(3, 3));
    }

    [Fact]
    public async Task 客戶退回的單不能拿來退給供應商()
    {
        var r = await PostAsync("/api/returns/1/ship", new { userId = 3 });   // RMA-20261110-001
        AssertError(r, HttpStatusCode.Conflict, "NOT_SUPPLIER_RETURN");
    }

    [Fact]
    public async Task 隔離區的量不夠_擋下()
    {
        // 假設有人把 500 顆搬出隔離區（直接寫一筆調撥流水）
        await TestDatabase.ExecAsync(
            "INSERT INTO stock_moves (move_type, item_id, lot_id, from_location_id, to_location_id, qty_base, doc_type, doc_id, user_id) " +
            "VALUES ('transfer', 1101, 3, 3, 13, 500, 'transfer', 0, 3)");

        var r = await PostAsync("/api/returns/2/ship", new { userId = 3 });
        var message = AssertError(r, HttpStatusCode.Conflict, "NOT_IN_QUARANTINE");
        Assert.Contains("隔離區", message);
    }

    [Fact]
    public async Task 客服不能出貨退回供應商()
    {
        var r = await PostAsync("/api/returns/2/ship", new { userId = 5 });
        AssertError(r, HttpStatusCode.Forbidden, "FORBIDDEN");
    }
}
