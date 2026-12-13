using System.Diagnostics;
using CodexClient.Acceptance;

namespace CodexClient.AppServer.Workflows.Internal;

internal sealed class WorkflowProgressScope : IAsyncDisposable
{
    // Fields
    private IProgress<AppServerWorkflowProgress>? _reporter;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _sync = new();
    private readonly Task _heartbeat;
    private string? _stepName;
    private (int Position, int Count, TimeSpan StartedAt)? _stepTiming;
    internal TimeSpan Elapsed => _elapsed.Elapsed;
    private AppServerWorkflowProgress? _current;
    internal Exception? ReportingError { get; private set; }


    // Constructors
    /// <summary>
    /// 建立進度回報範圍，驗證提醒間隔並啟動定期心跳。
    /// </summary>
    internal WorkflowProgressScope(IProgress<AppServerWorkflowProgress>? reporter, TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero || interval.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(interval));
        }

        _reporter = reporter;
        _heartbeat = reporter is null ? Task.CompletedTask : HeartbeatAsync(interval);
    }


    // Methods
    internal IDisposable? TrackActivity(IAppServerClient client)
        => client is CodexAppServerClient server && _reporter is ConsoleUI.ConsoleWorkflowProgressReporter console
            ? console.TrackActivity(server, _stepName!)
            : null;

    internal void BeginStep(string name, int position, int count)
    {
        _stepName = name;
        _stepTiming = (position, count, _elapsed.Elapsed);
    }

    /// <summary>
    /// 更新目前 Workflow 狀態並立即回報。
    /// </summary>
    /// <param name="status">新的 Workflow 狀態。</param>
    /// <param name="message">狀態訊息。</param>
    /// <param name="stepName">相關步驟名稱。</param>
    /// <param name="threadId">相關 thread 識別碼。</param>
    /// <param name="stepDuration">步驟結束時的本次耗時。</param>
    /// <param name="messageKind">選填的顯示分類，不參與流程判定。</param>
    internal void Update(AppServerWorkflowStatus status, string message, string? stepName = null, string? threadId = null, TimeSpan? stepDuration = null, AppServerWorkflowMessageKind? messageKind = null)
    {
        lock (_sync)
        {
            _current = new(DateTimeOffset.Now, status, stepName, threadId, message, _elapsed.Elapsed)
            {
                StepTiming = stepName == _stepName ? _stepTiming : null,
                StepDuration = stepDuration,
                MessageKind = messageKind
            };
            Report(_current);
        }
    }

    /// <summary>
    /// 將已判定的步驟結果轉為進度訊息，不參與流程分流。
    /// </summary>
    internal void ReportStepResult(AppServerWorkflowStepResult result)
    {
        Update(GetStepStatus(result), GetStepMessage(result), result.Name, result.ThreadId, result.Duration, GetStepMessageKind(result));
    }

    /// <summary>
    /// 依步驟錯誤、接受條件與驗收決策取得進度狀態。
    /// </summary>
    private static AppServerWorkflowStatus GetStepStatus(AppServerWorkflowStepResult result)
    {
        if (result.Accepted)
        {
            return AppServerWorkflowStatus.StepCompleted;
        }
        if (result.Error is not null)
        {
            return AppServerWorkflowStatus.StepFailed;
        }
        return result.AcceptanceDecision switch
        {
            AcceptanceDecision.NeedsRevision => AppServerWorkflowStatus.NeedsRevision,
            AcceptanceDecision.Inconclusive => AppServerWorkflowStatus.Validating,
            _ => AppServerWorkflowStatus.StepFailed
        };
    }

    /// <summary>
    /// 依步驟錯誤、問題與驗收決策產生進度說明。
    /// </summary>
    private static string GetStepMessage(AppServerWorkflowStepResult result)
    {
        if (result.Error is not null)
        {
            return $"步驟失敗：{result.Error.Message}";
        }
        if (!result.Accepted && result.HasIssues)
        {
            return $"步驟有未解決問題：{string.Join("；", result.Execution!.Issues)}";
        }
        if (result.AcceptanceDecision == AcceptanceDecision.NeedsRevision)
        {
            return $"驗收不通過，累計失敗 {result.FailureCount} 次。";
        }
        if (result.AcceptanceDecision == AcceptanceDecision.Inconclusive)
        {
            return "驗收尚未完成或無法判斷。";
        }
        if (result.HasIssues)
        {
            return $"步驟完成，保留 {result.Execution!.Issues.Count} 個問題。";
        }
        return "步驟完成。";
    }

    /// <summary>
    /// 決定步驟結果的顯示分類，與既有狀態及接受條件分開。
    /// </summary>
    private static AppServerWorkflowMessageKind GetStepMessageKind(AppServerWorkflowStepResult result)
    {
        if (result.Error is not null)
        {
            return AppServerWorkflowMessageKind.Error;
        }
        if (result.HasIssues || !result.Accepted)
        {
            return AppServerWorkflowMessageKind.Warning;
        }
        return AppServerWorkflowMessageKind.Success;
    }

    /// <summary>
    /// 以指定間隔產生 Workflow 心跳通知。
    /// </summary>
    /// <param name="interval">心跳通知間隔。</param>
    /// <returns>表示心跳工作的非同步工作。</returns>
    private async Task HeartbeatAsync(TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                lock (_sync)
                {
                    // 輸入期間保持安靜，避免打斷使用者回答；完成或停止後也不再輸出。
                    if (_current?.SupportsHeartbeat == true)
                    {
                        Report(_current with
                        {
                            Timestamp = DateTimeOffset.Now,
                            Elapsed = _elapsed.Elapsed,
                            IsHeartbeat = true
                        });
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// 嘗試回報 Workflow 進度並保留回報錯誤。
    /// </summary>
    /// <param name="progress">要回報的 Workflow 進度。</param>
    private void Report(AppServerWorkflowProgress progress)
    {
        try
        {
            _reporter?.Report(progress);
        }
        catch (Exception ex)
        {
            // 顯示錯誤不能取代原本的任務結果；停用後續輸出並保留原因供呼叫端查詢。
            ReportingError = ex;
            _reporter = null;
        }
    }

    /// <summary>
    /// 停止心跳並釋放進度範圍資源。
    /// </summary>
    /// <returns>表示釋放作業的非同步值工作。</returns>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await _heartbeat;
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
