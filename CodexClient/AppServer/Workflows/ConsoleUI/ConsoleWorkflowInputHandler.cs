using CodexClient.Acceptance;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

public sealed class ConsoleWorkflowInputHandler
{
    /// <summary>
    /// 每批 AI 問答或需求決策確認提醒一次；無效輸入重問不重複通知。
    /// </summary>
    public bool EnableNotifications { get; init; } = true;

    /// <summary>
    /// 在主控台逐題取得 Workflow 所需的使用者回答。
    /// </summary>
    /// <param name="request">使用者輸入要求。</param>
    /// <param name="cancellationToken">用於取消等待輸入的權杖。</param>
    /// <returns>非同步回傳使用者回答集合。</returns>
    public async Task<IReadOnlyList<string>> AnswerAsync(AppServerWorkflowInputRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        WriteHeader(request);
        if (EnableNotifications && request.Questions.Count > 0)
        {
            ConsoleWorkflowNotifier.Notify();
        }
        if (request.InconclusiveResult is not null)
        {
            return await ReadInterventionAsync(request, cancellationToken);
        }

        var answers = new List<string>();
        for (int i = 0; i < request.Questions.Count; i++)
        {
            string question = request.Questions[i];
            if (!request.IsDiscussion && !request.IsDecisionConfirmation)
            {
                question = $"[{i + 1}/{request.Questions.Count}] {question}";
            }
            WriteQuestion(question, request.IsDecisionConfirmation);
            string answer = await ReadAnswerAsync(request.IsDecisionConfirmation, cancellationToken, request.IsDiscussion);
            cancellationToken.ThrowIfCancellationRequested();
            answers.Add(answer);
        }
        return answers;
    }

    /// <summary>
    /// 輸出一般問答標題；需求決策確認時改以空行分隔。
    /// </summary>
    private static void WriteHeader(AppServerWorkflowInputRequest request)
    {
        if (request.InconclusiveResult is { } result)
        {
            ConsoleWorkflowOutput.WriteQuestionLine($"[{request.StepName}] 驗收需要人工處理");
            ConsoleWorkflowOutput.WriteLine($"驗收無法判定，已達補查上限（共 {result.InconclusiveCount} 次無法判定）。");
            ConsoleWorkflowOutput.WriteLine(result.Execution?.Message ?? request.Message);
            if (result.Execution?.Data is not null)
            {
                var checks = result.GetData<AcceptanceResult>().Checks;
                foreach (var check in checks.Where(check => check.Status == AcceptanceCheckStatus.NotEvaluated))
                {
                    ConsoleWorkflowOutput.WriteOrangeLine($"  [{check.CriterionId}] 尚未確認：{check.Evidence}");
                }
                foreach (string missing in request.RequiredCriteria.Except(checks.Select(check => check.CriterionId), StringComparer.Ordinal))
                {
                    ConsoleWorkflowOutput.WriteOrangeLine($"  [{missing}] 未回報必要項目");
                }
            }
            return;
        }
        if (request.IsDiscussion)
        {
            ConsoleWorkflowOutput.WriteQuestionLine($"[{request.StepName}] 討論結果：");
            ConsoleWorkflowOutput.WriteLine(request.Message);
            return;
        }
        if (request.IsDecisionConfirmation)
        {
            ConsoleWorkflowOutput.WriteLine("");
            return;
        }
        ConsoleWorkflowOutput.WriteQuestionLine($"[{request.StepName}] 請回答以下問題：");
        ConsoleWorkflowOutput.WriteLine(request.Message);
    }

