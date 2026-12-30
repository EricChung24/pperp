using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Pperp.Api.Errors;

namespace Pperp.Api.Shared;

/// <summary>
/// 登入和權限用到的小工具。
///
/// 用門禁卡來想：
///   登入   = 到櫃台用帳號密碼換一張門禁卡（token），卡上寫著你是誰、你有哪些角色
///   打 API = 每次刷卡（Authorization: Bearer token），門口看卡決定讓不讓你進
///   操作人 = 一律以卡上的人為準，請求內容裡寫別人的 id 也沒用
/// </summary>
public static class Auth
{
    // ---- 誰可以按哪個按鈕：依角色分四組，主管每一組都可以 ----
    public const string Warehouse = "warehouse";          // 收貨、上架、出貨、退貨出入
    public const string Quality = "quality";              // 檢驗判定、放行、客戶退貨判定
    public const string WarehouseOrQuality = "handling";  // 待檢清單、登記烘烤、提出報廢
    public const string Sales = "sales";                  // 預留、開客戶退貨單

    public static readonly Dictionary<string, string[]> PolicyRoles = new()
    {
        [Warehouse] = ["warehouse", "manager"],
        [Quality] = ["qc", "manager"],
        [WarehouseOrQuality] = ["warehouse", "qc", "manager"],
        [Sales] = ["sales", "manager"],
    };

    /// <summary>從門禁卡上拿登入者的 id。</summary>
    public static long UserId(this ClaimsPrincipal user) =>
        long.TryParse(user.FindFirstValue("sub"), out var id)
            ? id
            : throw new ApiException(StatusCodes.Status401Unauthorized, "UNAUTHORIZED", "請先登入");

    /// <summary>做一張門禁卡：寫上 id、名字、角色，簽名後 8 小時內有效。</summary>
    public static (string Token, DateTime ExpiresAt) CreateToken(IConfiguration config, long userId, string name, IEnumerable<string> roles)
    {
        var expires = DateTime.UtcNow.AddHours(8);
        var claims = new List<Claim> { new("sub", userId.ToString()), new("name", name) };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = config["Jwt:Issuer"],
            Audience = config["Jwt:Audience"],
            Expires = expires,
            SigningCredentials = new SigningCredentials(SigningKey(config), SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }

    /// <summary>
    /// 金鑰檢查：至少 32 個字元（256 位元）；不是開發環境的話，不能用 appsettings.json 裡 DEV-ONLY 開頭的示範金鑰。
    /// 正式環境請用環境變數 Jwt__Key 設定自己的金鑰。
    /// </summary>
    public static void EnsureSigningKeyIsSafe(IConfiguration config, IHostEnvironment env)
    {
        var key = config["Jwt:Key"] ?? throw new InvalidOperationException("appsettings.json 裡沒有設定 Jwt:Key");
        if (Encoding.UTF8.GetByteCount(key) < 32)
            throw new InvalidOperationException("Jwt:Key 太短，至少要 32 個字元");
        if (!env.IsDevelopment() && key.StartsWith("DEV-ONLY", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "正式環境不能用示範金鑰：請用環境變數 Jwt__Key 設定一組自己的隨機金鑰（至少 32 個字元）");
    }

    public static SymmetricSecurityKey SigningKey(IConfiguration config) =>
        new(Encoding.UTF8.GetBytes(config["Jwt:Key"]
            ?? throw new InvalidOperationException("appsettings.json 裡沒有設定 Jwt:Key")));

    // ---- 密碼：不存原文，只存「加鹽、算十萬次」之後的結果 ----
    // 格式：pbkdf2-sha256$次數$鹽$結果（鹽和結果用 Base64）
    private const int Iterations = 100_000;

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>帳號不存在時拿來比對的假密碼：讓「沒這個帳號」和「密碼錯」花一樣久，別人量時間也猜不出帳號在不在。</summary>
    public static readonly string DummyHash = HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations))
            return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);   // 比對時間固定，避免被猜
    }
}
