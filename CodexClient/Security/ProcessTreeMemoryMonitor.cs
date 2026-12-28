
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CodexClient.Security;

/// <summary>
/// 取得 Windows Process Tree 的記憶體使用量。
/// </summary>
internal static class ProcessTreeMemoryMonitor
{
    private const uint SnapshotProcess = 0x00000002;
    private const int ErrorNoMoreFiles = 18;

    public static (long PrivateBytes, long WorkingSetBytes) GetMemoryBytes(int rootProcessId)
    {
        var processIds = GetProcessTreeIds(rootProcessId);

        long privateBytes = 0;
        long workingSetBytes = 0;

        foreach (var processId in processIds)
        {
            try
            {
                using var process = Process.GetProcessById(processId);

                if (process.HasExited)
                {
                    continue;
                }

                privateBytes += process.PrivateMemorySize64;
                workingSetBytes += process.WorkingSet64;
            }
            catch (ArgumentException)
            {
                // Process 可能已在取得快照後結束。
            }
            catch (InvalidOperationException)
            {
                // Process 已結束，無法取得記憶體資訊。
            }
            catch (Win32Exception)
            {
                // Process 可能已結束或無法存取。
            }
        }

        return (privateBytes, workingSetBytes);
    }

    private static HashSet<int> GetProcessTreeIds(int rootProcessId)
    {
        var childrenByParent = GetProcessChildren();

        var processIds = new HashSet<int>();
        var pendingProcessIds = new Queue<int>();

        pendingProcessIds.Enqueue(rootProcessId);

        while (pendingProcessIds.Count > 0)
        {
            var processId = pendingProcessIds.Dequeue();

            if (!processIds.Add(processId))
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(
                    processId,
                    out var childProcessIds))
            {
                continue;
            }

            foreach (var childProcessId in childProcessIds)
            {
                pendingProcessIds.Enqueue(childProcessId);
            }
        }

        return processIds;
    }

    private static Dictionary<int, List<int>> GetProcessChildren()
    {
        using var snapshot = CreateToolhelp32Snapshot(
            SnapshotProcess,
            0);

        if (snapshot.IsInvalid)
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error());
        }

        var processEntry = new ProcessEntry32
        {
            Size = (uint)Marshal.SizeOf<ProcessEntry32>(),
            ExecutableFile = string.Empty
        };

        var childrenByParent =
            new Dictionary<int, List<int>>();

        if (!Process32First(snapshot, ref processEntry))
        {
            var error = Marshal.GetLastWin32Error();

            if (error == ErrorNoMoreFiles)
            {
                return childrenByParent;
            }

            throw new Win32Exception(error);
        }

        do
        {
            var processId = (int)processEntry.ProcessId;
            var parentProcessId = (int)processEntry.ParentProcessId;

            if (!childrenByParent.TryGetValue(
                    parentProcessId,
                    out var children))
            {
                children = new List<int>();

                childrenByParent.Add(
                    parentProcessId,
                    children);
            }

            children.Add(processId);
        }
        while (Process32Next(snapshot, ref processEntry));

        var lastError = Marshal.GetLastWin32Error();

        if (lastError != ErrorNoMoreFiles)
        {
            throw new Win32Exception(lastError);
        }

        return childrenByParent;
    }

    [StructLayout(
        LayoutKind.Sequential,
        CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;

        [MarshalAs(
            UnmanagedType.ByValTStr,
            SizeConst = 260)]
        public string ExecutableFile;
    }

    [DllImport(
        "kernel32.dll",
        SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(
        uint flags,
        uint processId);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "Process32FirstW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(
        SafeFileHandle snapshot,
        ref ProcessEntry32 processEntry);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "Process32NextW",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(
        SafeFileHandle snapshot,
        ref ProcessEntry32 processEntry);
}
