namespace Pperp.Api.Shared;

/// <summary>
/// 把資料庫裡的英文代碼翻成現場看得懂的中文，錯誤訊息用。
/// </summary>
public static class Words
{
    public static string LotStatus(string status) => status switch
    {
        "pending_inspection" => "待檢",
        "available" => "可用",
        "needs_bake" => "需烘烤",
        "quarantined" => "隔離中",
        "frozen" => "凍結",
        "scrapped" => "報廢",
        "depleted" => "已用完",
        _ => status
    };

    public static string StorageTag(string tag) => tag switch
    {
        "dry" => "防潮",
        "battery" => "電池",
        "hanging" => "吊掛",
        "temp_control" => "恆溫",
        "hazmat" => "危險品",
        _ => tag
    };

    /// <summary>檢查表項目的中文名稱。</summary>
    public static string CheckItem(string code) => code switch
    {
        "label" => "標籤",
        "appearance" => "外觀",
        "vacuum" => "真空包裝",
        "humidity_card" => "濕度卡",
        "seal" => "封膜",
        "desiccant" => "乾燥包",
        "vacuum_seal" => "真空封口",
        _ => code
    };
}
