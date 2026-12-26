using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexClient.Security;

/// <summary>在 Windows 建立程序時即納入專屬 Job，避免遺漏提早啟動的子程序。</summary>
internal sealed class SecurityProcessJob : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;
    private const int BasicAccountingInformation = 1;
    private const int HandleList = 0x20002;
    private const int JobList = 0x2000D;
    private const uint CreateSuspended = 4;
    private const uint UnicodeEnvironment = 0x400;
    private const uint ExtendedStartupInfo = 0x80000;
    private const uint CreateNoWindow = 0x08000000;
    private const int UseStdHandles = 0x100;

    private readonly SafeFileHandle _job = CreateJobObjectW(0, null);

    public SecurityProcessJob()
    {
        if (_job.IsInvalid)
            throw new Win32Exception();

        var limits = new JobLimits { Flags = KillOnJobClose };
        if (!SetInformationJobObject(_job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<JobLimits>()))
        {
            var error = new Win32Exception();
            Dispose();
            throw error;
        }
    }

    public Process Start(ProcessStartInfo info, AnonymousPipeServerStream stdout, AnonymousPipeServerStream stderr)
    {
        using var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var startup = new StartupInfoEx
        {
            Size = Marshal.SizeOf<StartupInfoEx>(),
            Flags = UseStdHandles,
            Input = stdin.ClientSafePipeHandle.DangerousGetHandle(),
            Output = stdout.ClientSafePipeHandle.DangerousGetHandle(),
            Error = stderr.ClientSafePipeHandle.DangerousGetHandle()
        };

        var command = new StringBuilder(Quote(info.FileName));
        foreach (var arg in info.ArgumentList)
            command.Append(' ').Append(Quote(arg));
        var environment = string.Join('\0', info.Environment
            .Where(pair => pair.Value != null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";

        // 屬性值必須保留到 DeleteProcThreadAttributeList，僅繼承三個標準管線。
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        var storage = Marshal.AllocHGlobal(checked((int)size + 4 * IntPtr.Size));
        try
        {
            if (!InitializeProcThreadAttributeList(storage, 2, 0, ref size))
                throw new Win32Exception();
            startup.Attributes = storage;
            var handles = storage + (int)size;
            Marshal.Copy(new[] { startup.Input, startup.Output, startup.Error, _job.DangerousGetHandle() },
                0, handles, 4);
            if (!UpdateProcThreadAttribute(storage, 0, HandleList, handles, 3 * IntPtr.Size, 0, 0) ||
                !UpdateProcThreadAttribute(storage, 0, JobList, handles + 3 * IntPtr.Size, IntPtr.Size, 0, 0))
                throw new Win32Exception();

            // 先取得穩定的 Process Handle，再讓短命的 CLI 開始執行。
            if (!CreateProcessW(info.FileName, command, 0, 0, true,
                CreateSuspended | UnicodeEnvironment | ExtendedStartupInfo | CreateNoWindow,
                environment, info.WorkingDirectory, ref startup, out var created))
                throw new Win32Exception();

            using var nativeProcess = new SafeFileHandle(created.Process, true);
            using var thread = new SafeFileHandle(created.Thread, true);
            var process = Process.GetProcessById(created.Id);
            try
            {
                _ = process.Handle;
                stdout.DisposeLocalCopyOfClientHandle();
                stderr.DisposeLocalCopyOfClientHandle();
                if (ResumeThread(thread) == uint.MaxValue)
                    throw new Win32Exception();
                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            if (startup.Attributes != 0)
                DeleteProcThreadAttributeList(storage);
            Marshal.FreeHGlobal(storage);
            GC.KeepAlive(this);
        }
    }

    public async Task TerminateAsync(TimeSpan timeout)
    {
        if (!HasActiveProcesses())
            return;
        if (!TerminateJobObject(_job, 1))
            throw new Win32Exception();

        // 終止要求送出後，等待整個 Job 清空，包含未繼承管線的後代程序。
        var elapsed = Stopwatch.StartNew();
        while (HasActiveProcesses())
        {
            if (elapsed.Elapsed >= timeout)
                throw new TimeoutException("Codex Security job still has active processes.");
            await Task.Delay(10);
        }
    }

    private bool HasActiveProcesses()
    {
        if (!QueryInformationJobObject(_job, BasicAccountingInformation, out var accounting,
            Marshal.SizeOf<JobAccounting>(), 0))
            throw new Win32Exception();
        return accounting.ActiveProcesses != 0;
    }

    public void Dispose() => _job.Dispose();

    // Windows 的引號前及結尾的反斜線需要加倍。
    private static string Quote(string value)
    {
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"'))
            return value;
        return "\"" + Regex.Replace(value, @"(\\*)(""|$)", m =>
            new string('\\', 2 * m.Groups[1].Length) + (m.Groups[2].Length == 0 ? "" : "\\\"")) + "\"";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int Id, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobLimits limits, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint key, nint value, nint size, nint previous, nint returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string app, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inherit, uint flags, string environment, string directory,
        ref StartupInfoEx startup, out ProcessInfo created);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int type, out JobAccounting accounting, int length, nint returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
}
