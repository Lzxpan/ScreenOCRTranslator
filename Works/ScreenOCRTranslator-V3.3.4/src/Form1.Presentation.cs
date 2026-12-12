using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private readonly ComboBox presentationMode = new() { Name = "translationPresentation", DropDownStyle = ComboBoxStyle.DropDownList,
            Bounds = new Rectangle(550, 1, 160, 28), AccessibleName = "譯文呈現方式" };
        private Control manualPresentationBar;
        private readonly TranslationReaderState readerState = new();
        private TranslationReaderForm translationReader;
        private bool readerDismissed, manualReaderActive, readerExplicitlyOpened;
        private string lastManualReaderText;
        private Rectangle lastManualReaderRegion;
        private byte[] lastManualReaderPng;
        private DateTimeOffset manualSourceCapturedAt;
        private TranslationReaderState.Entry lastManualReaderContext;
        private string lastManualReaderGameId,lastManualReaderRegionId,lastManualReaderCategory;
        private string lastManualReaderCacheLayer;
        private string lastManualReaderSourceId;
        private Rectangle lastManualReaderGameBounds;
        // 只用於隱藏視窗的同核心驗證；正式 UI 預設顯示，不改鍵鼠／擷取入口。
        internal bool PresentationWindowsEnabled = true;
        private TranslationPresentationMode PresentationMode =>
            (TranslationPresentationMode)Math.Max(0, presentationMode.SelectedIndex);

        private void InitializePresentationControls(Control parent)
        {
            presentationMode.Items.AddRange(new object[] { "原位置", "獨立浮窗", "原位置優先" });
            presentationMode.SelectedIndex = 0;
            presentationMode.Size = new Size(160, 28);
            var open = new Button { Text = "顯示全文", Size = new Size(96, 30), AccessibleName = "開啟獨立譯文視窗" };
            toolTips.SetToolTip(presentationMode, "原位置優先：無法完整安全顯示時，在遊戲外閱讀全文。切換不重送。單次截圖改回原位置，於下次框選生效。");
            toolTips.SetToolTip(open, "使用已取得的譯文，不重新送出翻譯請求。");
            presentationMode.SelectedIndexChanged += (_, _) =>
            {
                if (lastCaptureOrigin?.RegionId != null) return; // 手動頁呈現選擇不改動遊戲外窗。
                readerDismissed = false; manualReaderActive = false; readerExplicitlyOpened = false;
                if (Volatile.Read(ref automaticController) is { } controller)
                { controller.CaptureReaderSources = PresentationMode != TranslationPresentationMode.InPlace;
                    controller.ReaderOnlyPresentation = PresentationMode == TranslationPresentationMode.Reader;
                    if (controller.CaptureReaderSources) controller.RequestPresentationRefresh(); }
                if (PresentationMode == TranslationPresentationMode.Reader)
                {
                    CloseOverlay();
                    foreach (var overlay in automaticOverlays.Values) overlay.Hide();
                    foreach (var status in automaticStatusOverlays.Values) status.Hide();
                    if (translationActivityGameBound) translationActivity?.Hide();
                }
                else
                {
                    RestoreAutomaticOverlays();
                    Volatile.Read(ref automaticController)?.RequestPresentationRefresh();
                }
                foreach (var job in automaticPaintJobs.Values) _ = job.Cancel.CancelAsync();
                RefreshReader();
            };
            open.Click += (_, _) =>
            {
                if (readerState.Entries.Count == 0 && string.IsNullOrWhiteSpace(lastManualReaderText))
                {
                    lblTranslationInfo.Text = "目前尚無譯文；可按「框選翻譯」選取需要理解的文字。";
                    return;
                }
                readerDismissed = false; manualReaderActive = false; readerExplicitlyOpened = true; RefreshReader(force: true);
                if (Volatile.Read(ref automaticController) is { } controller)
                { controller.CaptureReaderSources = true; controller.RequestPresentationRefresh(); }
            };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 360, WrapContents = false,
                Padding = new Padding(0, 5, 0, 0) };
            bar.Controls.AddRange(new Control[] { new Label { Text = "譯文顯示", Width = 72, Height = 28,
                TextAlign = ContentAlignment.MiddleLeft }, presentationMode, open });
            parent.Controls.Add(bar);
            manualPresentationBar = bar;
            // 2026-12-02 Steve Peng：手動快照原先只在回覆時擺位，遊戲移動／最大化後可能壓住原畫。
            // 僅在可見手動外窗核對綁定視窗位置；不擷取影像、不重送翻譯、不更新內容或畫權。
            var placementTimer = new System.Windows.Forms.Timer { Interval = 250 };
            placementTimer.Tick += (_, _) =>
            {
                if (!PresentationWindowsEnabled || !(manualReaderActive || journalReaderActive) ||
                    translationReader is not { IsDisposed: false, Visible: true } || manualWindowSource == null ||
                    !manualWindowSource.TryGetClientBounds(out var game, false) || game == lastManualReaderGameBounds) return;
                lastManualReaderGameBounds = game;
                PositionReaderOutsideGame(game);
            };
            placementTimer.Start();
            Disposed += (_, _) => { placementTimer.Stop(); placementTimer.Dispose(); };
            Disposed += (_, _) => translationReader?.Dispose();
        }

        // 2026-11-30 Steve Peng：原位置畫權不是譯文內容資格；先核對同一來源／版本再更新全文。
        // 不呼叫翻譯、不重算 OCR，也不給原位置任何額外畫區。
        private void ApplyReaderUpdate(long session, AutoTranslationController.Update update)
        {
            if (update.ReaderHistoryOnly)
            {
                if (session == Interlocked.Read(ref automaticSession) && automaticCancellation is { IsCancellationRequested: false } &&
                    readerState.Accept(session, automaticProfile?.Id, update, automaticProfile?.Name))
                {
                    // 2026-12-01 Steve Peng：只補上已核對的歷史，不覆蓋玩家正在閱讀的手動快照。
                    if(manualReaderActive)translationReader?.AddHistoryEntries(readerState.Entries);
                    else RefreshReader();
                }
                return;
            }
            if (session != Interlocked.Read(ref automaticSession) || automaticCancellation == null ||
                automaticFocus is { } focus && !focus.CanPaint(update.VisibilityEpoch) ||
                !automaticRevisions.TryGetValue(update.Region.Id, out long revision) || revision != update.Revision ||
                automaticUpdateSequences.TryGetValue(update.Region.Id, out long sequence) && sequence != update.Sequence ||
                IsAutomaticallyRetired(update.Region.Id, update.VisibilityEpoch, update.Revision) && update.TranslationCurrent)
                return;
            if (!readerState.Accept(session, automaticProfile?.Id, update, automaticProfile?.Name)) return;
            if (update.TranslationLines?.Count > 0)
            {
                string full = string.Join(Environment.NewLine, update.TranslationLines);
                txtTranslation.Text = full.ReplaceLineEndings(Environment.NewLine);
                lblTranslationInfo.Text = update.Region.Name + " · " +
                    (update.TranslationCurrent ? update.Status : "擷取時譯文，目前畫面待確認");
                UpdateWorkflowActions();
            }
            RefreshReader();
        }

        private void TrackReaderPaint(AutoTranslationController.Update update, bool usable)
        {
            readerState.PaintResult(update, usable);
            RefreshReader();
        }

        private void ExpireReader(string reason, bool hide = false)
        {
            // 外部助手由玩家主動取得焦點時仍可閱讀快照；遊戲畫權照舊作廢，絕不標示為目前譯文。
            bool readingAssistant = translationReader is { IsDisposed: false, Visible: true } &&
                WindowCaptureSource.GetForegroundWindow() == translationReader.Handle;
            hide &= !readingAssistant;
            readerState.Expire();
            if (!string.IsNullOrWhiteSpace(txtTranslation.Text)) lblTranslationInfo.Text = "已過期 · " + reason;
            if (hide) { manualReaderActive = false; readerExplicitlyOpened = false; }
            if (translationReader is { IsDisposed: false })
            {
                // 2026-12-01 Steve Peng：自動來源失效曾把正在閱讀的手動快照卡片換成空白。
                // 只有明確的非即時手動快照可繼續閱讀；自動內容仍失效，不靠手動旗標授予當前畫權。
                bool keepManualSnapshot = manualReaderActive && translationReader.CurrentEntries.Any() &&
                    translationReader.CurrentEntries.All(entry => entry.ManualSnapshot && !entry.Current);
                if (!keepManualSnapshot && !journalReaderActive)
                {
                    translationReader.SetContent(translationReader.DisplayText, false, "已過期 · " + reason);
                    translationReader.SetEntries(readerState.Entries);
                }
                if (hide) translationReader.Hide();
            }
        }

        private void RefreshReader(bool force = false)
        {
            // 2026-12-02 Steve Peng：背景自動狀態更新曾因沒有目前正文而隱藏使用者正在讀的分類歷史。
            // 歷史只取得閱讀資格，沒有當前畫權；明確顯示全文或新的手動快照仍可切回原路。
            if (journalReaderActive && !force) return;
            if (force) journalReaderActive = false;
            if (!force && (PresentationMode == TranslationPresentationMode.InPlace && !readerExplicitlyOpened ||
                readerDismissed || automaticOriginalVisible))
            { translationReader?.Hide(); return; }
            if (manualReaderActive && !force) return;
            string text = readerState.Text(force || readerExplicitlyOpened ? TranslationPresentationMode.Reader : PresentationMode, out bool current);
            if (string.IsNullOrWhiteSpace(text))
            {
                if (current) { translationReader?.Hide(); return; }
                var pending = readerState.Entries.FirstOrDefault(entry => entry.PendingConfirmation);
                if (pending != null)
                {
                    ShowReader("候選文字等待確認", ReaderGameBounds(pending.Bounds), false, "候選文字需玩家確認", structuredContent: true);
                    translationReader.SetEntries(readerState.Entries); return;
                }
                if (lastManualReaderText != null)
                { ShowManualReader(lastManualReaderText, lastManualReaderRegion); return; }
                var snapshot = readerState.Entries.OrderByDescending(entry => entry.Sequence).FirstOrDefault();
                if (snapshot != null)
                {
                    ShowReader(snapshot.Name + Environment.NewLine + string.Join(Environment.NewLine, snapshot.Lines),
                        ReaderGameBounds(snapshot.Bounds), false, snapshot.Expired ? "上一頁譯文（已過期）" : "擷取時譯文 · 目前畫面待確認", structuredContent: true);
                    translationReader.SetEntries(readerState.Entries);
                }
                else translationReader?.Hide();
                return;
            }
            Rectangle game = ReaderGameBounds(readerState.Entries.Where(entry => entry.Current)
                .Select(entry => entry.Bounds).Aggregate(Rectangle.Empty, (a, b) => a.IsEmpty ? b : Rectangle.Union(a, b)));
            ShowReader(text, game, current, structuredContent: true);
            translationReader.SetEntries(readerState.Entries.Where(entry =>
                !entry.Current || force || readerExplicitlyOpened || PresentationMode != TranslationPresentationMode.InPlaceFirst || entry.NeedsReader).ToArray());
        }

        private Rectangle ReaderGameBounds(Rectangle fallback) =>
            automaticSource != null && automaticSource.TryGetClientBounds(out var client, false) ? client :
            SelectedGameWindow is { } target && new WindowCaptureSource(target).TryGetClientBounds(out client, false) ? client :
            PresentationWindowsEnabled ? Screen.FromRectangle(fallback).Bounds : fallback;

        private void ShowReader(string text, Rectangle game, bool current, string status = null, bool structuredContent = false)
        {
            // 2026-12-08 Steve Peng：使用者關窗會Dispose；重新開啟只重建已關閉的Reader，現役視窗持續沿用。
            if (translationReader == null || translationReader.IsDisposed) translationReader = new TranslationReaderForm();
            translationReader.UseSnapshotNavigation();
            RestoreMessageJournal();
            translationReader.Dismissed -= ReaderDismissed;
            translationReader.Dismissed += ReaderDismissed;
            translationReader.ManualSelectionRequested -= ReaderManualSelection;
            translationReader.ManualSelectionRequested += ReaderManualSelection;
            translationReader.ManualRefreshRequested -= ReaderManualRefresh;
            translationReader.ManualRefreshRequested += ReaderManualRefresh;
            translationReader.ManualRetryRequested -= ReaderManualRetry;
            translationReader.ManualRetryRequested += ReaderManualRetry;
            translationReader.NextRegionRequested -= ReaderNextRegion;
            translationReader.NextRegionRequested += ReaderNextRegion;
            translationReader.JournalGlossaryRequested -= ReaderJournalGlossary;
            translationReader.JournalGlossaryRequested += ReaderJournalGlossary;
            translationReader.JournalChineseReplacementRequested -= ReaderJournalChineseReplacement;
            translationReader.JournalChineseReplacementRequested += ReaderJournalChineseReplacement;
            translationReader.ChineseReplacementRequested -= ReaderChineseReplacement;
            translationReader.ChineseReplacementRequested += ReaderChineseReplacement;
            translationReader.OriginalGlossaryRequested -= ReaderOriginalGlossary;
            translationReader.OriginalGlossaryRequested += ReaderOriginalGlossary;
            translationReader.SetChinesePresenter(PresentChinese);
            translationReader.SetRegionNavigationAvailable(boundGameWindow != null && SavedGame != null);
            translationReader.SetManualRefreshAvailable(lockCapture.Checked);
            UpdateSavedRegionContext("手動指定／上次快照");
            translationReader.CandidateTranslationRequested -= ReaderTranslateCandidate;
            translationReader.CandidateTranslationRequested += ReaderTranslateCandidate;
            // 2026-12-01 Steve Peng：結構化更新原先先切回純文字，再立即切回項目頁；同文亦反覆更動可見控制項。
            // 已有項目資料時由SetEntries一次更新；手動及純文字入口維持原路。
            if (!structuredContent) translationReader.SetContent(text, current, status);
            if (!PresentationWindowsEnabled) return;
            if (PositionReaderOutsideGame(game) && !translationReader.Visible)
            {
                translationReader.Show();
                DiagnosticLog.Write("reader.shown",new {hwnd=translationReader.Handle.ToInt64(),bounds=translationReader.Bounds,structured=structuredContent});
            }
        }

        private bool PositionReaderOutsideGame(Rectangle game)
        {
            var primary = Screen.FromRectangle(game);
            // 隔離助手不自動跨到另一台螢幕；遊戲外空間不足時保留主窗譯文。
            var workAreas = new[] { primary.WorkingArea };
            if (!TranslationReaderForm.TryPlace(game, workAreas, translationReader.Size, out var placement))
            {
                translationReader.Hide();
                lblTranslationInfo.Text = "遊戲外空間不足，全文保留在「翻譯」分頁";
                return false;
            }
            if (translationReader.Bounds.IntersectsWith(game) || !workAreas.Any(work => work.Contains(translationReader.Bounds)))
                translationReader.Bounds = placement;
            return true;
        }

        private void ReaderDismissed() { journalReaderActive = false; readerDismissed = true; readerExplicitlyOpened = false; }
        private void ReaderManualSelection()
        { toolPages.SelectedIndex = 0; StartSelectionOverlay(); }
        private async void ReaderManualRefresh() => await RepeatCaptureAsync(true);
        private async void ReaderManualRetry() => await RepeatCaptureAsync(false);

        private async void ReaderTranslateCandidate(TranslationReaderState.Entry entry)
        {
            if (isSelecting || entry.SourcePng == null || entry.SourcePng.Length > 8 * 1024 * 1024) return;
            try
            {
                using var stream = new MemoryStream(entry.SourcePng, false);
                using var source = Image.FromStream(stream);
                if (source.Width > 4096 || source.Height > 4096 || source.Size != entry.Bounds.Size) return;
                // 使用者選取的是明示的來源快照；不再對舊座標授予原位置畫權。
                lastCapturedRegion = entry.Bounds;
                await HandleCapturedImageCore(new Bitmap(source), "reader_candidate_confirmation", readerSnapshotOnly: true, snapshotContext: entry,
                    captureOrigin: new ManualCaptureOrigin(entry.CapturedAt,entry.GameId,profileDocument.Profiles.FirstOrDefault(p=>p.Id==entry.GameId)?.Name,entry.RegionId,
                        entry.SourceId??"reader-unattributed-snapshot",entry.Bounds));
            }
            catch (ArgumentException) { lblTranslationInfo.Text = "來源裁圖無法讀取，請重新框選。"; }
            catch (Exception ex) { DiagnosticLog.Write("reader.manual_snapshot_failed", new { exception_type=ex.GetType().Name });
                lblTranslationInfo.Text = "快照翻譯未完成，請使用既有框選翻譯。"; }
        }

        private void ShowManualReader(string text, Rectangle region, Bitmap source = null,
            TranslationReaderState.Entry snapshotContext = null)
            => ShowManualReaderCore(text,region,source,snapshotContext);
        private void ShowManualReaderCore(string text, Rectangle region, Bitmap source = null,
            TranslationReaderState.Entry snapshotContext = null,string gameId=null,string regionId=null,string category=null,string originLabel="人工快照")
        {
            journalReaderActive = false;
            bool sameSnapshot = text == lastManualReaderText && region == lastManualReaderRegion;
            if (!sameSnapshot) lastManualReaderPng = null;
            if (source != null || !sameSnapshot) lastManualReaderContext = snapshotContext;
            if(source!=null || !sameSnapshot)
            {lastManualReaderGameId=gameId;lastManualReaderRegionId=regionId;lastManualReaderCategory=category;}
            lastManualReaderText = text; lastManualReaderRegion = region;
            Rectangle game = snapshotContext == null && manualWindowSource != null &&
                manualWindowSource.TryGetClientBounds(out var manualClient, false) ? manualClient : ReaderGameBounds(region);
            // 2026-12-10 Steve Peng：自動對話不需手動預選區域；舊擺位卻依賴manualWindowSource，會把全螢幕當遊戲而隱藏Reader。
            // 只對目前綁定遊戲的快照重用既有來源核對；一般手動框選、歷史來源與顯示生命週期維持原流程。
            if (gameId != null && gameId == SavedGame?.Id && gameId == boundGameId)
            {
                try { CheckSavedWindow(out var boundClient); game = boundClient; }
                catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is System.ComponentModel.Win32Exception) { }
            }
            manualReaderActive = true;
            lastManualReaderGameBounds = game;
            // 單次選取無持續畫格身分；不能把擷取時的內容冒稱為仍在遊戲目前頁。
            readerDismissed = false;
            // 2026-12-08 Steve Peng：原先先顯示純文字，再立即重建快照卡片，實際換句出現空白影格。
            // 此入口必定接SetManualSnapshotCore，直接更新結構化內容，不切換中間body頁。
            ShowReader(text, game, false, "手動截圖譯文 · 擷取時內容", structuredContent: true);
            if (source != null && source.Size == region.Size)
            { using var buffer = new MemoryStream(); source.Save(buffer, System.Drawing.Imaging.ImageFormat.Png); lastManualReaderPng = buffer.ToArray(); }
            translationReader.SetManualSnapshotKind(lastManualReaderCacheLayer,lastManualReaderContext?.SourceId??lastManualReaderSourceId,originLabel);
            translationReader.SetManualSnapshotCore(text, lastManualReaderPng, region, manualSourceCapturedAt, lastManualReaderContext,
                lastManualReaderGameId,lastManualReaderRegionId,lastManualReaderCategory);
            if (regionId == null)
            { translationReader.SetRegionContext("手動框選｜擷取時快照"); translationReader.SetRegionNavigationAvailable(false); }
            else
            {
                var profile=profileDocument.Profiles.FirstOrDefault(p=>p.Id==gameId);
                translationReader.SetRegionContext($"{profile?.Name??"原遊戲"}｜{profile?.Regions.FirstOrDefault(r=>r.Id==regionId)?.Name??"原區域"}｜擷取時快照");
            }
            translationReader.AddHistoryEntries(readerState.Entries);
        }
    }
}
