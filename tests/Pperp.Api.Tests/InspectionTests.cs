using System.Net;
using System.Net.Http.Json;

namespace Pperp.Api.Tests;

/// <summary>
/// 檢驗判定。
/// 每個測試都先向現貨商（603）買 1 捲 STM32（2,500 顆），陳倉管（3）收貨，貨會自動進待檢區。
/// 黃品檢（4）負責驗，李主管（6）負責簽核。
/// </summary>
public class InspectionTests(ApiFactory factory) : ApiTestBase(factory)
{
    // 半導體模板要求的四個檢查項目
    private static Dictionary<string, bool> AllChecked() => new()
    {
        ["label"] = true, ["appearance"] = true, ["vacuum"] = true, ["humidity_card"] = true
    };

    private record Received(long ReceiptId, long ReceiptLineId, long LotId, string LotCode, long InspectionId);

    private async Task<Received> ReceiveFromBrokerAsync()
    {
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-99", trackDateLabel = "2540" } }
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

    private static Task<decimal> QtyAsync(long lotId, long locationId) =>
        TestDatabase.ScalarAsync<decimal>(
            $"SELECT COALESCE(SUM(qty_on_hand_base), 0) FROM stock_balances WHERE lot_id = {lotId} AND location_id = {locationId}");

    private static Task<string> LotStatusAsync(long lotId) =>
        TestDatabase.ScalarAsync<string>($"SELECT status FROM lots WHERE id = {lotId}");

    [Fact]
    public async Task 合格_批改可用_接著可以上架()
    {
        var x = await ReceiveFromBrokerAsync();

        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "pass", checklist = AllChecked()
        });

        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal("available", j.Body.GetProperty("lotStatus").GetString());
        Assert.Equal(2500m, j.Body.GetProperty("qtyPassedBase").GetDecimal());
        Assert.Equal("available", await LotStatusAsync(x.LotId));
        Assert.Equal("done", await TestDatabase.ScalarAsync<string>($"SELECT status FROM inspections WHERE id = {x.InspectionId}"));
        // 狀態變化有留紀錄：誰、從待檢改成可用
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM lot_events WHERE lot_id = {x.LotId} AND doc_type = 'inspection' AND from_status = 'pending_inspection' AND to_status = 'available' AND user_id = 4"));

