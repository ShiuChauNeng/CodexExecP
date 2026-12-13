using CodexClient.Acceptance;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 以緊湊時間線輸出 Workflow 執行結果，並列出未解決問題與已確認需求決策。
/// </summary>
public sealed class ConsoleWorkflowResultReporter
{
    /// <summary>
    /// 輸出流程結果、停止原因、各次步驟紀錄及耗時、未解決問題與已確認需求決策；只有驗收結果顯示累計次數。
    /// </summary>
    /// <param name="result">要輸出的 Workflow 結果。</param>
    public void Report(AppServerWorkflowResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ConsoleWorkflowOutput.WriteLine("=================================", ConsoleColor.DarkGray);
        var latest = result.Steps.GroupBy(step => step.Name, StringComparer.Ordinal)
            .Select(group => group.Last()).ToArray();
        var issues = latest.Where(step => step.HasIssues).ToArray();
        ReportSummary(result, latest, issues.Sum(step => step.Execution!.Issues.Count));
        if (!result.Succeeded)
        {
            ReportStopReason(result);
        }

        var statuses = result.Steps.Select(GetStatus).ToArray();
        var durations = result.Steps.Select(step => ConsoleTextFormatter.FormatDuration(step.Duration)).ToArray();
        int nameWidth = result.Steps.Select(step => ConsoleTextFormatter.GetDisplayWidth(step.Name)).DefaultIfEmpty(0).Max();
        int statusWidth = statuses.Select(status => ConsoleTextFormatter.GetDisplayWidth(status.Text)).DefaultIfEmpty(0).Max();
        int durationWidth = durations.Select(ConsoleTextFormatter.GetDisplayWidth).DefaultIfEmpty(0).Max();
        int numberWidth = Math.Max(2, result.Steps.Count.ToString().Length);
        for (int index = 0; index < result.Steps.Count; index++)
        {
            var step = result.Steps[index];
            var status = statuses[index];
            ConsoleWorkflowOutput.Write((index + 1).ToString($"D{numberWidth}") + "  ", ConsoleColor.DarkGray);
            ConsoleWorkflowOutput.Write(step.Name + new string(' ', nameWidth - ConsoleTextFormatter.GetDisplayWidth(step.Name) + 2));
            ConsoleWorkflowOutput.WriteMessage(status.Text, status.Kind);

            ConsoleWorkflowOutput.Write(new string(' ', statusWidth - ConsoleTextFormatter.GetDisplayWidth(status.Text)));
            ConsoleWorkflowOutput.Write($" | 耗時{durations[index]}", ConsoleColor.DarkGray);
            if (step.FailureCount > 0 || step.InconclusiveCount > 0)
            {
                ConsoleWorkflowOutput.Write(new string(' ', durationWidth - ConsoleTextFormatter.GetDisplayWidth(durations[index])));
            }

            if (step.FailureCount > 0)
            {
                ConsoleWorkflowOutput.Write($" | 累計失敗 {step.FailureCount} 次", ConsoleColor.DarkGray);
            }
            if (step.InconclusiveCount > 0)
            {
                ConsoleWorkflowOutput.Write($" | 累計無法判定 {step.InconclusiveCount} 次", ConsoleColor.DarkGray);
            }
            ConsoleWorkflowOutput.WriteLine("");
            ReportAcceptanceIssues(step, numberWidth + 2);
            if (step.Intervention is { } intervention)
            {
                string action = intervention.Action switch
                {
                    AcceptanceInterventionAction.RetryAcceptance => "補充說明後再驗收",
                    AcceptanceInterventionAction.ReturnToStep => "返回指定步驟",
                    AcceptanceInterventionAction.Waive => "豁免本次驗收",
                    _ => "停止流程"
                };
                ConsoleWorkflowOutput.WriteOrangeLine($"{new string(' ', numberWidth + 2)}人工處理：{action}" +
                    $"{(intervention.TargetStep is null ? "" : $" 返回 {intervention.TargetStep}")} | {intervention.Reason} | {intervention.ConfirmedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
            }
        }
        ConsoleWorkflowOutput.WriteLine("");
        ReportIssues(issues);
        ReportDecisions(result.Decisions);
    }

    private static void ReportSummary(AppServerWorkflowResult result,
        IReadOnlyList<AppServerWorkflowStepResult> latest, int issueCount)
    {
        bool stopped = result.Steps.LastOrDefault()?.Intervention?.Action == AcceptanceInterventionAction.Stop;
        int waived = latest.Count(step => step.Intervention?.Action == AcceptanceInterventionAction.Waive);
        ConsoleWorkflowOutput.Write("執行結果：");
        if (!result.Succeeded)
        {
            ConsoleWorkflowOutput.WriteLine(stopped ? "已中止" : "執行失敗", stopped ? ConsoleColor.Yellow : ConsoleColor.Red);
        }
        else if (waived > 0 || issueCount > 0)
        {
            ConsoleWorkflowOutput.WriteOrangeLine("完成但有警告");
        }
        else
        {
            ConsoleWorkflowOutput.WriteLine("成功", ConsoleColor.Green);
        }

        var steps = result.Steps;
        int rechecks = 0;
        for (int i = 1; i < steps.Count; i++)
        {
            if (steps[i - 1].AcceptanceDecision == AcceptanceDecision.Inconclusive && steps[i - 1].Name == steps[i].Name)
            {
                rechecks++;
            }
        }
        string time = result.Elapsed is { } elapsed ? $"總耗時：{ConsoleTextFormatter.FormatDuration(elapsed)} | " : "";
        ConsoleWorkflowOutput.WriteLine($"{time}執行步驟：{steps.Count} 次 | 未解決問題共 {issueCount} 項");
        int failures = steps.Count(step => step.AcceptanceDecision == AcceptanceDecision.NeedsRevision);
        int interventions = steps.Count(step => step.Intervention is not null);
        ConsoleWorkflowOutput.WriteLine($"驗收失敗 {failures} 次 | 補查 {rechecks} 次 | 人工介入 {interventions} 次");
        var assessments = latest.Where(step => step.AcceptanceDecision is not null).ToArray();
        if (assessments.Length > 0)
        {
            int passed = assessments.Count(step => step.Accepted && step.AcceptanceDecision == AcceptanceDecision.Passed);
            ConsoleWorkflowOutput.WriteLine($"最終驗收：{passed}/{assessments.Length} 個驗收步驟通過 | 已豁免 {waived} 個");
        }
        ConsoleWorkflowOutput.WriteLine("---------------------------------", ConsoleColor.DarkGray);
    }

    /// <summary>
    /// 顯示停止步驟與原因；手動建立的結果未提供原因時，退回錯誤訊息或明確提示。
    /// </summary>
    private static void ReportStopReason(AppServerWorkflowResult result)
    {
        ConsoleWorkflowOutput.WriteLine($"停止步驟：{result.FailedStep ?? "未提供"}");
        string reason = $"停止原因：{result.StopReason ?? result.Error?.Message ?? "未提供停止原因。"}";
        var kind = result.StopMessageKind ?? (result.Error is null ? AppServerWorkflowMessageKind.Warning : AppServerWorkflowMessageKind.Error);
        ConsoleWorkflowOutput.WriteMessageLine(reason, kind);
    }

    /// <summary>
    /// 依步驟完成、接受與驗收結果，取得顯示標籤及顏色。
    /// </summary>
    internal static (string Text, AppServerWorkflowMessageKind Kind) GetStatus(AppServerWorkflowStepResult step)
    {
        if (!step.Completed)
        {
            return ("[執行失敗]", AppServerWorkflowMessageKind.Error);
        }
        if (step.Intervention?.Action == AcceptanceInterventionAction.Waive)
        {
            return ("[已豁免]", AppServerWorkflowMessageKind.Warning);
        }
        if (step.Accepted)
        {
            return ("[通過]", step.HasIssues ? AppServerWorkflowMessageKind.Warning : AppServerWorkflowMessageKind.Success);
        }
        return step.AcceptanceDecision switch
        {
            AcceptanceDecision.NeedsRevision => ("[需修正]", AppServerWorkflowMessageKind.Warning),
            AcceptanceDecision.Inconclusive => ("[無法判定]", AppServerWorkflowMessageKind.Warning),
            _ => ("[未通過]", step.HasIssues ? AppServerWorkflowMessageKind.Warning : AppServerWorkflowMessageKind.Error)
        };
    }

    /// <summary>
    /// 在需修正的驗收紀錄下列出當輪 Findings，沒有對應 Finding 的失敗項目則以證據補充。
    /// 這是當輪歷程，不代表後續驗收通過後仍未修復。
    /// </summary>
    private static void ReportAcceptanceIssues(AppServerWorkflowStepResult step, int indentation)
    {
        if (!step.Completed || step.AcceptanceDecision != AcceptanceDecision.NeedsRevision)
        {
            return;
        }

        var acceptance = step.GetData<AcceptanceResult>();
        string prefix = new(' ', indentation);
        foreach (var finding in acceptance.Findings)
        {
            ConsoleWorkflowOutput.WriteOrangeLine($"{prefix}需修正問題：[{ConsoleTextFormatter.FormatSeverity(finding.Severity)}] {finding.Message}");
        }

        var describedCriteria = acceptance.Findings.Where(finding => finding.CriterionId is not null)
            .Select(finding => finding.CriterionId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var check in acceptance.Checks)
        {
            if (check.Status == AcceptanceCheckStatus.Failed && !describedCriteria.Contains(check.CriterionId))
            {
                ConsoleWorkflowOutput.WriteOrangeLine($"{prefix}需修正問題：[{check.CriterionId}] 驗收未通過；{check.Evidence}");
            }
        }
    }

    /// <summary>
    /// 只列出各步驟最後一次執行回報的 issues，避免顯示重跑前的舊問題。
    /// </summary>
    private static void ReportIssues(IReadOnlyList<AppServerWorkflowStepResult> steps)
    {
        if (steps.Count == 0)
        {
            return;
        }

        ConsoleWorkflowOutput.WriteOrangeLine("未解決問題：");
        foreach (var step in steps)
        {
            foreach (string issue in step.Execution!.Issues)
            {
                ConsoleWorkflowOutput.WriteOrangeLine($"[{step.Name}] {issue}");
            }
        }
        ConsoleWorkflowOutput.WriteLine("");
    }

    /// <summary>
    /// 列出已確認需求決策的筆數、來源、確認時間、問題與回答。
    /// </summary>
    private static void ReportDecisions(IReadOnlyList<AppServerWorkflowDecision> decisions)
    {
        ConsoleWorkflowOutput.WriteLine($"已確認需求決策：{decisions.Count} 筆");
        foreach (var decision in decisions)
        {
            ConsoleWorkflowOutput.WriteLine($"[{decision.Group}] 來源：{decision.StepName}，確認時間：{decision.ConfirmedAt.ToLocalTime():HH:mm:ss}", ConsoleColor.DarkGray);
            ConsoleWorkflowOutput.WriteQuestionLine($"問題：{decision.Question}");
            ConsoleWorkflowOutput.WriteLine($"回答：{decision.Answer}");
        }
    }
}
