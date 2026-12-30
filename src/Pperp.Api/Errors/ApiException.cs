namespace Pperp.Api.Errors;

/// <summary>
/// 業務規則被擋下時丟出的例外。
/// 例如「預留超過可賣量」「這批在隔離中」。
/// ErrorHandlingMiddleware 會把它轉成 JSON：{ code, message, details }。
/// 交易還沒 Commit 就丟例外，資料庫會整個撤銷，不會留下做一半的資料。
/// </summary>
public class ApiException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public object? Details { get; }

    public ApiException(int status, string code, string message, object? details = null)
        : base(message)
    {
        Status = status;
        Code = code;
        Details = details;
    }

    // 找不到資料：404
    public static ApiException NotFound(string what) =>
        new(StatusCodes.Status404NotFound, "NOT_FOUND", $"找不到{what}");

    // 請求本身寫錯（少填、格式錯）：400
    public static ApiException BadRequest(string code, string message, object? details = null) =>
        new(StatusCodes.Status400BadRequest, code, message, details);

    // 請求格式正確，但和目前的資料狀態衝突（庫存不夠、批被隔離）：409
    public static ApiException Conflict(string code, string message, object? details = null) =>
        new(StatusCodes.Status409Conflict, code, message, details);

    // 現場該做的檢查沒做（包裝檢查沒打勾）：422
    public static ApiException Unprocessable(string code, string message, object? details = null) =>
        new(StatusCodes.Status422UnprocessableEntity, code, message, details);
}
