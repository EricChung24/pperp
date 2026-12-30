using System.Net;

namespace Pperp.Api.Tests;

/// <summary>收貨與上架</summary>
public class ReceivingTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task 收貨後上架_庫存從收貨區搬到儲位_採購單收齊()
    {
        // 範例資料的 PO8：向代理商訂 1 捲電容（4,000 顆），還沒到貨
        var r = await PostAsync("/api/receipts", new
        {
            poId = 8, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = 11, qty = 1, supplierLotNo = "M2551B", trackDateLabel = "2551" } }
        });

        Assert.Equal(HttpStatusCode.Created, r.Status);
        Assert.Equal("received", r.Body.GetProperty("purchaseOrderStatus").GetString());
        Assert.Equal(2000m, r.Body.GetProperty("payableAmount").GetDecimal());
        var lot = r.Body.GetProperty("lots")[0];
        Assert.Equal("RCV", lot.GetProperty("locationCode").GetString());
        Assert.Equal("2025-12-15", lot.GetProperty("trackDate").GetDateTime().ToString("yyyy-MM-dd")); // 2025 第 51 週的星期一

        var receiptId = r.Body.GetProperty("receiptId").GetInt64();
        var lineId = lot.GetProperty("receiptLineId").GetInt64();
        var lotId = lot.GetProperty("lotId").GetInt64();
        Assert.Equal(4000m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT qty_on_hand_base FROM stock_balances WHERE lot_id = {lotId} AND location_id = 1"));

        // 上架到 A-01-02
        var p = await PostAsync($"/api/receipts/{receiptId}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = lineId, locationId = 12 } }
        });

        Assert.Equal(HttpStatusCode.OK, p.Status);
        Assert.Equal("done", p.Body.GetProperty("receiptStatus").GetString());
        Assert.Equal(4000m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT qty_on_hand_base FROM stock_balances WHERE lot_id = {lotId} AND location_id = 12"));
        Assert.Equal(0m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT qty_on_hand_base FROM stock_balances WHERE lot_id = {lotId} AND location_id = 1"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 不能超收()
    {
        var r = await PostAsync("/api/receipts", new
        {
            poId = 8, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = 11, qty = 2, supplierLotNo = "M2551B", trackDateLabel = "2551" } }
        });

        var message = AssertError(r, HttpStatusCode.Conflict, "OVER_RECEIVE");
        Assert.Contains("超過", message);
        // 交易整個撤銷，沒有留下收一半的單
        Assert.Equal(0L, await TestDatabase.ScalarAsync<long>("SELECT count(*) FROM receipts WHERE po_id = 8"));
    }

    [Fact]
    public async Task 掃原廠標籤的品項沒帶批號_擋下()
    {
        var r = await PostAsync("/api/receipts", new
        {
            poId = 8, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = 11, qty = 1 } }
        });

        AssertError(r, HttpStatusCode.BadRequest, "LOT_NO_REQUIRED");
    }

    [Fact]
    public async Task 濕敏件放到一般儲位_擋下()
    {
        // 新開一張向原廠買 1 捲 MCU 的採購單
        var (poId, lineId) = await CreatePurchaseOrderAsync(601, 1101, 2, 1, 2500, 96250);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "6C0101", trackDateLabel = "2601" } }
        });
        Assert.Equal(HttpStatusCode.Created, r.Status);

        var receiptId = r.Body.GetProperty("receiptId").GetInt64();
        var receiptLineId = r.Body.GetProperty("lots")[0].GetProperty("receiptLineId").GetInt64();

        // B-01-01（13）沒有防潮條件
        var p = await PostAsync($"/api/receipts/{receiptId}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId, locationId = 13 } }
        });

        var message = AssertError(p, HttpStatusCode.Conflict, "STORAGE_MISMATCH");
        Assert.Contains("防潮", message);
    }

    [Fact]
    public async Task 現貨商的貨自動進待檢區_檢驗前不能上架()
    {
        var (poId, lineId) = await CreatePurchaseOrderAsync(603, 1101, 2, 1, 2500, 75000);
        var r = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId = lineId, qty = 1, supplierLotNo = "BRK-99", trackDateLabel = "2540" } }
        });

        Assert.Equal(HttpStatusCode.Created, r.Status);
        var lot = r.Body.GetProperty("lots")[0];
        Assert.True(lot.GetProperty("needsInspection").GetBoolean());
        Assert.Equal("QC", lot.GetProperty("locationCode").GetString());
        Assert.Equal("pending_inspection", lot.GetProperty("lotStatus").GetString());

        var p = await PostAsync($"/api/receipts/{r.Body.GetProperty("receiptId").GetInt64()}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = lot.GetProperty("receiptLineId").GetInt64(), locationId = 11 } }
        });

        var message = AssertError(p, HttpStatusCode.Conflict, "LOT_NOT_AVAILABLE");
        Assert.Contains("待檢", message);
    }
}
