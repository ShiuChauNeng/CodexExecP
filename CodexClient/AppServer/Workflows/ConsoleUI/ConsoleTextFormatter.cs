using CodexClient.Acceptance;
using System.Globalization;
using System.Text;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 統一主控台文字的顯示欄寬、等待行截短與耗時格式，不操作主控台狀態。
/// </summary>
internal static class ConsoleTextFormatter
{
    internal static string FormatSeverity(FindingSeverity severity) => severity switch
    {
        FindingSeverity.Error => "錯誤",
        FindingSeverity.Warning => "警告",
        FindingSeverity.Info => "資訊",
        _ => severity.ToString()
    };

    /// <summary>
    /// 以總分鐘與剩餘秒數顯示耗時，超過一小時仍持續累計分鐘。
    /// </summary>
    internal static string FormatDuration(TimeSpan duration)
        => $"{(long)duration.TotalMinutes}分{duration.Seconds}秒";

    /// <summary>
    /// 依共用的 Unicode 字元欄寬規則計算文字的顯示寬度。
    /// </summary>
    internal static int GetDisplayWidth(string text)
        => text.EnumerateRunes().Sum(GetColumnWidth);

    /// <summary>
    /// 依顯示欄寬縮短等待行的中段，保留開頭的步驟資訊與結尾的耗時，避免窄視窗每次刷新都換行。
    /// </summary>
    internal static string FitProgressLine(string text, int maxWidth)
    {
        if (maxWidth <= 0)
        {
            return string.Empty;
        }
        var characters = text.EnumerateRunes().ToArray();
        if (characters.Sum(GetColumnWidth) <= maxWidth)
        {
            return text;
        }
        if (maxWidth <= 3)
        {
            return new string('.', maxWidth);
        }

        int leftBudget = (maxWidth - 3) / 2;
        int rightBudget = maxWidth - 3 - leftBudget;
        int left = 0;
        int right = characters.Length;
        int width = 0;
        while (left < right && width + GetColumnWidth(characters[left]) <= leftBudget)
        {
            width += GetColumnWidth(characters[left++]);
        }
        width = 0;
        while (right > left && width + GetColumnWidth(characters[right - 1]) <= rightBudget)
        {
            width += GetColumnWidth(characters[--right]);
        }

        var result = new StringBuilder();
        for (int index = 0; index < left; index++)
        {
            result.Append(characters[index].ToString());
        }
        result.Append("...");
        for (int index = right; index < characters.Length; index++)
        {
            result.Append(characters[index].ToString());
        }
        return result.ToString();
    }

    /// <summary>
    /// 計算常見終端機中的中英文與 emoji 欄寬；合併字元及格式控制字元不另占欄位。
    /// </summary>
    private static int GetColumnWidth(Rune character)
    {
        if (Rune.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
        {
            return 0;
        }
        return character.Value is >= 0x2E80 and <= 0xA4CF or >= 0xF900 and <= 0xFAFF or
            >= 0xFF01 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF or
            >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    }
}
