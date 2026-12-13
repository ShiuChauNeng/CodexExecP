using System.Text.Json;
using CodexClient.AppServer;
using CodexClient.AppServer.Workflows.ConsoleUI;
using CodexClient.AppServer.Internal;
using Microsoft.Extensions.Logging.Abstractions;

internal static class AppServerTurnCollectorChecks
{
    /// <summary>
    /// 驗證回覆選擇、快速完成通知、thread 隔離與診斷快照保留。
    /// </summary>
    internal static async Task<int> RunAsync()
    {
        AppServerTurnDiagnostics? latest = null;
        string standardError = "initial stderr";
        var collector = new AppServerTurnCollector("thread", NullLogger.Instance, () => standardError,
            diagnostics => latest = diagnostics);
        Notify(collector, "turn/completed", new { threadId = "other", turn = new { id = "foreign", status = "completed" } });
        Notify(collector, "item/agentMessage/delta", new { threadId = "other", delta = "foreign text" });
        Notify(collector, "item/completed", new { threadId = "other", item = new { type = "agentMessage", text = "foreign answer" } });
        Assert(!collector.Completion.IsCompleted && latest is null && collector.Response == "");
        Notify(collector, "turn/completed", new { threadId = "thread", turn = new { id = "old", status = "failed" } });
        Notify(collector, "item/agentMessage/delta", new { threadId = "thread", turnId = "fast-turn", delta = "第一段" });
        Notify(collector, "item/agentMessage/delta", new { threadId = "thread", turnId = "old", delta = "stale" });
        Notify(collector, "item/agentMessage/delta", new { threadId = "thread", turnId = "fast-turn", delta = "第二段" });
        Notify(collector, "turn/completed", new { threadId = "thread", turn = new { id = "fast-turn", status = "completed" } });
        Assert(!collector.Completion.IsCompleted && collector.TurnId is null && latest is null);
        collector.SetTurnId("fast-turn");
        Assert(collector.Completion.IsCompleted);
        JsonElement completed = await collector.Completion;
        Assert(completed.GetProperty("id").GetString() == "fast-turn" && collector.Response == "第一段第二段");
        Assert(latest?.TurnId == "fast-turn");
        Console.WriteLine("PASS: collector ignores other threads and retains deltas when completion precedes the start response");

        collector = new AppServerTurnCollector("thread", NullLogger.Instance, () => standardError,
            diagnostics => latest = diagnostics);
        Notify(collector, "error", new { threadId = "thread", turnId = "old", message = "stale" });
        Notify(collector, "item/completed", new { threadId = "thread", turnId = "current", item = new { type = "commandExecution", status = "failed", exitCode = 1 } });
        collector.SetTurnId("current");
        Notify(collector, "turn/completed", new { threadId = "thread", turn = new { id = "old", status = "completed" } });
        Notify(collector, "item/completed", new { threadId = "thread", turnId = "old", item = new { type = "agentMessage", text = "stale" } });
        Notify(collector, "error", new { threadId = "thread", turnId = "old", message = "late error" });
        Notify(collector, "item/agentMessage/delta", new { threadId = "thread", delta = "unidentified" });
        Assert(!collector.Completion.IsCompleted && collector.Response == "" && latest!.TurnId == "current");
        Console.WriteLine("PASS: stale turns cannot publish diagnostics, change the answer or complete the current turn");
        AppServerTurnDiagnostics beforeRecovery = latest!;
        Notify(collector, "error", new { threadId = "thread", turnId = "current", message = "Recoverable error", willRetry = true });
        Notify(collector, "item/completed", new { threadId = "thread", turnId = "current", item = new { type = "commandExecution", status = "completed", exitCode = 0 } });
        standardError = "latest stderr";
        var recovered = collector.Snapshot();
        Assert(beforeRecovery.CompletedItems.Count == 1 && beforeRecovery.Errors.Count == 0 && beforeRecovery.StandardError == "initial stderr");
        Assert(recovered.CompletedItems.Count == 2 && recovered.Errors.Count == 1 && recovered.StandardError == "latest stderr");
        Assert(recovered.CompletedItems[0].GetProperty("exitCode").GetInt32() == 1 &&
            recovered.CompletedItems[1].GetProperty("exitCode").GetInt32() == 0 &&
            recovered.Errors[0].GetProperty("message").GetString() == "Recoverable error");
        Assert(completed.GetProperty("status").GetString() == "completed");
        Console.WriteLine("PASS: collector keeps recovered errors and detached JSON snapshots without changing completion status");

        Notify(collector, "item/completed", new { threadId = "thread", turnId = "current", item = new { type = "agentMessage", text = "完整回答" } });
        Notify(collector, "item/agentMessage/delta", new { threadId = "thread", turnId = "current", delta = "extra delta" });
        Notify(collector, "turn/completed", new { threadId = "thread", turn = new { id = "current", status = "completed" } });
        Notify(collector, "item/completed", new { threadId = "thread", turnId = "current", item = new { type = "agentMessage", text = "late" } });
        Assert(collector.Completion.IsCompletedSuccessfully);
        Assert(collector.Response == "完整回答" && latest!.CompletedItems.Count == 3);
        var next = new AppServerTurnCollector("thread", NullLogger.Instance, () => "", _ => { });
        Assert(next.Response == "" && !next.Completion.IsCompleted && next.Snapshot().CompletedItems.Count == 0);
        Console.WriteLine("PASS: complete agent messages take precedence over deltas and the next collector starts empty");
        using var malformed = new AppServerTurnCollector("thread", NullLogger.Instance, () => "", _ => { });
        Notify(malformed, "turn/completed", new { threadId = "thread", turn = new { status = "failed" } });
        malformed.SetTurnId("current");
        Notify(malformed, "turn/completed", new { threadId = "thread", turn = new { id = " " } });
        Notify(malformed, "item/agentMessage/delta", new { threadId = "thread", turnId = "current", delta = "active" });
        malformed.CheckIdleTimeout();
        Assert(!malformed.Completion.IsCompleted);
        Console.WriteLine("PASS: a queued timeout callback rechecks current turn activity");
        Notify(malformed, "turn/completed", new { threadId = "thread", turn = new { id = "current", status = "completed" } });
        Assert(malformed.Completion.IsCompletedSuccessfully);
        Console.WriteLine("PASS: unidentified completions before and after turn/start do not fail the current turn");

        using var idle = new AppServerTurnCollector("thread", NullLogger.Instance, () => "", _ => { }, TimeSpan.FromMilliseconds(100));
        Notify(idle, "turn/completed", new { threadId = "thread" });
        idle.SetTurnId("current");
        try
        {
            await idle.Completion.WaitAsync(TimeSpan.FromSeconds(3));
            throw new Exception("Expected an idle timeout.");
        }
        catch (TimeoutException) when (idle.Completion.IsFaulted)
        {
            Console.WriteLine("PASS: a missing Turn ID without a valid completion cannot hang indefinitely");
        }
        using var progress = new AppServerTurnCollector("thread", NullLogger.Instance, () => "", _ => { }, TimeSpan.FromMilliseconds(600));
        progress.SetTurnId("current");
        Notify(progress, "turn/completed", new { threadId = "thread" });
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(160);
            Notify(progress, "item/commandExecution/outputDelta", new { threadId = "thread", turnId = "current", delta = "build" });
        }
        progress.CheckIdleTimeout();
        Assert(!progress.Completion.IsCompleted && progress.Response == "" && progress.Snapshot().CompletedItems.Count == 0);
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(160);
            Notify(progress, "item/commandExecution/outputDelta", new { threadId = "thread", turnId = "old" });
            Notify(progress, "item/commandExecution/outputDelta", new { threadId = "other", turnId = "current" });
        }
        progress.CheckIdleTimeout();
        Assert(progress.Completion.Exception?.InnerException is TimeoutException);
        Console.WriteLine("PASS: only matching command output extends the idle deadline without changing the response");
        var log = new StepActivityLog();
        using var tracked = new AppServerTurnCollector("thread", NullLogger.Instance, () => "", _ => { })
        {
            ItemActivity = log.Record
        };
        var command = new { type = "commandExecution", command = "dotnet build --token SECRET" };
        Notify(tracked, "item/started", new { threadId = "thread", turnId = "old", item = command });
        Notify(tracked, "item/started", new { threadId = "thread", turnId = "current", item = command });
        tracked.SetTurnId("current");
        Notify(tracked, "item/completed", new { threadId = "thread", turnId = "current",
            item = new { type = "agentMessage", text = "SECRET" } });
        Assert(log.Snapshot().Total == 1 && log.Latest!.Contains("dotnet build") && !log.Latest.Contains("SECRET"));
        Notify(tracked, "item/completed", new { threadId = "thread", turnId = "current",
            item = new { type = "commandExecution", command = "private", status = "failed" } });
        Assert(log.Latest!.Contains("未成功") && !log.Latest.Contains("private"));
        var file = JsonSerializer.SerializeToElement(new { type = "fileChange", changes = new[] { new { path = "secret/file\u001b.cs" } } });
        for (int n = 0; n < StepActivityLog.Capacity; n++) log.Record(file, true);
        var history = log.Snapshot();
        Assert(history.Total == StepActivityLog.Capacity + 2 && history.Lines.Length == StepActivityLog.Capacity);
        Assert(history.Lines.All(line => line.Contains("file.cs") && !line.Contains("secret")));
        Console.WriteLine("PASS: activity summaries isolate turns, bound history and exclude command arguments and control codes");
        VerifyCommandSummaries();
        Console.WriteLine("PASS: command summaries handle PowerShell, compound actions and private arguments");
        return 10;
    }

    private static void VerifyCommandSummaries()
    {
        static string Describe(string command, params object[] actions)
            => CommandActivitySummary.Describe(JsonSerializer.SerializeToElement(new { command, commandActions = actions }));

        Assert(Describe("pwsh -Command Get-Content -LiteralPath 'C:\\private\\my spec.md' -Encoding UTF8") == "讀取檔案 my spec.md");
        Assert(Describe("powershell.exe -NoProfile -Command \"Test-Path -Path demo.txt\"") == "檢查路徑 demo.txt");
        Assert(Describe("pwsh -Command ...", new { type = "unknown", command = "Set-Content -LiteralPath demo.txt -Value 'SECRET; Remove-Item fake'" }) == "寫入檔案 demo.txt");
        Assert(Describe("git diff", new { type = "read", path = "/secret/a.cs" }, new { type = "search", query = "SECRET" },
            new { type = "unknown", command = "rg SECRET" }) == "讀取檔案 a.cs、搜尋檔案 等 3 個動作");
        Assert(Describe("Get-Content a.txt; Get-Content b.txt; if (Test-Path c.txt) { Remove-Item c.txt }") ==
            "讀取檔案 a.txt、讀取檔案 b.txt 等 3 個動作");
        Assert(Describe("$body = @'\nRemove-Item private.txt\n'@\n[System.IO.File]::WriteAllText((Join-Path (Get-Location) 'demo.md'), $body)") ==
            "寫入檔案 demo.md");
        Assert(Describe("[IO.File]::WriteAllText($path, 'SECRET'); Get-Content -Raw demo.md") == "寫入檔案、讀取檔案 demo.md");
        Assert(Describe("Get-Item -LiteralPath C:\\private\\report.md") == "查看項目 report.md");
        Assert(Describe("if (Test-Path demo.txt) {\nRemove-Item demo.txt\n}") == "檢查路徑 demo.txt");
        Assert(Describe("foreach ($x in $paths) { Get-Content $x; Set-Content private.txt $x }") == "執行命令");
        Assert(Describe("Set-Content -Value SECRET -Path x") == "寫入檔案");
        Assert(Describe("Add-Content log.txt 'SECRET'") == "附加檔案內容 log.txt");
        Assert(Describe("Get-ChildItem -File | Select-String -Pattern SECRET") == "列出檔案、搜尋文字");
        Assert(Describe("New-Item -Path folder; Remove-Item -Force folder") == "建立項目 folder、刪除項目 folder");
        Assert(Describe("pwsh -Command dotnet test --token SECRET; git diff -- SECRET") == "執行 dotnet test、執行 git diff");
        Assert(Describe("Write-Output 'Get-Content SECRET'") == "執行命令");
        Assert(Describe("unknown SECRET", new { type = "unknown", command = "private SECRET" }) == "執行命令");
    }

    /// <summary>
    /// 模擬通知處理後釋放原始 JSON 文件，確認保留資料不依賴文件生命週期。
    /// </summary>
    private static void Notify(AppServerTurnCollector collector, string method, object parameters)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(parameters));
        collector.HandleNotification(new(method, document.RootElement));
    }

    /// <summary>
    /// 驗證回合收集結果，不符合時中止測試。
    /// </summary>
    private static void Assert(bool condition)
    {
        if (!condition)
        {
            throw new Exception("Turn collector assertion failed.");
        }
    }
}
