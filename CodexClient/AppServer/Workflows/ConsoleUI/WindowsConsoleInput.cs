using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace CodexClient.AppServer.Workflows.ConsoleUI;

/// <summary>
/// 保留 Windows 原生整行編輯，在取消時只中斷本次讀取所在的專用執行緒。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsConsoleInput
{
    private static readonly object InputLock = new();
    private static Task<string?>? _activeRead;
    private static CancellationToken _activeToken;
    private static readonly TimeSpan CancellationGracePeriod = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 使用專用執行緒，避免取消時誤中斷執行緒集區的其他工作。
    /// </summary>
    internal static async Task<string?> ReadLineAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<string?>? cancelling;
        lock (InputLock)
        {
            cancelling = _activeToken.IsCancellationRequested ? _activeRead : null;
        }
        if (cancelling is { IsCompleted: false })
        {
            // Workflow 可能比原生讀取更早返回。只等待已取消的輸入，不接收其結果。
            await Task.WhenAny(cancelling, Task.Delay(CancellationGracePeriod, token));
            token.ThrowIfCancellationRequested();
        }

        Task<string?> read;
        lock (InputLock)
        {
            if (_activeRead is { IsCompleted: false })
            {
                throw new IOException("上一次主控台輸入仍在等待，請按 Enter 結束該次輸入。");
            }
            read = Task.Factory.StartNew(() => ReadLine(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _activeRead = read;
            _activeToken = token;
        }

        try
        {
            return await read.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 正常取消時等待原生讀取退出，讓下一題能立即使用主控台。
            await Task.WhenAny(read, Task.Delay(CancellationGracePeriod));
            throw;
        }
    }

    /// <summary>
    /// 取消後重試中斷，涵蓋檢查權杖與進入同步讀取之間的時間差。
    /// </summary>
    private static string? ReadLine(CancellationToken token)
    {
        const uint threadTerminate = 0x0001;
        using var thread = OpenThread(threadTerminate, false, GetCurrentThreadId());
        if (thread.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        using var retry = new Timer(_ => CancelRead(thread), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            using var registration = token.Register(() => retry.Change(0, Timeout.Infinite));
            token.ThrowIfCancellationRequested();
            string? line = Console.In.ReadLine();
            token.ThrowIfCancellationRequested();
            return line;
        }
        catch (IOException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            // 等待已排程的中斷回呼結束後才能關閉執行緒控制代碼。
            retry.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// 僅在讀取尚未進入同步 I/O 時短暫重試，成功或其他錯誤立即停止。
    /// </summary>
    private static void CancelRead(SafeFileHandle thread)
    {
        CancelPendingRead(() => CancelSynchronousIo(thread) ? 0 : Marshal.GetLastWin32Error());
    }

    /// <summary>
    /// 限制取消嘗試次數，避免背景工作永久輪詢。
    /// </summary>
    internal static void CancelPendingRead(Func<int> cancel)
    {
        const int errorNotFound = 1168;
        for (int attempt = 1; attempt <= 10; attempt++)
        {
            if (cancel() != errorNotFound || attempt == 10)
            {
                return;
            }
            Thread.Sleep(25);
        }
    }

    /// <summary>
    /// 取得目前 Windows 執行緒識別碼。
    /// </summary>
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>
    /// 開啟可中斷同步 I/O 的執行緒控制代碼。
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenThread(uint access, bool inheritHandle, uint threadId);

    /// <summary>
    /// 要求 Windows 取消指定執行緒尚未完成的同步 I/O。
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelSynchronousIo(SafeFileHandle thread);
}
