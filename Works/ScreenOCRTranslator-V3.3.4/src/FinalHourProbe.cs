using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Newtonsoft.Json;

namespace ScreenOCRTranslator;

// 2026-11-20 Steve Peng：隔離量測只在程序退出時保存，不在監看入口同步寫新檔。
internal static class FinalHourProbe
{
    private static readonly string Output = Environment.GetEnvironmentVariable("SCREENOCR_FINAL_TRACE");
    internal static bool Enabled => !string.IsNullOrEmpty(Output);
    private static readonly ConcurrentQueue<object> Records = new();
    private static int count;
    private static Process worker;
    [ThreadStatic] private static LogWork log;

    static FinalHourProbe()
    {
        if (Enabled)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => File.WriteAllText(Output, JsonConvert.SerializeObject(new
                { pid = Environment.ProcessId, frequency = Stopwatch.Frequency, records = Records.ToArray(), clipped = Math.Max(0, count - Capacity) }));
    }

    private static int Capacity => NaturalActivity.Instrumented ? 12000 : 4096;

    internal readonly record struct LogWork(long Wait, long Locked, long File, int Calls);
    internal readonly record struct Mark(long Tick, long ThreadCpu100ns, long AppCpu100ns, long WorkerCpu100ns, uint NativeThread, LogWork Log);

    internal static void LogRecord(long requested, long acquired, long fileStarted)
    {
        long end = Stopwatch.GetTimestamp();
        log = new(log.Wait + acquired - requested, log.Locked + end - acquired,
            log.File + (fileStarted == 0 ? 0 : end - fileStarted), log.Calls + 1);
    }

    internal static void Event(string kind, long session, long capture, long tick)
    {
        if (Enabled) Add(new { kind, session, capture, tick });
    }

    internal static Mark Stamp()
    {
        if (!Enabled) return default;
        long tick = Stopwatch.GetTimestamp();
        if (NaturalActivity.Instrumented) return new(tick,-1,-1,-1,0,default);
        long thread = GetThreadTimes(new IntPtr(-2), out _, out _, out long kernel, out long user) ? kernel + user : -1;
        long process = GetProcessTimes(new IntPtr(-1), out _, out _, out kernel, out user) ? kernel + user : -1;
        long workerCpu = FinalHourJobProbe.CpuTime100ns();
        return new(tick, thread, process, workerCpu, GetCurrentThreadId(), log);
    }

    internal static void Identity(long session, long capture, string sha256, long started)
    {
        Add(new { kind = "identity", session, capture, sha256, started, tick = Stopwatch.GetTimestamp() });
    }

    internal static void Stage(string kind, long session, long capture, Mark started, Mark ended)
    {
        if (Enabled) Add(new { kind, session, capture, started, ended });
    }

    internal static void AttachWorker(Process child)
    {
        if (!Enabled) return;
        Volatile.Write(ref worker, child);
        try
        {
            Add(new { kind = "worker_identity", pid = child.Id, started = child.StartTime.ToUniversalTime(),
                priority = child.PriorityClass.ToString(), tick = Stopwatch.GetTimestamp() });
        }
        catch (InvalidOperationException) { } // worker 已停止。
        catch (System.ComponentModel.Win32Exception) { } // 若無法讀回，保留無證據。
    }

    internal static void DetachWorker() => Volatile.Write(ref worker, null);

    private static void Add(object data)
    {
        if (Interlocked.Increment(ref count) <= Capacity) Records.Enqueue(data);
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
}
