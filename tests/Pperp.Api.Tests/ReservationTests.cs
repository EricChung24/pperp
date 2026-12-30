using System.Net;

namespace Pperp.Api.Tests;

/// <summary>預留</summary>
public class ReservationTests(ApiFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task 自動挑批_跳過太舊的DateCode()
    {
        // 星河電子要求 Date Code 兩年內。R-0101（2445）太舊，R-0102（2532）可以
        var soLineId = await CreateSalesOrderAsync(501, 1101, 200);

        var r = await PostAsync("/api/reservations", new { soLineId, userId = 5 });

        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal("reserved", r.Body.GetProperty("soStatus").GetString());
        var reservation = r.Body.GetProperty("reservations")[0];
        Assert.Equal("R-0102", reservation.GetProperty("lotCode").GetString());
        Assert.Equal(200m, reservation.GetProperty("qtyBase").GetDecimal());

        // 範例資料原本在 R-0102 已預留 500，現在變 700
        Assert.Equal(700m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT qty_reserved_base FROM stock_balances WHERE lot_id = 2 AND location_id = 11"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }

    [Fact]
    public async Task 指定隔離中的批_擋下並說明原因()
    {
        var soLineId = await CreateSalesOrderAsync(501, 1101, 100);

        var r = await PostAsync("/api/reservations", new { soLineId, userId = 5, lotId = 3 });

        var message = AssertError(r, HttpStatusCode.Conflict, "LOT_NOT_AVAILABLE");
        Assert.Contains("隔離中", message);
    }

    [Fact]
    public async Task 指定太舊的批_不符合客戶要求()
    {
        var soLineId = await CreateSalesOrderAsync(501, 1101, 100);

        var r = await PostAsync("/api/reservations", new { soLineId, userId = 5, lotId = 1 });

        var message = AssertError(r, HttpStatusCode.Conflict, "DATE_REQUIREMENT_NOT_MET");
        Assert.Contains("24 個月", message);
    }

    [Fact]
    public async Task 預留超過可賣量_擋下並告訴你還有多少()
    {
        // 符合星河電子要求的只有 R-0102，還沒被保留的有 1,700 顆
        var soLineId = await CreateSalesOrderAsync(501, 1101, 5000);

        var r = await PostAsync("/api/reservations", new { soLineId, userId = 5 });

        var message = AssertError(r, HttpStatusCode.Conflict, "INSUFFICIENT_STOCK");
        Assert.Contains("1700", message);
        Assert.Equal(1700m, r.Body.GetProperty("details").GetProperty("available").GetDecimal());
    }

    [Fact]
    public async Task 允許部分預留_訂單變缺貨()
    {
        var soLineId = await CreateSalesOrderAsync(501, 1101, 5000);

        var r = await PostAsync("/api/reservations", new { soLineId, userId = 5, allowPartial = true });

        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal("short", r.Body.GetProperty("soStatus").GetString());
        Assert.Equal(1700m, r.Body.GetProperty("qtyReservedBase").GetDecimal());
        Assert.Equal(3300m, r.Body.GetProperty("qtyShortBase").GetDecimal());
    }

    [Fact]
    public async Task 放掉預留_已預留量扣回去()
    {
        // 範例資料的預留 9：SO7 在 R-0102 保留 500
        var r = await PostAsync("/api/reservations/9/release", new { userId = 5, reason = "客戶改期" });

        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal("new", r.Body.GetProperty("soStatus").GetString());
        Assert.Equal(0m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT qty_reserved_base FROM stock_balances WHERE lot_id = 2 AND location_id = 11"));
    }

    [Fact]
    public async Task 兩張訂單同時搶最後的貨_只有一張成功()
    {
        // 兩張訂單都要 1,700 顆，R-0102 剛好只剩 1,700 顆沒被保留
        var a = await CreateSalesOrderAsync(501, 1101, 1700);
        var b = await CreateSalesOrderAsync(501, 1101, 1700);

        var results = await Task.WhenAll(
            PostAsync("/api/reservations", new { soLineId = a, userId = 5 }),
            PostAsync("/api/reservations", new { soLineId = b, userId = 5 }));

        Assert.Single(results, x => x.Status == HttpStatusCode.OK);
        Assert.Single(results, x => x.Status == HttpStatusCode.Conflict);
        Assert.Equal(2200m, await TestDatabase.ScalarAsync<decimal>(
            "SELECT qty_reserved_base FROM stock_balances WHERE lot_id = 2 AND location_id = 11"));
        await TestDatabase.AssertLedgerBalancedAsync();
    }
}
