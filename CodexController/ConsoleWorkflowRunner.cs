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

    public bool EnableDiscussion { get; init; } = true;
    public bool EnableNotifications { get; init; } = true;
    public bool EnableActivityHistory { get; init; } = true;
    public bool ShowPlan { get; init; } = true;
    public bool ShowResult { get; init; } = true;

    /// <summary>
    /// 啟用時會輸出完整請求，包含提示文字。
    /// </summary>
    public bool LogRequests { get; init; }
    public string? DiscussionModel { get; init; }
    public string DiscussionPrompt { get; init; } = "說明這次流程的整體結果、停止原因、實作、驗收與需求決策；後續依使用者問題做唯讀調查，不修改檔案。";
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromSeconds(1);


    // Constructors
    public ConsoleWorkflowRunner(string applicationId, string workspaceRoot, string? executablePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _applicationId = applicationId;
        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        _executablePath = executablePath;
    }


    // Methods
    public ConsoleWorkflowRunner Add(AppServerWorkflowStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        lock (_steps)
        {
            _steps.Add(step);
        }
        return this;
    }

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
                loggerFactory.CreateLogger(CodexAppServerClient.RequestLogCategory));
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

    private ILoggerFactory CreateLoggerFactory() => LoggerFactory.Create(builder =>
    {
        builder.SetMinimumLevel(LogLevel.Error);
        builder.AddFilter(CodexAppServerClient.RequestLogCategory, LogRequests ? LogLevel.Debug : LogLevel.None);
        builder.AddSimpleConsole(options => options.IncludeScopes = true);
    });

    private ConsoleWorkflowProgressReporter CreateReporter() => new()
    {
        EnableNotifications = EnableNotifications,
        EnableActivityHistory = EnableActivityHistory
    };

    private AppServerWorkflow CreateWorkflow(IAppServerClient client, ConsoleWorkflowProgressReporter reporter)
    {
        var handler = new ConsoleWorkflowInputHandler { EnableNotifications = EnableNotifications };
        return new AppServerWorkflow(client, _workspaceRoot, handler.AnswerAsync, reporter)
        {
            ProgressInterval = ProgressInterval
        };
    }

    private async Task<AppServerWorkflowResult> ExecuteWorkflowAsync(AppServerWorkflow workflow, CancellationToken token)
    {
        if (ShowPlan) new ConsoleWorkflowPlanReporter().Report(workflow);
        var result = await workflow.RunAsync(token);
        if (ShowResult) new ConsoleWorkflowResultReporter().Report(result);
        return result;
    }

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
