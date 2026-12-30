using System.Globalization;
using System.Text.RegularExpressions;

namespace Pperp.Api.Shared;

/// <summary>
/// 追蹤日期的換算規則（排先出順序用）。
/// 不同產業的「日期」意思不同：
///   半導體 Date Code「2445」= 2024 年第 45 週
///   美妝效期「2028-06-30」= 那一天
///   服飾季別「2026SS」= 春夏季，當作 3 月 1 日；「2025FW」= 秋冬季，當作 9 月 1 日
///   沒有日期的（電商、五金自動建批）= 收貨那一週的星期一
/// </summary>
public static partial class TrackDates
{
    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex YyWw();

    [GeneratedRegex(@"^(\d{4})(SS|FW)$")]
    private static partial Regex Season();

    /// <summary>把標籤上印的字換成日期；看不懂就回傳 null。</summary>
    public static DateTime? FromLabel(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        label = label.Trim();

        // 2445 → 2024 年第 45 週的星期一
        if (YyWw().IsMatch(label))
        {
            var year = 2000 + int.Parse(label[..2]);
            var week = int.Parse(label[2..]);
            if (week is < 1 or > 53) return null;
            return ISOWeek.ToDateTime(year, week, DayOfWeek.Monday);
        }

        // 2028-06-30 → 那一天
        if (DateTime.TryParseExact(label, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;

        // 2026SS → 2026-03-01；2025FW → 2025-09-01
        var m = Season().Match(label);
        if (m.Success)
            return new DateTime(int.Parse(m.Groups[1].Value), m.Groups[2].Value == "SS" ? 3 : 9, 1);

        return null;
    }

    /// <summary>某一天所在那一週的星期一，電商、五金自動建批用。</summary>
    public static DateTime WeekMonday(DateTime day)
    {
        var diff = ((int)day.DayOfWeek + 6) % 7; // 星期一 = 0
        return day.Date.AddDays(-diff);
    }

    /// <summary>週的寫法，例如 2026-W51，存在 track_date_label 給人看。</summary>
    public static string WeekLabel(DateTime day) =>
        $"{ISOWeek.GetYear(day)}-W{ISOWeek.GetWeekOfYear(day):00}";
}
