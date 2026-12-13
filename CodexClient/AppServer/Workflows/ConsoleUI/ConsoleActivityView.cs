using System.Runtime.InteropServices;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 使用 Windows 主控台的替代畫面。按鍵輪詢與進度輸出共用鎖，交給問答前先還原畫面。
/// </summary>
internal sealed class ConsoleActivityView : IDisposable
{
    private readonly CodexAppServerClient _server;
    private readonly object _sync;
    private readonly Action _detach;
    private readonly ConsoleActivityHistory _history;
    private readonly StepActivityLog _log;
    private readonly Timer _timer;
    private readonly IntPtr _output = GetStdHandle(-11);
    private readonly IntPtr _input = GetStdHandle(-10);
    private InputRecord[] _pending = new InputRecord[32];
    private uint _originalMode;
    private bool _available;
    private bool _expanded;
    private object? _key;
    private string _prefix = "";
    private string _message = "";
    private string _timing = "";
    private AppServerWorkflowMessageKind _kind;

    internal ConsoleActivityView(CodexAppServerClient server, object sync, ConsoleActivityHistory history, Action detach)
    {
        _history = history;
        _log = history.Current;
        _server = server;
        _sync = sync;
        _detach = detach;
        _timer = new Timer(Poll);
        _server.ItemActivity += _log.Record;
    }

    internal void Refresh(object key, string prefix, string message, string timing, AppServerWorkflowMessageKind kind)
    {
        if (_key is null)
        {
            const uint enableVirtualTerminalProcessing = 4;
            _available = GetConsoleMode(_input, out _) && GetConsoleMode(_output, out _originalMode) &&
                SetConsoleMode(_output, _originalMode | enableVirtualTerminalProcessing);
            if (_available) _timer.Change(75, 75);
        }
        _key = key;
        _prefix = prefix;
        _message = message;
        _timing = timing;
        _kind = kind;
        try
        {
            Draw();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            Pause();
            ConsoleWorkflowOutput.WriteMessageProgressLine(key, $"{prefix} {message}（{timing}）", kind);
        }
    }

    private void Poll(object? state)
    {
        lock (_sync)
        {
            if (_key is null || !_available) return;
            try
            {
                if (!TryReadShortcut(out var key)) return;

                if (key == ConsoleKey.F2)
                {
                    if (_expanded)
                    {
                        Collapse();
                    }
                    else
                    {
                        _expanded = true;
                        Console.Write("\x1b[?1049h");
                    }
                    _history.FollowLatest();
                }
                else
                {
                    _history.Navigate(key);
                }
                Draw();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            {
                Pause();
            }
        }
    }

    private bool TryReadShortcut(out ConsoleKey key)
    {
        key = default;
        if (!Console.KeyAvailable || !GetNumberOfConsoleInputEvents(_input, out uint count) || count == 0) return false;
        if (count > _pending.Length) _pending = new InputRecord[count];
        if (!PeekConsoleInput(_input, _pending, count, out uint peeked)) return false;

        // 一般輸入可能排在 F2 前面。沒有快捷鍵時不移動佇列中的任何事件。
        int index = 0;
        while (index < peeked && !IsShortcut(_pending[index])) index++;
        if (index == peeked) return false;

        // 若快捷鍵就在最前面，只取出該筆。否則將其餘事件依原順序放回。
        uint length = index == 0 ? 1 : peeked;
        if (!ReadConsoleInput(_input, _pending, length, out uint read)) return false;
        if (index < read && IsShortcut(_pending[index]))
        {
            key = (ConsoleKey)_pending[index].VirtualKey;
            read--;
            Array.Copy(_pending, index + 1, _pending, index, (int)read - index);
        }
        while (read > 0)
        {
            if (!WriteConsoleInput(_input, _pending, read, out uint written) || written == 0)
            {
                throw new IOException("無法還原主控台輸入。");
            }
            read -= written;
            if (read > 0) Array.Copy(_pending, written, _pending, 0, read);
        }
        return key != default;
    }

    private bool IsShortcut(InputRecord record)
    {
        if (record.Type != 1 || record.Down == 0) return false;
        var key = (ConsoleKey)record.VirtualKey;
        return key == ConsoleKey.F2 || (_expanded && ConsoleActivityHistory.IsNavigation(key));
    }

    private void Draw()
    {
        if (!_expanded)
        {
            string hint = _available ? "[F2] " : "";
            string action = _log.Latest ?? _message;
            string line = $"{hint}{_prefix} {action}（{_timing}）";
            int available = Console.WindowWidth - 1;
            if (ConsoleTextFormatter.GetDisplayWidth(line) > available)
            {
                // 窄視窗先省略時間戳與累計時間，避免原地縮排時把動作整段截掉。
                string step = _prefix[(_prefix.IndexOf(' ') + 1)..];
                string elapsed = _timing.Split('，')[0];
                line = $"{hint}{step} {action}（{elapsed}）";
                if (ConsoleTextFormatter.GetDisplayWidth(line) > available)
                {
                    line = $"{hint}{step} {action}";
                }
            }
            ConsoleWorkflowOutput.WriteMessageProgressLine(_key!, line, _kind);
            return;
        }

        _history.Draw(_timing);
    }

    // 流程已結束時不啟動輪詢，只有此檢視會讀取按鍵。
    internal static void Review(ConsoleActivityHistory history, CancellationToken token)
    {
        var output = GetStdHandle(-11);
        if (!GetConsoleMode(output, out uint mode) || !SetConsoleMode(output, mode | 4))
        {
            Console.WriteLine("目前的主控台不支援暫時檢視。");
            return;
        }
        try
        {
            history.FollowLatest();
            Console.Write("\x1b[?1049h");
            while (true)
            {
                history.Draw(null);
                while (token.CanBeCanceled && !Console.KeyAvailable)
                {
                    if (token.WaitHandle.WaitOne(50)) token.ThrowIfCancellationRequested();
                }
                token.ThrowIfCancellationRequested();
                var key = Console.ReadKey(true).Key;
                if (key is ConsoleKey.F2 or ConsoleKey.Escape) break;
                if (ConsoleActivityHistory.IsNavigation(key)) history.Navigate(key);
            }
        }
        finally
        {
            try { Console.Write("\x1b[?1049l"); }
            finally { SetConsoleMode(output, mode); }
        }
    }

    private void Collapse()
    {
        if (!_expanded) return;
        _expanded = false;
        Console.Write("\x1b[?1049l");
    }

    internal void Pause()
    {
        _key = null;
        _history.FollowLatest();
        if (!_available) return;
        _available = false;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        try { Collapse(); }
        catch (IOException) { }
        finally { SetConsoleMode(_output, _originalMode); }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _server.ItemActivity -= _log.Record;
            Pause();
            _timer.Dispose();
            _detach();
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct InputRecord
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(4)] public int Down;
        [FieldOffset(10)] public ushort VirtualKey;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll")]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);
    [DllImport("kernel32.dll")]
    private static extern bool GetNumberOfConsoleInputEvents(IntPtr input, out uint count);
    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleInputW")]
    private static extern bool WriteConsoleInput(IntPtr input, InputRecord[] records, uint length, out uint count);
    [DllImport("kernel32.dll", EntryPoint = "PeekConsoleInputW")]
    private static extern bool PeekConsoleInput(IntPtr input, [Out] InputRecord[] records, uint length, out uint count);
    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleInputW")]
    private static extern bool ReadConsoleInput(IntPtr input, [Out] InputRecord[] records, uint length, out uint count);
}
