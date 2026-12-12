using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace ScreenOCRTranslator;

// 2026-11-20 Steve Peng：只在隔離測試把已封存原圖按固定前序送入原監看。許可等待位在擷取計時之外。
internal static class StateMatchProbe
{
    private static readonly SemaphoreSlim Permit = new(0, 1);
    private static readonly List<object> Observations = new();
    private static EventWaitHandle ready, release;
    private static string label;
    private static object before;
    private static long begin;
    private static int completed;
    internal static bool Active { get; private set; }
    internal static int Completed => Volatile.Read(ref completed);
    internal static bool WorkerReady => ready?.WaitOne(0) == true;

    internal static void Initialize(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) throw new ArgumentException("Expected the isolated event prefix.");
        ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix+"-ready", out bool madeReady);
        release = new EventWaitHandle(false, EventResetMode.ManualReset, prefix+"-release", out bool madeRelease);
        if (!madeReady || !madeRelease) throw new InvalidOperationException("Trial event would reuse another process's state.");
        Active = true;
    }

    internal static Task WaitForPicture(CancellationToken cancel) => Permit.WaitAsync(cancel);

    internal static void Deliver(string phase)
    {
        Volatile.Write(ref label, phase);
        Permit.Release();
    }

    internal static void Begin(AutoTranslationController control)
    {
        before = control.StateMatchSnapshot();
        if (Volatile.Read(ref label) == "transition")
        {
            begin = Stopwatch.GetTimestamp();
            release.Set();
        }
        else begin = Stopwatch.GetTimestamp();
    }

    internal static void End(long capture, AutoTranslationController control)
    {
        Observations.Add(new
        {
            capture, phase=Volatile.Read(ref label), gate=begin, before,
            after=control.StateMatchSnapshot()
        });
        Interlocked.Increment(ref completed);
    }

    internal static void Save(string output)
    {
        File.WriteAllText(output, JsonConvert.SerializeObject(new {frequency=Stopwatch.Frequency, observations=Observations}));
        release?.Dispose();
        ready?.Dispose();
    }
}
