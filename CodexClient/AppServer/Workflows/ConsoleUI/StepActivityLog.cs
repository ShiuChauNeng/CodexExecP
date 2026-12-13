using System.Text.Json;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 每次步驟只保留有用的事件摘要，不保存命令參數、工具輸出或對話內容。
/// </summary>
internal sealed class StepActivityLog
{
    internal const int Capacity = 500;
    private readonly Queue<string> _entries = new();
    private int _total;
    private string? _latest;

    internal void Record(JsonElement item, bool completed)
    {
        string? action = Text(item, "type") switch
        {
            "commandExecution" => CommandActivitySummary.Describe(item),
            "fileChange" => FileChange(item),
            "mcpToolCall" or "dynamicToolCall" => "呼叫工具",
            "webSearch" => "搜尋網頁",
            "imageView" => "檢視圖片",
            "collabAgentToolCall" => "協作任務",
            "contextCompaction" => "整理對話內容",
            _ => null
        };
        if (action is null)
        {
            return;
        }

        bool failed = Text(item, "status") is "failed" or "declined" ||
            item.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number &&
            code.TryGetInt32(out int exit) && exit != 0;
        string status = !completed ? "進行中" : failed ? "未成功" : "已結束";
        lock (_entries)
        {
            if (_entries.Count == Capacity)
            {
                _entries.Dequeue();
            }
            _latest = $"{action}（{status}）";
            _entries.Enqueue($"{DateTime.Now:HH:mm:ss}  {status}  {action}");
            _total++;
        }
    }

    internal string? Latest
    {
        get { lock (_entries) return _latest; }
    }

    internal (int Total, string[] Lines) Snapshot()
    {
        lock (_entries) return (_total, _entries.ToArray());
    }

    private static string FileChange(JsonElement item)
    {
        if (!item.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array ||
            changes.GetArrayLength() == 0 || changes[0].ValueKind != JsonValueKind.Object)
        {
            return "修改檔案";
        }
        string first = FileName(Text(changes[0], "path"));
        return changes.GetArrayLength() == 1 ? $"修改檔案 {first}" : $"修改 {first} 等 {changes.GetArrayLength()} 個檔案";
    }

    internal static string FileName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        string name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        return new string(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) !=
            System.Globalization.UnicodeCategory.Format).Take(160).ToArray());
    }

    internal static string? Text(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
