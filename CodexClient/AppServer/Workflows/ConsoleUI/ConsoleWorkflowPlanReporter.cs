using CodexClient.Models;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 顯示執行前的流程設定摘要，不執行任務、提示產生器或分流 callback。
/// </summary>
public sealed class ConsoleWorkflowPlanReporter
{
    /// <summary>
    /// 依步驟宣告順序輸出模型、權限、決策群組與驗收設定。
    /// 摘要不取代 RunAsync 的設定驗證，也不保證動態分流後的實際路徑。
    /// </summary>
    /// <param name="workflow">要顯示設定的工作流程。</param>
    public void Report(AppServerWorkflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        var steps = workflow.Steps;
        ConsoleWorkflowOutput.WriteLine("=================================", ConsoleColor.DarkGray);
        ConsoleWorkflowOutput.WriteLine($"流程摘要：{steps.Count} 個步驟（宣告順序）");
        ConsoleWorkflowOutput.WriteLine($"工作區：{workflow.WorkspaceRoot}");

        int numberWidth = Math.Max(2, steps.Count.ToString().Length);
        string indent = new(' ', numberWidth + 2);
        for (int index = 0; index < steps.Count; index++)
        {
            ConsoleWorkflowOutput.WriteLine("---------------------------------", ConsoleColor.DarkGray);
            var step = steps[index];
            ConsoleWorkflowOutput.Write((index + 1).ToString($"D{numberWidth}") + "  ", ConsoleColor.DarkGray);
            ConsoleWorkflowOutput.WriteLine($"{step.Name} | 模型：{step.Options.Model ?? "沿用 Codex 設定"} | 權限：{(step.Options.Sandbox == CodexSandboxMode.ReadOnly ? "唯讀" : "工作區可寫")}");
            ConsoleWorkflowOutput.WriteLine($"{indent}速度：{FormatSpeed(step.Options.ServiceTier)}");
            ConsoleWorkflowOutput.WriteLine($"{indent}推理：{FormatEffort(step.Options.ReasoningEffort)} | 網路：{GetNetworkAccess(step.Options)} | 遇到問題：{(step.StopOnIssues ? "停止" : "允許繼續")}");
            if (step.Thread.Mode != AppServerThreadMode.PerStep)
            {
                ConsoleWorkflowOutput.WriteLine($"{indent}對話：{FormatThread(step.Thread.Mode)}{(step.Thread.Key is null ? "" : $"（{step.Thread.Key}）")}");
            }
            if (step.RecordDecisionsTo is not null || step.ReadDecisionsFrom.Count > 0)
            {
                string readers = step.ReadDecisionsFrom.Count == 0 ? "無" : string.Join("、", step.ReadDecisionsFrom);
                ConsoleWorkflowOutput.WriteLine($"{indent}決策：記錄至 {step.RecordDecisionsTo ?? "無"} | 讀取 {readers}");
            }
            if (step is AppServerAcceptanceStep acceptance)
            {
                ConsoleWorkflowOutput.WriteLine($"{indent}補查達上限：{(acceptance.OnInconclusiveLimit == InconclusiveLimitAction.AskUser ? "詢問使用者" : "停止流程")}");
                ConsoleWorkflowOutput.WriteLine($"{indent}驗收：{ConsoleTextFormatter.FormatSeverity(acceptance.FailureSeverity)} 以上視為失敗 | 失敗上限 {acceptance.MaxFailures} 次 | 額外補查 {acceptance.MaxInconclusiveRetries} 次 | 返回 {acceptance.RetryStep}");
                if (acceptance.RequiredCriterionIds.Count > 0)
                {
                    ConsoleWorkflowOutput.WriteLine($"{indent}必要項目：{string.Join("、", acceptance.RequiredCriterionIds)}");
                }
            }
            if (step is AppServerDiscussionStep)
            {
                ConsoleWorkflowOutput.WriteLine($"{indent}討論：沿用同一對話 持續追問，直接按 Enter 結束");
            }
            if (step is not AppServerAcceptanceStep && step.NextStep is not null)
            {
                ConsoleWorkflowOutput.WriteLine($"{indent}分流：執行後動態決定");
            }
        }
        ConsoleWorkflowOutput.WriteLine("=================================", ConsoleColor.DarkGray);
        ConsoleWorkflowOutput.WriteLine("");
    }

    private static string FormatSpeed(CodexServiceTier? tier) => tier switch
    {
        CodexServiceTier.Standard => "標準",
        CodexServiceTier.Fast => "快速",
        _ => "沿用對話設定"
    };

    private static string FormatEffort(CodexReasoningEffort? effort) => effort switch
    {
        CodexReasoningEffort.Minimal => "最低",
        CodexReasoningEffort.Low => "低",
        CodexReasoningEffort.Medium => "中",
        CodexReasoningEffort.High => "高",
        CodexReasoningEffort.XHigh => "最高",
        _ => "沿用對話設定"
    };

    private static string FormatThread(AppServerThreadMode mode) => mode switch
    {
        AppServerThreadMode.New => "新建",
        AppServerThreadMode.Create => "建立具名對話",
        AppServerThreadMode.Use => "沿用",
        AppServerThreadMode.GetOrCreate => "沿用或建立",
        _ => mode.ToString()
    };

    /// <summary>
    /// 顯示沙箱命令的網路選項；WorkspaceWrite 未設定時實際禁止連網。
    /// </summary>
    private static string GetNetworkAccess(AppServerOptions options)
        => options.NetworkAccess switch
        {
            true => "允許",
            false => "禁止",
            null when options.Sandbox == CodexSandboxMode.WorkspaceWrite => "禁止（預設）",
            _ => "未設定"
        };
}
