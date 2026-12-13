using System.Diagnostics;

namespace CodexClient.AppServer.Workflows.Internal;

/// <summary>
/// 收集並驗證驗收達上限後的人工處理，保留原始結果並套用輸入與整體時限。
/// </summary>
internal static class WorkflowAcceptanceIntervention
{
    /// <summary>
    /// 等待明確的人工處理；無效回答、逾時或回呼失敗會停止流程，外部取消仍向外拋出。
    /// </summary>
    internal static async Task<AppServerWorkflowStepResult> ResolveAsync(AppServerAcceptanceStep step,
        AppServerWorkflowStepResult result, IReadOnlyList<string> returnSteps,
        IReadOnlyCollection<string> knownCriteria,
        Func<AppServerWorkflowInputRequest, CancellationToken, Task<IReadOnlyList<string>>> answerAsync,
        WorkflowProgressScope progress, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        using var inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            TimeSpan? timeout = step.InputTimeout;
            if (step.Timeout is { } overall)
            {
                TimeSpan remaining = overall - result.Duration;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("Acceptance intervention exceeded the overall time limit.");
                }
                timeout = timeout is { } input && input < remaining ? input : remaining;
            }
            if (timeout is { } limit)
            {
                inputCancellation.CancelAfter(limit);
            }
            progress.Update(AppServerWorkflowStatus.WaitingForInput, "驗收補查已達上限，等待使用者決定處理方式。", step.Name, result.ThreadId);
            var request = new AppServerWorkflowInputRequest(step.Name, result.ThreadId!, result.Execution!.TurnId,
                $"驗收補查已達上限。\n{result.Execution.Message}\n{result.Execution.Data}",
                ["1 補充說明後再驗收　2 返回指定步驟　3 豁免本次驗收並繼續　4 停止流程"])
            {
                InconclusiveResult = result,
                ReturnStepNames = returnSteps,
                RequiredCriteria = (step.RequiredCriterionIds.Count > 0 ? step.RequiredCriterionIds : knownCriteria).ToArray()
            };
            var answers = await answerAsync(request, inputCancellation.Token).WaitAsync(inputCancellation.Token);
            inputCancellation.Token.ThrowIfCancellationRequested();
            var intervention = ValidateAnswer(answers, returnSteps);
            result = result with
            {
                Accepted = intervention.Action == AcceptanceInterventionAction.Waive,
                Intervention = intervention
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (inputCancellation.IsCancellationRequested)
        {
            result = result with { Error = new TimeoutException("Acceptance intervention exceeded its input or overall time limit.", exception) };
        }
        catch (Exception exception)
        {
            result = result with { Error = exception };
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result with { Duration = result.Duration + elapsed.Elapsed };
    }

    private static AppServerAcceptanceIntervention ValidateAnswer(
        IReadOnlyList<string>? answers, IReadOnlyList<string> returnSteps)
    {
        if (answers is null || answers.Count != 3 || answers.Any(answer => answer is null) ||
            answers[0] is not ("1" or "2" or "3" or "4"))
        {
            throw new ArgumentException("Acceptance intervention requires a choice (1-4), a reason and a target step.");
        }
        var action = (AcceptanceInterventionAction)int.Parse(answers[0]);
        if (action != AcceptanceInterventionAction.Stop && string.IsNullOrWhiteSpace(answers[1]))
        {
            throw new ArgumentException("A reason or instruction is required for acceptance intervention.");
        }
        string? target = action == AcceptanceInterventionAction.ReturnToStep ? answers[2] : null;
        if (target is not null && !returnSteps.Contains(target, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown or nonpreceding return step: '{target}'.");
        }
        return new(action, answers[1], target, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 回報人工處理結果。豁免時不指定重試步驟或停止原因，流程依序前進。
    /// </summary>
    internal static (string? RetryStep, string? StopReason) ResolveAction(
        AppServerWorkflowStepResult result, WorkflowProgressScope progress)
    {
        if (result.Error is not null)
        {
            progress.ReportStepResult(result);
            string errorReason = $"驗收人工處理失敗：{result.Error.Message}";
            progress.Update(AppServerWorkflowStatus.Stopped, errorReason, result.Name, result.ThreadId,
                messageKind: AppServerWorkflowMessageKind.Error);
            return (null, errorReason);
        }

        var intervention = result.Intervention!;
        switch (intervention.Action)
        {
            case AcceptanceInterventionAction.Waive:
                progress.Update(AppServerWorkflowStatus.StepCompleted, $"使用者已豁免本次驗收：{intervention.Reason}",
                    result.Name, result.ThreadId, result.Duration, AppServerWorkflowMessageKind.Warning);
                return (null, null);

            case AcceptanceInterventionAction.RetryAcceptance:
            case AcceptanceInterventionAction.ReturnToStep:
                string target = intervention.TargetStep ?? result.Name;
                progress.Update(AppServerWorkflowStatus.Running, $"依使用者指示前往 {target}。",
                    result.Name, result.ThreadId, messageKind: AppServerWorkflowMessageKind.Warning);
                return (target, null);

            case AcceptanceInterventionAction.Stop:
                string reason = $"使用者選擇停止流程。{intervention.Reason}";
                progress.Update(AppServerWorkflowStatus.Stopped, $"{result.Name}：{reason}", result.Name, result.ThreadId,
                    messageKind: AppServerWorkflowMessageKind.Warning);
                return (null, reason);

            default:
                throw new ArgumentOutOfRangeException(nameof(intervention.Action));
        }
    }
}
