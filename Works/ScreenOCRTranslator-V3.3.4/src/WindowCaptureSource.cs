using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenOCRTranslator
{
    // 2026-10-02 Steve Peng：自動模式固定綁定使用者選定的視窗，
    // 只在前景與可見座標有效時擷取；Bitmap 由呼叫端釋放。
    internal sealed class WindowCaptureSource
    {
        internal sealed class Target
        {
            public IntPtr Handle { get; init; }
            public uint ProcessId { get; init; }
            public string ProcessName { get; init; }
            public string Title { get; init; }
            public override string ToString() => $"{Title} ({ProcessName})";
        }

        internal const uint ExcludeFromCapture = 0x11;
        // 單輪觀察與派送共用同一份已擷取的 client 原圖；呼叫端在該輪結束釋放 Pixels。
        internal readonly record struct FrameSnapshot(Bitmap Pixels, long Session, IntPtr Window, long CaptureId,
            long Timestamp, DateTimeOffset CapturedAt, Rectangle Client, Rectangle Viewport, uint Dpi, string Backend);
        private readonly Target target;
        private readonly IntPtr renderRoot;

        public WindowCaptureSource(Target target)
        {
            this.target = target ?? throw new ArgumentNullException(nameof(target));
            renderRoot = GetAncestor(Handle, 2); // GA_ROOT follows parents, never the owner of a popup.
        }

        public IntPtr Handle => target.Handle;
        internal uint ProcessId => target.ProcessId;
        internal bool IsRenderRoot(IntPtr hwnd) => hwnd != IntPtr.Zero && (hwnd == Handle || hwnd == renderRoot);
        internal bool IsRenderWindow(IntPtr hwnd) => hwnd != IntPtr.Zero && renderRoot != IntPtr.Zero &&
            (hwnd == renderRoot || GetAncestor(hwnd, 2) == renderRoot);

        internal bool HasGameForeground() => HasGameForeground(GetForegroundWindow());

        internal bool HasGameForeground(IntPtr hwnd)
        {
            if (!IsRenderWindow(hwnd) || !IsWindow(Handle) || !IsWindowVisible(Handle) || IsIconic(renderRoot))
                return false;
            return GetWindowThreadProcessId(Handle, out uint pid) != 0 && pid == target.ProcessId;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeRect { public int Left, Top, Right, Bottom; }
        private delegate bool EnumWindowProc(IntPtr hwnd, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, IntPtr data);
        [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        internal static bool IsInputTransparent(Target candidate) =>
            (GetWindowLongPtr(candidate.Handle, -20).ToInt64() & 0x20) != 0; // WS_EX_TRANSPARENT：不作玩家選取目標。
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder title, int count);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint color, byte alpha, uint flags);
        [DllImport("dwmapi.dll")] internal static extern int DwmFlush();

        public static Target Describe(IntPtr handle)
        {
            GetWindowThreadProcessId(handle, out uint pid);
            var title = new StringBuilder(512);
            GetWindowText(handle, title, title.Capacity);
            using var process = Process.GetProcessById((int)pid);
            return new Target { Handle = handle, ProcessId = pid, ProcessName = process.ProcessName, Title = title.ToString() };
        }

        public static List<Target> ListTargets()
        {
            var result = new List<Target>();
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                try
                {
                    var item = Describe(hwnd);
                    if (item.ProcessId != Environment.ProcessId && !string.IsNullOrWhiteSpace(item.Title)) result.Add(item);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception) { }
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public bool TryGetClientBounds(out Rectangle bounds, bool requireForeground = true)
        {
            bounds = Rectangle.Empty;
            if (!IsWindow(Handle) || !IsWindowVisible(Handle) || IsIconic(Handle) ||
                (requireForeground && !HasGameForeground())) return false;
            GetWindowThreadProcessId(Handle, out uint pid);
            if (pid != target.ProcessId || !GetClientRect(Handle, out var rect)) return false;
            var origin = new Point(rect.Left, rect.Top);
            if (!ClientToScreen(Handle, ref origin)) return false;
            bounds = new Rectangle(origin.X, origin.Y, rect.Right - rect.Left, rect.Bottom - rect.Top);
            return bounds.Width >= 8 && bounds.Height >= 8;
        }

        public bool IsRegionAvailable(Rectangle region) => TryGetClientBounds(out var client) && client.Contains(region);

        // 2026-10-03 Steve Peng：原本擷取桌面並以整個上層視窗矩形判斷遮擋，
        // 錄影與透明游標浮窗會使監看永久停止。改由選定 HWND 繪製 client，
        // 只裁切遊戲區域，不包含其他程式或譯文浮窗；切離、移動及擷取失敗均拒絕送出。
        // PrintWindow 同步呼叫只在背景監看執行；不支援此 API 的遊戲不退回桌面擷取。
        public Bitmap Capture(Rectangle region) => CaptureCore(region, true);

        // 2026-12-02 Steve Peng：玩家點助手刷新時前景是助手；只允許已綁定HWND的PrintWindow，不退回桌面。
        internal Bitmap CaptureManual(Rectangle region) => CaptureCore(region, false);

        private Bitmap CaptureCore(Rectangle region, bool requireForeground)
        {
            if (!TryGetClientBounds(out var client, requireForeground) || !client.Contains(region))
                throw new InvalidOperationException("遊戲已切離或翻譯區域已失效");
            if ((long)client.Width * client.Height > 16_000_000) throw new InvalidOperationException("遊戲視窗過大，請縮小視窗後重試");
            using var window = new Bitmap(client.Width, client.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(window))
            {
                IntPtr dc = graphics.GetHdc();
                try
                {
                    if (!PrintWindow(Handle, dc, 3)) throw new InvalidOperationException("無法擷取遊戲視窗；請確認遊戲使用視窗模式");
                }
                finally { graphics.ReleaseHdc(dc); }
            }
            if (!TryGetClientBounds(out var current, requireForeground) || current != client)
                throw new InvalidOperationException("擷取期間遊戲已切離或移動");
            return window.Clone(new Rectangle(region.X - client.X, region.Y - client.Y, region.Width, region.Height), PixelFormat.Format24bppRgb);
        }

        internal static Bitmap CapturePixels(Rectangle region)
        {
            if (region.Width <= 0 || region.Height <= 0 || (long)region.Width * region.Height > 16_000_000)
                throw new ArgumentOutOfRangeException(nameof(region));
            var image = new Bitmap(region.Width, region.Height, PixelFormat.Format24bppRgb);
            try
            {
                using var graphics = Graphics.FromImage(image);
                graphics.CopyFromScreen(region.Location, Point.Empty, region.Size, CopyPixelOperation.SourceCopy);
                return image;
            }
            catch { image.Dispose(); throw; }
        }
    }
}
