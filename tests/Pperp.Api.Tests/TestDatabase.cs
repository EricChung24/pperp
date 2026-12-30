using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Pperp.Api.Tests;

/// <summary>
/// 測試用資料庫。每個測試開始前都重建一次：跑 schema.sql 再跑 seed.sql，
/// 所以每個測試都從同一份範例資料出發，互不影響。
///
/// 連線字串從環境變數 PPERP_TEST_CONNECTION 讀，沒設就用預設值。
/// 注意：schema.sql 會刪掉整個 pperp schema 再重建，請用專門測試的資料庫（預設 pperp_test）。
/// </summary>
public static class TestDatabase
{
    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("PPERP_TEST_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=pperp_test;Username=postgres;Password=postgres;Search Path=pperp";

    public static async Task ResetAsync()
    {
        var dir = FindDatabaseFolder();
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        foreach (var file in new[] { "schema.sql", "seed.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(dir, file));
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public static async Task<T> ScalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return (T)Convert.ChangeType(value!, typeof(T));
    }

    public static async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>對帳：每一格的餘額都要等於流水加總，已預留都要等於有效預留加總。</summary>
    public static async Task AssertLedgerBalancedAsync()
    {
        var mismatches = await ScalarAsync<long>(
            """
            SELECT
              (SELECT count(*) FROM (
                 SELECT item_id, lot_id, loc, SUM(q) q FROM (
                   SELECT item_id, lot_id, to_location_id loc, qty_base q FROM stock_moves WHERE to_location_id IS NOT NULL
                   UNION ALL
                   SELECT item_id, lot_id, from_location_id, -qty_base FROM stock_moves WHERE from_location_id IS NOT NULL) x
                 GROUP BY 1, 2, 3) m
               FULL JOIN stock_balances b ON b.item_id = m.item_id AND b.lot_id = m.lot_id AND b.location_id = m.loc
               WHERE COALESCE(m.q, 0) <> COALESCE(b.qty_on_hand_base, 0))
            + (SELECT count(*) FROM stock_balances b
               LEFT JOIN (SELECT item_id, lot_id, location_id, SUM(qty_base) q
                          FROM reservations WHERE status = 'active' GROUP BY 1, 2, 3) r
                 USING (item_id, lot_id, location_id)
               WHERE b.qty_reserved_base <> COALESCE(r.q, 0))
            """);
        Assert.Equal(0, mismatches);
    }

    private static string FindDatabaseFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "database");
            if (File.Exists(Path.Combine(candidate, "schema.sql"))) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到 database/schema.sql，請在專案資料夾裡跑測試");
    }
}

/// <summary>啟動整個 API（不用真的開 port），測試直接對它發 HTTP 請求。</summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    public ApiFactory()
    {
        // 讓 API 連到測試資料庫
        Environment.SetEnvironmentVariable("ConnectionStrings__Pperp", TestDatabase.ConnectionString);
        // 測試會一直登入，把登入次數限制放寬（另外有一個測試專門驗這個限制）
        Environment.SetEnvironmentVariable("Login__MaxAttemptsPerMinute", "100000");
    }
}
