using CodexClient.AppServer;
using CodexClient.AppServer.Workflows;
using CodexClient.AppServer.Workflows.ConsoleUI;
using CodexClient.Models;
using Microsoft.Extensions.Logging;

namespace CodexController;

/// <summary>
/// 管理單次主控台流程的 App Server、輸入、進度、報告與選用的後續討論。
/// </summary>
public sealed class ConsoleWorkflowRunner
{
    private readonly string _applicationId;
    private readonly string _workspaceRoot;
    private readonly string? _executablePath;
    private readonly List<AppServerWorkflowStep> _steps = [];
    private int _running;

    /// <summary>
    /// 是否在主流程結束且用戶端仍可用時，詢問使用者是否進入唯讀討論。預設啟用。
    /// </summary>
    public bool EnableDiscussion { get; init; } = true;
    /// <summary>
    /// 是否在需要使用者回答或流程結束時發送主控台通知。預設啟用。
    /// </summary>
    public bool EnableNotifications { get; init; } = true;
    /// <summary>
    /// 是否在支援的互動式主控台收集步驟動作，供使用者按 F2 回看。預設啟用。
    /// </summary>
    public bool EnableActivityHistory { get; init; } = true;
    /// <summary>
    /// 是否在主流程與討論流程開始前顯示執行計畫。預設顯示。
    /// </summary>
    public bool ShowPlan { get; init; } = true;
    /// <summary>
    /// 是否在主流程與討論流程結束後顯示結果報告。預設顯示。
    /// </summary>
    public bool ShowResult { get; init; } = true;

    /// <summary>
    /// 是否將包含提示文字的完整請求輸出至主控台。預設關閉，啟用時請留意敏感資訊。
    /// </summary>
    public bool LogRequests { get; init; }

    /// <summary>
    /// OpenAI API Key。留空時沿用 Codex 既有的登入方式。
    /// </summary>
    public string? ApiKey { get; init; }

    /// <summary>
    /// 討論步驟使用的模型。預設為 <see langword="null"/>，由 Codex 決定模型。
    /// </summary>
    public string? DiscussionModel { get; init; }
    /// <summary>
    /// 討論步驟的起始指令。執行時會附上主流程結果與步驟紀錄。
    /// </summary>
    public string DiscussionPrompt { get; init; } = "說明這次流程的整體結果、停止原因、實作、驗收與需求決策；後續依使用者問題做唯讀調查，不修改檔案。";
    /// <summary>
    /// 等待期間更新執行進度的間隔，預設為一秒。
    /// </summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(1);


    // Constructors
    /// <summary>
    /// 建立主控台流程執行器，並將工作區路徑轉為絕對路徑。
    /// </summary>
    /// <param name="applicationId">啟動 App Server 時使用的應用程式識別碼。</param>
    /// <param name="workspaceRoot">工作區根目錄，執行前須已存在。</param>
    /// <param name="executablePath">Codex 執行檔路徑。省略時從 PATH 搜尋。</param>
    public ConsoleWorkflowRunner(string applicationId, string workspaceRoot, string? executablePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _applicationId = applicationId;
        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        _executablePath = executablePath;
    }


    // Methods
    /// <summary>
    /// 將一個步驟加入主流程。
    /// </summary>
    /// <param name="step">要加入的步驟。</param>
    /// <returns>目前的執行器，可繼續串接其他步驟。</returns>
    public ConsoleWorkflowRunner Add(AppServerWorkflowStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        lock (_steps)
        {
            _steps.Add(step);
        }
        return this;
    }

    /// <summary>
    /// 依列舉順序將多個步驟加入主流程。
    /// </summary>
    /// <param name="steps">要加入的步驟集合。</param>
    /// <returns>目前的執行器，可繼續串接其他步驟。</returns>
    public ConsoleWorkflowRunner AddRange(IEnumerable<AppServerWorkflowStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        foreach (var step in steps)
        {
            Add(step);
        }
        return this;
    }

