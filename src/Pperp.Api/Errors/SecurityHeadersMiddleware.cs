namespace Pperp.Api.Errors;

/// <summary>
/// 每個回應都加上幾個瀏覽器防護標頭：
///   不准被別的網站用 iframe 包起來（防點擊挾持）、不要亂猜檔案類型、換頁時不把網址帶給別的網站；
///   前端畫面再加一條內容安全政策：只能載入自己網站的程式和樣式，就算有人塞了奇怪的字串也跑不起來。
/// Swagger 頁面自己會用內嵌程式，所以不加內容安全政策。
/// </summary>
public class SecurityHeadersMiddleware(RequestDelegate next)
{
    private const string ContentPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var h = context.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            if (!context.Request.Path.StartsWithSegments("/swagger"))
                h.ContentSecurityPolicy = ContentPolicy;
            return Task.CompletedTask;
        });
        return next(context);
    }
}
