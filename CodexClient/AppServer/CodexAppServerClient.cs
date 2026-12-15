
using CodexClient.AppServer.Internal;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodexClient.AppServer;

public sealed class CodexAppServerClient : IAsyncDisposable, IAppServerClient
{
    /// <summary>
    /// 完整 turn/start 請求的建議 Log 分類；只有額外提供 requestLogger 並啟用 Debug 時才會輸出。
    /// </summary>
    public const string RequestLogCategory = "CodexClient.AppServer.Requests";

    // Fields
    internal event Action<JsonElement, bool>? ItemActivity;
    private readonly AppServerConnection _connection;
    private readonly ILogger _logger;
    private readonly ILogger _requestLogger;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private AppServerTurnDiagnostics? _lastTurnDiagnostics;

    /// <summary>
    /// 最近一次 turn 的診斷快照，失敗或取消後仍可讀取。
    /// </summary>
    public AppServerTurnDiagnostics? LastTurnDiagnostics
    {
        get => Volatile.Read(ref _lastTurnDiagnostics);
        private set => Volatile.Write(ref _lastTurnDiagnostics, value);
    }

    /// <summary>
    /// 連線層級 stderr 尾端，最多保留 16384 個字元及截斷提示。
    /// </summary>
    public string StandardError => _connection.StandardError;

    private bool _initialized;
    private int _disposed;

    /// <summary>
    /// 用戶端是否已開始釋放，無法再啟動新回合。
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// OpenAI API Key。留空時沿用 Codex 既有的登入方式。
    /// </summary>
    public string? ApiKey { get; init; }

    internal TimeSpan? MissingIdTimeout { get; init; }


    // Constructors
    /// <summary>
    /// 建立 App Server 用戶端及其底層連線。
    /// </summary>
    /// <param name="executablePath">選填的 Codex 執行檔路徑。</param>
    /// <param name="logger">一般啟動、執行與釋放紀錄的記錄器。</param>
    /// <param name="requestLogger">選填的完整請求記錄器；未提供時不輸出請求內容。</param>
    public CodexAppServerClient(string? executablePath = null, ILogger<CodexAppServerClient>? logger = null, ILogger? requestLogger = null)
    {
        _logger = logger ?? NullLogger<CodexAppServerClient>.Instance;
        _requestLogger = requestLogger ?? NullLogger.Instance;
        _connection = new AppServerConnection(executablePath, _logger);
    }


