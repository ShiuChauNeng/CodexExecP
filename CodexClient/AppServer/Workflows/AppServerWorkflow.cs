using CodexClient.Acceptance;
using CodexClient.AppServer.Workflows.Internal;

namespace CodexClient.AppServer.Workflows;

/// <summary>
/// 依加入順序或 NextStep 指定的方向執行步驟。呼叫端負責啟動與釋放 client，執行期間應獨占該 client。
/// 每次 RunAsync 建立新的 thread 對應表，不提供跨程序的 workflow 恢復功能。
/// </summary>
public sealed class AppServerWorkflow
{
    // Fields
    private readonly WorkflowStepExecutor _stepExecutor;
    private readonly string _workspaceRoot;
    private readonly IProgress<AppServerWorkflowProgress>? _progress;
    private readonly Func<AppServerWorkflowInputRequest, CancellationToken, Task<IReadOnlyList<string>>> _answerQuestionsAsync;
    private readonly List<AppServerWorkflowStep> _steps = [];
    private readonly object _sync = new();
    private int _running;

    /// <summary>
    /// 此 Workflow 使用的絕對工作區路徑。
    /// </summary>
    public string WorkspaceRoot => _workspaceRoot;

    /// <summary>
    /// 依加入順序取得步驟清單快照；不包含重跑歷程，也不預先計算動態分流。
    /// </summary>
    public IReadOnlyList<AppServerWorkflowStep> Steps
    {
        get
        {
            lock (_sync)
            {
                return Array.AsReadOnly(_steps.ToArray());
            }
        }
    }

    /// <summary>
    /// 等待 AI 或其他執行階段時的狀態提醒間隔；等待使用者輸入期間不輸出定期提醒。
    /// </summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 最近一次執行時同步 Report 的錯誤；不影響步驟的執行結果。
    /// </summary>
    public Exception? ProgressError { get; private set; }


    // Constructors
    /// <summary>
    /// 建立工作流程，設定工作區、單步執行器、問答處理與進度回報。
    /// </summary>
    public AppServerWorkflow(
        IAppServerClient client,
        string workspaceRoot,
        Func<AppServerWorkflowInputRequest, CancellationToken, Task<IReadOnlyList<string>>> answerQuestionsAsync,
        IProgress<AppServerWorkflowProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(answerQuestionsAsync);

        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        _stepExecutor = new WorkflowStepExecutor(client, _workspaceRoot, answerQuestionsAsync);
        _progress = progress;
        _answerQuestionsAsync = answerQuestionsAsync;
    }


    // Methods
    /// <summary>
    /// 將步驟加入 Workflow。
    /// </summary>
    /// <param name="step">要加入的 Workflow 步驟。</param>
    /// <returns>目前的 Workflow 實例，方便串接呼叫。</returns>
    public AppServerWorkflow Add(AppServerWorkflowStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(step.Thread);
        ArgumentNullException.ThrowIfNull(step.Options);

        lock (_sync)
        {
            _steps.Add(step);
        }
        return this;
    }

    /// <summary>
    /// 將多個步驟依序加入 Workflow。
    /// </summary>
    /// <param name="steps">要加入的 Workflow 步驟集合。</param>
    /// <returns>目前的 Workflow 實例，方便串接呼叫。</returns>
    public AppServerWorkflow AddRange(IEnumerable<AppServerWorkflowStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);

        foreach (var step in steps)
        {
            Add(step);
        }

