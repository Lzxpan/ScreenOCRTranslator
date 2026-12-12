using System;
using System.Threading;

namespace ScreenOCRTranslator;

// Shared by the capture thread, consumer and UI only. The worker never owns this lock.
internal static class NaturalActivity
{
    private static readonly object Sync = new();
    private static EventWaitHandle gate;
    private static int count, peak, begins, ends;
    internal static bool Instrumented => gate != null;

    internal static void Initialize(string prefix)
    {
        gate = new EventWaitHandle(true, EventResetMode.ManualReset, prefix+"-foreground-idle", out bool fresh);
        if (!fresh) throw new InvalidOperationException("The isolated idle event already exists");
        using (var outer = Enter())
        {
            using (Enter()) { }
            if (gate.WaitOne(0)) throw new InvalidOperationException("Nested activity advertised idle early");
        }
        if (!gate.WaitOne(0)) throw new InvalidOperationException("Final activity did not advertise idle");
        peak=begins=ends=0;
    }

    internal static Scope Enter()
    {
        if (gate == null) return default;
        lock (Sync)
        {
            if (count++ == 0) gate.Reset();
            peak = Math.Max(count,peak);
            begins++;
        }
        return new Scope(true);
    }

    internal static object Snapshot()
    {
        lock (Sync) return new {count,peak,begins,ends};
    }

    internal readonly struct Scope(bool live) : IDisposable
    {
        public void Dispose()
        {
            if (!live) return;
            lock (Sync)
            {
                ends++;
                if (--count == 0) gate.Set();
            }
        }
    }
}
