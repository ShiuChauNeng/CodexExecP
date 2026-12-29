using CodexClient.AppServer.Workflows.ConsoleUI;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CodexClient.Security;

/// <summary>
/// @openai/codex-security 的 CLI 執行介面。
/// </summary>
public sealed class CodexSecurityRunner
{
    private static readonly TimeSpan DefaultDryRunTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultDeepScanTimeout = TimeSpan.FromHours(96);
    private static readonly TimeSpan StreamDrainTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MemoryMonitorInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProgressCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan NoProgressWarning = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan NoProgressTimeout = TimeSpan.FromMinutes(60);
    private const int StreamBufferSize = 8192;

    private readonly ILogger _logger;
    private readonly string? _executablePath;
    private readonly string _apiKey;

    // Constructors
    public CodexSecurityRunner(
        ILogger logger,
        string apiKey,
        string? executablePath = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        _logger = logger;
        _apiKey = apiKey;
        _executablePath = executablePath;
    }


    // Methods
    /// <summary>
    /// 執行 Deep Scan，可限制掃描範圍、執行時間及記憶體使用量。
    /// </summary>
    public Task<SecurityExecutionResult> ExecuteAsync(
        string workspaceRoot,
        string outputDirectory,
        string? scanDirectory = null,
        TimeSpan? executionTimeout = null,
        long? maxMemoryBytes = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync(
            workspaceRoot,
            outputDirectory,
            scanDirectory,
            dryRun: false,
            executionTimeout ?? DefaultDeepScanTimeout,
            maxMemoryBytes,
            cancellationToken);
    }

    /// <summary>
    /// 驗證掃描設定，不執行實際安全掃描。
    /// </summary>
    public Task<SecurityExecutionResult> DryRunAsync(
        string workspaceRoot,
        string outputDirectory,
        string? scanDirectory = null,
        TimeSpan? executionTimeout = null,
        long? maxMemoryBytes = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync(
            workspaceRoot,
            outputDirectory,
            scanDirectory,
            dryRun: true,
            executionTimeout ?? DefaultDryRunTimeout,
            maxMemoryBytes,
            cancellationToken);
    }

    private async Task<SecurityExecutionResult> ExecuteCoreAsync(
        string workspaceRoot,
        string outputDirectory,
        string? scanDirectory,
        bool dryRun,
        TimeSpan executionTimeout,
        long? maxMemoryBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            executionTimeout,
            TimeSpan.Zero);