        return this;
    }

    /// <summary>
    /// 執行目前設定的 Workflow。
    /// </summary>
    /// <param name="cancellationToken">用於取消 Workflow 的權杖。</param>
    /// <returns>非同步回傳 Workflow 執行結果。</returns>
    public async Task<AppServerWorkflowResult> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw new InvalidOperationException("This workflow is already running.");
        }

        ProgressError = null;
        WorkflowProgressScope? progress = null;
        try
        {
            progress = new(_progress, ProgressInterval);
            progress.Update(AppServerWorkflowStatus.Starting, "開始執行，檢查流程設定。");
            cancellationToken.ThrowIfCancellationRequested();

            AppServerWorkflowStep[] steps;
            lock (_sync)
            {
                steps = _steps.ToArray();
            }
            ValidatePlan(steps);

            var result = await RunStepsAsync(steps, progress, cancellationToken);
            return result with { Elapsed = progress.Elapsed };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            progress?.Update(AppServerWorkflowStatus.Cancelled, "流程已中止（已取消）。");
            throw;
        }
        catch (Exception ex)
        {
            progress?.Update(AppServerWorkflowStatus.Faulted, $"流程發生錯誤：{ex.Message}");
            throw;
        }
        finally
        {
            try
            {
                if (progress is not null)
                {
                    await progress.DisposeAsync();
                    ProgressError = progress.ReportingError;
                }
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }
    }

    /// <summary>
    /// 驗證工作區、步驟設定、名稱唯一性、thread 宣告順序與驗收返回目標。
    /// </summary>
    private void ValidatePlan(AppServerWorkflowStep[] steps)
    {
        if (!Directory.Exists(_workspaceRoot))
        {
            throw new DirectoryNotFoundException(_workspaceRoot);
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (!names.Add(step.Name))
            {
                throw new InvalidOperationException($"Duplicate step name: {step.Name}");
            }

            step.Validate(_workspaceRoot);

            if (step.Thread.Mode == AppServerThreadMode.Create && !keys.Add(step.Thread.Key!))
            {
                throw new InvalidOperationException($"Thread '{step.Thread.Key}' already exists. Step: {step.Name}");
            }

            if (step.Thread.Mode == AppServerThreadMode.GetOrCreate)
            {
                keys.Add(step.Thread.Key!);
            }

            if (step.Thread.Mode == AppServerThreadMode.Use && !keys.Contains(step.Thread.Key!))
            {
                throw new InvalidOperationException($"Thread '{step.Thread.Key}' must be created before step '{step.Name}'.");
            }
        }
        foreach (var acceptance in steps.OfType<AppServerAcceptanceStep>())
        {
            if (!names.Contains(acceptance.RetryStep))
            {
                throw new InvalidOperationException($"Acceptance step '{acceptance.Name}' refers to an unknown retry step: '{acceptance.RetryStep}'.");
            }
        }
    }

    /// <summary>
    /// 依執行結果決定繼續、補查、返回修正或停止。
    /// </summary>
    private async Task<AppServerWorkflowResult> RunStepsAsync(AppServerWorkflowStep[] steps, WorkflowProgressScope progress, CancellationToken cancellationToken)
    {
        var state = new WorkflowRunState(steps);
        var acceptanceTracker = new WorkflowAcceptanceTracker(steps);
        while (state.HasNextStep)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var step = state.CurrentStep;
            progress.BeginStep(step.Name, state.StepPosition, steps.Length);
            var result = await _stepExecutor.ExecuteAsync(
                step, state.CreateContext(), progress, cancellationToken,
                acceptanceTracker.GetKnownCriterionIds(step.Name), state.RetryFeedback);
            bool taskAccepted = result.Completed && (!step.StopOnIssues || !result.HasIssues);
            result = acceptanceTracker.Record(result, taskAccepted);
            state.RecordResult(result);
            progress.ReportStepResult(result);

            // 如果步驟未被接受，則停止 Workflow 並回傳結果。
            if (!taskAccepted)
            {
                string reason = result.Error is not null
                    ? $"步驟執行或驗證失敗：{result.Error.Message}"
                    : $"步驟有未解決問題：{string.Join("；", result.Execution!.Issues)}";
                progress.Update(AppServerWorkflowStatus.Stopped, $"流程停止於 {step.Name}。", step.Name, result.ThreadId,
                    messageKind: result.Error is null ? AppServerWorkflowMessageKind.Warning : AppServerWorkflowMessageKind.Error);
                return state.Finish(false, step.Name, result.Error, reason);
            }

            state.RememberThread(step, result);

            // 各分支更新下一步索引，只有需要停止時才回傳流程結果。
            AppServerWorkflowResult? stopped = step switch
            {
                AppServerAcceptanceStep acceptance when result.AcceptanceDecision == AcceptanceDecision.Inconclusive
                    => await HandleInconclusiveAsync(acceptance, result),
                AppServerAcceptanceStep acceptance when result.AcceptanceDecision == AcceptanceDecision.NeedsRevision
                    => HandleNeedsRevision(acceptance, result),
                _ => ResolveNextStep(step, result)
            };
            if (stopped is not null)
            {
                return stopped;
            }
        }

        return CompleteWorkflow(state, progress);

        async Task<AppServerWorkflowResult?> HandleInconclusiveAsync(AppServerAcceptanceStep step, AppServerWorkflowStepResult result)
        {
            if (result.InconclusiveCount <= step.MaxInconclusiveRetries)
            {
                state.MoveToStep(step.Name, result);
                progress.Update(AppServerWorkflowStatus.Validating,
                    $"{step.Name} 尚有必要項目無法判定，補查驗收（第 {result.InconclusiveCount}/{step.MaxInconclusiveRetries} 次）。",
                    step.Name, result.ThreadId, messageKind: AppServerWorkflowMessageKind.Warning);
                return null;
            }

            if (step.OnInconclusiveLimit == InconclusiveLimitAction.AskUser)
            {
                result = await WorkflowAcceptanceIntervention.ResolveAsync(step, result,
                    state.GetAvailableReturnSteps(), acceptanceTracker.GetKnownCriterionIds(step.Name)!,
                    _answerQuestionsAsync, progress, cancellationToken);
                state.ReplaceLastResult(result);
                var (retryStep, stopReason) = WorkflowAcceptanceIntervention.ResolveAction(result, progress);
                if (stopReason is not null)
                {
                    return state.Finish(false, step.Name, result.Error, stopReason);
                }

                if (retryStep is not null)
                {
                    state.MoveToStep(retryStep, result);
                }
                else
                {
                    state.Advance();
                }
                return null;
            }

            string reason = $"必要驗收項目仍無法判定，已達補查上限（{step.MaxInconclusiveRetries} 次）。";
            progress.Update(AppServerWorkflowStatus.Stopped, $"{step.Name}：{reason}", step.Name, result.ThreadId,
                messageKind: AppServerWorkflowMessageKind.Warning);
            return state.Finish(false, step.Name, stopReason: reason);
        }

        AppServerWorkflowResult? HandleNeedsRevision(AppServerAcceptanceStep step, AppServerWorkflowStepResult result)
        {
            if (result.FailureCount >= step.MaxFailures)
            {
                var error = new InvalidOperationException($"Acceptance step '{step.Name}' reached its failure limit ({step.MaxFailures}). Failures: {result.FailureCount}.");
                string reason = $"驗收不通過，已達失敗上限（{step.MaxFailures} 次）。";
                progress.Update(AppServerWorkflowStatus.Stopped, $"{step.Name}：{reason}", step.Name, result.ThreadId,
                    messageKind: AppServerWorkflowMessageKind.Warning);
                return state.Finish(false, step.Name, error, reason, AppServerWorkflowMessageKind.Warning);
            }

            state.MoveToStep(step.RetryStep, result);
            progress.Update(AppServerWorkflowStatus.NeedsRevision, $"{step.Name} 驗收不通過，返回 {step.RetryStep}（累計失敗 {result.FailureCount} 次）。", step.Name, result.ThreadId);
            return null;
        }

        AppServerWorkflowResult? ResolveNextStep(AppServerWorkflowStep step, AppServerWorkflowStepResult result)
        {
            try
            {
                string? target = step.NextStep?.Invoke(state.CreateContext());
                cancellationToken.ThrowIfCancellationRequested();
                if (target is null)
                {
                    state.Advance();
                    return null;
                }
                state.MoveToStep(target);
                progress.Update(AppServerWorkflowStatus.Running, $"由 {step.Name} 前往 {target}。", step.Name, result.ThreadId);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason = $"步驟分流失敗：{ex.Message}";
                progress.Update(AppServerWorkflowStatus.Faulted, reason, step.Name, result.ThreadId);
                return state.Finish(false, step.Name, ex, reason);
            }
        }
    }

    private static AppServerWorkflowResult CompleteWorkflow(
        WorkflowRunState state, WorkflowProgressScope progress)
    {
        var pendingAcceptances = state.Results.Where(result => result.AcceptanceDecision is not null)
            .GroupBy(result => result.Name, StringComparer.Ordinal)
            .Select(group => group.Last())
            .Where(result => !result.Accepted)
            .ToArray();
        if (pendingAcceptances.Length > 0)
        {
            var first = pendingAcceptances[0];
            string names = string.Join("、", pendingAcceptances.Select(result => $"{result.Name}（{result.AcceptanceDecision}）"));
            string reason = $"流程結束前檢查未通過：{names} 的最後一次驗收仍未通過，需完成修正或補查並重新驗收。";
            progress.Update(AppServerWorkflowStatus.Stopped, reason, first.Name, first.ThreadId,
                messageKind: AppServerWorkflowMessageKind.Warning);
            return state.Finish(false, first.Name, stopReason: reason);
        }

        progress.Update(AppServerWorkflowStatus.Completed, $"流程已完成，共執行 {state.Results.Count} 次步驟。");

        return state.Finish(true, null);
    }
}
