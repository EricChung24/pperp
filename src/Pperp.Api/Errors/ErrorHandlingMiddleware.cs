using Npgsql;

namespace Pperp.Api.Errors;

/// <summary>
/// 把例外轉成統一格式的 JSON 錯誤回應。
/// 回應長這樣：
/// { "code": "INSUFFICIENT_STOCK", "message": "可賣量不足：…", "details": { … } }
/// </summary>
public class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ApiException ex)
        {
            // 我們自己判斷出來的業務錯誤
            await WriteAsync(context, ex.Status, ex.Code, ex.Message, ex.Details);
        }
        catch (PostgresException ex) when (IsRuleViolation(ex))
        {
            // 程式沒先檢查到、但被資料庫規則擋下的情況（觸發器、CHECK、唯一鍵）
            // 這是第二道防線：就算程式有漏，資料也不會壞掉
            await WriteAsync(context, StatusCodes.Status409Conflict, "DB_RULE",
                $"資料庫規則擋下了這個動作：{ex.MessageText}",
                new { constraint = ex.ConstraintName, table = ex.TableName });
        }
        catch (BadHttpRequestException ex)
        {
            await WriteAsync(context, StatusCodes.Status400BadRequest, "BAD_REQUEST",
                $"請求格式錯誤：{ex.Message}", null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "未預期的錯誤");
            await WriteAsync(context, StatusCodes.Status500InternalServerError, "SERVER_ERROR",
                "伺服器發生未預期的錯誤，請看伺服器的紀錄", null);
        }
    }

    // 23514 = CHECK 規則、23505 = 唯一鍵重複、23503 = 外鍵找不到、P0001 = 觸發器 RAISE EXCEPTION
    private static bool IsRuleViolation(PostgresException ex) =>
        ex.SqlState is "23514" or "23505" or "23503" or "P0001";

    private static Task WriteAsync(HttpContext context, int status, string code, string message, object? details)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ErrorResponse(code, message, details));
    }
}

public record ErrorResponse(string Code, string Message, object? Details);