        var p = await PostAsync($"/api/receipts/{x.ReceiptId}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = x.ReceiptLineId, locationId = 11 } }
        });
        Assert.Equal(HttpStatusCode.OK, p.Status);
        Assert.Equal("done", p.Body.GetProperty("receiptStatus").GetString());
        Assert.Equal(2500m, await QtyAsync(x.LotId, 11));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 待檢清單_看得到剛收的貨()
    {
        var x = await ReceiveFromBrokerAsync();
        var (status, list) = await GetAsync("/api/inspections/pending", 4);
        Assert.Equal(HttpStatusCode.OK, status);

        Assert.Contains(list.EnumerateArray(), e => e.GetProperty("inspectionId").GetInt64() == x.InspectionId
                                                   && e.GetProperty("lotCode").GetString() == x.LotCode);
    }

    [Fact]
    public async Task 收貨的人不能驗自己收的貨()
    {
        // 李主管（6）可以收貨也可以判定，但不能驗自己收的那一批
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 6,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-66", trackDateLabel = "2540" } }
        });
        var lot = r.Body.GetProperty("lots")[0];
        var x = (LotId: lot.GetProperty("lotId").GetInt64(), InspectionId: lot.GetProperty("inspectionId").GetInt64());

        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 6, result = "pass", checklist = AllChecked()
        });

        var message = AssertError(j, HttpStatusCode.Conflict, "SAME_PERSON");
        Assert.Contains("不能自己驗", message);
        Assert.Equal("pending_inspection", await LotStatusAsync(x.LotId));
    }

    [Fact]
    public async Task 不是品檢不能判定()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 5, result = "pass", checklist = AllChecked()   // 張客服
        });

        AssertError(j, HttpStatusCode.Forbidden, "FORBIDDEN");
    }

    [Fact]
    public async Task 不合格退回供應商_整批搬到隔離區_開退貨單草稿_收貨單結案()
    {
        var x = await ReceiveFromBrokerAsync();
        var checklist = AllChecked();
        checklist["label"] = false;

        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "fail", checklist,
            reason = "標籤字體和原廠不同，疑似翻新品",
            rejectAction = "return_to_supplier", approverId = 6
        });

        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal("quarantined", j.Body.GetProperty("lotStatus").GetString());
        Assert.Equal(2500m, j.Body.GetProperty("qtyFailedBase").GetDecimal());
        var returnCode = j.Body.GetProperty("returnCode").GetString();
        Assert.StartsWith("RT-", returnCode);

        // 庫存：待檢區 0、隔離區 2,500，流水是 quarantine
        Assert.Equal(0m, await QtyAsync(x.LotId, 2));
        Assert.Equal(2500m, await QtyAsync(x.LotId, 3));
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM stock_moves WHERE lot_id = {x.LotId} AND move_type = 'quarantine' AND doc_type = 'inspection' AND doc_id = {x.InspectionId}"));

        // 簽核：黃品檢提出、李主管簽
        Assert.Equal(1L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM approvals WHERE doc_type = 'inspection' AND doc_id = {x.InspectionId} AND requested_by = 4 AND approver_id = 6 AND status = 'approved'"));

        // 退貨單草稿：退給現貨商、品質原因、2,500 顆
        Assert.Equal(2500m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT rl.qty_base FROM returns r JOIN return_lines rl ON rl.return_id = r.id WHERE r.code = '{returnCode}' AND r.direction = 'out' AND r.partner_id = 603 AND r.reason_code = 'quality' AND rl.lot_id = {x.LotId}"));

        // 判定原因記下來了
        Assert.Equal("標籤字體和原廠不同，疑似翻新品", await TestDatabase.ScalarAsync<string>(
            $"SELECT reason FROM inspections WHERE id = {x.InspectionId}"));

        // 剩下的都被隔離了，收貨單結案
        Assert.Equal("done", await TestDatabase.ScalarAsync<string>($"SELECT status FROM receipts WHERE id = {x.ReceiptId}"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 不合格沒有主管簽核_擋下()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "fail", checklist = AllChecked(), reason = "外箱破損受潮"
        });

        AssertError(j, HttpStatusCode.BadRequest, "APPROVAL_REQUIRED");
        // 交易整個撤銷，什麼都沒動
        Assert.Equal("pending_inspection", await LotStatusAsync(x.LotId));
        Assert.Equal(2500m, await QtyAsync(x.LotId, 2));
    }

    [Fact]
    public async Task 不能自己簽自己的判定()
    {
        var x = await ReceiveFromBrokerAsync();
        // 李主管（6）也有判定權，但自己判不合格、又自己簽，不行
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 6, result = "fail", checklist = AllChecked(), reason = "外箱破損受潮", approverId = 6
        });

        var message = AssertError(j, HttpStatusCode.Conflict, "SELF_APPROVAL");
        Assert.Contains("自己簽自己", message);
        Assert.Equal(0L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM approvals WHERE doc_type = 'inspection' AND doc_id = {x.InspectionId}"));
    }

    [Fact]
    public async Task 簽核的人不是主管_擋下()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "fail", checklist = AllChecked(), reason = "外箱破損受潮", approverId = 7  // 吳會計
        });

        AssertError(j, HttpStatusCode.Forbidden, "NOT_APPROVER");
    }

    [Fact]
    public async Task 部分合格_拆出子批隔離_母批可以上架()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "partial", checklist = AllChecked(),
            reason = "其中兩盤真空袋破損", passQtyBase = 2000, approverId = 6
        });

        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal(2000m, j.Body.GetProperty("qtyPassedBase").GetDecimal());
        Assert.Equal(500m, j.Body.GetProperty("qtyFailedBase").GetDecimal());
        var childCode = j.Body.GetProperty("rejectedLotCode").GetString();
        Assert.Equal($"{x.LotCode}-1", childCode);

        var childId = await TestDatabase.ScalarAsync<long>($"SELECT id FROM lots WHERE code = '{childCode}'");
        // 母批：可用，待檢區剩 2,000
        Assert.Equal("available", await LotStatusAsync(x.LotId));
        Assert.Equal(2000m, await QtyAsync(x.LotId, 2));
        // 子批：隔離，在隔離區 500，記得母批是誰、追溯日期一樣
        Assert.Equal("quarantined", await LotStatusAsync(childId));
        Assert.Equal(500m, await QtyAsync(childId, 3));
        Assert.Equal(0m, await QtyAsync(childId, 2));
        Assert.Equal(x.LotId, await TestDatabase.ScalarAsync<long>($"SELECT parent_lot_id FROM lots WHERE id = {childId}"));
        Assert.True(await TestDatabase.ScalarAsync<bool>(
            $"SELECT c.track_date = p.track_date FROM lots c JOIN lots p ON p.id = c.parent_lot_id WHERE c.id = {childId}"));
        // 流水：split_out、split_in、quarantine 各一筆
        Assert.Equal(3L, await TestDatabase.ScalarAsync<long>(
            $"SELECT count(*) FROM stock_moves WHERE doc_type = 'inspection' AND doc_id = {x.InspectionId} AND move_type IN ('split_out','split_in','quarantine')"));

        // 母批上架，只搬 2,000
        var p = await PostAsync($"/api/receipts/{x.ReceiptId}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = x.ReceiptLineId, locationId = 11 } }
        });
        Assert.Equal(HttpStatusCode.OK, p.Status);
        Assert.Equal(2000m, p.Body.GetProperty("lines")[0].GetProperty("qtyBase").GetDecimal());
        Assert.Equal(2000m, await QtyAsync(x.LotId, 11));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 部分合格的數量不對_擋下()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "partial", checklist = AllChecked(),
            reason = "其中兩盤真空袋破損", passQtyBase = 2500, approverId = 6
        });

        AssertError(j, HttpStatusCode.BadRequest, "BAD_PASS_QTY");
    }

    [Fact]
    public async Task 有項目沒通過不能判合格()
    {
        var x = await ReceiveFromBrokerAsync();
        var checklist = AllChecked();
        checklist["vacuum"] = false;

        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "pass", checklist
        });

        var message = AssertError(j, HttpStatusCode.UnprocessableEntity, "CHECKLIST_FAILED");
        Assert.Contains("真空包裝", message);
    }

    [Fact]
    public async Task 檢查表沒填完_擋下()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "pass", checklist = new Dictionary<string, bool> { ["label"] = true }
        });

        var message = AssertError(j, HttpStatusCode.UnprocessableEntity, "CHECKLIST_INCOMPLETE");
        Assert.Contains("濕度卡", message);
    }

    [Fact]
    public async Task 不合格沒寫原因_擋下()
    {
        var x = await ReceiveFromBrokerAsync();
        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "fail", checklist = AllChecked(), approverId = 6
        });

        AssertError(j, HttpStatusCode.BadRequest, "REASON_REQUIRED");
    }

    [Fact]
    public async Task 同一筆不能判兩次()
    {
        var x = await ReceiveFromBrokerAsync();
        var first = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "pass", checklist = AllChecked()
        });
        Assert.Equal(HttpStatusCode.OK, first.Status);

        var second = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "pass", checklist = AllChecked()
        });
        AssertError(second, HttpStatusCode.Conflict, "ALREADY_JUDGED");
    }

    [Fact]
    public async Task 濕度卡變色_判要先烘烤_還不能上架()
    {
        var x = await ReceiveFromBrokerAsync();
        var checklist = AllChecked();
        checklist["humidity_card"] = false;

        var j = await PostAsync($"/api/inspections/{x.InspectionId}/judge", new
        {
            inspectorId = 4, result = "bake", checklist, reason = "濕度卡 10% 格變粉紅"
        });

        Assert.Equal(HttpStatusCode.OK, j.Status);
        Assert.Equal("needs_bake", await LotStatusAsync(x.LotId));
        Assert.Null(j.Body.GetProperty("approvalId").GetString());   // 烘烤不用主管簽

        var p = await PostAsync($"/api/receipts/{x.ReceiptId}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = x.ReceiptLineId, locationId = 11 } }
        });
        AssertError(p, HttpStatusCode.Conflict, "LOT_NOT_AVAILABLE");
    }
}