    // Methods
    /// <summary>
    /// 啟動 App Server 並完成初始化交握。
    /// </summary>
    /// <param name="applicationName">要提供給 App Server 的應用程式名稱。</param>
    /// <param name="cancellationToken">用於取消啟動作業的權杖。</param>
    /// <returns>表示啟動作業的非同步工作。</returns>
    public async Task StartAsync(string applicationName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        if (_initialized)
        {
            throw new InvalidOperationException("App Server has already been initialized.");
        }

        try
        {
            _logger.LogInformation("Codex App Server starting. ApplicationName: {ApplicationName}", applicationName);
            string? apiKey = ApiKey?.Trim();
            await _connection.StartAsync(cancellationToken, useApiKey: !string.IsNullOrEmpty(apiKey));
            _logger.LogInformation("Codex App Server initializing");
            await _connection.SendRequestAsync("initialize",
                new
                {
                    clientInfo = new
                    {
                        name = applicationName,
                        title = applicationName,
                        version = "1.0.0"
                    }
                },
                cancellationToken);

            await _connection.SendNotificationAsync("initialized", cancellationToken);
            if (!string.IsNullOrEmpty(apiKey))
            {
                try
                {
                    await _connection.SendRequestAsync("account/login/start",
                        new { type = "apiKey", apiKey }, cancellationToken);
                }
                catch (InvalidOperationException)
                {
                    // 避免伺服器回傳的錯誤內容將金鑰帶入紀錄。
                    throw new InvalidOperationException("Codex API Key 登入失敗，請檢查金鑰與帳戶設定。");
                }
            }

            _initialized = true;
            _logger.LogInformation("Codex App Server started");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Codex App Server startup cancelled");
            await DisposeAsync();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Codex App Server startup failed");
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 在指定工作區建立新的 App Server thread。
    /// </summary>
    /// <param name="workspaceRoot">thread 使用的工作區根目錄。</param>
    /// <param name="cancellationToken">用於取消建立作業的權杖。</param>
    /// <returns>新建立的 thread 識別碼。</returns>
    public async Task<string> StartThreadAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        if (!Directory.Exists(workspaceRoot))
        {
            throw new DirectoryNotFoundException(workspaceRoot);
        }

        _logger.LogInformation("Codex thread starting. WorkspaceRoot: {WorkspaceRoot}", workspaceRoot);
        JsonElement result = await _connection.SendRequestAsync("thread/start",
            new
            {
                cwd = Path.GetFullPath(workspaceRoot),
                approvalPolicy = "never",
                sandbox = "read-only"
            },
            cancellationToken);

        string threadId = result.GetProperty("thread").GetProperty("id").GetString() ?? throw new JsonException("Thread ID is missing.");
        _logger.LogInformation("Codex thread started: {SessionId}", threadId);
        return threadId;
    }

    /// <summary>
    /// 確認 Client 已完成 App Server 初始化。
    /// </summary>
    private void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!_initialized)
        {
            throw new InvalidOperationException("App Server has not been initialized.");
        }
    }

    /// <summary>
    /// 在指定 thread 執行一個 turn。
    /// </summary>
    /// <param name="threadId">目標 thread 識別碼。</param>
    /// <param name="prompt">要傳送給模型的提示文字。</param>
    /// <param name="outputSchema">選用的結構化輸出描述。</param>
    /// <param name="options">App Server 執行選項。</param>
    /// <param name="cancellationToken">用於取消 turn 的權杖。</param>
    /// <returns>非同步回傳 turn 執行結果。</returns>
    public async Task<TurnResult> RunTurnAsync(
        string threadId,
        string prompt,
        JsonElement? outputSchema = null,
        AppServerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        options ??= new();
        Dictionary<string, object?> parameters = options.CreateParameters(threadId, prompt, outputSchema);

        await _turnLock.WaitAsync(cancellationToken);
        using var logScope = _logger.BeginScope("ThreadId: {ThreadId}", threadId);
        using var collector = new AppServerTurnCollector(threadId, _logger, () => StandardError,
            diagnostics => LastTurnDiagnostics = diagnostics, MissingIdTimeout)
        {
            ItemActivity = ItemActivity
        };
        LastTurnDiagnostics = null;
        try
        {
            _logger.LogInformation("Codex turn starting");
            // 必須在送出 turn/start 前訂閱，避免漏接快速完成的 Turn。
            _connection.NotificationReceived += collector.HandleNotification;

            try
            {
                LogTurnRequest(threadId, prompt, parameters);
                JsonElement result = await _connection.SendRequestAsync("turn/start", parameters, cancellationToken);
                string turnId = result.GetProperty("turn").GetProperty("id").GetString() ?? throw new JsonException("Turn ID is missing.");
                _logger.LogInformation("Codex turn started. TurnId: {TurnId}", turnId);

                collector.SetTurnId(turnId);
                // 同時等待 Turn 完成或底層連線終止。
                Task finished = await Task.WhenAny(collector.Completion, _connection.Completion).WaitAsync(cancellationToken);
                if (finished == _connection.Completion)
                {
                    await _connection.Completion;
                    throw new EndOfStreamException("Connection closed before Turn completed.");
                }

                JsonElement completed = await collector.Completion.WaitAsync(cancellationToken);
                string completedTurnId = completed.GetProperty("id").GetString() ?? throw new JsonException("Completed Turn ID is missing.");
                if (completedTurnId != turnId)
                {
                    throw new InvalidOperationException("Completed Turn ID does not match the started Turn.");
                }

                string status = completed.GetProperty("status").GetString() ?? throw new JsonException("Turn status is missing.");
                if (status == "failed")
                {
                    _logger.LogError("Codex turn failed. TurnId: {TurnId}, Error: {Error}", turnId,
                        completed.TryGetProperty("error", out var turnError) ? turnError.ToString() : null);
                }
                else
                {
                    _logger.LogInformation("Codex turn finished. TurnId: {TurnId}, Status: {Status}", turnId, status);
                }
                return new TurnResult(
                    threadId,
                    turnId,
                    status,
                    collector.Response)
                {
                    Diagnostics = collector.Snapshot(),
                    Error = completed.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
                        ? error.ToString()
                        : null
                };
            }
            finally
            {
                _connection.NotificationReceived -= collector.HandleNotification;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Codex execution interrupted. Reason: {Reason}, TurnId: {TurnId}", "Cancelled", collector.TurnId);
            // 第一版不支援中斷後繼續重用相同連線。
            // 直接關閉 Process，避免背景 Turn 繼續執行。
            await DisposeAsync();
            throw;
        }
        catch (TimeoutException ex) when (collector.Completion.Exception?.InnerException == ex)
        {
            _logger.LogError(ex, "Codex turn completion timed out. TurnId: {TurnId}", collector.TurnId);
            await DisposeAsync();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Codex execution failed. TurnId: {TurnId}", collector.TurnId);
            throw;
        }
        finally
        {
            LastTurnDiagnostics = collector.Snapshot();
            _turnLock.Release();
        }
    }

    /// <summary>
    /// 僅在專用記錄器啟用 Debug 時，分別輸出原始 Prompt 與不含 input 的請求參數。
    /// 顯示用參數另行建立，不改動實際請求。
    /// </summary>
    private void LogTurnRequest(string threadId, string prompt, Dictionary<string, object?> parameters)
    {
        if (!_requestLogger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var settings = parameters.Where(pair => pair.Key != "input").ToDictionary(pair => pair.Key, pair => pair.Value);
        string request = JsonSerializer.Serialize(new { method = "turn/start", @params = settings }, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
        });
        _requestLogger.LogDebug("Codex App Server request. ThreadId: {ThreadId}{NewLine}Prompt:{NewLine}{Prompt}{NewLine}Parameters (excluding input):{NewLine}{Request}",
            threadId, Environment.NewLine, Environment.NewLine, prompt, Environment.NewLine, Environment.NewLine, request);
    }

    /// <summary>
    /// 非同步釋放 App Server Client 使用的資源。
    /// </summary>
    /// <returns>表示釋放作業的非同步值工作。</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _connection.DisposeAsync();
    }


}
