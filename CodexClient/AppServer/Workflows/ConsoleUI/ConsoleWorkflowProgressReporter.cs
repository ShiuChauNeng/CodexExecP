namespace CodexClient.AppServer.Workflows.ConsoleUI;

public sealed class ConsoleWorkflowProgressReporter : IProgress<AppServerWorkflowProgress>
{
    private readonly object _sync = new();
    private AppServerWorkflowProgress? _waiting;
    private object? _waitingLineKey;
    private readonly ConsoleActivityHistory _history = new();
    private ConsoleActivityView? _activity;
    private bool _terminalNotified;

    /// <summary>
    /// 流程完成、停止、失敗或取消時通知一次；等待刷新與一般步驟完成不通知。
    /// </summary>
    public bool EnableNotifications { get; init; } = true;

    /// <summary>是否收集主控台工具動作並提供 F2 檢視。</summary>
    public bool EnableActivityHistory { get; init; } = true;

    /// <summary>目前流程是否有可在互動式主控台回看的步驟。</summary>
    public bool HasActivityHistory => _history.Count > 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>流程結束後顯示各次步驟紀錄，按 F2 或 Esc 返回。</summary>
    public void ShowActivityHistory() => ShowActivityHistory(CancellationToken.None);

    /// <summary>顯示步驟紀錄，取消時還原原本的主控台畫面。</summary>
    public void ShowActivityHistory(CancellationToken token)
    {
        lock (_sync)
        {
            if (HasActivityHistory && _activity is null)
            {
                ConsoleActivityView.Review(_history, token);
            }
        }
    }

    internal IDisposable? TrackActivity(CodexAppServerClient server, string stepName)
    {
        if (!EnableActivityHistory || Console.IsOutputRedirected || Console.IsInputRedirected || !OperatingSystem.IsWindows())
        {
            return null;
        }
        lock (_sync)
        {
            _history.BeginStep(stepName);
            _activity = new ConsoleActivityView(server, _sync, _history, () => _activity = null);
            return _activity;
        }
    }

    /// <summary>
    /// 將 Workflow 進度輸出至主控台。
    /// </summary>
    /// <param name="progress">要輸出的 Workflow 進度。</param>
    public void Report(AppServerWorkflowProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        lock (_sync)
        {
            if (progress.Status == AppServerWorkflowStatus.Starting && !progress.IsHeartbeat)
            {
                _history.Clear();
            }
            ReportCore(progress);
            NotifyIfFinished(progress);
        }
    }

    /// <summary>
    /// 依進度狀態選擇輸出文字與顏色，等待期間改用同一行更新。
    /// </summary>
    private void ReportCore(AppServerWorkflowProgress progress)
    {
        if (progress.Status != AppServerWorkflowStatus.Running)
        {
            _activity?.Pause();
        }
        if (progress.SupportsHeartbeat)
        {
            WriteWaitingProgress(progress);
            return;
        }

        _waiting = null;
        _waitingLineKey = null;
        string name = FormatStep(progress);
        string line = $"[{progress.Timestamp:HH:mm:ss}] [{name}] {progress.Message}（{FormatTiming(progress)}）";
        ConsoleWorkflowOutput.WriteMessageLine(line, GetMessageKind(progress));
    }

    /// <summary>
    /// 保留等待開始時間並更新等待行的累計分秒。
    /// </summary>
    private void WriteWaitingProgress(AppServerWorkflowProgress progress)
    {
        // 心跳延續原訊息與時間；切換步驟、thread 或階段時另起一行。
        bool continuesWaiting = progress.IsHeartbeat && _waiting is not null && _waiting.Status == progress.Status
            && _waiting.StepName == progress.StepName && _waiting.ThreadId == progress.ThreadId && _waiting.Message == progress.Message;
        if (!continuesWaiting)
        {
            _waiting = progress;
            _waitingLineKey = new object();
        }

        DateTimeOffset timestamp = Console.IsOutputRedirected ? progress.Timestamp : _waiting!.Timestamp;
        string name = FormatStep(progress);
        string prefix = $"[{timestamp:HH:mm:ss}] [{name}]";
        string timing = FormatTiming(progress);
        if (_activity is not null && progress.Status == AppServerWorkflowStatus.Running)
        {
            _activity.Refresh(_waitingLineKey!, prefix, progress.Message, timing, GetMessageKind(progress));
            return;
        }
        ConsoleWorkflowOutput.WriteMessageProgressLine(_waitingLineKey!, $"{prefix} {progress.Message}（{timing}）", GetMessageKind(progress));
    }

    private static string FormatStep(AppServerWorkflowProgress progress)
        => progress.StepTiming is { } timing
            ? $"{timing.Position:D2}/{timing.Count:D2} {progress.StepName}"
            : progress.StepName ?? "流程";

    /// <summary>
    /// 顯示本次步驟與流程累計時間，步驟結束時採用實際耗時。
    /// </summary>
    private static string FormatTiming(AppServerWorkflowProgress progress)
    {
        string total = $"累計{ConsoleTextFormatter.FormatDuration(progress.Elapsed)}";
        if (progress.StepDuration is { } duration)
        {
            return $"本次步驟耗時{ConsoleTextFormatter.FormatDuration(duration)}，{total}";
        }
        return progress.StepTiming is { } timing
            ? $"本步驟{ConsoleTextFormatter.FormatDuration(progress.Elapsed - timing.StartedAt)}，{total}"
            : total;
    }

    /// <summary>
    /// 優先使用明確的顯示分類；未指定時相容舊狀態與耗時判斷，心跳不覆寫分類。
    /// </summary>
    internal static AppServerWorkflowMessageKind GetMessageKind(AppServerWorkflowProgress progress)
        => progress.MessageKind ?? progress.Status switch
        {
            AppServerWorkflowStatus.Validating when progress.StepDuration is not null => AppServerWorkflowMessageKind.Warning,
            AppServerWorkflowStatus.Starting or AppServerWorkflowStatus.CreatingThread or AppServerWorkflowStatus.Running or
                AppServerWorkflowStatus.Validating => AppServerWorkflowMessageKind.Waiting,
            AppServerWorkflowStatus.WaitingForInput => AppServerWorkflowMessageKind.Question,
            AppServerWorkflowStatus.StepCompleted or AppServerWorkflowStatus.Completed => AppServerWorkflowMessageKind.Success,
            AppServerWorkflowStatus.NeedsRevision or AppServerWorkflowStatus.Cancelled => AppServerWorkflowMessageKind.Warning,
            AppServerWorkflowStatus.StepFailed or AppServerWorkflowStatus.Stopped or AppServerWorkflowStatus.Faulted => AppServerWorkflowMessageKind.Error,
            _ => AppServerWorkflowMessageKind.Information
        };

    /// <summary>
    /// 在流程完成、停止、失敗或取消時通知一次，忽略心跳與重複通知。
    /// </summary>
    private void NotifyIfFinished(AppServerWorkflowProgress progress)
    {
        if (progress.IsHeartbeat)
        {
            return;
        }
        if (progress.Status == AppServerWorkflowStatus.Starting)
        {
            _terminalNotified = false;
        }

        bool finished = progress.Status is AppServerWorkflowStatus.Completed or AppServerWorkflowStatus.Stopped
            or AppServerWorkflowStatus.Faulted or AppServerWorkflowStatus.Cancelled;
        if (!EnableNotifications || _terminalNotified || !finished)
        {
            return;
        }
        _terminalNotified = true;
        ConsoleWorkflowNotifier.Notify();
    }
}
