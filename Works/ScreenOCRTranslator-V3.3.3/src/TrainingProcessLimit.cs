using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ScreenOCRTranslator.DetectionTraining;

// 2026-11-19 Steve Peng：限制本機 Python 子程序的整棵程序樹。最後持有者結束時，Windows 關閉仍活著的子程序。
internal static class TrainingProcessLimit
{
    private const uint KillOnJobClose = 0x2000, JobMemory = 0x0200;
    private const int ExtendedLimitInformation = 9;

    internal static SafeFileHandle Create(string name)
    {
        var handle = CreateJobObject(IntPtr.Zero, name);
        if (handle.IsInvalid) throw new Win32Exception();
        var limit = new ExtendedLimit { Basic = new BasicLimit { Flags = KillOnJobClose | JobMemory },
            JobMemoryLimit = (nuint)(3UL * 1024 * 1024 * 1024) };
        if (SetInformationJobObject(handle, ExtendedLimitInformation, ref limit, (uint)Marshal.SizeOf<ExtendedLimit>()))
            return handle;
        var error = new Win32Exception();
        handle.Dispose();
        throw error;
    }

    internal static void Assign(SafeFileHandle job, SafeProcessHandle process)
    {
        if (AssignProcessToJobObject(job, process)) return;
        var error = new Win32Exception();
        if (!IsProcessInJob(process, job, out bool joined) || !joined) throw error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ProcessCount;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimit limit, uint size);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);
}
