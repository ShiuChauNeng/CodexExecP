using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using CodexClient.AppServer;
using CodexClient.AppServer.Workflows;
using CodexClient.AppServer.Workflows.ConsoleUI;

[SupportedOSPlatform("windows")]
internal static class WindowsConsoleResizeChecks
{
    /// <summary>
    /// 啟動隱藏的獨立 Windows 主控台，實際驗證縮放、刷新與其他輸出的保留。
    /// </summary>
    internal static async Task<int> RunAsync()
    {
        string report = Path.GetTempFileName();
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            start.ArgumentList.Add("--console-resize-check");
            start.ArgumentList.Add(report);
            using var child = Process.Start(start) ?? throw new Exception("Console resize check did not start.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await child.WaitForExitAsync(deadline.Token);
                string result = await File.ReadAllTextAsync(report);
                if (child.ExitCode != 0 || result != "PASS")
                {
                    throw new Exception("Native console resize check failed: " + result);
                }
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }
        }
        finally
        {
            File.Delete(report);
        }
        Console.WriteLine("PASS: real hidden Windows console keeps one updating line across viewport and buffer resizes");
        Console.WriteLine("PASS: exact-width wrapping and rapid shrink/restore continue refreshing without duplicate records");
        Console.WriteLine("PASS: native redraw preserves history and intervening output instead of clearing an inferred range");
        Console.WriteLine("PASS: reading history suppresses heartbeat drawing, scrolling back resumes it and a new stage follows the cursor");
        Console.WriteLine("PASS: heartbeat returns from blank space at the bottom after resizing");
        Console.WriteLine("PASS: enlarged question output followed by shrinking preserves scrolling while the waiting cursor is visible");
        Console.WriteLine("PASS: Windows console input cancels without Enter and releases the reader for the next prompt");
        int attempts = 0;
        WindowsConsoleInput.CancelPendingRead(() => ++attempts < 3 ? 1168 : 0);
        Assert(attempts == 3, "Cancellation should stop on success.");
        attempts = 0;
        WindowsConsoleInput.CancelPendingRead(() => { attempts++; return 5; });
        Assert(attempts == 1, "Access denied should not be retried.");
        attempts = 0;
        WindowsConsoleInput.CancelPendingRead(() => { attempts++; return 1168; });
        Assert(attempts == 10, "Cancellation retries must be bounded.");
        Console.WriteLine("PASS: native input cancellation stops on success, permanent failure or retry limit");
        Console.WriteLine("PASS: discussion prompt cannot compete with an active workflow input");
        Console.WriteLine("PASS: discussion input can start immediately after workflow input cancellation");
        Console.WriteLine("PASS: F2 toggles a temporary action view, supports paging and releases the console before input");
        return 11;
    }

    /// <summary>
    /// 在自己的隱藏 Console 執行測試，結果寫檔，避免操作使用者的執行視窗。
    /// </summary>
    internal static void RunChild(string report)
    {
        string stage = "initialization";
        try
        {
            Assert(!Console.IsOutputRedirected, "Expected an independent console.");
            var key = Reset();
            int seconds = 6;
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(seconds), null);
            foreach (int width in new[] { 40, 80, 55, 60 })
            {
                stage = "viewport width " + width;
                Console.SetWindowSize(width, 12);
                ConsoleWorkflowOutput.WriteProgressLine(key, Message(++seconds), null);
                CheckFrame(seconds);
            }
            foreach (int height in new[] { 8, 16, 12 })
            {
                stage = "viewport height " + height;
                Console.SetWindowSize(60, height);
                ConsoleWorkflowOutput.WriteProgressLine(key, Message(++seconds), null);
                CheckFrame(seconds);
            }

            foreach (int width in new[] { 28, 40, 80, 55, 60 })
            {
                stage = "buffer width " + width;
                ResizeBuffer(width);
                ConsoleWorkflowOutput.WriteProgressLine(key, Message(++seconds), null);
                CheckFrame(seconds);
            }
            stage = "rapid shrink and restore";
            ResizeBuffer(40);
            ResizeBuffer(60);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(++seconds), null);
            CheckFrame(seconds);

            stage = "in-place timer digits";
            key = Reset();
            ConsoleWorkflowOutput.WriteProgressLine(key, "等待 1分19秒，累計 2分29秒", ConsoleColor.DarkGray);
            var timerEnd = Console.GetCursorPosition();
            ConsoleWorkflowOutput.WriteProgressLine(key, "等待 1分20秒，累計 2分30秒", ConsoleColor.DarkGray);
            Assert(Console.GetCursorPosition() == timerEnd && ReadScreen().Contains("等待 1分20秒，累計 2分30秒"),
                "Updating timer digits moved the cursor or left incorrect text.");

            stage = "shorter timer update";
            key = Reset();
            ConsoleWorkflowOutput.WriteProgressLine(key, "elapsed 59 seconds", null);
            ConsoleWorkflowOutput.WriteProgressLine(key, "elapsed 0", null);
            Assert(Console.CursorLeft == 9 && ReadScreen(2).EndsWith("elapsed 0", StringComparison.Ordinal),
                "Shorter progress left stale text or moved the cursor.");

            stage = "exact-width wrapping";
            key = Reset();
            ConsoleWorkflowOutput.WriteProgressLine(key, "BOUNDARY" + new string('x', 32), null);
            ResizeBuffer(20);
            ConsoleWorkflowOutput.WriteProgressLine(key, "BOUNDARY" + new string('y', 32), null);
            string boundary = ReadScreen();
            Assert(Count(boundary, "BOUNDARY") == 1 && boundary.Contains("yyyy") && !boundary.Contains("xxxx"), "Exact-width redraw is stale or duplicated.");

            stage = "intervening output";
            key = Reset();
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(6), null);
            string other = new('Y', Console.CursorLeft);
            Console.Write("\n" + other);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(7), null);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(8), null);
            string screen = ReadScreen();
            Assert(screen.Contains(other) && screen.Contains("HISTORY SENTINEL"), "Redraw erased another output source.");
            Assert(Count(screen, "[15:35:41]") == 2 && screen.Contains("1分8秒"), "Waiting output did not continue after an intervening message.");
            stage = "scrolling history during waiting";
            key = Reset();
            for (int index = 0; index < 40; index++)
            {
                Console.WriteLine($"HISTORY {index}");
            }
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(6), null);
            var waitingCursor = Console.GetCursorPosition();
            Console.SetWindowPosition(0, 0);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(7), null);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(8), null);
            Assert(Console.WindowTop == 0 && Console.GetCursorPosition() == waitingCursor, "Heartbeat interrupted history scrolling.");
            Assert(ReadScreen(60).Contains("1分6秒") && !ReadScreen(60).Contains("1分8秒"), "Heartbeat redrew an off-screen waiting line.");

            Console.SetWindowPosition(0, waitingCursor.Top - Console.WindowHeight + 1);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(9), null);
            Assert(ReadScreen(60).Contains("1分9秒") && Count(ReadScreen(60), "[15:35:41]") == 1, "Scrolling back did not resume the latest elapsed time.");

            Console.SetWindowPosition(0, 0);
            ConsoleWorkflowOutput.WriteProgressLine(new object(), "[15:35:42] [Implement] Next stage", null);
            Assert(Console.WindowTop > 0 && IsCursorVisible(), "A new stage did not return to the current output.");
            Console.SetWindowPosition(0, 0);
            ConsoleWorkflowOutput.WriteLine("Question or completion message");
            Assert(IsCursorVisible(), "A normal message did not return to the current output.");

            stage = "scrolling to blank space after resizing";
            key = Reset();
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(6), null);
            ResizeBuffer(40);
            Console.SetWindowPosition(0, Console.BufferHeight - Console.WindowHeight);
            Assert(Console.CursorTop < Console.WindowTop, "Expected the viewport below the current output.");
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(7), null);
            screen = ReadScreen();
            Assert(IsCursorVisible(), "Heartbeat did not return from blank space to the current output.");
            Assert(Count(screen, "[15:35:41]") == 1 && screen.Contains("1分7秒") && screen.Contains("HISTORY SENTINEL"),
                "Waiting output was stale, duplicated, or damaged history after returning to the current output.");

            stage = "enlarge, answer, shrink and scroll with a visible cursor";
            key = Reset();
            for (int index = 0; index < 40; index++)
            {
                Console.WriteLine($"HISTORY {index}");
            }
            Console.SetWindowSize(Math.Min(100, Console.LargestWindowWidth), Math.Min(30, Console.LargestWindowHeight));
            ConsoleWorkflowOutput.WriteQuestionLine("Question shown in the enlarged window");
            ConsoleWorkflowOutput.WriteAnswerPrompt("Answer: ");
            Console.WriteLine("Confirmed answer");
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(6), ConsoleColor.DarkGray);
            ResizeBuffer(40);
            waitingCursor = Console.GetCursorPosition();
            int visibleTop = waitingCursor.Top - 3;
            Console.SetWindowPosition(0, visibleTop);
            Assert(IsCursorVisible(), "Expected the waiting cursor inside the scrolled viewport.");
            for (int index = 7; index <= 9; index++)
            {
                ConsoleWorkflowOutput.WriteProgressLine(key, Message(index), ConsoleColor.DarkGray);
                Assert(Console.WindowTop == visibleTop, "Heartbeat moved the viewport with the waiting cursor still visible.");
            }
            screen = ReadScreen(80);
            Assert(Count(screen, "[15:35:41]") == 1 && screen.Contains("1分9秒") && screen.Contains("Confirmed answer"),
                "Resumed waiting output was stale, duplicated, or erased the answer.");
            Console.SetWindowPosition(0, 0);
            ConsoleWorkflowOutput.WriteProgressLine(key, Message(10), ConsoleColor.DarkGray);
            Assert(Console.WindowTop == 0, "Heartbeat interrupted history after answering and shrinking.");
            ConsoleWorkflowOutput.WriteProgressLine(new object(), "Next stage after answering", null);
            Assert(IsCursorVisible(), "A new stage did not reveal output after answering and shrinking.");
            stage = "F2 activity view";
            VerifyActivityViewAsync().GetAwaiter().GetResult();
            stage = "cancel console input without Enter";
            VerifyInputCancellationAsync().GetAwaiter().GetResult();
            File.WriteAllText(report, "PASS");
        }
        catch (Exception error)
        {
            File.WriteAllText(report, stage + Environment.NewLine + error);
            Environment.ExitCode = 1;
        }
    }

    private static async Task VerifyActivityViewAsync()
    {
        Reset();
        await using var client = new CodexAppServerClient(Environment.ProcessPath!);
        await client.StartAsync("activity-test");
        var reporter = new ConsoleWorkflowProgressReporter { EnableNotifications = false };
        var waiting = new AppServerWorkflowProgress(DateTimeOffset.Now, AppServerWorkflowStatus.Running,
            "Review", "thread", "waiting", TimeSpan.Zero);
        using (reporter.TrackActivity(client, "Review"))
        {
            reporter.Report(waiting);
            await client.RunTurnAsync("thread", "[activity-view]");
            reporter.Report(waiting with { IsHeartbeat = true });
            Assert(ReadScreen().Contains("[F2]") && ReadScreen().Contains("Item15.cs"), "Missing hotkey hint or latest file: " + ReadScreen());
            Press(ConsoleKey.F2, "PgUp");
            Assert(!ReadScreen().Contains("HISTORY SENTINEL"), "Expected alternate buffer.");
            Assert(ReadScreen(12).Contains("Item15.cs"), "Missing latest item in expanded view.");
            reporter.Report(waiting with { IsHeartbeat = true, Elapsed = TimeSpan.FromSeconds(8) });
            Assert(ReadScreen(12).Contains("8秒") && ReadScreen(12).Contains("Item15.cs"),
                "Expanded timer failed to update or erased the activity log.");
            Press(ConsoleKey.PageUp, "Item01.cs");
            Press(ConsoleKey.PageDown, "Item15.cs");
            Press(ConsoleKey.PageUp, "Item01.cs");
            Press(ConsoleKey.End, "Item15.cs");
            Press(ConsoleKey.F2, "HISTORY SENTINEL");
            Press(ConsoleKey.F2, "PgUp");
            var text = new[]
            {
                new KeyRecord(ConsoleKey.X, 1) { Character = 'x' }, new KeyRecord(ConsoleKey.X, 0),
                new KeyRecord(ConsoleKey.Y, 1) { Character = 'y' }, new KeyRecord(ConsoleKey.Y, 0),
                new KeyRecord(ConsoleKey.Enter, 1) { Character = '\r' }, new KeyRecord(ConsoleKey.Enter, 0)
            };
            Assert(WriteConsoleInput(GetStdHandle(-10), text, (uint)text.Length, out _), "Could not send ordinary input.");
            Press(ConsoleKey.F2, "HISTORY SENTINEL");
            Press(ConsoleKey.F2, "PgUp");
            Press(ConsoleKey.PageUp, "Item01.cs");
            reporter.Report(waiting with { Status = AppServerWorkflowStatus.WaitingForInput, Message = "QUESTION" });
            foreach (char expected in "xy\r")
            {
                Assert(Console.KeyAvailable && Console.ReadKey(true).KeyChar == expected, "Activity view lost or reordered ordinary input.");
            }
            Assert(ReadScreen().Contains("HISTORY SENTINEL") && ReadScreen().Contains("QUESTION"), "Did not restore before prompt.");
            reporter.Report(waiting);
            Press(ConsoleKey.F2, "PgUp");
            reporter.Report(waiting with { Status = AppServerWorkflowStatus.Cancelled, Message = "CANCELLED" });
            Assert(ReadScreen().Contains("HISTORY SENTINEL"), "Did not restore on cancellation.");
        }

        using (reporter.TrackActivity(client, "Build"))
        {
            reporter.Report(waiting with { StepName = "Build" });
            Press(ConsoleKey.F2, "[2/2] Build");
            Press(ConsoleKey.LeftArrow, "[1/2] Review");
            Assert(ReadScreen(12).Contains("Item15.cs"), "Previous step lost its activity log.");
            Press(ConsoleKey.RightArrow, "[2/2] Build");
        }
        using (reporter.TrackActivity(client, "Review"))
        {
            reporter.Report(waiting);
            Press(ConsoleKey.F2, "[3/3] Review 第2次");
            Press(ConsoleKey.Home, "[1/3] Review 第1次");
            Press(ConsoleKey.End, "[3/3] Review 第2次");
        }
        reporter.Report(waiting with { Status = AppServerWorkflowStatus.Completed, Message = "DONE" });
        Assert(reporter.HasActivityHistory, "History must survive completion.");
        var review = Task.Run(reporter.ShowActivityHistory);
        Assert(SpinWait.SpinUntil(() => ReadScreen().Contains("[3/3]"), 2000), "Post-run history did not open.");
        Press(ConsoleKey.Home, "[1/3] Review");
        Press(ConsoleKey.F2, "DONE");
        await review.WaitAsync(TimeSpan.FromSeconds(2));
        reporter.Report(waiting with { Status = AppServerWorkflowStatus.Starting });
        Assert(!reporter.HasActivityHistory, "History leaked into a new run.");
    }

    private static void Press(ConsoleKey key, string expected)
    {
        var records = new[] { new KeyRecord(key, 1), new KeyRecord(key, 0) };
        Assert(WriteConsoleInput(GetStdHandle(-10), records, 2, out uint written) && written == 2, "Key injection failed.");
        Assert(SpinWait.SpinUntil(() => ReadScreen(12).Contains(expected), 2000), $"After {key}, expected {expected}: {ReadScreen(12)}");
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct KeyRecord(ConsoleKey key, int down)
    {
        [FieldOffset(0)] public ushort Type = 1;
        [FieldOffset(4)] public int Down = down;
        [FieldOffset(8)] public ushort Repeat = 1;
        [FieldOffset(10)] public ushort VirtualKey = (ushort)key;
        [FieldOffset(14)] public ushort Character;
    }

    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleInputW")]
    private static extern bool WriteConsoleInput(IntPtr input, KeyRecord[] records, uint length, out uint written);

    /// <summary>
    /// 驗證實際主控台連續兩次未輸入即可取消，不讓舊讀取占用下一輪輸入。
    /// </summary>
    private static async Task VerifyInputCancellationAsync()
    {
        Assert(!Console.IsInputRedirected, "Expected native console input.");
        var handler = new ConsoleWorkflowInputHandler { EnableNotifications = false };
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var read = handler.AnswerAsync(new("Input", "thread", "turn", "Test", ["Question"]), cancel.Token);
            if (attempt == 0)
            {
                try
                {
                    await ConsoleWorkflowInputHandler.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    throw new Exception("Expected the discussion prompt to reject overlapping input.");
                }
                catch (IOException ex) when (ex.Message.Contains("上一次主控台輸入"))
                {
                }
                cancel.Cancel();
                using var next = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var discussion = ConsoleWorkflowInputHandler.ReadLineAsync(next.Token);
                await Task.Delay(1200);
                Assert(!discussion.IsCompleted, "Discussion input should be waiting for its own answer.");
                next.Cancel();
                try
                {
                    await discussion.WaitAsync(TimeSpan.FromSeconds(3));
                    throw new Exception("Discussion input completed without cancellation.");
                }
                catch (OperationCanceledException) when (discussion.IsCanceled)
                {
                }
            }
            try
            {
                await read.WaitAsync(TimeSpan.FromSeconds(3));
                throw new Exception("Input completed without cancellation.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && read.IsCanceled)
            {
            }
        }
    }

    /// <summary>
    /// 重設測試自己的 Console 與等待行，不碰使用者視窗。
    /// </summary>
    private static object Reset()
    {
        ConsoleWorkflowOutput.WriteLine(string.Empty);
        Console.SetWindowSize(Math.Min(Console.WindowWidth, 60), Math.Min(Console.WindowHeight, 12));
        Console.SetBufferSize(100, 200);
        Console.SetWindowSize(60, 12);
        Console.Clear();
        Console.WriteLine("HISTORY SENTINEL");
        return new object();
    }

    /// <summary>
    /// 依合法順序調整視窗與緩衝區，讓主控台實際重新換行。
    /// </summary>
    private static void ResizeBuffer(int width)
    {
        Console.SetWindowSize(Math.Min(width, Console.WindowWidth), 12);
        Console.SetBufferSize(width, 200);
        Console.SetWindowSize(width, 12);
    }

    /// <summary>
    /// 建立每次秒數不同的等待文字，以確認真的有刷新而非只保留舊畫面。
    /// </summary>
    private static string Message(int seconds)
        => $"[15:35:41] [Acceptance] 等待 AI 執行結果。（累計1分{seconds}秒）";

    /// <summary>
    /// 驗證等待訊息只有一筆、秒數已更新，且歷史紀錄仍在。
    /// </summary>
    private static void CheckFrame(int seconds)
    {
        string screen = ReadScreen();
        Assert(Count(screen, "[15:35:41]") == 1 && screen.Contains($"1分{seconds}秒"), "Waiting output is duplicated or stale: " + screen);
        Assert(screen.Contains("HISTORY SENTINEL") && !screen.Contains('\u001b'), "History or clear-line output was corrupted.");
    }

    /// <summary>
    /// 讀取指定列數的實際畫面，僅採用 Windows API 回報的有效字元數。
    /// </summary>
    private static string ReadScreen(int rows = 8)
    {
        var result = new StringBuilder();
        // 切換替代畫面時寬度可能改變，原生 API 的讀取長度必須與已配置的緩衝區一致。
        int width = Console.BufferWidth;
        var line = new StringBuilder(width + 1);
        for (short row = 0; row < rows; row++)
        {
            line.Clear();
            Assert(ReadConsoleOutputCharacter(GetStdHandle(-11), line, (uint)width, new Coordinate(0, row), out uint read), "Cannot read console buffer.");
            result.Append(line.ToString(0, Math.Min(line.Length, (int)read)).TrimEnd());
        }
        return result.ToString();
    }

    /// <summary>
    /// 計算實際畫面中的訊息筆數。
    /// </summary>
    private static int Count(string text, string value) => text.Split(value, StringSplitOptions.None).Length - 1;

    /// <summary>
    /// 確認實際輸出游標位於測試視窗的可見列。
    /// </summary>
    private static bool IsCursorVisible()
    {
        int cursor = Console.CursorTop;
        int top = Console.WindowTop;
        return cursor >= top && cursor < top + Console.WindowHeight;
    }

    /// <summary>
    /// 確認真實 Console 結果，不符時附上原因。
    /// </summary>
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Coordinate(short X, short Y);

    /// <summary>
    /// 取得測試自己的標準輸出。
    /// </summary>
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    /// <summary>
    /// 從測試自己的 Windows 主控台讀取實際文字。
    /// </summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "ReadConsoleOutputCharacterW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadConsoleOutputCharacter(IntPtr output, StringBuilder text, uint length, Coordinate position, out uint read);
}
