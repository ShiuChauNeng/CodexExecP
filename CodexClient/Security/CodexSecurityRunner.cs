using CodexClient.AppServer.Workflows.ConsoleUI;
using CodexClient.Models;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text;

namespace CodexClient.Security;

/// <summary>
/// @openai/codex-security 的 CLI 執行介面。
/// </summary>
public sealed class CodexSecurityRunner
{
    private static readonly TimeSpan DefaultDryRunTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultDeepScanTimeout = TimeSpan.FromHours(96);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MemoryMonitorInterval = TimeSpan.FromSeconds(2);

    private const int StreamBufferSize = 8192;

    private readonly ILogger _logger;
    private readonly string? _executablePath;
    private readonly string _apiKey;


    /// <summary>模型 ID，可使用 <see cref="CodexModels"/> 的常數。</summary>
    public string? Model { get; init; }

    /// <summary>推理強度，未指定時使用 CLI 預設值。</summary>
    public CodexReasoningEffort? ReasoningEffort { get; init; }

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

        using var process = new Process
        {
            StartInfo = startInfo
        };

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

        long peakMemoryBytes = 0;

        _logger.LogInformation(
            "Codex Security {Operation} started. " +
            "Workspace: {Workspace}, " +
            "ScanDirectory: {ScanDirectory}, " +
            "OutputDirectory: {OutputDirectory}, " +
            "LogDirectory: {LogDirectory}, " +
            "Timeout: {Timeout}, " +
            "MaxMemoryBytes: {MaxMemoryBytes}",
            operation,
            workspaceRoot,
            scanDirectory ?? workspaceRoot,
            outputDirectory,
            logDirectory,
            executionTimeout,
            maxMemoryBytes);

        var stopwatch = Stopwatch.StartNew();

        executionToken.ThrowIfCancellationRequested();

        if (!process.Start())
        {
            throw new InvalidOperationException(
                "Unable to start Codex Security CLI.");
        }

        Task? outputTask = null;
        Task? errorTask = null;
        Task? exitTask = null;
        Task? monitorTask = null;

        try
        {
            process.StandardInput.Close();

            outputTask = WriteStreamToFileAsync(
                process.StandardOutput.BaseStream,
                standardOutputPath,
                executionToken);

            errorTask = WriteStreamToFileAsync(
                process.StandardError.BaseStream,
                standardErrorPath,
                executionToken,
                stopwatch);

            exitTask = process.WaitForExitAsync(executionToken);

            monitorTask = MonitorMemoryAsync(
                process.Id,
                maxMemoryBytes,
                memoryBytes =>
                {
                    if (memoryBytes > Interlocked.Read(ref peakMemoryBytes))
                    {
                        Interlocked.Exchange(
                            ref peakMemoryBytes,
                            memoryBytes);
                    }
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

            while (pendingTasks.Count > 0)
            {
                var completedTask = await Task.WhenAny(
                        pendingTasks.Append(monitorTask))
                    .WaitAsync(executionToken);

                await completedTask;

                if (completedTask == monitorTask)
                {
                    throw new InvalidOperationException(
                        "Memory monitor stopped unexpectedly.");
                }

                pendingTasks.Remove(completedTask);
            }

            monitorSource.Cancel();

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
        catch (OperationCanceledException)
        {
            executionSource.Cancel();
            monitorSource.Cancel();

            await CleanupProcessAsync(
                process,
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
                process,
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

        if (exitCode == 0)
        {
            _logger.LogInformation(
                "Codex Security {Operation} completed. " +
                "Duration: {Duration}, " +
                "PeakMemoryBytes: {PeakMemoryBytes}",
                operation,
                stopwatch.Elapsed,
                peakMemoryBytes);
        }
        else
        {
            _logger.LogError(
                "Codex Security {Operation} failed. " +
                "ExitCode: {ExitCode}, " +
                "PeakMemoryBytes: {PeakMemoryBytes}",
                operation,
                exitCode,
                peakMemoryBytes);
        }

        return new SecurityExecutionResult(
            exitCode,
            standardOutputPath,
            standardErrorPath,
            stopwatch.Elapsed,
            outputDirectory,
            peakMemoryBytes);
    }

    /// <summary>
    /// 使用固定容量的 Buffer 持續將輸出寫入檔案。
    /// </summary>
    private static async Task WriteStreamToFileAsync(
        Stream source,
        string filePath,
        CancellationToken cancellationToken,
        Stopwatch? elapsed = null)
    {
        await using var destination = new FileStream(
            filePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: StreamBufferSize,
            useAsync: true);

        if (elapsed is null)
            await source.CopyToAsync(destination, StreamBufferSize, cancellationToken);
        else
            await ShowProgressAsync(source, destination, elapsed, cancellationToken);

        await destination.FlushAsync(cancellationToken);
    }

    private static async Task ShowProgressAsync(
        Stream source,
        Stream destination,
        Stopwatch elapsed,
        CancellationToken cancellationToken)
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
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);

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
        Action<long> onMemorySampled,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var memoryBytes =
                ProcessTreeMemoryMonitor.GetWorkingSetBytes(
                    rootProcessId);

            onMemorySampled(memoryBytes);

            _logger.LogDebug(
                "Codex Security memory usage: {MemoryMB:F2} MB",
                memoryBytes / 1024d / 1024d);

            if (maxMemoryBytes.HasValue &&
                memoryBytes > maxMemoryBytes.Value)
            {
                throw new SecurityMemoryLimitExceededException(
                    memoryBytes,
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
        Process process,
        params Task?[] pendingTasks)
    {
        var cleanupTask = Task.Run(async () =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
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

            try
            {
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
                // 取消後的串流及監控工作可能正常拋出取消例外。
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
            WorkingDirectory = workspaceRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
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
        startInfo.ArgumentList.Add("--auth");
        startInfo.ArgumentList.Add("api-key");

        if (relativeScanPath is not null)
        {
            startInfo.ArgumentList.Add("--path");
            startInfo.ArgumentList.Add(relativeScanPath.Replace('\\', '/'));
        }

        if (Model is not null)
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(Model);
        }

        if (ReasoningEffort is { } effort)
        {
            startInfo.ArgumentList.Add("--effort");
            startInfo.ArgumentList.Add(CodexOptionMapper.ToValue(effort));
        }

        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add("deep");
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
}
