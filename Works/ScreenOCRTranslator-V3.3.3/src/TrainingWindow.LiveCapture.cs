using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;
using Timer = System.Windows.Forms.Timer;
using System.Windows.Forms;

namespace ScreenOCRTranslator.DetectionTraining;

internal sealed partial class TrainingWindow
{
    private readonly ComboBox captureWindow = new() { Name = "trainingGameWindow", Width = 520, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox captureGame = new() { Name = "trainingGameId", Width = 180 },
        captureScene = new() { Name = "trainingSceneId", Width = 230 }, captureLanguage = new() { Name = "trainingCaptureLanguage", Width = 80 };
    private readonly NumericUpDown captureSeconds = new() { Minimum = 1, Maximum = 60, Value = 3, Width = 64 },
        captureLimit = new() { Minimum = 1, Maximum = 200, Value = 30, Width = 64 };
    private readonly Button stopCapture = new() { Text = "停止遊戲取樣", AutoSize = true, Enabled = false };
    private readonly Label captureStatus = Line(70);
    private readonly Timer captureTimer = new();
    private CaptureSession captureSession;
    private int capturing;

    private sealed record CaptureSession(TrainingProject Project, WindowCaptureSource Source,
        string Game, string Scene, string Language, int Limit, TimeSpan Interval)
    {
        internal int Saved { get; set; }
        internal long LastOffered;
    }

    private TabPage BuildCapturePage(WindowCaptureSource.Target initialWindow, string initialGameId)
    {
        var page = new TabPage("遊戲取樣");
        captureGame.Text = initialGameId ?? "";
        captureGame.ReadOnly = !string.IsNullOrWhiteSpace(initialGameId);
        captureLanguage.Text = "ja";
        void RefreshWindows()
        {
            var selected = captureWindow.SelectedItem as WindowCaptureSource.Target ?? initialWindow;
            var windows = WindowCaptureSource.ListTargets();
            captureWindow.Items.Clear();
            captureWindow.Items.AddRange(windows.Cast<object>().ToArray());
            captureWindow.SelectedItem = selected == null ? null : windows.Find(t => t.Handle == selected.Handle && t.ProcessId == selected.ProcessId);
        }

        RefreshWindows();
        captureTimer.Tick += async (_, _) => await CaptureNextFrame();
        stopCapture.Click += (_, _) => StopCapture("已停止遊戲取樣。");
        captureStatus.Text = "開始後切回選定的遊戲。只取樣前景中的遊戲 client，畫面會放入目前專案的待覆核清單。\r\n" +
            "同一場景的游標與相鄰畫面請使用同一場景群。語言為原文標記。覆核後再封存。";
        var guides = Bar(30, Caption("間隔 1–60 秒，越短越易取到相鄰畫面。上限 1–200 張，越大需要覆核越多原圖。"));
        page.Controls.Add(captureStatus);
        page.Controls.Add(guides);
        page.Controls.Add(Bar(40, Caption("間隔（秒）"), captureSeconds, Caption("最多保存張數"), captureLimit, Button("開始遊戲取樣", StartCapture)));
        page.Controls.Add(Bar(40, Caption("遊戲 ID"), captureGame, Caption("場景群"), captureScene, Caption("語言"), captureLanguage));
        page.Controls.Add(Bar(40, Caption("遊戲視窗"), captureWindow, Button("更新視窗清單", RefreshWindows)));
        return page;
    }

    private void RequireCaptureStopped()
    {
        if (captureSession != null) throw new InvalidOperationException("請先停止本次遊戲取樣，再切換標註專案。");
    }

    private void StartCapture()
    {
        if (ManualTrainingActive) throw new InvalidOperationException("請等訓練及保存完成後再開始遊戲取樣。");
        RequireProject();
        RequireCaptureStopped();
        if (captureWindow.SelectedItem is not WindowCaptureSource.Target target)
            throw new InvalidOperationException("請選擇目前開啟的遊戲視窗。");
        string gameId = captureGame.Text.Trim(), group = captureScene.Text.Trim(), lang = captureLanguage.Text.Trim();
        if (gameId.Length == 0 || group.Length == 0 || lang.Length == 0)
            throw new InvalidOperationException("請填遊戲 ID、場景群與語言，例如 ja。");
        Save();
        Volatile.Write(ref captureSession, new CaptureSession(project, new WindowCaptureSource(target), gameId, group, lang,
            (int)captureLimit.Value, TimeSpan.FromSeconds((int)captureSeconds.Value)));
        captureTimer.Interval = (int)captureSeconds.Value * 1000;
        stopCapture.Enabled = true;
        captureStatus.Text = "等待遊戲進入前景 · " + target.Title;
        captureTimer.Start();
    }

    private void StopCapture(string message)
    {
        captureTimer.Stop();
        if (captureSession is { } previous) message += $" 已保存 {previous.Saved} 張待覆核原圖。";
        Volatile.Write(ref captureSession, null);
        stopCapture.Enabled = false;
        captureStatus.Text = message;
    }

    // 2026-11-17 Steve Peng：沿用原 HWND PrintWindow；在背景擷取與編碼。停止、失焦或視窗變動時丟棄尚未保存的畫面。
    private async Task CaptureNextFrame()
    {
        if (captureSession is not { } session || monitoringTarget?.Invoke(session.Source.Handle) == true ||
            Interlocked.CompareExchange(ref capturing, 1, 0) != 0) return;
        await AcceptSample(session, () => CapturePng(session.Source));
    }

    // 2026-11-19 Steve Peng：監看中的遊戲使用既有乾淨擷取。只在取樣間隔到且前一張已處理時複製。
    internal void OfferMonitoringSample(IntPtr handle, Bitmap source)
    {
        if (Volatile.Read(ref captureSession) is not { } session || session.Source.Handle != handle) return;
        long now = Stopwatch.GetTimestamp(), previous = Volatile.Read(ref session.LastOffered);
        if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < session.Interval) return;
        if (Interlocked.CompareExchange(ref capturing, 1, 0) != 0) return;
        Bitmap copy = null;
        try
        {
            copy = new Bitmap(source);
            var accepted = copy;
            var at = DateTimeOffset.Now;
            BeginInvoke(new Action(async () =>
            {
                using (accepted)
                    await AcceptSample(session, () => EncodeCapture(accepted, at));
            }));
            Volatile.Write(ref session.LastOffered, now);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            copy?.Dispose();
            Volatile.Write(ref capturing, 0);
        }
    }

