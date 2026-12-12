using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    // 2026-11-10 Steve Peng：原本由擷取迴圈發現失焦。用獨立訊息迴圈即時撤畫權，
    // 只保存前景世代及時間，不接觸影像、翻譯結果或 WinForms 浮窗。
    internal sealed class GameFocusWatch : IDisposable
    {
        internal sealed record Visibility(long Epoch, bool Foreground, long Since, Rectangle Client = default, uint Dpi = 0);
        internal readonly record struct Transition(Visibility Visibility, IntPtr Foreground, string Reason,
            long? EventTimestamp, long ReceivedTimestamp, uint? NativeEventTick, uint ReceivedTick, bool GeometryChanged);

        private const uint ForegroundChanged = 0x0003;
        private const uint MinimizeStart = 0x0016;
        private const uint MinimizeEnd = 0x0017;
        private const uint WindowDestroyed = 0x8001;
        private const uint WindowHidden = 0x8003;
        private const uint WindowLocationChanged = 0x800B;

        private readonly WindowCaptureSource source;
        private readonly Action<Transition> changed;
        private readonly WinEventProc onEvent;
        private Visibility current;
        private Control messageReceiver;
        private int disposed, destroyed, minimizing;

        internal GameFocusWatch(WindowCaptureSource source, Action<Transition> changed)
        {
            this.source = source;
            this.changed = changed;
            bool visible = source.TryGetClientBounds(out var client);
            current = new Visibility(1, visible, Stopwatch.GetTimestamp(), visible ? client : Rectangle.Empty,
                visible ? WindowCaptureSource.GetDpiForWindow(source.Handle) : 0);
            onEvent = OnEvent;
            var thread = new Thread(Run) { IsBackground = true, Name = "Game foreground events" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal Visibility Current => Volatile.Read(ref current);

        // Poll also closes the gate if a native event has not arrived. A commit always checks the live HWND.
        internal Visibility Refresh()
        {
            long now = Stopwatch.GetTimestamp();
            var hwnd = WindowCaptureSource.GetForegroundWindow();
            return Update(Eligible(hwnd), hwnd, "foreground_sample", null, now, null, unchecked((uint)Environment.TickCount));
        }

        internal bool CanPaint(long epoch)
        {
            var state = Refresh();
            return epoch > 0 && state.Epoch == epoch && state.Foreground &&
                Volatile.Read(ref disposed) == 0 && ReferenceEquals(state, Current);
        }

        private bool Eligible(IntPtr hwnd) => Volatile.Read(ref disposed) == 0 &&
            Volatile.Read(ref destroyed) == 0 && Volatile.Read(ref minimizing) == 0 && source.HasGameForeground(hwnd);

        // 2026-11-22 Steve Peng：位置、client 尺寸與 DPI 都是畫權的一部分。幾何變更
        // 撤銷舊影格，保留焦點和已送的請求，由同一監看流程確認新影格。
        internal static Visibility Advance(Visibility prior, bool visible, Rectangle client, uint dpi, long now)
        {
            if (prior.Foreground == visible && (!visible || prior.Client == client && prior.Dpi == dpi)) return prior;
            return new Visibility(prior.Epoch + 1, visible, now, visible ? client : Rectangle.Empty, visible ? dpi : 0);
        }

        private Visibility Update(bool visible, IntPtr hwnd, string reason, long? when, long received, uint? nativeTick, uint receivedTick)
        {
            while (true)
            {
                var prior = Current;
                if (Volatile.Read(ref disposed) != 0) return prior;
                var client = Rectangle.Empty;
                bool hasClient = visible && source.TryGetClientBounds(out client);
                uint dpi = hasClient ? WindowCaptureSource.GetDpiForWindow(source.Handle) : 0;
                var next = Advance(prior, hasClient, client, dpi, Stopwatch.GetTimestamp());
                if (ReferenceEquals(prior, next)) return prior;
                if (Interlocked.CompareExchange(ref current, next, prior) != prior) continue;
                bool geometryChanged = prior.Foreground && next.Foreground;
                changed(new Transition(next, hwnd, geometryChanged ? "window_geometry_changed" : reason,
                    when, received, nativeTick, receivedTick, geometryChanged));
                return next;
            }
        }

        private void OnEvent(IntPtr hook, uint kind, IntPtr hwnd, int objectId, int childId, uint threadId, uint eventTime)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            bool focusEvent = kind == ForegroundChanged;
            if (!focusEvent && (!source.IsRenderRoot(hwnd) || objectId != 0 || childId != 0)) return;
            long received = Stopwatch.GetTimestamp();
            uint receivedTick = unchecked((uint)Environment.TickCount);
            uint queuedMs = unchecked(receivedTick - eventTime);
            long? when = queuedMs <= int.MaxValue
                ? received - (long)(queuedMs * (Stopwatch.Frequency / 1000d)) : null;
            if (kind == WindowDestroyed) Volatile.Write(ref destroyed, 1);
            if (kind == MinimizeStart) Volatile.Write(ref minimizing, 1);
            if (kind == MinimizeEnd) Volatile.Write(ref minimizing, 0);
            string reason = kind switch
            {
                MinimizeStart => "minimized",
                MinimizeEnd => "restored",
                WindowDestroyed => "destroyed",
                WindowHidden => "hidden",
                _ => "foreground_event"
            };
            // Treat a queued loss as a revocation even if focus has already returned by the callback.
            if (kind is WindowDestroyed or WindowHidden or MinimizeStart || focusEvent && !source.IsRenderWindow(hwnd))
                Update(false, hwnd, reason, when, received, eventTime, receivedTick);
            else
                Update(Eligible(WindowCaptureSource.GetForegroundWindow()), hwnd, reason, when, received, eventTime, receivedTick);
        }

        private void Run()
        {
            using var receiver = new Control();
            _ = receiver.Handle;
            Volatile.Write(ref messageReceiver, receiver);
            if (Volatile.Read(ref disposed) != 0) return;
            IntPtr foreground = SetWinEventHook(ForegroundChanged, ForegroundChanged, IntPtr.Zero, onEvent, 0, 0, 0);
            IntPtr minimized = SetWinEventHook(MinimizeStart, MinimizeEnd, IntPtr.Zero, onEvent, source.ProcessId, 0, 0);
            IntPtr lifetime = SetWinEventHook(WindowDestroyed, WindowHidden, IntPtr.Zero, onEvent, source.ProcessId, 0, 0);
            IntPtr location = SetWinEventHook(WindowLocationChanged, WindowLocationChanged, IntPtr.Zero, onEvent, source.ProcessId, 0, 0);
            try
            {
                if (foreground == IntPtr.Zero || minimized == IntPtr.Zero || lifetime == IntPtr.Zero || location == IntPtr.Zero)
                    ThreadPool.QueueUserWorkItem(_ => DiagnosticLog.Write("visibility.hook_unavailable",
                        new { foreground = foreground != IntPtr.Zero, minimize = minimized != IntPtr.Zero, lifetime = lifetime != IntPtr.Zero,
                            location = location != IntPtr.Zero }));
                Refresh();
                if (Volatile.Read(ref disposed) == 0) Application.Run();
            }
            finally
            {
                if (foreground != IntPtr.Zero) UnhookWinEvent(foreground);
                if (minimized != IntPtr.Zero) UnhookWinEvent(minimized);
                if (lifetime != IntPtr.Zero) UnhookWinEvent(lifetime);
                if (location != IntPtr.Zero) UnhookWinEvent(location);
                Volatile.Write(ref messageReceiver, null);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { Volatile.Read(ref messageReceiver)?.BeginInvoke((Action)Application.ExitThread); }
            catch (InvalidOperationException) { }
        }

        private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr hwnd, int objectId, int childId, uint threadId, uint eventTime);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
            WinEventProc callback, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    }
}
