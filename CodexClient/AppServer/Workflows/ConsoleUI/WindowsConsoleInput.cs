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
    /// <summary>
    /// 使用專用執行緒，避免取消時誤中斷執行緒集區的其他工作。
    /// </summary>
    internal static Task<string?> ReadLineAsync(CancellationToken token)
        => Task.Factory.StartNew(() => ReadLine(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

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
        using var retry = new Timer(_ => CancelSynchronousIo(thread), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            using var registration = token.Register(() => retry.Change(0, 25));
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
    [DllImport("kernel32.dll")]
    private static extern bool CancelSynchronousIo(SafeFileHandle thread);
}
