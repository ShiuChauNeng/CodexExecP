using System.Text;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 每次執行各有自己的紀錄與次序，後續步驟不會擠掉先前步驟的動作。
/// </summary>
internal sealed class ConsoleActivityHistory
{
    private readonly List<(string Name, int Attempt, StepActivityLog Log)> _steps = [];
    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);
    private int _selected;
    private int? _pageEnd;
    private (StepActivityLog Log, int Total, int End, int Width, int Size)? _lastPage;
    private string? _lastTitle;

    internal int Count => _steps.Count;
    internal StepActivityLog Current => _steps[^1].Log;
    private static int PageSize => Math.Max(1, Console.WindowHeight - 3);

    internal void Clear()
    {
        _steps.Clear();
        _attempts.Clear();
        _pageEnd = null;
        _selected = 0;
    }

    internal void BeginStep(string name)
    {
        int attempt = _attempts.GetValueOrDefault(name) + 1;
        _attempts[name] = attempt;
        _steps.Add((name, attempt, new StepActivityLog()));
        FollowLatest();
    }

    internal void FollowLatest()
    {
        _lastPage = null;
        _selected = Count - 1;
        _pageEnd = null;
    }

    internal static bool IsNavigation(ConsoleKey key)
        => key is ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.Home or ConsoleKey.End
            or ConsoleKey.PageUp or ConsoleKey.PageDown;

    internal void Navigate(ConsoleKey key)
    {
        if (key is ConsoleKey.PageUp or ConsoleKey.PageDown)
        {
            int total = _steps[_selected].Log.Snapshot().Total;
            int size = PageSize;
            int firstEnd = Math.Min(total, Math.Max(0, total - StepActivityLog.Capacity) + size);
            int end = (_pageEnd ?? total) + (key == ConsoleKey.PageUp ? -size : size);
            _pageEnd = end >= total ? null : Math.Max(firstEnd, end);
            return;
        }

        _selected = key switch
        {
            ConsoleKey.Home => 0,
            ConsoleKey.End => Count - 1,
            ConsoleKey.LeftArrow => Math.Max(0, _selected - 1),
            ConsoleKey.RightArrow => Math.Min(Count - 1, _selected + 1),
            _ => _selected
        };
        _pageEnd = null;
    }

    internal void Draw(string? liveTiming)
    {
        var (name, attempt, log) = _steps[_selected];
        var (total, lines) = log.Snapshot();
        int size = PageSize;
        int oldest = total - lines.Length;
        int end = Math.Clamp(_pageEnd ?? total, Math.Min(total, oldest + size), total);
        int start = Math.Max(oldest, end - size);
        int width = Math.Max(0, Console.WindowWidth - 1);
        var frame = new StringBuilder("\x1b[H");
        void Row(string text) => frame.Append(ConsoleTextFormatter.FitProgressLine(text, width)).Append("\x1b[K\r\n");

        bool live = liveTiming is not null && _selected == Count - 1;
        string range = total == 0 ? "0/0" : $"{start + 1}-{end}/{total}";
        string title = $"[{_selected + 1}/{Count}] {name} 第{attempt}次 | {range}";
        if (oldest > 0) title += $"（保留最近 {lines.Length} 筆）";
        if (live && ConsoleTextFormatter.GetDisplayWidth($"{title} | {liveTiming}") <= width)
        {
            title += $" | {liveTiming}";
        }
        // 計時更新時保留原有紀錄，切換頁面或調整視窗才重新輸出。
        var page = (log, total, end, width, size);
        if (liveTiming is not null && _lastPage == page)
        {
            if (_lastTitle != title)
            {
                Console.Write($"\x1b[H{ConsoleTextFormatter.FitProgressLine(title, width)}\x1b[K");
                _lastTitle = title;
            }
            return;
        }
        Row(title);
        Row("[F2] 收合  ← → 步驟  PgUp/PgDn 翻頁  Home 最早  End 最新");
        if (total == 0) Row(live ? "等待工具動作…" : "此步驟沒有工具動作紀錄。");
        for (int i = start; i < end; i++) Row(lines[i - oldest]);
        Console.Write(frame.Append("\x1b[J").ToString());
        _lastPage = liveTiming is null ? null : page;
        _lastTitle = title;
    }
}