        if (maxMemoryBytes.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
                maxMemoryBytes.Value);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Process tree memory monitoring requires Windows.");
        }

        workspaceRoot = Path.GetFullPath(workspaceRoot);
        outputDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(outputDirectory));

        if (!Directory.Exists(workspaceRoot))
        {
            throw new DirectoryNotFoundException(workspaceRoot);
        }

        string? relativeScanPath = null;

        if (scanDirectory is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scanDirectory);

            scanDirectory = Path.GetFullPath(
                scanDirectory,
                workspaceRoot);

            if (!Directory.Exists(scanDirectory))
            {
                throw new DirectoryNotFoundException(scanDirectory);
            }

            relativeScanPath = Path.GetRelativePath(
                workspaceRoot,
                scanDirectory);

            // 掃描目標必須位於 Repository 範圍內。
            if (Path.IsPathRooted(relativeScanPath) ||
                relativeScanPath == ".." ||
                relativeScanPath.StartsWith(
                    $"..{Path.DirectorySeparatorChar}",
                    StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Scan directory must be within the workspace.",
                    nameof(scanDirectory));
            }
        }

        // 報告與 Log 不應寫入掃描工作區。
        var relativeOutputPath = Path.GetRelativePath(
            workspaceRoot,
            outputDirectory);

        if (!Path.IsPathRooted(relativeOutputPath) &&
            relativeOutputPath != ".." &&
            !relativeOutputPath.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Output directory must be outside the workspace.",
                nameof(outputDirectory));
        }

        var logDirectory = Path.Combine(
            outputDirectory + ".logs",
            $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");

        Directory.CreateDirectory(logDirectory);

        var standardOutputPath = Path.Combine(
            logDirectory,
            "stdout.log");

        var standardErrorPath = Path.Combine(
            logDirectory,
            "stderr.log");

        var startInfo = CreateStartInfo(
            workspaceRoot,
            relativeScanPath,
            outputDirectory,
            dryRun);

        using var timeoutSource =
            new CancellationTokenSource(executionTimeout);

        using var executionSource =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutSource.Token);

        using var monitorSource =
            CancellationTokenSource.CreateLinkedTokenSource(
                executionSource.Token);

        var executionToken = executionSource.Token;
        var operation = dryRun ? "Dry Run" : "Deep Scan";

        long peakWorkingSetBytes = 0;
        long peakPrivateMemoryBytes = 0;

        _logger.LogInformation(
            "Codex Security {Operation} started. " +
            "Workspace: {Workspace}, " +
            "ScanDirectory: {ScanDirectory}, " +
            "OutputDirectory: {OutputDirectory}, " +
            "LogDirectory: {LogDirectory}, " +
            "Timeout: {Timeout}, " +
            "MaxPrivateMemoryBytes: {MaxMemoryBytes}",
            operation,
            workspaceRoot,
            scanDirectory ?? workspaceRoot,
            outputDirectory,
            logDirectory,
            executionTimeout,
            maxMemoryBytes);

        var stopwatch = Stopwatch.StartNew();

        executionToken.ThrowIfCancellationRequested();

        using var job = new SecurityProcessJob();
        using var stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var process = job.Start(startInfo, stdout, stderr);

        Task? outputTask = null;
        Task? errorTask = null;
        Task? exitTask = null;
        Task? monitorTask = null;

        // stderr 只有一個讀取端。只將進度訊號交給定時檢查，不累積訊息。
        var phases = new HashSet<string>();
        long completedReviews = 0;
        long outputTokens = 0;
        int progressChanged = 0;
        int reviewWorking = 0;

        void ObserveStatus(string message)
        {
            if (!message.Contains("Running scan:", StringComparison.Ordinal))
                return;

            var phase = Regex.Match(message, @"Running scan:\s*(\w+)");
            if (phase.Success && phases.Add(phase.Groups[1].Value))
                Interlocked.Exchange(ref progressChanged, 1);

            var reviews = Regex.Match(message, @"Reviews:\s*(\d+) completed,\s*(\d+) active");
            if (!reviews.Success)
                return;

            if (long.TryParse(reviews.Groups[1].Value, out var completed) && completed > completedReviews)
            {
                completedReviews = completed;
                Interlocked.Exchange(ref progressChanged, 1);
            }

            // 同一輪仍在產生模型輸出時，暫緩終止，但不重設實質進度警告。
            var tokens = Regex.Match(message, @"Tokens:[^|]*?\b([\d,]+) output\b");
            if (tokens.Success && long.TryParse(tokens.Groups[1].Value.Replace(",", ""), out var count)
                && count > outputTokens)
            {
                outputTokens = count;
                if (int.TryParse(reviews.Groups[2].Value, out var active) && active > 0)
                    Interlocked.Exchange(ref reviewWorking, 1);
            }
        }

        try
        {
            outputTask = WriteStreamToFileAsync(
                stdout,
                standardOutputPath,
                executionToken);

            errorTask = WriteStreamToFileAsync(
                stderr,
                standardErrorPath,
                executionToken,
                stopwatch,
                dryRun ? null : ObserveStatus);

            exitTask = process.WaitForExitAsync(executionToken);

            monitorTask = MonitorMemoryAsync(
                process.Id,
                maxMemoryBytes,
                (privateBytes, workingSetBytes) =>
                {
                    peakPrivateMemoryBytes = Math.Max(peakPrivateMemoryBytes, privateBytes);
                    peakWorkingSetBytes = Math.Max(peakWorkingSetBytes, workingSetBytes);
                    _logger.LogDebug(
                        "Codex Security memory usage: PrivateMemoryBytes={PrivateMemoryBytes}, " +
                        "WorkingSetBytes={WorkingSetBytes}, PeakPrivateMemoryBytes={PeakPrivateMemoryBytes}, " +
                        "PeakWorkingSetBytes={PeakWorkingSetBytes}",
                        privateBytes, workingSetBytes, peakPrivateMemoryBytes, peakWorkingSetBytes);
                },
                monitorSource.Token);

            // 任一工作失敗時立即進入清理流程，
            // 不必等待其他工作全部結束。
            var pendingTasks = new List<Task>
{
    outputTask,
    errorTask,
    exitTask
};

            var manifestPath = Path.Combine(
                outputDirectory,
                "scan-manifest.json");

            var findingsPath = Path.Combine(
                outputDirectory,
                "findings.json");

            var reportPath = Path.Combine(
                outputDirectory,
                "report.md");

            var checkpointPath = Path.Combine(
                outputDirectory,
                "checkpoint-head.json");

            var monitoredFiles = new[]
            {
    standardOutputPath,
    standardErrorPath,
    manifestPath,
    findingsPath,
    reportPath,
    checkpointPath
};

            var lastActivity = stopwatch.Elapsed;
            var lastProgress = lastActivity;
            var lastReviewWork = lastActivity;
            var lastWarning = TimeSpan.Zero;

            var fileStates = new Dictionary<string, (long Length, DateTime Modified)>();
            var artifactStates = new Dictionary<string, string>();

            Task progressTask = Task.Delay(
                ProgressCheckInterval,
                executionToken);

            Task? drainTask = null;

            while (pendingTasks.Count > 0)
            {
                var waitingTasks = new List<Task>(pendingTasks)
    {
        monitorTask,
        progressTask
    };

                if (drainTask is not null)
                    waitingTasks.Add(drainTask);

                var completedTask = await Task.WhenAny(waitingTasks)
                    .WaitAsync(executionToken);

                executionToken.ThrowIfCancellationRequested();

                // 記憶體監控異常。
                if (completedTask == monitorTask)
                {
                    await monitorTask;

                    throw new InvalidOperationException(
                        "記憶體監控程序非預期停止。");
                }

                // CLI 已結束，但 stdout 或 stderr 尚未關閉。
                if (completedTask == drainTask)
                {
                    _logger.LogWarning(
                        "CLI 已結束，但輸出管線超過 {Timeout} 尚未關閉。",
                        StreamDrainTimeout);

                    await job.TerminateAsync(CleanupTimeout);

                    try
                    {
                        await Task.WhenAll(pendingTasks)
                            .WaitAsync(CleanupTimeout, executionToken);
                    }
                    catch (TimeoutException)
                    {
                        throw new TimeoutException(
                            "CLI 已結束，但輸出管線無法正常關閉。");
                    }

                    break;
                }

                // 定期檢查執行狀態。
                if (completedTask == progressTask)
                {
                    await progressTask;

                    progressTask = Task.Delay(
                        ProgressCheckInterval,
                        executionToken);

                    bool hasActivity = false;
                    bool hasProgress = false;

                    foreach (var path in monitoredFiles)
                    {
                        try
                        {
                            var file = new FileInfo(path);

                            if (!file.Exists)
                                continue;

                            var currentState = (
                                Length: file.Length,
                                Modified: file.LastWriteTimeUtc);

                            if (!fileStates.TryGetValue(path, out var previousState)
                                || previousState != currentState)
                            {
                                hasActivity = true;
                                if (!dryRun && path != standardOutputPath && path != standardErrorPath
                                    && currentState.Length > 0)
                                {
                                    var state = path == manifestPath
                                        ? ReadScanStatus(path)
                                        : await GetArtifactHashAsync(path, executionToken);
                                    if (state is null)
                                        continue;

                                    if (!artifactStates.TryGetValue(path, out var previous) || previous != state)
                                    {
                                        artifactStates[path] = state;
                                        hasProgress = true;
                                    }
                                }
                                fileStates[path] = currentState;
                            }
                        }
                        catch (IOException)
                        {
                            // 檔案可能正被 CLI 寫入，下次再檢查。
                        }
                        catch (UnauthorizedAccessException)
                        {
                            // 保留執行流程。
                        }
                    }

                    var now = stopwatch.Elapsed;
                    if (hasActivity)
                        lastActivity = now;

                    if (Interlocked.Exchange(ref reviewWorking, 0) != 0)
                        lastReviewWork = now;

                    if (Interlocked.Exchange(ref progressChanged, 0) != 0 || hasProgress)
                    {
                        lastProgress = now;
                        lastWarning = TimeSpan.Zero;
                    }

                    var idleTime = now - lastProgress;
                    if (dryRun || process.HasExited || idleTime < NoProgressWarning)
                        continue;

                    bool reportExists = File.Exists(reportPath);
                    bool manifestCompleted = IsScanCompleted(manifestPath);
                    bool recentReviewWork = now - lastReviewWork < NoProgressWarning;

                    if (lastWarning == TimeSpan.Zero || now - lastWarning >= NoProgressWarning)
                    {
                        lastWarning = stopwatch.Elapsed;

                        _logger.LogWarning(
                            """
                Codex Security 長時間未偵測到掃描進度
                距上次檔案活動：{ActivityIdleTime}
                近期有進行中的 Review 產生新輸出：{RecentReviewWork}
                PID：{ProcessId}
                程序已結束：{HasExited}
                累計時間：{Elapsed}
                無進度時間：{IdleTime}
                Manifest 完成：{ManifestCompleted}
                Report 已產生：{ReportExists}
                Stdout 狀態：{OutputStatus}
                Stderr 狀態：{ErrorStatus}
                ExitTask 狀態：{ExitStatus}
                """,
                            now - lastActivity,
                            recentReviewWork,
                            process.Id,
                            process.HasExited,
                            stopwatch.Elapsed,
                            idleTime,
                            manifestCompleted,
                            reportExists,
                            outputTask.Status,
                            errorTask.Status,
                            exitTask.Status);

                        if (manifestCompleted && !reportExists)
                        {
                            _logger.LogWarning(
                                "掃描清單已標示完成，但尚未產生 report.md，等待 CLI 收尾。");
                        }
                    }

                    if (idleTime >= NoProgressTimeout && !recentReviewWork && !process.HasExited)
                    {
                        throw new TimeoutException(
                            $"CLI 已連續 {idleTime.TotalMinutes:F0} 分鐘" +
                            $"未偵測到掃描進度，距上次檔案活動 {now - lastActivity}。" +
                            $" ManifestCompleted={manifestCompleted}," +
                            $" ReportExists={reportExists}。" +
                            $" 將終止執行並保留現有檔案。");
                    }

                    continue;
                }

                // 傳遞 stdout、stderr 或程序等待發生的例外。
                await completedTask;

                pendingTasks.Remove(completedTask);

                if (completedTask == exitTask)
                {
                    _logger.LogInformation(
                        "CLI 主程序已結束。ExitCode={ExitCode}，Elapsed={Elapsed}",
                        process.ExitCode,
                        stopwatch.Elapsed);

                    if (pendingTasks.Count > 0)
                    {
                        drainTask = Task.Delay(
                            StreamDrainTimeout,
                            executionToken);
                    }
                }
                else if (completedTask == outputTask)
                {
                    _logger.LogInformation("Stdout 管線已關閉。");
                }
                else if (completedTask == errorTask)
                {
                    _logger.LogInformation("Stderr 管線已關閉。");
                }
            }

            monitorSource.Cancel();
            await job.TerminateAsync(CleanupTimeout);

            try
            {
                await monitorTask.WaitAsync(executionToken);
            }
            catch (OperationCanceledException)
                when (monitorSource.IsCancellationRequested &&
                      !executionToken.IsCancellationRequested)
            {
                // 掃描正常完成，停止記憶體監控。
            }

            executionToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException exception)
        {
            executionSource.Cancel();
            monitorSource.Cancel();

            await CleanupProcessAsync(
                job,
                process,
                exception,
                outputTask,
                errorTask,
                exitTask,
                monitorTask);

            stopwatch.Stop();

            // 同時發生取消與逾時時，優先視為使用者取消。
            if (cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Codex Security {Operation} cancelled.",
                    operation);

                cancellationToken.ThrowIfCancellationRequested();
            }

            if (timeoutSource.IsCancellationRequested)
            {
                _logger.LogError(
                    "Codex Security {Operation} timed out. " +
                    "Timeout: {Timeout}",
                    operation,
                    executionTimeout);

                throw new TimeoutException(
                    $"Codex Security {operation} exceeded " +
                    $"the execution timeout of {executionTimeout}.");
            }

            throw;
        }
        catch (Exception exception)
        {
            executionSource.Cancel();
            monitorSource.Cancel();

            await CleanupProcessAsync(
                job,
                process,
                exception,
                outputTask,
                errorTask,
                exitTask,
                monitorTask);

            _logger.LogError(
                exception,
                "Codex Security {Operation} execution failed.",
                operation);

            throw;
        }

        stopwatch.Stop();

        var exitCode = process.ExitCode;

        if (!dryRun && exitCode == 0)
        {
            var finalManifestPath = Path.Combine(
                outputDirectory,
                "scan-manifest.json");

            var finalFindingsPath = Path.Combine(
                outputDirectory,
                "findings.json");

            var finalReportPath = Path.Combine(
                outputDirectory,
                "report.md");

            var errors = new List<string>();

            if (!IsScanCompleted(finalManifestPath))
            {
                errors.Add(
                    "scan-manifest.json 未完成或無法解析");
            }

            if (!File.Exists(finalFindingsPath) ||
                new FileInfo(finalFindingsPath).Length == 0)
            {
                errors.Add(
                    "findings.json 不存在或內容為空");
            }

            if (!File.Exists(finalReportPath) ||
                new FileInfo(finalReportPath).Length == 0)
            {
                errors.Add(
                    "report.md 不存在或內容為空");
            }

            if (errors.Count > 0)
            {
                throw new InvalidOperationException(
                    "CLI 已結束，但掃描產物不完整：" +
                    Environment.NewLine +
                    string.Join(Environment.NewLine, errors));
            }

            _logger.LogInformation(
                "掃描產物檢查完成。Report={ReportPath}",
                finalReportPath);
        }

        if (exitCode == 0)
        {
            _logger.LogInformation(
                "Codex Security {Operation} completed. " +
                "Duration: {Duration}, " +
                "PeakWorkingSetBytes: {PeakWorkingSetBytes}, PeakPrivateMemoryBytes: {PeakPrivateMemoryBytes}",
                operation,
                stopwatch.Elapsed,
                peakWorkingSetBytes, peakPrivateMemoryBytes);
        }
        else
        {
            _logger.LogError(
                "Codex Security {Operation} failed. " +
                "ExitCode: {ExitCode}, " +
                "PeakWorkingSetBytes: {PeakWorkingSetBytes}, PeakPrivateMemoryBytes: {PeakPrivateMemoryBytes}",
                operation,
                exitCode,
                peakWorkingSetBytes, peakPrivateMemoryBytes);
        }

        return new SecurityExecutionResult(
            exitCode,
            standardOutputPath,
            standardErrorPath,
            stopwatch.Elapsed,
            outputDirectory,
            peakWorkingSetBytes)
        {
            PeakPrivateMemoryBytes = peakPrivateMemoryBytes
        };
    }

    /// <summary>
    /// 使用固定容量的 Buffer 持續將輸出寫入檔案。
    /// </summary>
    private static async Task WriteStreamToFileAsync(
        Stream source,
        string filePath,
        CancellationToken cancellationToken,
        Stopwatch? elapsed = null,
        Action<string>? observeStatus = null)
    {
        await using var destination = new FileStream(
            filePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: StreamBufferSize,
            useAsync: true);

        if (elapsed is null)
        {
            await source.CopyToAsync(destination, StreamBufferSize, cancellationToken);
        }
        else
            await ShowProgressAsync(source, destination, elapsed, cancellationToken, observeStatus);

        await destination.FlushAsync(cancellationToken);
    }

    private static async Task ShowProgressAsync(
        Stream source,
        Stream destination,
        Stopwatch elapsed,
        CancellationToken cancellationToken,
        Action<string>? observeStatus)
    {
        var key = new object();
        var stepStart = TimeSpan.Zero;
        var buffer = new byte[StreamBufferSize];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        var line = new StringBuilder();

        void ShowMessage()
        {
            var message = line.ToString();
            line.Clear();
            if (string.IsNullOrWhiteSpace(message))
                return;

            observeStatus?.Invoke(message);
            ConsoleWorkflowOutput.WriteLine(message);
            stepStart = elapsed.Elapsed;
        }

        void ShowWaiting()
        {
            var total = elapsed.Elapsed;
            var step = ConsoleTextFormatter.FormatDuration(total - stepStart);
            ConsoleWorkflowOutput.WriteProgressLine(key,
                $"等待回應中（本步驟{step}，累計{ConsoleTextFormatter.FormatDuration(total)}）",
                ConsoleColor.DarkGray);
        }

        // 重新導向時無法覆寫同一行，降低等待提示的輸出頻率。
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Console.IsOutputRedirected ? 60 : 1));
        var tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
        try
        {
            ShowWaiting();
            while (true)
            {
                var read = source.ReadAsync(buffer, cancellationToken).AsTask();
                while (await Task.WhenAny(read, tick) == tick)
                {
                    await tick;
                    ShowWaiting();
                    tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                }

                // 原樣保存 stderr，只在顯示時解碼，避免截斷跨區塊的中文字。
                int count = await read;
                if (count > 0)
                {
                    await destination.WriteAsync(
                        buffer.AsMemory(0, count),
                        cancellationToken);

                    await destination.FlushAsync(cancellationToken);
                }

                int length = decoder.GetChars(buffer, 0, count, chars, 0, flush: count == 0);
                for (int i = 0; i < length; i++)
                {
                    if (chars[i] is '\r' or '\n')
                    {
                        ShowMessage();
                        continue;
                    }

                    line.Append(chars[i]);
                    if (line.Length >= StreamBufferSize && !char.IsHighSurrogate(chars[i]))
                        ShowMessage();
                }

                if (count == 0)
                {
                    ShowMessage();
                    break;
                }
            }
        }
        finally
        {
            ConsoleWorkflowOutput.Write(string.Empty);
        }
    }

    /// <summary>
    /// 定期監控整個 Process Tree 的記憶體使用量。
    /// </summary>
    private async Task MonitorMemoryAsync(
        int rootProcessId,
        long? maxMemoryBytes,
        Action<long, long> onMemorySampled,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (privateBytes, workingSetBytes) = ProcessTreeMemoryMonitor.GetMemoryBytes(rootProcessId);
            onMemorySampled(privateBytes, workingSetBytes);

            if (maxMemoryBytes.HasValue &&
                privateBytes > maxMemoryBytes.Value)
            {
                throw new SecurityMemoryLimitExceededException(
                    privateBytes,
                    maxMemoryBytes.Value);
            }

            await Task.Delay(
                MemoryMonitorInterval,
                cancellationToken);
        }
    }

    /// <summary>
    /// 嘗試終止 Process Tree，並限制資源清理等待時間。
    /// </summary>
    private async Task CleanupProcessAsync(
        SecurityProcessJob job,
        Process process,
        Exception originalException,
        params Task?[] pendingTasks)
    {
        var cleanupTask = Task.Run(async () =>
        {
            try
            {
                await job.TerminateAsync(CleanupTimeout);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Unable to terminate Codex Security process tree.");
            }

            var tasks = pendingTasks
                .OfType<Task>()
                .ToList();

            tasks.Add(process.WaitForExitAsync());

            // 取消的工作不算清理失敗。逐一檢查所有錯誤，避免原始例外掩蓋其他失敗。
            var completion = Task.WhenAll(tasks);
            await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (completion.Exception is { } failures)
            {
                foreach (var failure in failures.InnerExceptions)
                {
                    if (!ReferenceEquals(failure, originalException))
                        _logger.LogWarning(failure, "Codex Security process cleanup failed.");
                }
            }
        });

        try
        {
            await cleanupTask.WaitAsync(CleanupTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning(
                "Codex Security process cleanup timed out " +
                "after {Timeout}. Child processes may still be running.",
                CleanupTimeout);

            _ = cleanupTask.ContinueWith(
                task =>
                {
                    _logger.LogWarning(
                        task.Exception,
                        "Codex Security deferred cleanup failed.");
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted |
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Codex Security process cleanup failed.");
        }
    }

    private ProcessStartInfo CreateStartInfo(
        string workspaceRoot,
        string? relativeScanPath,
        string outputDirectory,
        bool dryRun)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = workspaceRoot
        };

        startInfo.Environment["OPENAI_API_KEY"] = _apiKey;
        if (!string.IsNullOrWhiteSpace(_executablePath))
        {
            startInfo.FileName = Path.GetFullPath(_executablePath);
            var extension = Path.GetExtension(startInfo.FileName);
            if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    "Executable path must point to a native executable.");
            }
        }
        else
        {
            startInfo.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");

            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("npx.cmd");
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add("@openai/codex-security");
        }

        startInfo.ArgumentList.Add("scan");
        startInfo.ArgumentList.Add(".");
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Security", "deep.yaml"));

        if (relativeScanPath is not null)
        {
            startInfo.ArgumentList.Add("--path");
            startInfo.ArgumentList.Add(relativeScanPath.Replace('\\', '/'));
        }

        startInfo.ArgumentList.Add("--headless");
        startInfo.ArgumentList.Add("--json");
        startInfo.ArgumentList.Add("--output-dir");
        startInfo.ArgumentList.Add(outputDirectory);

        if (dryRun)
        {
            startInfo.ArgumentList.Add("--dry-run");
        }

        return startInfo;
    }


    private static async Task<string> GetArtifactHashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, StreamBufferSize, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
    }

    private static bool IsScanCompleted(string manifestPath) =>
        string.Equals(ReadScanStatus(manifestPath), "completed", StringComparison.OrdinalIgnoreCase);

    private static string? ReadScanStatus(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            return null;

        try
        {
            using var stream = new FileStream(
                manifestPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            using var document =
                System.Text.Json.JsonDocument.Parse(stream);

            var root = document.RootElement;

            return root.ValueKind == System.Text.Json.JsonValueKind.Object
                && root.TryGetProperty("scan", out var scan)
                && scan.ValueKind ==
                    System.Text.Json.JsonValueKind.Object
                && scan.TryGetProperty("status", out var status)
                && status.ValueKind ==
                    System.Text.Json.JsonValueKind.String
                ? status.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
