using System.Collections.ObjectModel;

namespace CodexClient.AppServer.Workflows.Internal;

/// <summary>
/// 保存單次 RunAsync 的執行歷程、命名 thread 與下一步位置。
/// </summary>
internal sealed class WorkflowRunState(AppServerWorkflowStep[] steps)
{
    private readonly List<AppServerWorkflowStepResult> _results = [];
    private readonly Dictionary<string, string> _threads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _indices = steps.Select((step, index) => (step.Name, index))
        .ToDictionary(pair => pair.Name, pair => pair.index, StringComparer.Ordinal);
    private int _nextIndex;

    internal int StepPosition => _nextIndex + 1;
    internal bool HasNextStep => _nextIndex < steps.Length;
    internal AppServerWorkflowStep CurrentStep => steps[_nextIndex];
    internal IReadOnlyList<AppServerWorkflowStepResult> Results => _results;
    internal AppServerWorkflowStepResult? RetryFeedback { get; private set; }

    // Prompt 與分流回呼取得固定快照，後續執行不會改變已保留的 Context。
    internal AppServerWorkflowContext CreateContext()
        => new(Array.AsReadOnly(_results.ToArray()),
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(_threads, StringComparer.Ordinal)));

    internal void RecordResult(AppServerWorkflowStepResult result)
    {
        // 重試回饋只供本次執行使用。
        RetryFeedback = null;
        _results.Add(result);
    }

    internal void RememberThread(AppServerWorkflowStep step, AppServerWorkflowStepResult result)
    {
        if (step.Thread.Mode is AppServerThreadMode.Create or AppServerThreadMode.GetOrCreate)
        {
            _threads[step.Thread.Key!] = result.ThreadId!;
        }
    }

    internal IReadOnlyList<string> GetAvailableReturnSteps()
    {
        var executedNames = _results.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var returnSteps = steps.Take(_nextIndex)
            .Where(item => executedNames.Contains(item.Name))
            .Where(item => item.Thread.Mode != AppServerThreadMode.Use || _threads.ContainsKey(item.Thread.Key!))
            .Select(item => item.Name).ToArray();
        return Array.AsReadOnly(returnSteps);
    }

    internal void ReplaceLastResult(AppServerWorkflowStepResult result) => _results[^1] = result;

    internal void MoveToStep(string target, AppServerWorkflowStepResult? feedback = null)
    {
        if (!_indices.TryGetValue(target, out int index))
        {
            throw new InvalidOperationException($"Step '{CurrentStep.Name}' selected an unknown next step: '{target}'.");
        }
        _nextIndex = index;
        RetryFeedback = feedback;
    }

    internal void Advance() => _nextIndex++;

    /// <summary>
    /// 建立 Workflow 結束結果。
    /// </summary>
    /// <param name="succeeded">Workflow 是否成功完成。</param>
    /// <param name="failedStep">失敗或停止的步驟名稱。</param>
    /// <param name="error">導致 Workflow 結束的錯誤。</param>
    /// <param name="stopReason">流程停止的原因；成功時省略。</param>
    /// <param name="stopMessageKind">選填的停止原因顯示分類。</param>
    /// <returns>Workflow 結果。</returns>
    internal AppServerWorkflowResult Finish(bool succeeded, string? failedStep,
        Exception? error = null, string? stopReason = null, AppServerWorkflowMessageKind? stopMessageKind = null)
        // 回傳後這次執行不再變更 threads，唯讀包裝即可，不需再複製。
        => new(succeeded, failedStep, Array.AsReadOnly(_results.ToArray()), new ReadOnlyDictionary<string, string>(_threads))
        {
            Error = error,
            StopReason = stopReason,
            StopMessageKind = succeeded ? null : stopMessageKind ?? (error is null ? AppServerWorkflowMessageKind.Warning : AppServerWorkflowMessageKind.Error),
            Decisions = Array.AsReadOnly(_results.SelectMany(result => result.Decisions).ToArray())
        };
}
