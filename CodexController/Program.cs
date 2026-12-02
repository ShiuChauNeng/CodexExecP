using CodexClient.Acceptance;
using CodexClient.AppServer;
using CodexClient.AppServer.Workflows;
using CodexClient.AppServer.Workflows.ConsoleUI;
using CodexClient.Exec;
using CodexClient.Models;
using Microsoft.Extensions.Logging;
using System.Diagnostics;


Stopwatch stopwatch = new Stopwatch();
stopwatch.Start();
try
{
    var applicationId = "CodexController";
    bool logRequests = false;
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


    // 啟動 Runner
    // ILogger logger = loggerFactory.CreateLogger(applicationId);
    // var runner = new CodexExecRunner(logger);

    // Session 取得
    //var store = new SessionStore(applicationId);
    //string workspaceRoot = @"C:\Users\User\Desktop\TestProj";
    //string sessionName = "order-service-analysis";sd
    //var lookupResult = await store.FindAsync(sessionName, workspaceRoot);
    //SessionInfo? session = null;
    ////if (lookupResult.Status == SessionLookupStatus.Matched)
    ////{
    ////    session = lookupResult.Session;
    ////}

    //// 設定 Option
    //var options = new ExecutionOptions
    //{
    //    SessionId = session?.SessionId,
    //    Sandbox = CodexSandboxMode.WorkspaceWrite
    //};

    //string prompt = session is null ? "理解VerificationTool.cs 後告訴我這個工具能做什麼?" : "我最喜歡的程式語言是什麼?";
    //ExecutionResult result = await runner.ExecuteAsync(workspaceRoot, prompt, options);
    //if (!result.Completed || string.IsNullOrWhiteSpace(result.SessionId))
    //{
    //    throw new InvalidOperationException("Codex execution did not complete successfully.");
    //}

    //await store.SaveAsync(new SessionInfo(sessionName, result.SessionId, Path.GetFullPath(workspaceRoot), DateTimeOffset.UtcNow));

    //Console.WriteLine($"Session: {result.SessionId}");
    //Console.WriteLine(result.FinalResponse);
    //Console.WriteLine($"Outcome: {result.Outcome}");
    //Console.WriteLine($"Completed: {result.Completed}");
    //Console.WriteLine($"HasIssues: {result.HasIssues}");



    // Workflow
    //var workflow = new CodexWorkflow(runner);
    //string workspaceRoot = @"C:\Users\User\Desktop\TestProj";
    //WorkflowResult result = await workflow.ExecuteAsync(workspaceRoot, "VerificationTool");

    //Console.WriteLine("===== Analysis =====");
    //Console.WriteLine(result.Analysis.Summary);

    //Console.WriteLine();
    //Console.WriteLine("===== Review =====");
    //Console.WriteLine(result.Review.Summary);

    //Console.WriteLine();
    //Console.WriteLine("Workflow completed.");

    // Workflows
    //string workspaceRoot = @"C:\Users\User\Desktop\TestProj";
    //var workflow = new CodexWorkflow(runner, loggerFactory.CreateLogger<CodexWorkflow>(), workspaceRoot);


    //var analysisStep = new CodexWorkflowStep("Analysis", "分析 VerificationTool.cs 的邏輯")
    //{
    //    Session = Session.Create("analysis"),
    //};
    //var TestStep = new CodexWorkflowStep("Test", "9*9=??");
    //var verifyStep = new CodexWorkflowStep("Verify", "告訴我分析的結果")
    //{
    //    Session = Session.Use("analysis"),
    //};

    //workflow.Add(analysisStep)
    //        .Add(TestStep)
    //        .Add(verifyStep);

    //WorkflowResult result = await workflow.RunAsync();

    //Console.WriteLine($"Workflow Succeeded: {result.Succeeded}");

    //foreach (WorkflowStepResult step in result.Steps)
    //{
    //    Console.WriteLine($"Step: {step.Name}");
    //    Console.WriteLine($"Outcome: {step.Execution.Outcome}");
    //    Console.WriteLine($"SessionId: {step.Execution.SessionId}");
    //    Console.WriteLine($"Response: {step.Execution.FinalResponse}");
    //}

    //string workspaceRoot = @"C:\Users\User\Desktop\TestProj";
    //await using var client = new CodexAppServerClient(logger: loggerFactory.CreateLogger<CodexAppServerClient>());
    //await client.StartAsync(applicationId);

    //var handler = new ConsoleWorkflowInputHandler();
    //var reporter = new ConsoleWorkflowProgressReporter();
    //AppServerWorkflow workflow = new AppServerWorkflow(client, workspaceRoot, handler.AnswerAsync, reporter);

    //var analysisStep = new AppServerWorkflowStep("Analysis", "分析 VerificationTool.cs 的邏輯")
    //{
    //    Thread = AppServerThread.Create("Analysis"),
    //    Options = new AppServerOptions
    //    {
    //        Sandbox = CodexSandboxMode.WorkspaceWrite,
    //        WorkspaceRoot = workspaceRoot
    //    }
    //};
    //var TestStep = new AppServerWorkflowStep("Test", "9*9=??");
    //var verifyStep = new AppServerWorkflowStep("Verify", "告訴我分析的結果")
    //{
    //    Thread = AppServerThread.Use("Analysis")
    //};

    //workflow.Add(analysisStep).Add(TestStep).Add(verifyStep);

    //workflow.Add(new AppServerAcceptanceStep("Acceptance", "使用驗收 Skill")
    //{
    //    FailureSeverity = FindingSeverity.Error,
    //    MaxFailures = 3,
    //    RetryStep = "Implement"
    //});

    //var result = await workflow.RunAsync();
    //Console.WriteLine($"Result : {result}");
    //foreach (var step in result.Steps)
    //{
    //    Console.WriteLine($"Step: {step.Name}");
    //    Console.WriteLine($"Error: {step.Error}");
    //}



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
    string workspaceRoot = @"C:\Users\User\Desktop\TestProj";
    var workflow = new AppServerWorkflow(client, workspaceRoot, handler.AnswerAsync, reporter);

    Console.WriteLine($"測試工作區：{workspaceRoot}");
    Console.WriteLine("本次使用 InconclusiveDemo.Spec.md、InconclusiveDemo.Result.txt、InconclusiveDemo.Evidence.txt、InconclusiveDemo.Acceptance.md。");
    Console.WriteLine("Spec 會刪除本範例的舊證據檔，確保每次重新執行都能測試人工處理選單。");
    Console.WriteLine("選 1：輸入「再次確認證據檔是否存在；不存在就維持 NotEvaluated」，可觀察再次詢問。");
    Console.WriteLine("選 2：輸入「建立 InconclusiveDemo.Evidence.txt，內容為 VERIFIED」，返回步驟輸入 Implement，可觀察補齊後通過。");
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

    stopwatch.Stop();

    Console.Write("是否進入討論環節？[Y/N] ");
    string? discussionChoice = (await Console.In.ReadLineAsync())?.Trim();
    if (string.Equals(discussionChoice, "Y", StringComparison.OrdinalIgnoreCase))
    {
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
}
catch (Exception ex)
{
    Console.WriteLine(ex.Message);
}
stopwatch.Stop();
Console.WriteLine("Spend time : " + stopwatch.ElapsedMilliseconds);
