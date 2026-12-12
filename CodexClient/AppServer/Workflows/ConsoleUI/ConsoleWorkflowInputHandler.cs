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
        foreach (string question in request.Questions)
        {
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
        ConsoleWorkflowOutput.WriteQuestionLine(request.Questions[0]);
        string choice;
        do
        {
            choice = (await ReadAnswerAsync(false, cancellationToken)).Trim();
            if (choice is not ("1" or "2" or "3" or "4"))
            {
                ConsoleWorkflowOutput.WriteQuestionLine("請輸入 1、2、3 或 4。");
            }
            else if (choice == "2" && request.ReturnStepNames.Count == 0)
            {
                ConsoleWorkflowOutput.WriteQuestionLine("沒有可返回的先前步驟，請改選其他方式。");
            }
        }
        while (choice is not ("1" or "2" or "3" or "4") || choice == "2" && request.ReturnStepNames.Count == 0);

        if (choice == "4")
        {
            return [choice, "", ""];
        }
        ConsoleWorkflowOutput.WriteQuestionLine(choice == "3" ? "請說明豁免原因（本次驗收仍保留無法判定）：" : "請提供補充說明或處理指示：");
        string reason = await ReadAnswerAsync(false, cancellationToken);
        string target = "";
        if (choice == "2")
        {
            ConsoleWorkflowOutput.WriteQuestionLine($"請輸入返回步驟名稱：{string.Join("、", request.ReturnStepNames)}");
            do
            {
                target = (await ReadAnswerAsync(false, cancellationToken)).Trim();
                if (!request.ReturnStepNames.Contains(target, StringComparer.Ordinal))
                {
                    ConsoleWorkflowOutput.WriteQuestionLine("請輸入清單中的步驟名稱（區分大小寫）。");
                }
            }
            while (!request.ReturnStepNames.Contains(target, StringComparer.Ordinal));
        }
        return [choice, reason, target];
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
    private static async Task<string> ReadAnswerAsync(bool decisionConfirmation, CancellationToken cancellationToken, bool allowEmpty = false)
    {
        string answer;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConsoleWorkflowOutput.WriteAnswerPrompt("請輸入答案：");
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