    /// <summary>
    /// 收集人工處理選項、必要說明與有效返回目標；輸入結束時維持取消，不自動豁免。
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadInterventionAsync(AppServerWorkflowInputRequest request,
        CancellationToken cancellationToken)
    {
        var names = request.ReturnStepNames;
        while (true)
        {
            ConsoleWorkflowOutput.WriteQuestionLine("[1] 補充說明並重新驗收");
            ConsoleWorkflowOutput.WriteQuestionLine(names.Count > 0 ? "[2] 返回先前步驟修正" : "[2] 無可返回的步驟（不可用）");
            ConsoleWorkflowOutput.WriteQuestionLine("[3] 豁免並繼續（仍保留無法判定）");
            ConsoleWorkflowOutput.WriteQuestionLine("[4] 停止流程");
            string choice = (await ReadAnswerAsync(false, cancellationToken, prompt: "請選擇 [1-4]：")).Trim();
            if (choice == "4")
            {
                return [choice, "", ""];
            }
            if (choice is not ("1" or "2" or "3") || choice == "2" && names.Count == 0)
            {
                ConsoleWorkflowOutput.WriteQuestionLine("請選擇可用的選項。");
                continue;
            }

            string reason = await ReadAnswerAsync(false, cancellationToken,
                prompt: choice == "3" ? "請說明豁免原因：" : "請提供補充說明或處理指示：");
            if (choice != "2")
            {
                return [choice, reason, ""];
            }

            string? target = await ReadReturnStepAsync(names, cancellationToken);
            if (target is not null)
            {
                return [choice, reason, target];
            }
        }
    }

    private static async Task<string?> ReadReturnStepAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        ConsoleWorkflowOutput.WriteQuestionLine("[0] 返回上一層");
        for (int i = 0; i < names.Count; i++)
        {
            ConsoleWorkflowOutput.WriteQuestionLine($"[{i + 1}] {names[i]}");
        }
        while (true)
        {
            string input = (await ReadAnswerAsync(false, cancellationToken, prompt: "請輸入編號或步驟名稱：")).Trim();
            if (input == "0")
            {
                return null;
            }
            if (int.TryParse(input, out int number) && number > 0 && number <= names.Count)
            {
                return names[number - 1];
            }
            if (names.Contains(input, StringComparer.Ordinal))
            {
                return input;
            }
            ConsoleWorkflowOutput.WriteQuestionLine("請輸入清單中的編號或完整名稱（區分大小寫）。");
        }
    }

    /// <summary>
    /// 輸出問題，並在需求決策確認時區分標題與選項。
    /// </summary>
    private static void WriteQuestion(string question, bool decisionConfirmation)
    {
        if (!decisionConfirmation)
        {
            ConsoleWorkflowOutput.WriteLine(question);
            return;
        }

        var lines = question.Split('\n', 2);
        ConsoleWorkflowOutput.WriteQuestionLine(lines[0].TrimEnd('\r'));
        if (lines.Length > 1)
        {
            ConsoleWorkflowOutput.WriteLine(lines[1]);
        }
    }

    /// <summary>
    /// 顯示輸入提示並讀取回答；需求決策確認僅接受 1 或 2，討論可用空白或輸入結束離開。
    /// </summary>
    private static async Task<string> ReadAnswerAsync(bool decisionConfirmation, CancellationToken cancellationToken, bool allowEmpty = false,
        string prompt = "請輸入答案：")
    {
        string answer;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConsoleWorkflowOutput.WriteAnswerPrompt(prompt);
            answer = await ReadLineAsync(cancellationToken)
                ?? (allowEmpty ? "" : throw new OperationCanceledException("使用者輸入已結束。"));
            if (decisionConfirmation)
            {
                answer = answer.Trim();
                if (answer is not ("1" or "2"))
                {
                    ConsoleWorkflowOutput.WriteQuestionLine("請輸入 1（確認記錄）或 2（不記錄）。");
                }
            }
        }
        while (!allowEmpty && string.IsNullOrWhiteSpace(answer) || decisionConfirmation && answer is not ("1" or "2"));
        return answer;
    }

    /// <summary>
    /// Windows 主控台的同步讀取需要中斷底層 I/O，才能在未按 Enter 時取消。
    /// </summary>
    public static async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsWindows() && (cancellationToken.CanBeCanceled || !Console.IsInputRedirected))
        {
            return await WindowsConsoleInput.ReadLineAsync(cancellationToken);
        }
        return await Console.In.ReadLineAsync(cancellationToken);
    }
}