    private async Task AcceptSample(CaptureSession session, Func<(byte[] Png, Size Size, DateTimeOffset At)> acquire)
    {
        try
        {
            if (captureSession != session || IsDisposed) return;
            var frame = await Task.Run(acquire);
            if (captureSession != session || IsDisposed) return;
            if (frame.Png == null)
            {
                if (!WindowCaptureSource.IsWindow(session.Source.Handle)) StopCapture("遊戲視窗已關閉。");
                else captureStatus.Text = $"等待所選遊戲回到前景 · 已保存 {session.Saved} 張。";
                return;
            }
            if (!session.Source.HasGameForeground()) return;
            var item = session.Project.ImportCapture(frame.Png, frame.Size, frame.At, session.Game, session.Scene, session.Language);
            if (item == null) return;
            images.Items.Add(item);
            // 留在待覆核狀態。另存專案資料，進行中的訓練只讀取先前封存的快照。
            session.Project.Save();
            session.Saved++;
            captureStatus.Text = $"已保存 {session.Saved}／{session.Limit} 張待覆核原圖。";
            if (session.Saved >= session.Limit) StopCapture("本次遊戲取樣完成。");
        }
        catch (InvalidOperationException ex)
        {
            if (captureSession == session && !IsDisposed) captureStatus.Text = ex.Message;
        }
        catch (Exception ex)
        {
            if (captureSession == session && !IsDisposed)
            {
                dirty = true;
                StopCapture("取樣停止 · " + ex.Message);
            }
        }
        finally { Volatile.Write(ref capturing, 0); }
    }

    private static (byte[] Png, Size Size, DateTimeOffset At) CapturePng(WindowCaptureSource source)
    {
        if (!source.TryGetClientBounds(out var client)) return default;
        using var bitmap = source.Capture(client);
        return EncodeCapture(bitmap, DateTimeOffset.Now);
    }

    private static (byte[] Png, Size Size, DateTimeOffset At) EncodeCapture(Bitmap bitmap, DateTimeOffset at)
    {
        using var bytes = new MemoryStream();
        bitmap.Save(bytes, ImageFormat.Png);
        return (bytes.ToArray(), bitmap.Size, at);
    }
}
