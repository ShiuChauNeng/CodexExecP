using CodexClient.Acceptance;
using CodexClient.AppServer;
using CodexClient.AppServer.Workflows;
using CodexClient.AppServer.Workflows.ConsoleUI;
using CodexClient.Models;
using Microsoft.Extensions.Logging;

try
{
    var applicationId = "CodexController";
    bool logRequests = false;
    string workspaceRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TestProj");
    Directory.CreateDirectory(workspaceRoot);

    // 設定 Log
    using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(LogLevel.Error);
        builder.AddFilter(CodexAppServerClient.RequestLogCategory, logRequests ? LogLevel.Debug : LogLevel.None);
        builder.AddSimpleConsole(options =>
        {
            options.IncludeScopes = true;
        });
    });

    await using var client = new CodexAppServerClient(
        logger: loggerFactory.CreateLogger<CodexAppServerClient>(),
        requestLogger: loggerFactory.CreateLogger(CodexAppServerClient.RequestLogCategory));
    await client.StartAsync(applicationId);

    // 人工處理測試：首次缺少證據，立即觸發 Inconclusive 選單。
    var handler = new ConsoleWorkflowInputHandler();
    var reporter = new ConsoleWorkflowProgressReporter();
    var writeOptions = new AppServerOptions
    {
        Sandbox = CodexSandboxMode.WorkspaceWrite,
        Model = CodexModels.Gpt61Sol
    };
    var workflow = new AppServerWorkflow(client, workspaceRoot, handler.AnswerAsync, reporter);

    Console.WriteLine($"測試工作區：{workspaceRoot}");
    Console.WriteLine("本次使用 InconclusiveDemo.Spec.md、InconclusiveDemo.Result.txt、InconclusiveDemo.Evidence.txt、InconclusiveDemo.Acceptance.md。");
    Console.WriteLine("Spec 會刪除本範例的舊證據檔，確保每次重新執行都能測試人工處理選單。");
    Console.WriteLine("選 1：輸入「再次確認證據檔是否存在；不存在就維持無法判定」，可觀察再次詢問。");
    Console.WriteLine("選 2：輸入「建立 InconclusiveDemo.Evidence.txt，內容為 VERIFIED」，返回步驟可輸入編號或 Implement，可觀察補齊後通過。");
    Console.WriteLine("選 3：填寫豁免原因，觀察已豁免與後續 CodingStyle；選 4：觀察流程停止。");

    workflow
        .Add(new AppServerWorkflowStep(
            WorkflowNames.Spec,
            """
            這是驗收無法判定後由使用者介入的測試。不需要 Skill，也不需要建立程式專案。
            只建立或覆寫 InconclusiveDemo.Spec.md，內容如下：
            # 人工處理測試 Spec
            - ARITHMETIC：InconclusiveDemo.Result.txt 必須只有一行 1+1=2。
            - MANUAL_EVIDENCE：InconclusiveDemo.Evidence.txt 必須只有一行 VERIFIED。
            - 證據檔不存在時，MANUAL_EVIDENCE 必須回報 NotEvaluated，不能當作 Passed 或產品缺陷。
            - 證據檔存在但內容不正確時，MANUAL_EVIDENCE 回報 Failed。

            若 InconclusiveDemo.Evidence.txt 已存在，刪除這個檔案，確保本次測試從缺少證據開始。
            不刪除其他檔案，不自行補齊證據，不詢問使用者。
            """)
        {
            Options = writeOptions
        })
        .Add(new AppServerWorkflowStep(
            WorkflowNames.Implement,
            """
            讀取 InconclusiveDemo.Spec.md。只建立或覆寫 InconclusiveDemo.Result.txt，內容只有一行 1+1=2。
            首次執行刻意不建立 InconclusiveDemo.Evidence.txt，這是測試無法判定時的人工處理機制。
            不詢問使用者，不修改 Spec 或驗收報表，不修改其他檔案。
            後續若收到使用者提供的人工處理指示，依指示補齊本範例的證據檔，不重新執行 Spec 或刪除證據。
            """)
        {
            Options = writeOptions
        })
        .Add(new AppServerAcceptanceStep(
            WorkflowNames.Acceptance,
            """
            讀取 InconclusiveDemo.Spec.md、InconclusiveDemo.Result.txt 與 InconclusiveDemo.Evidence.txt，
            回報 ARITHMETIC 與 MANUAL_EVIDENCE 兩個驗收項目的實際狀態與證據。
            Result.txt 為 1+1=2 時，ARITHMETIC 回報 Passed；否則回報 Failed，問題列為 Error。
            Evidence.txt 不存在時，MANUAL_EVIDENCE 回報 NotEvaluated，證據說明實際缺少的路徑。
            缺少證據是刻意設計的無法判定，不列為 Error Finding，也不放在外層 issues，不提問，不要求 AI 自己決定是否豁免。
            Evidence.txt 存在且內容只有一行 VERIFIED 時，MANUAL_EVIDENCE 回報 Passed；其他內容回報 Failed，問題列為 Error。
            每次補查都重新讀取檔案，不沿用前次判定；不能因為已補查過或使用者要求重試就當成通過。
            只建立或覆寫 InconclusiveDemo.Acceptance.md，列出本次實際內容、狀態與原因，
            將此路徑放入 reportPath。不修改 Spec、Result.txt 或 Evidence.txt，不自行補齊證據。
            """)
        {
            Options = writeOptions,
            FailureSeverity = FindingSeverity.Error,
            MaxInconclusiveRetries = 0,
            OnInconclusiveLimit = InconclusiveLimitAction.AskUser,
            MaxFailures = 3,
            RetryStep = WorkflowNames.Implement,
            RequiredCriterionIds = ["ARITHMETIC", "MANUAL_EVIDENCE"]
        })
        .Add(new AppServerWorkflowStep(
            WorkflowNames.CodingStyle,
            "只整理 InconclusiveDemo.Result.txt 的文字格式：保留單行 1+1=2 與一個行尾換行，不修改 Spec、證據或驗收報表。")
        {
            Options = writeOptions
        });

    var planReporter = new ConsoleWorkflowPlanReporter();
    planReporter.Report(workflow);

    var result = await workflow.RunAsync();

    var resultReporter = new ConsoleWorkflowResultReporter();
    resultReporter.Report(result);

    if (reporter.HasActivityHistory)
    {
        // 檢視期間由紀錄畫面獨占按鍵，離開後才處理討論選項。
        Console.Write(client.IsDisposed
            ? "[F2] 回看流程紀錄  [Enter] 結束："
            : "[F2] 回看流程紀錄  [Y] 進入討論  [Enter] 結束：");
        while (true)
        {
            var key = Console.ReadKey(true).Key;
            if (key == ConsoleKey.F2)
            {
                reporter.ShowActivityHistory();
                continue;
            }
            if (key is ConsoleKey.Enter or ConsoleKey.N or ConsoleKey.Escape)
            {
                Console.WriteLine();
                return;
            }
            if (!client.IsDisposed && key == ConsoleKey.Y)
            {
                Console.WriteLine("Y");
                break;
            }
        }
    }
    else if (client.IsDisposed)
    {
        return;
    }
    else
    {
        Console.Write("是否進入討論？[Y] 是，其他輸入或 Enter 結束：");
        if (!string.Equals((await ConsoleWorkflowInputHandler.ReadLineAsync())?.Trim(), "Y", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
    }

    var discussionWorkflow = new AppServerWorkflow(client, workspaceRoot, handler.AnswerAsync,
        new ConsoleWorkflowProgressReporter())
        .Add(new AppServerDiscussionStep(
            WorkflowNames.Discussion,
            "說明這次流程的整體結果、停止原因、實作、驗收與需求決策；後續依使用者問題做唯讀調查，不修改檔案。",
            model: writeOptions.Model)
        {
            SourceResult = result
        });

    planReporter.Report(discussionWorkflow);
    var discussionResult = await discussionWorkflow.RunAsync();
    resultReporter.Report(discussionResult);
}
catch (Exception ex)
{
    Console.WriteLine(ex.Message);
}
