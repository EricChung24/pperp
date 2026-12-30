using System.Net;

namespace Pperp.Api.Tests;

/// <summary>出貨</summary>
public class ShippingTests(ApiFactory factory) : ApiTestBase(factory)
{
    // 濕敏件出貨前要打勾的三項
    private static readonly object MslChecks = new { desiccant = true, humidity_card = true, vacuum_seal = true };

    [Fact]
    public async Task 整捲只出一部分_自動拆零並扣庫存()
    {
        // 範例資料 SO7：星河電子要 500 顆，預留 9 保留在 R-0102（A-01-01）
        var r = await PostAsync("/api/shipments", new
        {
            soId = 7, userId = 3, carrier = "宅配通", trackingNo = "T000000099",
            packChecks = MslChecks,
            lines = new[] { new { reservationId = 9, scannedCode = "R-0102" } }
        });

        Assert.Equal(HttpStatusCode.Created, r.Status);
        Assert.Equal("shipped", r.Body.GetProperty("soStatus").GetString());
        Assert.Equal(30000m, r.Body.GetProperty("receivableAmount").GetDecimal());

        var line = r.Body.GetProperty("lines")[0];
        Assert.Equal("R-0102-2", line.GetProperty("lotCode").GetString()); // R-0102-1 範例資料已經用過了
        Assert.Equal("R-0102", line.GetProperty("splitFromLotCode").GetString());
        Assert.True(line.GetProperty("isSplit").GetBoolean());

        // 母批 2,200 → 1,700；已預留 500 → 0；拆出來的子批出完標成已用完
        Assert.Equal(1700m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT qty_on_hand_base FROM stock_balances WHERE lot_id = 2 AND location_id = 11"));
        Assert.Equal(0m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT qty_reserved_base FROM stock_balances WHERE lot_id = 2 AND location_id = 11"));
        Assert.Equal("depleted", await TestDatabase.ScalarAsync<string>(
            "SELECT status FROM lots WHERE code = 'R-0102-2'"));
        // 子批有拆封時間，濕敏等級 3 可以放 168 小時
        Assert.Equal(168, await TestDatabase.ScalarAsync<int>(
            "SELECT round(extract(epoch FROM exposure_deadline - opened_at) / 3600)::int FROM lots WHERE code = 'R-0102-2'"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 用內部條碼掃也可以()
    {
        var r = await PostAsync("/api/shipments", new
        {
            soId = 7, userId = 3, packChecks = MslChecks,
            lines = new[] { new { reservationId = 9, scannedCode = "PP:LOT:2" } }
        });

        Assert.Equal(HttpStatusCode.Created, r.Status);
    }

    [Fact]
    public async Task 拿錯捲_擋下而且什麼都沒改()
    {
        var r = await PostAsync("/api/shipments", new
        {
            soId = 7, userId = 3, packChecks = MslChecks,
            lines = new[] { new { reservationId = 9, scannedCode = "R-0101" } }
        });

        var message = AssertError(r, HttpStatusCode.Conflict, "WRONG_LOT");
        Assert.Contains("R-0102", message);
        Assert.Equal("active", await TestDatabase.ScalarAsync<string>("SELECT status FROM reservations WHERE id = 9"));
        Assert.Equal(0L, await TestDatabase.ScalarAsync<long>("SELECT count(*) FROM shipments WHERE so_id = 7"));
    }

    [Fact]
    public async Task 濕敏件少打勾_不能出貨()
    {
        var r = await PostAsync("/api/shipments", new
        {
            soId = 7, userId = 3, packChecks = new { desiccant = true },
            lines = new[] { new { reservationId = 9, scannedCode = "R-0102" } }
        });

        var message = AssertError(r, HttpStatusCode.UnprocessableEntity, "PACK_CHECK_MISSING");
        Assert.Contains("濕度卡", message);
        Assert.Contains("真空封口", message);
    }

    [Fact]
    public async Task 自動建批的商品出一部分_不拆零()
    {
        // 範例資料 SO4：服飾 M 黑 1 件，預留 5 保留在 L-1302-26SS（30 件）
        var r = await PostAsync("/api/shipments", new
        {
            soId = 4, userId = 3,
            lines = new[] { new { reservationId = 5, scannedCode = "L-1302-26SS" } }
        });

        Assert.Equal(HttpStatusCode.Created, r.Status);
        var line = r.Body.GetProperty("lines")[0];
        Assert.False(line.GetProperty("isSplit").GetBoolean());
        Assert.Equal("L-1302-26SS", line.GetProperty("lotCode").GetString());
        Assert.Equal(29m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT qty_on_hand_base FROM stock_balances WHERE lot_id = 7 AND location_id = 15"));
    }

    [Fact]
    public async Task 從收貨到出貨走一遍()
    {
        // 1. 收貨：向原廠買 1 捲 MCU
        var (poId, poLineId) = await CreatePurchaseOrderAsync(601, 1101, 2, 1, 2500, 96250);
        var rc = await PostAsync("/api/receipts", new
        {
            poId, warehouseId = 1, userId = 3,
            lines = new[] { new { poLineId, qty = 1, supplierLotNo = "6D0303", trackDateLabel = "2603" } }
        });
        var lot = rc.Body.GetProperty("lots")[0];
        var lotCode = lot.GetProperty("lotCode").GetString()!;

        // 2. 上架到防潮儲位 A-01-02
        await PostAsync($"/api/receipts/{rc.Body.GetProperty("receiptId").GetInt64()}/putaway", new
        {
            userId = 3, lines = new[] { new { receiptLineId = lot.GetProperty("receiptLineId").GetInt64(), locationId = 12 } }
        });

        // 3. 指定這一捲預留 100 顆
        var soLineId = await CreateSalesOrderAsync(501, 1101, 100);
        var rv = await PostAsync("/api/reservations", new { soLineId, userId = 5, lotId = lot.GetProperty("lotId").GetInt64() });
        Assert.Equal(HttpStatusCode.OK, rv.Status);
        var reservationId = rv.Body.GetProperty("reservations")[0].GetProperty("reservationId").GetInt64();
        var soId = rv.Body.GetProperty("soId").GetInt64();

        // 4. 出貨：拆出 100 顆
        var sh = await PostAsync("/api/shipments", new
        {
            soId, userId = 3, packChecks = MslChecks,
            lines = new[] { new { reservationId, scannedCode = lotCode } }
        });

        Assert.Equal(HttpStatusCode.Created, sh.Status);
        Assert.Equal($"{lotCode}-1", sh.Body.GetProperty("lines")[0].GetProperty("lotCode").GetString());
        Assert.Equal(2400m, await TestDatabase.ScalarAsync<decimal>(
            $"SELECT SUM(qty_on_hand_base) FROM stock_balances b JOIN lots t ON t.id = b.lot_id WHERE t.code = '{lotCode}'"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }
}
