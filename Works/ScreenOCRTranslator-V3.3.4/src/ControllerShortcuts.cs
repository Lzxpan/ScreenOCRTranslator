using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace ScreenOCRTranslator
{
    // 2026-12-05 Steve Peng：只讀Windows XInput狀態，不攔截、不注入、不改遊戲設定。
    // 首次連線、失焦及設定完成後必須先放開全部鍵，防止殘留長按誤觸發。
    internal sealed class ControllerShortcutEdges
    {
        private uint previous;
        private bool armed;
        internal void Reset() { previous = 0; armed = false; }
        internal (bool Next, bool Translate) Observe(uint buttons, uint next, uint translate, bool allowed)
        {
            if (!allowed) { Reset(); return (false, false); }
            bool nextHeld = next != 0 && (buttons & next) == next;
            bool translateHeld = translate != 0 && (buttons & translate) == translate;
            // 2026-12-06 Steve Peng：舊精確匹配會拒絕同時按方向／遊戲鍵的RT、LT。
            // 只接受唯一完整快捷組合的按下邊緣；兩組同按或回焦時仍按住均不補觸發。
            if (!armed) { armed = !nextHeld && !translateHeld; previous = buttons; return (false, false); }
            bool a = nextHeld && !translateHeld && (previous & next) != next;
            bool b = translateHeld && !nextHeld && (previous & translate) != translate;
            previous = buttons;
            return (a, b);
        }
    }

    internal sealed class ControllerShortcutSettings
    {
        public bool Enabled { get; set; }
        public uint Device { get; set; }
        public uint Next { get; set; }
        public uint Translate { get; set; }
        public bool ShowRegionPreview { get; set; } = true;
        public int PreviewMilliseconds { get; set; } = 1800;
        internal bool Conflicts => Next != 0 && Translate != 0 &&
            ((Next & Translate) == Next || (Next & Translate) == Translate);
    }

    // 2026-12-06 Steve Peng：保留XInput原按下門檻30，放至20才釋放，避免扳機邊界抖動重觸發。
    // 狀態只存兩個扳機位元；斷線、換裝置時Reset，不保存遊戲輸入。
    internal sealed class ControllerTriggerState
    {
        private uint held;
        internal void Reset() => held = 0;
        internal uint Observe(uint buttons, byte left, byte right)
        {
            held = Update(held, 65536, left); held = Update(held, 131072, right);
            return (buttons & ~196608u) | held;
        }
        private static uint Update(uint held, uint flag, byte value) =>
            value > 30 ? held | flag : value <= 20 ? held & ~flag : held;
    }

    internal sealed record ControllerForegroundSnapshot(long Foreground, uint ForegroundPid, long ForegroundRoot,
        long Game, uint GamePid, long GameRoot, bool SourceValid, bool IsGame, bool IsOwnWindow)
    {
        internal bool Allowed => SourceValid && (IsGame || IsOwnWindow);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        internal static ControllerForegroundSnapshot Read(WindowCaptureSource.Target target, IntPtr main, IntPtr reader)
        {
            var foreground = GetForegroundWindow(); var root = GetAncestor(foreground, 2);
            GetWindowThreadProcessId(foreground, out uint pid);
            if (target == null) return new(foreground.ToInt64(), pid, root.ToInt64(), 0, 0, 0, false, false, false);
            var source = new WindowCaptureSource(target);
            bool valid = source.TryGetClientBounds(out _, false);
            var gameRoot = GetAncestor(target.Handle, 2);
            // 2026-12-06 Steve Peng：明確控制器操作比照既有手動PrintWindow來源契約。
            // 只擴充已知主窗／閱讀窗，不放行其他同PID對話框或無關程式；動作仍完整核對綁定來源。
            bool own = pid == Environment.ProcessId && root != IntPtr.Zero &&
                ((main != IntPtr.Zero && root == GetAncestor(main, 2)) || (reader != IntPtr.Zero && root == GetAncestor(reader, 2)));
            return new(foreground.ToInt64(), pid, root.ToInt64(), target.Handle.ToInt64(), (uint)target.ProcessId,
                gameRoot.ToInt64(), valid, valid && source.HasGameForeground(foreground), own);
        }
    }

    internal static class ControllerInput
    {
        internal static readonly Dictionary<uint, string> Names = new()
        {
            [1]="方向上", [2]="方向下", [4]="方向左", [8]="方向右", [16]="Start", [32]="Back",
            [64]="左搖桿按下", [128]="右搖桿按下", [256]="LB", [512]="RB",
            [4096]="A", [8192]="B", [16384]="X", [32768]="Y", [65536]="LT", [131072]="RT"
        };
        [StructLayout(LayoutKind.Sequential)] private struct Pad
        { public ushort Buttons; public byte Left, Right; public short LX, LY, RX, RY; }
        [StructLayout(LayoutKind.Sequential)] private struct State { public uint Packet; public Pad Pad; }
        [DllImport("xinput1_4.dll", EntryPoint="XInputGetState")] private static extern uint GetState(uint index, out State state);
        internal static bool TryRead(uint device, out uint buttons)
            => TryRead(device, out buttons, out _, out _);
        internal static bool TryRead(uint device, out uint buttons, out byte left, out byte right)
        {
            buttons = 0; left = right = 0;
            try
            {
                if (device > 3 || GetState(device, out var state) != 0) return false;
                buttons = state.Pad.Buttons;
                left = state.Pad.Left; right = state.Pad.Right;
                if (state.Pad.Left > 30) buttons |= 65536;
                if (state.Pad.Right > 30) buttons |= 131072;
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }
        internal static string Describe(uint mask) => mask == 0 ? "尚未設定" : string.Join(" + ", Names.Where(pair => (mask & pair.Key) != 0).Select(pair => pair.Value));
    }
}
