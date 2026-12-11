using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private readonly CheckBox lockCapture = new() { Text = "鎖定區域", AutoSize = true, Enabled = false,
            AccessibleName = "鎖定目前遊戲視窗內的框選區域", Margin = new Padding(6, 6, 0, 0) };
        private readonly Button prepareLockedRegion = new() { Text = "預先框選", Size = new Size(88, 32),
            AccessibleName = "預先設定鎖定範圍，不送出翻譯" };
        private bool preparingLockedRegion;
        private WindowCaptureSource manualWindowSource;
        private Rectangle manualWindowClient, manualWindowRegion;
        private long manualWindowStarted;
        private string manualWindowTitle;

        // 2026-12-02 Steve Peng：鎖定只保存視窗身分及相對範圍，不持有影格、不自動派送。
        // 沿用既有重新翻譯按鈕；解除鎖定後恢復原桌面範圍操作，不改快捷鍵位。
        private void InitializeLockedCapture(Control bar)
        {
            // 2026-12-02 Steve Peng：新增預選入口後，最小880寬度會裁切末端按鈕；短標籤按鈕縮寬，保留單列操作與字級。
            btnCopyTranslation.Width = 80;
            btnQuotaBoard.Width = 96;
            bar.Controls.Add(lockCapture);
            bar.Controls.Add(prepareLockedRegion);
            toolTips.SetToolTip(prepareLockedRegion, "文字出現前，先框住預期的完整面板，可包含留白。不送API；之後按重新翻譯取得當時的新影像。");
            prepareLockedRegion.Click += (_, _) =>
            {
                if (isSelecting) return;
                preparingLockedRegion = true;
                StartSelectionOverlay();
            };
            toolTips.SetToolTip(lockCapture, "選取遊戲文字後鎖定。移動遊戲視窗後可重新翻譯；視窗縮放或切換來源時請重新框選。取消勾選即可解除。");
            lockCapture.CheckedChanged += (_, _) =>
            {
                btnRepeat.Text = lockCapture.Checked ? "重新翻譯鎖定區域" : "上次範圍再翻譯";
                btnRepeat.Width = lockCapture.Checked ? 156 : 132;
                translationReader?.SetManualRefreshAvailable(lockCapture.Checked);
                toolTips.SetToolTip(btnRepeat, lockCapture.Checked ? "擷取綁定遊戲視窗內的最新影像，不使用舊截圖。" : "重新擷取上次框選的螢幕位置；移窗後請先鎖定或重新框選。");
                SafeStatus(lockCapture.Checked ? "區域已鎖定；按重新翻譯取得目前畫面" : "已解除區域鎖定");
                UpdateWorkflowActions();
            };
        }

        // 2026-12-02 Steve Peng：原先必須先送出一次翻譯才能鎖定，無法預設尚未出現的戰鬥訊息範圍。
        // 現在只保存使用者選定的完整範圍與視窗身分；不要求有字、不裁成字框，也不派送API。
        // 輸入影像由既有選取事件釋放；預覽另存一份並沿既有ReplacePreview釋放舊圖，舊請求圖不冒充新範圍。
        private void PrepareLockedSelection(Bitmap image, Rectangle region,
            List<(WindowCaptureSource.Target Target, Rectangle Client)> candidates)
        {
            // 2026-12-05 Steve Peng：具名區域已由綁定遊戲的PrintWindow建立選取器，不再推斷桌面下方視窗。
            // 一般預先框選與單次快捷框選仍沿用原來的來源判斷。
            if (savingNamedRegion) { SaveNamedSelection(image, region); return; }
            RememberManualSelectionWindow(region, candidates);
            if (!lockCapture.Enabled)
            {
                SafeStatus("無法鎖定：請在同一遊戲視窗內重新框選，可包含面板留白");
                return;
            }
            lastCapture?.Dispose(); lastCapture = null;
            lastCapturedRegion = region;
            ReplacePreview((Bitmap)image.Clone());
            lockCapture.Checked = true;
            lblTranslationInfo.Text = "已預設鎖定範圍，尚未送譯；文字出現後按重新翻譯";
            translationReader?.ShowManualRefreshFailure("新範圍尚未翻譯，這是先前內容");
            SafeStatus("範圍已鎖定，未送API；文字出現後按重新翻譯");
            DiagnosticLog.Write("manual.region_prepared", new { region, sent_to_llm = false, requires_text = false });
        }

        private static List<(WindowCaptureSource.Target Target, Rectangle Client)> ManualSelectionWindows() =>
            WindowCaptureSource.ListTargets().Where(target => !WindowCaptureSource.IsInputTransparent(target))
                .Select(target => (Target: target, Source: new WindowCaptureSource(target)))
                .Select(item => (item.Target, Client: item.Source.TryGetClientBounds(out var client, false) ? client : Rectangle.Empty))
                .Where(item => !item.Client.IsEmpty).ToList();

        // 功能：將真正桌面框選歸屬到擷取前可見的單一頂層視窗；失配仍可作單次快照，不能鎖定。
        // 輸入為當次選區與擷取前視窗順序；不使用遊戲名稱、文字答案或歷史畫面座標。
        private void RememberManualSelectionWindow(Rectangle region,
            List<(WindowCaptureSource.Target Target, Rectangle Client)> candidates)
        {
            bool keepLock = lockCapture.Checked;
            manualWindowSource = null;
            lockCapture.Checked = false;
            lockCapture.Enabled = false;
            if (Visible && Bounds.IntersectsWith(region) ||
                translationReader is { Visible: true } && translationReader.Bounds.IntersectsWith(region)) return;
            // 主窗及外部助手自己遮住的畫面不可冒認為後方遊戲。
            foreach (var item in candidates)
            {
                if (!item.Client.IntersectsWith(region)) continue;
                var source = new WindowCaptureSource(item.Target);
                if (!item.Client.Contains(region) || !source.TryGetClientBounds(out var current, false) || current != item.Client) return;
                try
                {
                    using var process = Process.GetProcessById((int)item.Target.ProcessId);
                    manualWindowStarted = process.StartTime.ToUniversalTime().Ticks;
                    manualWindowTitle = item.Target.Title;
                    manualWindowClient = current;
                    manualWindowRegion = new Rectangle(region.X-current.X, region.Y-current.Y, region.Width, region.Height);
                    manualWindowSource = source;
                    lockCapture.Enabled = true;
                    lockCapture.Checked = keepLock;
                    DiagnosticLog.Write("manual.window_bound", new { window = source.Handle.ToInt64(), process = item.Target.ProcessId,
                        client = current, relative_region = manualWindowRegion, locked = keepLock });
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
                return;
            }
        }

        // 功能：手動刷新綁定視窗的新影像。移窗只改螢幕原點；縮放／換來源先拒收，避免擷取錯面板。
        // ponytail: 本版不猜測模擬器黑邊縮放；需可靠viewport映射證據後才擴充縮放支援。
        private Bitmap CaptureLockedPanel()
        {
            var source = manualWindowSource;
            if (source == null || !source.TryGetClientBounds(out var client, false))
                throw new InvalidOperationException("鎖定視窗已失效或最小化，請重新框選");
            using var process = Process.GetProcessById((int)source.ProcessId);
            if (process.StartTime.ToUniversalTime().Ticks != manualWindowStarted ||
                WindowCaptureSource.Describe(source.Handle).Title != manualWindowTitle)
                throw new InvalidOperationException("鎖定來源已改變，請重新框選");
            if (client.Size != manualWindowClient.Size)
                throw new InvalidOperationException("遊戲視窗已縮放，請重新框選以確認文字位置");
            if (namedRegionActive) ActivateSavedRegion();
            var mapped = new Rectangle(client.X+manualWindowRegion.X, client.Y+manualWindowRegion.Y,
                manualWindowRegion.Width, manualWindowRegion.Height);
            if (!client.Contains(mapped)) throw new InvalidOperationException("鎖定範圍已不適用，請重新框選");
            var image = namedRegionActive ? CaptureGameWindow(source,mapped) : source.CaptureManual(mapped);
            lastCapturedRegion = mapped;
            DiagnosticLog.Write("manual.locked_captured", new { window = source.Handle.ToInt64(), client, region = mapped,
                snapshot = true, automatic_dispatch = false });
            return image;
        }
    }
}