    /// <summary>
    /// 執行主流程，討論結束後仍回傳主流程的結果。
    /// </summary>
    /// <param name="cancellationToken">用於取消主流程、等待輸入或後續討論的權杖。</param>
    /// <returns>主流程的執行結果，包含步驟紀錄與停止原因。</returns>
    /// <exception cref="InvalidOperationException">同一個執行器已有流程正在執行。</exception>
    /// <exception cref="OperationCanceledException">呼叫端已要求取消執行。</exception>
    public async Task<AppServerWorkflowResult> RunAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            throw new InvalidOperationException("This console workflow is already running.");
        }

        try
        {
            using var loggerFactory = CreateLoggerFactory();
            await using var client = new CodexAppServerClient(_executablePath,
                loggerFactory.CreateLogger<CodexAppServerClient>(),
                loggerFactory.CreateLogger(CodexAppServerClient.RequestLogCategory))
            {
                ApiKey = ApiKey
            };
            var reporter = CreateReporter();
            var workflow = CreateWorkflow(client, reporter);
            lock (_steps)
            {
                workflow.AddRange(_steps);
            }

            await client.StartAsync(_applicationId, cancellationToken);
            var result = await ExecuteWorkflowAsync(workflow, cancellationToken);
            if (await ShouldEnterDiscussionAsync(reporter, EnableDiscussion && !client.IsDisposed, cancellationToken))
            {
                await RunDiscussionAsync(client, result, cancellationToken);
            }
            return result;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>
    /// 建立主控台記錄設定，依 <see cref="LogRequests"/> 決定是否額外記錄完整請求。
    /// </summary>
    /// <returns>本次執行使用的記錄器工廠。</returns>
    private ILoggerFactory CreateLoggerFactory() => LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(LogLevel.Error);
        builder.AddFilter(CodexAppServerClient.RequestLogCategory, LogRequests ? LogLevel.Debug : LogLevel.None);
        builder.AddSimpleConsole(options => options.IncludeScopes = true);
    });

    /// <summary>
    /// 建立獨立的進度回報器，套用通知及歷史紀錄設定。
    /// </summary>
    /// <returns>供單一流程使用的主控台進度回報器。</returns>
    private ConsoleWorkflowProgressReporter CreateReporter() => new()
    {
        EnableNotifications = EnableNotifications,
        EnableActivityHistory = EnableActivityHistory
    };

    /// <summary>
    /// 建立工作流程，設定主控台問答及進度更新間隔。
    /// </summary>
    /// <param name="client">執行步驟的 App Server 用戶端。</param>
    /// <param name="reporter">接收此流程進度的回報器。</param>
    /// <returns>尚未加入步驟的工作流程。</returns>
    private AppServerWorkflow CreateWorkflow(IAppServerClient client, ConsoleWorkflowProgressReporter reporter)
    {
        var handler = new ConsoleWorkflowInputHandler { EnableNotifications = EnableNotifications };
        return new AppServerWorkflow(client, _workspaceRoot, handler.AnswerAsync, reporter)
        {
            ProgressInterval = ProgressInterval
        };
    }

    /// <summary>
    /// 執行指定流程，依設定顯示執行計畫與結果報告。
    /// </summary>
    /// <param name="workflow">要執行的主流程或討論流程。</param>
    /// <param name="token">用於取消流程的權杖。</param>
    /// <returns>指定流程的執行結果。</returns>
    private async Task<AppServerWorkflowResult> ExecuteWorkflowAsync(AppServerWorkflow workflow, CancellationToken token)
    {
        if (ShowPlan) new ConsoleWorkflowPlanReporter().Report(workflow);
        var result = await workflow.RunAsync(token);
        if (ShowResult) new ConsoleWorkflowResultReporter().Report(result);
        return result;
    }

    /// <summary>
    /// 處理主流程結束後的紀錄回看與討論選項。
    /// </summary>
    /// <param name="reporter">保存主流程動作紀錄的回報器。</param>
    /// <param name="canDiscuss">是否已啟用討論且用戶端仍可用。</param>
    /// <param name="token">用於取消等待輸入或回看紀錄的權杖。</param>
    /// <returns>允許討論且使用者選擇進入時回傳 <see langword="true"/>。</returns>
    private static async Task<bool> ShouldEnterDiscussionAsync(ConsoleWorkflowProgressReporter reporter,
        bool canDiscuss, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!reporter.HasActivityHistory)
        {
            if (!canDiscuss) return false;
            Console.Write("是否進入討論？[Y] 是，其他輸入或 Enter 結束：");
            string? answer = await ConsoleWorkflowInputHandler.ReadLineAsync(token);
            return string.Equals(answer?.Trim(), "Y", StringComparison.OrdinalIgnoreCase);
        }

        Console.Write(canDiscuss
            ? "[F2] 回看流程紀錄  [Y] 進入討論  [Enter] 結束："
            : "[F2] 回看流程紀錄  [Enter] 結束：");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!Console.KeyAvailable)
            {
                await Task.Delay(50, token);
                continue;
            }
            var key = Console.ReadKey(true).Key;
            if (key == ConsoleKey.F2)
            {
                reporter.ShowActivityHistory(token);
            }
            else if (key is ConsoleKey.Enter or ConsoleKey.N or ConsoleKey.Escape)
            {
                Console.WriteLine();
                return false;
            }
            else if (canDiscuss && key == ConsoleKey.Y)
            {
                Console.WriteLine("Y");
                return true;
            }
        }
    }

    /// <summary>
    /// 以主流程結果為背景，沿用同一個用戶端執行唯讀討論。
    /// </summary>
    /// <param name="client">主流程已啟動的 App Server 用戶端。</param>
    /// <param name="source">提供討論所需背景資訊的主流程結果。</param>
    /// <param name="token">用於取消討論的權杖。</param>
    /// <returns>討論流程的執行結果。</returns>
    private Task<AppServerWorkflowResult> RunDiscussionAsync(IAppServerClient client,
        AppServerWorkflowResult source, CancellationToken token)
    {
        var discussion = CreateWorkflow(client, CreateReporter())
            .Add(new AppServerDiscussionStep(WorkflowNames.Discussion, DiscussionPrompt, model: DiscussionModel)
            {
                SourceResult = source
            });
        return ExecuteWorkflowAsync(discussion, token);
    }
}
