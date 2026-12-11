using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Drawing;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private ImageTranslationService imageTranslationService;
        private CancellationTokenSource automaticCancellation;
        private Task automaticTask = Task.CompletedTask;
        private long automaticSession;
        private bool automaticOriginalVisible;
        private WindowCaptureSource automaticSource;
        private GameFocusWatch automaticFocus;
        private long automaticUiVisibilityEpoch;
        private bool translationActivityGameBound;
        private string automaticActivityOwner;
        private long automaticActivityEpoch, automaticActivityRevision;
        private string automaticActivityStage;
        private GameProfile automaticProfile;
        private AutoTranslationController automaticController;
        private byte[] lastMonitoringPayload;
        private readonly Dictionary<string, RegionOverlayForm> automaticOverlays = new();
        private readonly Dictionary<string, RegionOverlayForm> automaticStatusOverlays = new();
        private readonly HashSet<string> automaticVisibleStatusIds = new();
        private readonly CheckBox automaticHints = new() { Text = "顯示狀態提示條", Checked = true, Bounds = new Rectangle(370, 3, 165, 25) };
        private RegionOverlayForm translationActivity;
        private readonly Dictionary<string, AutoTranslationController.Update> automaticDisplayed = new();
        private readonly Dictionary<string, string> automaticStatuses = new();
        private readonly ConcurrentDictionary<string, long> automaticRevisions = new();
        private readonly ConcurrentDictionary<string, long> automaticUpdateSequences = new();
        private readonly ConcurrentDictionary<string, AutoTranslationController.Update> automaticPaintUpdates = new();
        private readonly object automaticPaintGate = new();
        private readonly Dictionary<string, (CancellationTokenSource Cancel, AutoTranslationController.Update Basis)> automaticPaintJobs = new();
        private readonly SemaphoreSlim automaticPainter = new(1, 1);
        private readonly ConcurrentDictionary<string, AutoTranslationController.DisplayIntent> automaticDisplayStates = new();
        private readonly ConcurrentDictionary<string, (long Epoch, long Revision, long CaptureId)> automaticRetired = new();
        private readonly Queue<AutoTranslationController.CacheItem> automaticCache = new();
        private string automaticCacheContext;
        private readonly Label automaticStatus = new() { Text = "已停止；先選擇遊戲設定與遊戲視窗", AutoEllipsis = true };

        private ImageTranslationService SharedImageTranslationService
        {
            get
            {
                if (imageTranslationService == null)
                {
                    imageTranslationService = new ImageTranslationService(
#if PANEL_TEST_BUILD
                        modelAttemptBudgetMs: Program.ManualTestOnly ? 30000 : 6000
#endif
                        )
                    {
                        Log = line => AutomaticUi(() => AppendAutomaticLog(line)),
                        AttemptCompleted = (credential, result) => AutomaticUi(() =>
                        {
                            _quotaTracker?.RecordResult(DailyQuotaTracker.MapProvider(credential.Provider, credential.Model), credential.Model,
                                result?.Usage, result?.HttpStatus == 200 && string.IsNullOrWhiteSpace(result?.Error), result?.Error);
                            try { _quotaTracker?.Save(); }
                            catch (Exception ex) { DiagnosticLog.Write("usage.save_failed", new { exception_type = ex.GetType().Name }); AppendAutomaticLog("[用量] 保存失敗：" + ex.GetType().Name); }
                            UpdateTokensUi(result?.Usage);
                            RefreshQuotaBoard();
                        })
                    };
                }
                return imageTranslationService;
            }
        }

        private void BuildAutomaticControls(Control parent)
        {
            var start = new Button { Text = "開始翻譯", Bounds = new Rectangle(0, 0, 110, 30), BackColor = Color.FromArgb(17, 110, 119), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            var pause = new Button { Text = "暫停", Bounds = new Rectangle(120, 0, 80, 30) };
            var original = new Button { Text = "顯示／隱藏譯文", Bounds = new Rectangle(210, 0, 140, 30) };
            toolTips.SetToolTip(pause, "停止監看並撤下譯文；需要繼續時再按「開始翻譯」。");
            toolTips.SetToolTip(original, "只切換譯文顯示，仍持續監看及翻譯。");
            start.Click += async (_, _) => await StartAutomaticTranslationAsync();
            pause.Click += (_, _) => PauseAutomaticTranslation("已暫停");
            original.Click += (_, _) => ToggleAutomaticOriginal();
            automaticStatus.SetBounds(0, 36, 820, 34);
            parent.Controls.AddRange(new Control[] { start, pause, original, automaticHints, automaticStatus });
            // 呈現方式放在全程可見的共用標題列，手動與自動共用同一選擇。
            toolTips.SetToolTip(automaticHints, "關閉遊戲上的階段文字，保留轉圈提示。");
            Disposed += (_, _) => translationActivity?.Dispose();
        }

        private void InitializeAutomaticTranslation()
        {
            if (DialogueTrialTranslation.Enabled)
                Text += "｜C120 日間隔離候選";
            automaticHints.Checked = Properties.Settings.Default.ShowTranslationHints;
            automaticHints.CheckedChanged += (_, _) =>
            {
                if (!automaticHints.Checked) HideCursorHint();
                if(translationActivityGameBound&&translationActivity?.Visible==true&&automaticActivityOwner!=null)
                    ShowMonitorProgress(true,translationActivity.Bounds,automaticActivityOwner,automaticActivityEpoch,
                        automaticActivityRevision,automaticActivityStage);
                foreach (var item in automaticStatusOverlays)
                    if (automaticHints.Checked && automaticVisibleStatusIds.Contains(item.Key) &&
                        automaticFocus?.CanPaint(automaticUiVisibilityEpoch) == true) item.Value.Show();
                    else item.Value.Hide();
                Properties.Settings.Default.ShowTranslationHints = automaticHints.Checked;
                Properties.Settings.Default.Save();
            };
            LoadGameProfiles();
            void Changed(object sender, EventArgs e) => PauseAutomaticTranslation("設定已變更，請重新開始");
            cmbTargetLanguage.SelectedIndexChanged += Changed;
            cmbPreferredProvider.SelectedIndexChanged += Changed;
            foreach (var control in new ComboBox[] { cmbModel, cmbModel_MistralPixtral, cmbModel_Llama4, cmbModel_OpenRouter, cmbModel_OllamaCloud, cmbModel_OpenAI }) control.SelectedIndexChanged += Changed;
            foreach (var control in new TextBox[] { txtApiKey, txtApiKey_MistralPixtral, txtApiKey_Llama4, txtApiKey_OpenRouter, txtApiKey_OllamaCloud, txtApiKey_OpenAI })
                control.TextChanged += (_, _) => { PauseAutomaticTranslation("API 設定已變更，請重新開始"); imageTranslationService?.ResetAutomaticCredentials(); };
            foreach (var enabled in providerEnabled.Values) enabled.CheckedChanged += Changed;
            glossaryGrid.CellValueChanged += (_, _) => { if (!loadingModels) PauseAutomaticTranslation("詞彙表已變更，請重新開始"); };
            glossaryGrid.RowsRemoved += (_, _) => { if (!loadingModels) PauseAutomaticTranslation("詞彙表已變更，請重新開始"); };
            _trayMenu?.Items.Add(new ToolStripSeparator());
            _trayMenu?.Items.Add("開始／恢復自動翻譯", null, async (_, _) => await StartAutomaticTranslationAsync());
            _trayMenu?.Items.Add("暫停自動翻譯", null, (_, _) => PauseAutomaticTranslation("已暫停"));
            _trayMenu?.Items.Add("顯示／隱藏譯文", null, (_, _) => ToggleAutomaticOriginal());
        }

        // 2026-10-03 Steve Peng：UI 設定在啟動前製作快照，背景監看不讀控制項。
        private async Task StartAutomaticTranslationAsync(bool bypassInitialCache = false)
        {
#if PANEL_TEST_BUILD
            // 2026-12-02 Steve Peng：共用自動候選仍有回歸與效能失敗；本次交付只開放手動面板與鎖定刷新。
            // 此處涵蓋按鈕、托盤與恢復入口，不更動正式版本或共用控制器的判斷。
            if (Program.ManualTestOnly) { SafeStatus("本測試版只開放完整面板框選及鎖定刷新；自動模式尚未通過採用。"); return; }
#endif
            long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            if (detectorTraining?.ManualTrainingActive == true)
            {
                SafeStatus("訓練正在執行或保存，結束後請再按「開始翻譯」。");
                return;
            }
            if (isSelecting) { DiagnosticLog.Write("monitor.start_blocked", new { reason = "manual_operation_active", sent_to_llm = false }); if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new { action = "monitor.start", elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, outcome = "blocked", reason = "manual_operation_active" }); SafeStatus("請先完成或取消手動操作"); return; }
            if (!automaticTask.IsCompleted)
            {
                string reason = automaticCancellation == null ? "previous_request_not_finished" : "already_monitoring";
                DiagnosticLog.Write("monitor.start_blocked", new { reason, sent_to_llm = false });
                DiagnosticLog.Write("analysis.node", new { action = "monitor.start", elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, outcome = "blocked", reason });
                SafeStatus(automaticCancellation == null ? "上一輪監看正在結束，請稍後再按開始" : "自動翻譯監看中");
                return;
            }
            try
            {
                var selected = SelectedGameProfile ?? throw new InvalidOperationException("請先新增或選擇遊戲設定檔");
                var target = SelectedGameWindow ?? throw new InvalidOperationException("請先選擇目前的遊戲視窗");
                // 2026-11-21 Steve Peng：開始時核對綁定 HWND/PID，讓下拉誤選無法改寫已記住的遊戲。
                if (!new WindowCaptureSource(target).TryGetClientBounds(out _, requireForeground: false))
                    throw new InvalidOperationException("選擇的遊戲視窗已失效。請重新整理並選取遊戲。");
                if (!string.IsNullOrEmpty(selected.WindowProcessName) &&
                    !string.Equals(selected.WindowProcessName, target.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                    MessageBox.Show(this, $"原設定的程式是 {selected.WindowProcessName}。本次要監看的視窗是「{target}」。\r\n確認要切換嗎？",
                        "確認自動監看對象", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                RememberProfileWindow(selected, target);
                SaveSelectedGameProfile();
                DiagnosticLog.Write("monitor.target_bound", new { process = target.ProcessName, pid = target.ProcessId,
                    hwnd = target.Handle.ToInt64() });
                if (!selected.AutoDetectRegions && !selected.Regions.Any(r => r.Enabled)) throw new InvalidOperationException(GetProfileSetupHint(selected, true));
                if (selected.ClientAspectRatio <= 0 && !selected.AutoDetectRegions) throw new InvalidOperationException("請從「手動框選與管理 ▾」新增手動對話，框住完整外框並保存");
                ProfileStore.Validate(new ProfileDocument { Profiles = new List<GameProfile> { selected } });
                var snapshot = JsonConvert.DeserializeObject<GameProfile>(JsonConvert.SerializeObject(selected), new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
                var credentials = BuildLlmCredentials();
                DiagnosticLog.RegisterSecrets(credentials.Select(c => c.ApiKey));
                if (credentials.Count == 0) throw new InvalidOperationException("請先設定至少一組可用的 API Key 與模型");
                // 先驗證可錄影浮窗；遊戲 HWND 擷取是否含譯文仍需實機驗收。
                using (var probe = new RegionOverlayForm(new Rectangle(0, 0, 8, 8), Color.Black))
                {
                    _ = probe.Handle;
                    if (!probe.RecordingVisible) throw new InvalidOperationException("目前系統無法建立可錄影的譯文浮窗");
                }
                // 2026-11-07 Steve Peng：單一相容的 OpenAI 監看可直接啟用 B／low。保留多供應商備援及原試用旗標。
                string targetLanguage = GetSelectedTargetLanguageCode();
                string fastJapaneseMode = Environment.GetEnvironmentVariable("SCREENOCR_JPQ_B_LOW");
                bool fastJapanese = (fastJapaneseMode == "1" || (fastJapaneseMode == null && credentials.Count == 1)) &&
                    targetLanguage == "zh-TW" && FastJapaneseTranslation.Supports(credentials[0]);
                bool dialogueTrial = DialogueTrialTranslation.Enabled &&
                    targetLanguage == "zh-TW" && credentials.Count == 1 && DialogueTrialTranslation.Supports(credentials[0]);
                if (DialogueTrialTranslation.Enabled && !dialogueTrial)
                    throw new InvalidOperationException("B2 試用請選繁體中文，並單獨啟用 OpenAI GPT-4.1 或 gpt-6.2-sol。");
                bool useTaiwanMenuPrompt = !fastJapanese && targetLanguage == "zh-TW" && credentials[0].Provider == LlmProvider.OpenAI &&
                    credentials[0].Model == ProviderModels.OpenAiDefaultModel && snapshot.MenuTransport == MenuTransportMode.PerColumn;
                if (fastJapanese && credentials.Count > 1) credentials.RemoveRange(1, credentials.Count - 1);
                string glossaryJson = SerializeGlossary();
                string prompt = dialogueTrial ? DialogueTrialTranslation.Prompt :
                    fastJapanese ? FastJapaneseTranslation.BasePrompt(snapshot.Name, ReadGlossary(glossaryJson)) :
                    MenuTranslation.BuildMonitoringPrompt(BuildImagePrompt(glossaryJson, targetLanguage));
                string cachePrompt = dialogueTrial ? DialogueTrialTranslation.Version + "\n" + prompt :
                    fastJapanese ? FastJapaneseTranslation.Version + "\n" + prompt : prompt;
                // 監看完成結果與記憶體使用同一設定範圍。舊資料仍可管理；缺端點／帳號身分的紀錄不自動套用。
                string diskContext = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                {
                    Version = "r8-monitor-1", Game = snapshot.Id, Prompt = cachePrompt,
                    Credentials = credentials.Select(c => new { c.Provider, c.BaseUrl, c.Model, c.ApiKey }),
                    snapshot.MenuTransport, useTaiwanMenuPrompt
                }))));
                string detectorModelsRoot = DetectorBundleStore.RootForGame(
                    DetectorBundleStore.RootForProfile(profileStore.FilePath), snapshot.DetectorGameId);
                var service = SharedImageTranslationService;
                CloseOverlay();
                HideCursorHint();
                automaticOriginalVisible = false;
                automaticStatuses.Clear();
                automaticRevisions.Clear();
                automaticRetired.Clear();
                Volatile.Write(ref lastMonitoringPayload,null);
                var source = new WindowCaptureSource(target);
                // 2026-10-03 Steve Peng：原本開始後仍留在設定頁，必須另行切回遊戲。
                // 現在先完成前景切換，失敗則保留設定頁並顯示下一步，不啟動背景請求。
                ProfileSetForegroundWindow(target.Handle);
                if (!WaitForProfileWindowReady(target.Handle) || !source.TryGetClientBounds(out _))
                    throw new InvalidOperationException("無法切回遊戲；請確認遊戲未縮小，再按「開始翻譯」");
                long session = ++automaticSession;
                DiagnosticLog.Write("monitor.start", new { monitor_session = session, game_id = snapshot.Id,
                    autodetect = snapshot.AutoDetectRegions, enabled_regions = snapshot.Regions.Count(r => r.Enabled),
                    poll_ms = snapshot.PollIntervalMs, stable_ms = snapshot.StableMs, frame_confirm_ms = snapshot.FrameConfirmMs,
                    screen_change_limit = snapshot.ScreenChangeFraction, screen_change_source = "game.ScreenChangeFraction", change_limit_unit = "fraction",
                    disappear_ms = snapshot.DisappearMs, request_budget_ms = snapshot.RequestBudgetMs,
                    min_interval_ms = snapshot.MinRequestIntervalMs, requests_per_minute = snapshot.RequestsPerMinute,
                    translation_model = credentials[0].Model, prompt_version = dialogueTrial ? DialogueTrialTranslation.Version : null });
                // 2026-10-31 Steve Peng：只在診斷啟用時建立監看起始摘要，不記設定全文、提示或憑證。
                if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new
                {
                    action = "monitor.start", monitor_session = session, game_id = snapshot.Id,
                    autodetect = snapshot.AutoDetectRegions, enabled_regions = snapshot.Regions.Count(r => r.Enabled),
                    poll_ms = snapshot.PollIntervalMs, stable_ms = snapshot.StableMs, frame_confirm_ms = snapshot.FrameConfirmMs,
                    request_budget_ms = snapshot.RequestBudgetMs, min_interval_ms = snapshot.MinRequestIntervalMs,
                    elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    outcome = "started", reason = (string)null
                });
                automaticCancellation = new CancellationTokenSource();
                var cancellation = automaticCancellation;
                automaticSource = source;
                var focus = StartAutomaticFocusWatch(session, source);
                automaticProfile = snapshot;
                automaticStatus.Text = snapshot.AutoDetectRegions ? "已開始，正在尋找遊戲文字" : "已開始，正在等待對話文字穩定";
                SafeStatus(automaticStatus.Text);
                profileHint.Text = dialogueTrial
                    ? $"V3.0.0 C120｜B2｜{snapshot.Detector.ModelIdentity}｜{credentials[0].Model}｜監看 {snapshot.PollIntervalMs} ms，限速 {snapshot.RequestsPerMinute} 筆／分鐘"
                    : "自動翻譯執行中。新的文字確認後會送出；相同畫面使用已存翻譯。";
                AppendAutomaticLog($"[自動] {snapshot.Name}，{(snapshot.AutoDetectRegions ? "全遊戲畫面分析" : snapshot.Regions.Count(r => r.Enabled) + " 個手動區域")}；檢查間隔 {snapshot.PollIntervalMs} ms，文字穩定 {snapshot.StableMs} ms；確認文字後裁切並以原尺寸灰階送出。");
                if (fastJapanese) AppendAutomaticLog("[自動] 已啟用 OpenAI B／low 快速翻譯。");
                bool captureReaderSources = PresentationMode != TranslationPresentationMode.InPlace || readerExplicitlyOpened;
                bool readerOnlyPresentation = PresentationMode == TranslationPresentationMode.Reader;
                automaticTask = Task.Run(async () =>
                {
                    TextRegionDetector loadedDetector = null;
                    var selectedDetector = snapshot.Detector;
                    string trialSha = snapshot.AutoDetectRegions && DetectorBundleStore.IsHash(snapshot.ValidatedDetectorTrial)
                        ? snapshot.ValidatedDetectorTrial.ToUpperInvariant() : null;
                    if (snapshot.AutoDetectRegions || selectedDetector.Backend == DetectorBackend.CpuPpOcrV5 ||
                        selectedDetector.ImportedModelSha256 != null)
                    {
                        try
                        {
                            loadedDetector = DetectorTrial.Load(snapshot, detectorModelsRoot, out string fallback);
                            loadedDetector.ScreenChangeFraction = snapshot.ScreenChangeFraction;
                            snapshot.Detector = loadedDetector.EffectiveOptions;
                            string modelFile = snapshot.Detector.ModelSource(detectorModelsRoot);
                            DiagnosticLog.Write("detector.loaded", new { selected = selectedDetector, effective = snapshot.Detector,
                                model_path = modelFile, trial_sha256 = trialSha, fallback, fingerprint = snapshot.Detector.Fingerprint, cold_load_ms = loadedDetector.LoadMs });
                            ReportDetectorLoad(session, snapshot.Id, $"已載入 {snapshot.Detector.ModelIdentity} · {modelFile}" +
                                (fallback == null ? "" : "\r\n選用的模型載入失敗，已啟用可用的回退模型。" + fallback));
                        }
                        catch (Exception ex)
                        {
                            DiagnosticLog.Write("detector.load_failed", new { selected = selectedDetector.ModelIdentity, exception_type = ex.GetType().Name });
                            ReportDetectorLoad(session, snapshot.Id, "偵測器載入失敗 · " + ex.Message);
                        }
                    }
                    // 2026-11-19 Steve Peng：監看啟動各自建立偵測幾何，譯文快取仍使用已確認的翻譯條件。
                    if (diskContext != automaticCacheContext) { automaticCache.Clear(); automaticCacheContext = diskContext; }
                    var detector = snapshot.AutoDetectRegions ? loadedDetector : null;
                    using var ownedDetector = loadedDetector;
                    long captureSequence = 0;
                    var probes = new ConcurrentDictionary<string, AutoTranslationController.RetirementProbe>(StringComparer.Ordinal);
                    var rowChecks = new ConcurrentDictionary<string, AutoTranslationController.RowCaptureCheck>(StringComparer.Ordinal);
                    var coveredMenuChecks = new Dictionary<string, (long Epoch, long Revision, long CoveredAt)>();
                    var retirements = new ConcurrentQueue<(AutoTranslationController.RetirementProbe Probe, WindowCaptureSource.FrameSnapshot Stamp)>();
                    AutoTranslationController controller = null;
                    using var ownedController = controller = new AutoTranslationController(snapshot,
                        async (image, region, token) =>
                        {
                            string imageInfo = $"[圖片] {region.Name}：{image.Width} x {image.Height}，{region.Kind}";
                            AutomaticUi(() => AppendAutomaticLog(imageInfo));
                            var timer = System.Diagnostics.Stopwatch.StartNew();
                            // 2026-10-19 Steve Peng：圈圈位置由本次 flight 固定，不再從共用 service 猜測手動或自動來源。
                            var activityBounds = controller.ActiveTranslationBounds;
                            long activityEpoch = controller.ActiveTranslationVisibilityEpoch;
                            long activityRevision = controller.ActiveTranslationRevision;
                            ImageTranslationService.MonitorPayloadPreview.Value = bytes =>
                            {
                                if(session==Interlocked.Read(ref automaticSession))Volatile.Write(ref lastMonitoringPayload,bytes);
                            };
                            GeminiClient.GeminiResult result;
                            bool menuColumn = region.Kind == RegionKind.Menu && !region.IsMenuAtlas;
                            // 2026-11-17 Steve Peng：實際送出時從固定列欄 ID 得到目前欄位，供原監看提示條顯示。
                            int columns = region.ColumnEdges.Count - 1;
                            int firstSlot = menuColumn && columns > 1 ? Enumerable.Range(0, region.RequestAreas.Count)
                                .FirstOrDefault(i => !region.RequestAreas[i].IsEmpty, -1) : -1;
                            string columnName = firstSlot < 0 ? "" : columns == 2
                                ? (firstSlot % columns == 0 ? "左欄" : "右欄")
                                : $"第 {firstSlot % columns + 1} 欄";
                            bool reusableText = false;
                            var regionPrompt = region.ShopItemNames ? prompt + MenuTranslation.ShopItemPrompt : prompt;
                            try { result = await service.TranslateAsync(image, credentials,
                                dialogueTrial ? DialogueTrialTranslation.WithRegions(region.RequestAreas, image.Size) :
                                fastJapanese ? FastJapaneseTranslation.WithRegions(regionPrompt, region.RequestAreas, menuColumn) :
                                menuColumn ? MenuTranslation.BuildMenuColumnPrompt(regionPrompt,region.RequestAreas,region.RequestAreas.Count(a=>!a.IsEmpty),
                                    useTaiwanPrompt:useTaiwanMenuPrompt && region.AutomaticallyDetected, includeSource: true,
                                    containsBlankSlot:region.HasEmptyMenuSlot):
                                MenuTranslation.BuildLayoutPrompt(prompt,region.RequestAreas, includeSource: true),
                                token, true, snapshot.RequestBudgetMs, snapshot.MinRequestIntervalMs, snapshot.RequestsPerMinute,
                                status =>
                                {
                                    if(status.StartsWith("翻譯中：準備送出至",StringComparison.Ordinal))return;
                                    controller.ReportProgress(region.Id,status);
                                },
                                validateResponse: text =>
                                {
                                    var layout = region.Kind == RegionKind.Menu
                                        ? MenuTranslation.ParseMenuItems(text, region.RequestAreas)
                                        : MenuTranslation.ParseLayout(text, region.RequestAreas.Count, maximumCount: 100);
                                    reusableText = layout.HasText && region.RequestAreas.Select((area, i) =>
                                        area.IsEmpty || !string.IsNullOrWhiteSpace(layout.Lines[i])).All(covered => covered);
                                },
                                diagnosticOperation: controller.ActiveDiagnosticOperation,
                                outputTokenLimit: region.Kind == RegionKind.Dialogue ? 4096 : Math.Clamp(region.RequestAreas.Count * 384, 1024, 32768),
                                preserveImageResolution: !region.AutomaticallyDetected && region.Kind == RegionKind.Dialogue && region.BorderTemplate.Length > 0,
                                requestStateChanged: _ => { }, // 自動階段從真正准入後更新。快捷仍用既有圈圈。
                                fastJapaneseAreas: fastJapanese || dialogueTrial ? region.RequestAreas : null,
                                completedLookup: key => bypassInitialCache ? null : controller.ReadCompletedRequest(key),
                                reusableText: () => reusableText, beforeHttpSend: controller.ActiveHttpAdmission,
                                admitted: credential =>
                                {
                                    var stage=$"已送給 {credential.DisplayName}｜正在辨識與翻譯{columnName}";
                                    controller.ReportProgress(region.Id,stage);
                                    AutomaticUi(() =>
                                    {
                                        if(session==automaticSession&&focus.CanPaint(activityEpoch)&&
                                            automaticRevisions.TryGetValue(region.Id,out long revision)&&revision==activityRevision&&
                                            (!rowChecks.TryGetValue(region.Id,out var check)||check.Probe.Epoch!=activityEpoch||
                                                check.Probe.Revision!=activityRevision||check.Foreground.IsEmpty)&&
                                            !IsAutomaticallyRetired(region.Id,activityEpoch,activityRevision))
                                            ShowMonitorProgress(true,activityBounds,region.Id,activityEpoch,activityRevision,stage);
                                    });
                                }).ConfigureAwait(false); }
                            finally { ImageTranslationService.MonitorPayloadPreview.Value = null; }
                            string durationInfo = $"[等待及 API] {region.Name}：{timer.ElapsedMilliseconds} ms";
                            AutomaticUi(() => AppendAutomaticLog(durationInfo));
                            return result;
                        },
                        update =>
                        {
                            // 2026-12-01 Steve Peng：晚回覆只投遞外部歷史，不把原版本寫回當前版本／撤窗表。
                            if (update.ReaderHistoryOnly)
                            {
                                if (session == Interlocked.Read(ref automaticSession))
                                    AutomaticUi(() => ApplyAutomaticUpdate(session, source, snapshot, update));
                                return;
                            }
                            // UI 忙碌時 BeginInvoke 可能排隊；先在產生端作廢舊版，不能等 UI 取出才比。
                            lock (automaticPaintGate)
                            {
                                if (session != Interlocked.Read(ref automaticSession)) return;
                                automaticRevisions[update.Region.Id] = update.Revision;
                                automaticDisplayStates[update.Region.Id] = update.DisplayState;
                                automaticUpdateSequences[update.Region.Id] = update.Sequence;
                                if (update.Intent != AutoTranslationController.DisplayIntent.StatusOnly)
                                    automaticPaintUpdates[update.Region.Id] = update;
                                if (update.Retirement != null &&
                                    !IsAutomaticallyRetired(update.Region.Id, update.VisibilityEpoch, update.Revision))
                                    probes[update.Region.Id] = update.Retirement;
                                else if (update.Intent != AutoTranslationController.DisplayIntent.StatusOnly)
                                {
                                    probes.TryRemove(update.Region.Id, out _);
                                    rowChecks.TryRemove(update.Region.Id, out _);
                                }
                            }
                            AutomaticUi(() => ApplyAutomaticUpdate(session, source, snapshot, update));
                        }, cancellation.Token, automaticCache, new TranslationCache(snapshot.Id, diskContext,
                            line => AutomaticUi(() => AppendAutomaticLog(line)), root: ProfilePreviewRoot, perRegion: true),
                        cursorLearned: region =>
                        {
                            if (region.AutomaticallyDetected) return;
                            var learnedRegion = JsonConvert.DeserializeObject<TranslationRegion>(JsonConvert.SerializeObject(region),
                                new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
                            var learned = learnedRegion.CursorFeatures;
                            AutomaticUi(() =>
                            {
                                if (session != automaticSession) return;
                                var draft = ProfileStore.Copy(profileDocument);
                                var game = draft.Profiles.FirstOrDefault(p => p.Id == snapshot.Id);
                                var saved = game?.Regions.Concat(game.DetectedRegions).FirstOrDefault(r => r.Id == region.Id);
                                if (saved == null) return;
                                // 2026-10-04 Steve Peng：同一外框的當前種類與列槽同步回設定，清單不能一直顯示舊分類。
                                saved.Kind = learnedRegion.Kind;
                                saved.RowEdges = learnedRegion.RowEdges;
                                saved.ColumnEdges = learnedRegion.ColumnEdges;
                                saved.CursorFeatures = learned;
                                saved.TextOnlyDetection = learnedRegion.TextOnlyDetection;
                                saved.BorderTemplate = learnedRegion.BorderTemplate;
                                saved.Bounds = learnedRegion.Bounds;
                                saved.TextBounds = learnedRegion.TextBounds;
                                saved.PanelColorArgb = learnedRegion.PanelColorArgb;
                                saved.DetectorTextAreas = learnedRegion.DetectorTextAreas;
                                saved.DetectorSafeAreas = learnedRegion.DetectorSafeAreas;
                                try
                                {
                                    profileStore.Save(draft);
                                    profileDocument = draft;
                                    lastValidProfileDocument = ProfileStore.Copy(draft);
                                    RefreshGameProfiles(draft.Profiles.FirstOrDefault(p => p.Id == SelectedGameProfile?.Id));
                                    AppendAutomaticLog($"[游標] {snapshot.Name}／{region.Name}：已保存 {learned.Count} 種截圖特徵");
                                     // 監看會發佈當幀的孔與座標；不能從已顯示的舊圖再排一次。
                                }
                                catch (Exception ex) { DiagnosticLog.Write("profile.save_failed", new { exception_type = ex.GetType().Name }); AppendAutomaticLog("[游標] 特徵保存失敗：" + ex.Message); }
                            });
                        }, previewSaved: region => AutomaticUi(() =>
                        {
                            if (session != automaticSession || SelectedProfileRegion?.Id != region.Id) return;
                            profilePreviewRegionId = null;
                            UpdateProfileRegionPreview();
                        }), detectText: detector == null ? null : image =>
                        {
                            var boxes = controller.DetectMainFrame(detector,image);
                            controller.SourceFrameUnchanged=detector.ReusedFrame;
                            if (NaturalActivity.Instrumented) FinalHourProbe.Event(detector.ReusedFrame ? "main_reused" :
                                controller.AutomaticDetectionAreas?.Count == 0 ? "main_full_discovery" : "main_fresh",
                                session, captureSequence, System.Diagnostics.Stopwatch.GetTimestamp());
                            int resizedWidth = detector.ResizedSize.Width;
                            int resizedHeight = detector.ResizedSize.Height;
                            var scores = boxes.Where(b => float.IsFinite(b.Score)).Select(b => b.Score).OrderBy(v => v).ToArray();
                            var boxSamples = boxes.OrderByDescending(b => float.IsFinite(b.Score) ? b.Score : -1).Take(8)
                                .Select(b => new { x = b.Bounds.X, y = b.Bounds.Y, width = b.Bounds.Width, height = b.Bounds.Height,
                                    score = float.IsFinite(b.Score) ? b.Score : (float?)null }).ToArray();
                            DiagnosticLog.Write("detector.frame", new { effective = detector.EffectiveOptions, reused_frame=detector.ReusedFrame,
                                detector_instance=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(detector),
                                source_invalidated=controller.DetectionRefreshRequired,
                                change_areas_state=controller.AutomaticDetectionAreas==null?"null":controller.AutomaticDetectionAreas.Count==0?"empty":"present",
                                change_area_count=controller.AutomaticDetectionAreas?.Count,
                                capture_id = captureSequence, scope = "full_viewport", long_edge = detector.LongEdge,
                                ratio_x = detector.RatioX, ratio_y = detector.RatioY,
                                downscaled = resizedWidth < image.Width || resizedHeight < image.Height, resized_width = resizedWidth, resized_height = resizedHeight,
                                source_width = image.Width, source_height = image.Height, detector_content_bounds=detector.DetectionContentBounds, input_width = detector.InputSize.Width,
                                input_height = detector.InputSize.Height, detector_preprocess_ms = detector.PreprocessMs,
                                inference_and_postprocess_ms = detector.InferenceAndPostprocessMs,
                                coordinate_restore_ms = detector.RestoreCoordinatesMs, boxes = boxes.Count,
                                accepted_boxes = boxes.Count(b => float.IsFinite(b.Score) && b.Score >= b.MinimumScore),
                                rejected_boxes = boxes.Count(b => !float.IsFinite(b.Score) || b.Score < b.MinimumScore), score_threshold = detector.EffectiveOptions.BoxThreshold,
                                score_min = scores.Length == 0 ? (float?)null : scores[0],
                                score_median = scores.Length == 0 ? (float?)null : scores[scores.Length / 2],
                                score_max = scores.Length == 0 ? (float?)null : scores[^1],
                                sample_boxes = boxSamples, sample_boxes_truncated = boxes.Count > boxSamples.Length });
                            return boxes;
                        }, templateStore: LocalGraphicTemplateStore, detectorModelsRoot: detectorModelsRoot,
                        initialPaintDetector: snapshot.AutoDetectRegions ? null : loadedDetector) { BatchReadyRegions = true, BypassInitialCache = bypassInitialCache,
                            UseTaiwanMenuPrompt = useTaiwanMenuPrompt, TrackHttpSendStart = true,
                            CaptureReaderSources = captureReaderSources, ReaderOnlyPresentation = readerOnlyPresentation };
                    controller.LatestRowCheck = owner => rowChecks.TryGetValue(owner,out var check) ? check : null;
                    Volatile.Write(ref automaticController, controller);
                    var monitorClock = System.Diagnostics.Stopwatch.StartNew();
                    var monitorEpoch = DateTimeOffset.UtcNow;
                    DateTimeOffset MonitorNow() => monitorEpoch.AddTicks(monitorClock.Elapsed.Ticks);
                    // 2026-11-10 Steve Peng：擷取不再等待上一輪辨識。保留原 poll，原圖只有一個待分析槽，
                    // 不併行跑 V3，也不讓擷取端接觸分析持有的 Bitmap 或狀態。
                    var adaptiveShopIds = snapshot.Regions.Where(region => region.Enabled && ShopPanelLayout.IsAdaptive(region))
                        .Select(region => region.Id).ToHashSet(StringComparer.Ordinal);
                    var frames = Channel.CreateBounded<(WindowCaptureSource.FrameSnapshot Frame, long Epoch, string Error, bool AdaptiveShopOnly)>(
                        new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest },
                        dropped =>
                        {
                            if (FinalHourProbe.Enabled && dropped.Frame.Pixels != null)
                                FinalHourProbe.Event("dropped", session, dropped.Frame.CaptureId, System.Diagnostics.Stopwatch.GetTimestamp());
                            dropped.Frame.Pixels?.Dispose();
                        });
                    var producer = Task.Run(async () =>
                    {
                        long attempt = 0;
                        string previousError = null;
                        DateTimeOffset lastCaptureFailureLoggedAt = DateTimeOffset.MinValue;
                        long nextFullCapture = 0;
                        bool retirementOnly = false;
                        int interval = snapshot.PollIntervalMs;
                        long intervalTicks = interval * System.Diagnostics.Stopwatch.Frequency / 1000;
                        bool HasDisplayedSource(AutoTranslationController.RetirementProbe probe, long epoch) =>
                            probe.Epoch == epoch && !IsAutomaticallyRetired(probe.Owner, probe.Epoch, probe.Revision) &&
                            automaticDisplayStates.TryGetValue(probe.Owner, out var display) &&
                            display == AutoTranslationController.DisplayIntent.SetTranslation;
                        Task WaitUntil(long tick) => Task.Delay(TimeSpan.FromSeconds(
                            Math.Max(0, tick - System.Diagnostics.Stopwatch.GetTimestamp()) /
                            (double)System.Diagnostics.Stopwatch.Frequency), cancellation.Token);
                        try
                        {
                            while (!cancellation.IsCancellationRequested)
                            {
                                if (StateMatchProbe.Active) await StateMatchProbe.WaitForPicture(cancellation.Token).ConfigureAwait(false);
                                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                                var visibility = focus.Refresh();
                                string error = null;
                                bool adaptiveShopOnly = false;
                                WindowCaptureSource.FrameSnapshot capture = default;
                                var client = visibility.Client;
                                if (!visibility.Foreground)
                                    error = "已暫停擷取：請切回選定的遊戲視窗；切回後會自動繼續";
                                else if (ManualAspectChanged(snapshot, client.Size))
                                {
                                    // 2026-11-15 Steve Peng：固定手動框仍按登錄比例驗證；購物面板以當幀完整外框定位。
                                    adaptiveShopOnly = adaptiveShopIds.Count > 0;
                                    if (!adaptiveShopOnly) error = AutoTranslationController.ManualAspectChangedStatus;
                                }
                                if (retirementOnly && started >= nextFullCapture) retirementOnly = false;
                                if (retirementOnly && (error != null || !probes.Values.Any(p => HasDisplayedSource(p, visibility.Epoch))))
                                {
                                    retirementOnly = false;
                                    await WaitUntil(nextFullCapture).ConfigureAwait(false);
                                    continue;
                                }

                                bool offer = !retirementOnly;
                                if (error == null)
                                {
                                    var viewport = ProfileGeometry.ToScreen(snapshot.Viewport, client);
                                    ++attempt;
                                    Bitmap frame = null;
                                    try
                                    {
                                        using var captureActivity = NaturalActivity.Enter();
                                        frame = source.Capture(viewport);
                                        if (!ReferenceEquals(focus.Refresh(), visibility))
                                            throw new InvalidOperationException("擷取期間遊戲焦點或視窗幾何已改變");
                                        long completed = System.Diagnostics.Stopwatch.GetTimestamp();
                                        capture = new WindowCaptureSource.FrameSnapshot(frame,session,source.Handle,attempt,
                                            completed,MonitorNow(),client,viewport,visibility.Dpi,"PrintWindow/client");
                                        long probeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                                        int checkedProbes = 0;
                                        foreach (var entry in probes)
                                        {
                                            var probe = entry.Value;
                                            if (adaptiveShopOnly && !adaptiveShopIds.Contains(probe.Owner)) continue;
                                            if (probe.Epoch != visibility.Epoch || IsAutomaticallyRetired(probe.Owner, probe.Epoch, probe.Revision)) continue;
                                            if (retirementOnly && !HasDisplayedSource(probe, visibility.Epoch)) continue;
                                            checkedProbes++;
                                            bool recovering = coveredMenuChecks.TryGetValue(probe.Owner, out var covered) &&
                                                covered.Epoch == probe.Epoch && covered.Revision == probe.Revision &&
                                                probe.CaptureId <= covered.CoveredAt;
                                            if (!retirementOnly && !recovering) coveredMenuChecks.Remove(probe.Owner);
                                            var rowCheck = AutoTranslationController.CheckCapturedRows(probe, capture, recovering);
                                            bool newlyCovered = false;
                                            if (!retirementOnly && rowCheck != null)
                                            {
                                                lock (automaticPaintGate)
                                                    if (probes.TryGetValue(entry.Key,out var current) && ReferenceEquals(current,probe))
                                                    {
                                                        newlyCovered = !rowCheck.Foreground.IsEmpty &&
                                                            (!rowChecks.TryGetValue(entry.Key, out var previous) || previous.Foreground.IsEmpty ||
                                                                previous.Probe.Revision != probe.Revision || previous.Probe.Epoch != probe.Epoch);
                                                        rowChecks[entry.Key] = rowCheck;
                                                    }
                                            }
                                            if (!retirementOnly && rowCheck is { Foreground.IsEmpty: false })
                                                coveredMenuChecks[probe.Owner] = (probe.Epoch, probe.Revision, capture.CaptureId);
                                            if (newlyCovered) HideCoveredMenu(session, rowCheck, capture.Timestamp);
                                            if (rowCheck?.RetirementReason is { } reason && RevokeAutomaticSource(session, probes, probe, capture, reason))
                                            {
                                                probes.TryRemove(entry);
                                                rowChecks.TryRemove(entry.Key,out _);
                                                coveredMenuChecks.Remove(entry.Key);
                                                retirements.Enqueue((probe, capture with { Pixels = null }));
                                                offer = true;
                                            }
                                        }
                                        if (checkedProbes > 0 && DiagnosticLog.Current?.Enabled == true)
                                            DiagnosticLog.Write("analysis.node",new { action="source.early_retirement", capture_id=attempt,
                                                monitor_session=session, checked_probes=checkedProbes,
                                                elapsed_ms=System.Diagnostics.Stopwatch.GetElapsedTime(probeStarted).TotalMilliseconds });
                                        if (retirementOnly) DiagnosticLog.Write("monitor.retirement_probe", new
                                        {
                                            capture_id = attempt, monitor_session = session, checked_probes = checkedProbes,
                                            capture_started_timestamp = started, capture_completed_timestamp = completed, promoted = offer,
                                            elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds
                                        });
                                        if (offer)
                                        {
                                            Volatile.Read(ref detectorTraining)?.OfferMonitoringSample(source.Handle, frame);
                                            DiagnosticLog.Write("monitor.capture", new { capture_id = attempt,
                                            capture_started_timestamp = started, capture_completed_timestamp=completed,monitor_session=session,
                                            hwnd=capture.Window.ToInt64(),capture.Client,capture.Dpi,capture.Backend,
                                            viewport_x = viewport.X, viewport_y = viewport.Y, width = viewport.Width, height = viewport.Height,
                                            capture_ms = System.Diagnostics.Stopwatch.GetElapsedTime(started,completed).TotalMilliseconds });
                                            if (NaturalActivity.Instrumented) FinalHourProbe.Event("capture_ready", session, attempt, completed);
                                            frame = null; // Channel owns Pixels until the reader takes it.
                                        }
                                    }
                                    catch (InvalidOperationException ex)
                                    {
                                        capture = default;
                                        error = ex.Message;
                                        if (retirementOnly)
                                        {
                                            retirementOnly = false;
                                            await WaitUntil(nextFullCapture).ConfigureAwait(false);
                                            continue;
                                        }
                                        if (NaturalActivity.Instrumented) FinalHourProbe.Event("capture_failed", session, attempt, System.Diagnostics.Stopwatch.GetTimestamp());
                                        var failureTime = MonitorNow();
                                        if (error != previousError || (failureTime - lastCaptureFailureLoggedAt).TotalSeconds >= 5)
                                        {
                                            DiagnosticLog.Write("monitor.capture_failed", new { capture_attempt_id = attempt,
                                                capture_started_timestamp = started, exception_type = ex.GetType().Name,
                                                capture_ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,monitor_session = session });
                                            lastCaptureFailureLoggedAt = failureTime;
                                        }
                                    }
                                    finally { frame?.Dispose(); }
                                }
                                if (!offer)
                                {
                                    retirementOnly = false;
                                    await WaitUntil(nextFullCapture).ConfigureAwait(false);
                                    continue;
                                }
                                if (FinalHourProbe.Enabled && capture.Pixels != null)
                                    FinalHourProbe.Event("offer", session, capture.CaptureId, System.Diagnostics.Stopwatch.GetTimestamp());
                                if (!frames.Writer.TryWrite((capture, visibility.Epoch, error, adaptiveShopOnly))) capture.Pixels?.Dispose();
                                if (error != previousError) DiagnosticLog.Write("monitor.capture_state", new { available = error == null,
                                    reason = error == null ? "resumed" : error.StartsWith("遊戲比例") ? "viewport_aspect_changed" : "window_unavailable_or_capture_failed",
                                    monitor_session = session });
                                previousError = error;
                                // 2026-11-23 Steve Peng：已有當頁譯文時，可提早核對一次同來源原圖。
                                // 只有原有列比對確認換字或消失才交出該幀。一般 OCR、取樣與穩定觀察仍按原週期。
                                nextFullCapture = started + intervalTicks;
                                long halfway = started + intervalTicks / 2;
                                retirementOnly = !StateMatchProbe.Active && !Volatile.Read(ref automaticOriginalVisible) &&
                                    error == null && interval >= 200 && halfway > System.Diagnostics.Stopwatch.GetTimestamp() &&
                                    probes.Values.Any(p => HasDisplayedSource(p, visibility.Epoch));
                                await WaitUntil(retirementOnly ? halfway : nextFullCapture).ConfigureAwait(false);
                            }
                            frames.Writer.TryComplete();
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { frames.Writer.TryComplete(); }
                        catch (Exception ex) { frames.Writer.TryComplete(ex); }
                    });
                    try
                    {
                        Task<bool> frameReady = null;
                        void ApplyRetirements()
                        {
                            using var activity = NaturalActivity.Enter();
                            while (retirements.TryDequeue(out var retired))
                                controller.ObserveFastRetirement(retired.Probe, retired.Stamp);
                        }
                        bool initialAnalysis=true;
                        while (!cancellation.IsCancellationRequested)
                        {
                            frameReady ??= frames.Reader.WaitToReadAsync(cancellation.Token).AsTask();
                            var pending = controller.PendingTask;
                            if (controller.RequestInProgress &&
                                (pending.IsCompleted || await Task.WhenAny(frameReady, pending).ConfigureAwait(false) == pending))
                            {
                                ApplyRetirements();
                                var visibility = focus.Current;
                                if (!focus.CanPaint(visibility.Epoch))
                                    controller.SuspendCapture("遊戲焦點已變，等待新的來源擷取");
                                using (NaturalActivity.Enter()) controller.StoreCompletedWithoutPaint(MonitorNow());
                            }
                            if (!await frameReady.ConfigureAwait(false)) break;
                            frameReady = null;
                            if (!frames.Reader.TryRead(out var next)) continue;
                            var captured = next.Frame;
                            using var frame = captured.Pixels;
                            if (frame == null || !focus.CanPaint(next.Epoch))
                            {
                                if (next.Error?.StartsWith("遊戲比例") == true) controller.InvalidateAll(next.Error);
                                else controller.SuspendCapture(next.Error ?? "遊戲焦點已變，等待新的來源擷取");
                                controller.StoreCompletedWithoutPaint(MonitorNow());
                                if (next.Error != null)
                                    AutomaticUi(() => { if (session == automaticSession && focus.Current.Epoch == next.Epoch) automaticStatus.Text = next.Error; });
                                continue;
                            }
                            if (FinalHourProbe.Enabled) FinalHourProbe.Event("taken", session, captured.CaptureId, System.Diagnostics.Stopwatch.GetTimestamp());
                            captureSequence = captured.CaptureId;
                            using var observationActivity = NaturalActivity.Enter();
                            ApplyRetirements();
                            FinalHourJobProbe.ReadFrame(frame, session, captureSequence);
                            long observedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                            if(initialAnalysis)
                                AutomaticUi(() =>
                                {
                                    if(session!=automaticSession||!focus.CanPaint(next.Epoch)||automaticActivityOwner!=null)return;
                                    ShowMonitorProgress(true,captured.Viewport,"",next.Epoch,0,"開始分析文字");
                                });
                            if (StateMatchProbe.Active) StateMatchProbe.Begin(controller);
                            var observeProbe = FinalHourProbe.Stamp();
                            controller.ObserveFrame(frame, captured.Viewport, captured.CapturedAt, captured.CaptureId, next.Epoch,
                                adaptiveShopOnly: next.AdaptiveShopOnly);
                            var observeEndProbe = FinalHourProbe.Stamp();
                            if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new
                            {
                                action = "monitor.observe_frame", monitor_session = session, capture_id = captureSequence,
                                viewport_width = captured.Viewport.Width, viewport_height = captured.Viewport.Height,
                                adaptive_shop_only = next.AdaptiveShopOnly,
                                graphic_ms = controller.FrameGraphicMs, group_build_ms = controller.LastGroupBuildMs,
                                capture_to_observe_ms = System.Diagnostics.Stopwatch.GetElapsedTime(captured.Timestamp, observedAt).TotalMilliseconds,
                                elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(observedAt).TotalMilliseconds, outcome = "completed"
                            });
                            long pumpTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                            var pumpProbe = FinalHourProbe.Stamp();
                            ApplyRetirements();
                            if (focus.CanPaint(next.Epoch)) controller.Pump(MonitorNow(), frame, captured.Viewport, captured.CaptureId);
                            else controller.SuspendCapture("遊戲焦點已變，等待新的來源擷取");
                            if(initialAnalysis)
                            {
                                initialAnalysis=false;
                                bool pendingWork=controller.HasMonitorProgress;
                                AutomaticUi(() =>
                                {
                                    if(session!=automaticSession||!focus.CanPaint(next.Epoch)||automaticActivityOwner!="")return;
                                    if(pendingWork)ShowMonitorProgress(true,captured.Viewport,"",next.Epoch,0,"等待文字穩定");
                                    else
                                    {
                                        ShowMonitorProgress(false,captured.Viewport,"",next.Epoch,0,null);
                                        automaticStatus.Text="目前未找到可翻譯的文字";
                                    }
                                });
                            }
                            var pumpEndProbe = FinalHourProbe.Stamp();
                            FinalHourProbe.Stage("observe", session, captureSequence, observeProbe, observeEndProbe);
                            FinalHourProbe.Stage("pump", session, captureSequence, pumpProbe, pumpEndProbe);
                            if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new
                            {
                                action = "monitor.pump_with_frame", monitor_session = session, capture_id = captureSequence,
                                request_in_progress = controller.RequestInProgress,
                                elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(pumpTimestamp).TotalMilliseconds, outcome = "completed"
                            });
                            if (StateMatchProbe.Active) StateMatchProbe.End(captureSequence,controller);
                        }
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                    {
                        if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new
                        {
                            action = "monitor.loop", monitor_session = session, capture_id = captureSequence,
                            elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                            timing_origin = "monitor.start",
                            outcome = "cancelled", reason = "cancellation_requested"
                        });
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Write("monitor.failed", new { exception_type = ex.GetType().Name, monitor_session = session });
                        if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new
                        {
                            action = "monitor.loop", monitor_session = session, capture_id = captureSequence,
                            elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                            timing_origin = "monitor.start",
                            outcome = "failed", reason = "exception", exception_type = ex.GetType().Name
                        });
                        AutomaticUi(() => { if (session == automaticSession) PauseAutomaticTranslation("自動翻譯停止：" + ex.Message); });
                    }
                    finally
                    {
                        cancellation.Cancel();
                        await producer.ConfigureAwait(false);
                        while (frames.Reader.TryRead(out var remaining)) remaining.Frame.Pixels?.Dispose();
                        controller.InvalidateAll("已停止");
                        try { await controller.CompletePendingAsync(MonitorNow()).ConfigureAwait(false); }
                        finally { cancellation.Dispose(); }
                    }
                });
                await Task.CompletedTask;
            }
            catch (Exception ex) { DiagnosticLog.Write("monitor.start_failed", new { exception_type = ex.GetType().Name }); if (DiagnosticLog.Current?.Enabled == true) DiagnosticLog.Write("analysis.node", new { action = "monitor.start", elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, outcome = "failed", reason = "exception", exception_type = ex.GetType().Name }); SafeStatus(ex.Message); automaticStatus.Text = ex.Message; }
        }

        // 2026-10-11 Steve Peng：原本瀏覽紀錄只有唯讀操作；修改前先等待監看及舊請求結束。
        // 磁碟操作部分失敗也清掉記憶體結果，重建 controller 後再讀取磁碟，不讓舊錯譯復活。
        private async Task<bool> MutateSavedTranslationAsync(Func<bool> mutation, bool bypassInitialCache = false)
        {
            if (mutation == null) throw new ArgumentNullException(nameof(mutation));
            bool resume = automaticCancellation != null && !automaticTask.IsCompleted;
            PauseAutomaticTranslation("正在更新已存翻譯");
            try { await automaticTask; } catch (OperationCanceledException) { }
            bool changed = false;
            try { changed = mutation(); return changed; }
            finally
            {
                automaticCache.Clear();
                if (resume && !IsDisposed) await StartAutomaticTranslationAsync(bypassInitialCache && changed);
            }
        }

        private GameFocusWatch StartAutomaticFocusWatch(long session, WindowCaptureSource source)
        {
            var watch = new GameFocusWatch(source, transition => AutomaticUi(() =>
            {
                if (session != automaticSession || !ReferenceEquals(automaticSource, source)) return;
                long hideRequested = System.Diagnostics.Stopwatch.GetTimestamp();
                bool hide = (!transition.Visibility.Foreground || transition.GeometryChanged) &&
                    transition.Visibility.Epoch > automaticUiVisibilityEpoch;
                if (hide) AdvanceAutomaticVisibility(transition.Visibility.Epoch);
                DiagnosticLog.Write("visibility.foreground", new
                {
                    monitor_session = session, hwnd = source.Handle.ToInt64(), foreground_hwnd = transition.Foreground.ToInt64(),
                    epoch = transition.Visibility.Epoch, eligible = transition.Visibility.Foreground, transition.Reason,
                    client = transition.Visibility.Client, dpi = transition.Visibility.Dpi, transition.GeometryChanged,
                    event_timestamp = transition.EventTimestamp, callback_timestamp = transition.ReceivedTimestamp,
                    native_event_tick_ms = transition.NativeEventTick, received_system_tick_ms = transition.ReceivedTick,
                    event_time_source = transition.NativeEventTick.HasValue ? "WinEvent.dwmsEventTime_projected_to_qpc" : "foreground_poll_only",
                    revoked_timestamp = transition.Visibility.Since,
                    hide_requested_timestamp = hide ? (long?)hideRequested : null,
                    ui_hidden_timestamp = hide ? (long?)System.Diagnostics.Stopwatch.GetTimestamp() : null,
                    stopwatch_frequency = System.Diagnostics.Stopwatch.Frequency
                });
            }));
            automaticFocus = watch;
            automaticUiVisibilityEpoch = watch.Current.Epoch;
            return watch;
        }

        // 2026-11-10 Steve Peng：撤去舊世代的全部遊戲表面，再通知背景排版取消。
        // 已接受的正文與快取保留在 controller，返回後由新擷取產生新回貼資料。
        private void AdvanceAutomaticVisibility(long epoch)
        {
            automaticUiVisibilityEpoch = epoch;
            ExpireReader("遊戲畫面或焦點已改變", hide: true);
            foreach (var overlay in automaticOverlays.Values) overlay.Hide();
            foreach (var overlay in automaticStatusOverlays.Values) overlay.Hide();
            if (translationActivityGameBound) translationActivity?.Hide();
            automaticActivityOwner = null;
            automaticVisibleStatusIds.Clear();
            automaticDisplayed.Clear();
            automaticStatuses.Clear();
            automaticStatus.Text = "等待目前遊戲畫面";
            foreach (var job in automaticPaintJobs.Values) _ = job.Cancel.CancelAsync();
            automaticPaintJobs.Clear();
        }

        private bool IsAutomaticallyRetired(string owner, long epoch, long revision) =>
            automaticRetired.TryGetValue(owner, out var retired) && retired.Epoch == epoch && revision <= retired.Revision;

        private bool RevokeAutomaticSource(long session,
            ConcurrentDictionary<string, AutoTranslationController.RetirementProbe> probes, AutoTranslationController.RetirementProbe probe,
            WindowCaptureSource.FrameSnapshot capture, string reason)
        {
            lock (automaticPaintGate)
            {
                if (session != Interlocked.Read(ref automaticSession) || automaticFocus?.CanPaint(probe.Epoch) != true ||
                    !automaticRevisions.TryGetValue(probe.Owner, out var revision) || revision != probe.Revision ||
                    !probes.TryGetValue(probe.Owner,out var latest) || !ReferenceEquals(latest,probe) ||
                    IsAutomaticallyRetired(probe.Owner, probe.Epoch, probe.Revision)) return false;
                automaticRetired[probe.Owner] = (probe.Epoch, probe.Revision, capture.CaptureId);
            }
            long revoked = System.Diagnostics.Stopwatch.GetTimestamp();
            AutomaticUi(() =>
            {
                if (session != automaticSession || !automaticRetired.TryGetValue(probe.Owner, out var current) ||
                    current != (probe.Epoch, probe.Revision, capture.CaptureId)) return;
                if (automaticDisplayed.TryGetValue(probe.Owner, out var shown) &&
                    (shown.Revision > probe.Revision || shown.VisibilityEpoch != probe.Epoch)) return;
                long hideRequested = System.Diagnostics.Stopwatch.GetTimestamp();
                if (automaticOverlays.TryGetValue(probe.Owner, out var overlay)) overlay.Hide();
                if (automaticStatusOverlays.TryGetValue(probe.Owner, out var status)) status.Hide();
                if (translationActivityGameBound && automaticActivityOwner == probe.Owner)
                {
                    translationActivity?.Hide();
                    automaticActivityOwner = null;
                }
                automaticVisibleStatusIds.Remove(probe.Owner);
                automaticDisplayed.Remove(probe.Owner);
                automaticStatuses.Remove(probe.Owner);
                if (automaticPaintJobs.TryGetValue(probe.Owner, out var job)) _ = job.Cancel.CancelAsync();
                DiagnosticLog.Write("visibility.source_retired", new { monitor_session = session, region_id = probe.Owner,
                    probe.Epoch, probe.Revision, capture_id = capture.CaptureId, reason, capture_timestamp = capture.Timestamp,
                    revoked_timestamp = revoked, hide_requested_timestamp = hideRequested,
                    ui_hidden_timestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                    stopwatch_frequency = System.Diagnostics.Stopwatch.Frequency });
            });
            return true;
        }

        // 2026-11-13 Steve Peng：前景出現時保留譯文與工作，只先撤掉此選單的原生畫面。
        // 完整觀察恢復來源後會重新核對繪製資格；舊排版與提示不能在跨界畫面上補貼。
        private void HideCoveredMenu(long session, AutoTranslationController.RowCaptureCheck check, long captured)
        {
            var probe = check.Probe;
            AutomaticUi(() =>
            {
                lock (automaticPaintGate)
                {
                    if (session != automaticSession || automaticFocus?.CanPaint(probe.Epoch) != true ||
                        !automaticRevisions.TryGetValue(probe.Owner, out var revision) || revision != probe.Revision ||
                        automaticDisplayed.TryGetValue(probe.Owner, out var shown) && shown.SourceCaptureId > check.CaptureId) return;
                    if (automaticOverlays.TryGetValue(probe.Owner, out var overlay)) overlay.Hide();
                    if (automaticStatusOverlays.TryGetValue(probe.Owner, out var status)) status.Hide();
                    if (translationActivityGameBound && automaticActivityOwner == probe.Owner)
                    {
                        translationActivity?.Hide();
                        automaticActivityOwner = null;
                    }
                    automaticVisibleStatusIds.Remove(probe.Owner);
                }
                DiagnosticLog.Write("visibility.menu_covered", new { monitor_session = session, region_id = probe.Owner,
                    probe.Revision, capture_id = check.CaptureId, check.Foreground, capture_timestamp = captured,
                    ui_hidden_timestamp = System.Diagnostics.Stopwatch.GetTimestamp() });
            });
        }

        private void PauseAutomaticTranslation(string reason)
        {
            if (InvokeRequired) { AutomaticUi(() => PauseAutomaticTranslation(reason)); return; }
            automaticSession++;
            ExpireReader(reason, hide: true);
            readerState.Clear();
            Interlocked.Exchange(ref automaticFocus, null)?.Dispose();
            AdvanceAutomaticVisibility(0);
            var cancellation = automaticCancellation;
            if (cancellation != null) DiagnosticLog.Write("monitor.pause", new { reason = reason == "已暫停" ? "user_pause" :
                reason == "程式結束" ? "app_closing" : reason.Contains("設定") || reason.Contains("詞彙") ? "settings_changed" :
                reason.Contains("手動") || reason.Contains("模型測試") ? "manual_or_provider_test" : "runtime_or_profile_change" });
            automaticCancellation = null;
            Volatile.Write(ref automaticController, null);
            try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
            foreach (var job in automaticPaintJobs.Values) job.Cancel.Cancel();
            automaticPaintJobs.Clear();
            foreach (var overlay in automaticOverlays.Values) overlay.Dispose();
            automaticOverlays.Clear();
            foreach (var overlay in automaticStatusOverlays.Values) overlay.Dispose();
            automaticVisibleStatusIds.Clear();
            automaticStatusOverlays.Clear();
            automaticDisplayed.Clear();
            automaticSource = null;
            automaticProfile = null;
            automaticStatuses.Clear();
            automaticRevisions.Clear();
            automaticRetired.Clear();
            automaticUpdateSequences.Clear();
            automaticPaintUpdates.Clear();
            automaticDisplayStates.Clear();
            automaticStatus.Text = reason;
            if (!profileStoreLocked) profileHint.Text = GetProfileSetupHint(SelectedGameProfile, SelectedGameWindow != null);
        }

        // 2026-10-05 Steve Peng：原本 LLM 回覆後仍等下一輪間隔；完成時喚醒監看，先擷取確認當頁再顯示。
        // 輸入為剩餘監看間隔及尚未結算的請求；無請求仍等待，避免空轉。取消維持立即停止。
        internal static async Task WaitForAutomaticPollAsync(int delayMs, Task request, CancellationToken token)
        {
            var delay = Task.Delay(delayMs, token);
            if (request != null) await Task.WhenAny(delay, request).ConfigureAwait(false);
            else await delay.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        private async void ApplyAutomaticUpdate(long session, WindowCaptureSource source, GameProfile profile, AutoTranslationController.Update update)
        {
            ApplyReaderUpdate(session, update);
            if (update.ReaderHistoryOnly) return;
            if (!AutomaticUpdateIsCurrent(session,update,"ui_entry")) return;
            // 2026-11-20 Steve Peng：自動區須已確認版面才能把待處理提示錨定在遊戲內。
            bool canAnchorPendingProgress = !update.Region.AutomaticallyDetected || update.Region.Kind != RegionKind.Unclassified;
            if (automaticFocus != null && automaticUiVisibilityEpoch != update.VisibilityEpoch)
                AdvanceAutomaticVisibility(update.VisibilityEpoch);
            if (update.ForegroundOccluded)
            {
                automaticVisibleStatusIds.Remove(update.Region.Id);
                if (automaticStatusOverlays.TryGetValue(update.Region.Id,out var coveredStatus)) coveredStatus.Hide();
                if (update.Intent == AutoTranslationController.DisplayIntent.StatusOnly) return;
            }
            // 2026-10-10 Steve Peng：最新顯示許可由產生端保存；排隊 UI 快照不得寫回並覆蓋較新的 Clear/Suspend。
            if(update.DisplayState is AutoTranslationController.DisplayIntent.ClearTranslation or AutoTranslationController.DisplayIntent.SuspendTranslation)
            {
                if (update.Intent != AutoTranslationController.DisplayIntent.StatusOnly ||
                    update.DisplayState == AutoTranslationController.DisplayIntent.SuspendTranslation)
                {
                    automaticVisibleStatusIds.Remove(update.Region.Id);
                    if (automaticStatusOverlays.TryGetValue(update.Region.Id, out var retiredStatus)) retiredStatus.Hide();
                    if (automaticActivityOwner == update.Region.Id && translationActivityGameBound)
                    {
                        translationActivity?.Hide();
                        automaticActivityOwner = null;
                    }
                }
                if (automaticPaintJobs.TryGetValue(update.Region.Id, out var job)) _ = job.Cancel.CancelAsync();
                if(update.DisplayState==AutoTranslationController.DisplayIntent.ClearTranslation)automaticDisplayed.Remove(update.Region.Id);
                if(automaticOverlays.TryGetValue(update.Region.Id,out var invalidDisplay))
                {
                    bool wasVisible = invalidDisplay.Visible;
                    invalidDisplay.Hide();
                    if(update.DisplayState==AutoTranslationController.DisplayIntent.ClearTranslation)invalidDisplay.ResetDialogueFont();
                    // 2026-10-20 Steve Peng：記錄真正由顯示轉隱藏的時點，區分判定、UI排隊與實際撤字；顯示條件不變。
                    if(wasVisible) DiagnosticLog.Write("translation.hidden", new { region_id = update.Region.Id, revision = update.Revision,
                        sequence = update.Sequence, intent = update.DisplayState.ToString(), published_timestamp = update.PublishedTimestamp,
                        hidden_timestamp = System.Diagnostics.Stopwatch.GetTimestamp() }, update.DiagnosticOperation);
                }
            }
            if (PresentationMode == TranslationPresentationMode.Reader)
            {
                if (automaticOverlays.TryGetValue(update.Region.Id, out var originalOverlay)) originalOverlay.Hide();
                // 2026-11-30 Steve Peng：全文模式只略過原位置繪製，仍顯示等待及手動補救狀態。
                if (update.HasText) automaticStatuses[update.Region.Id] = update.Region.Name + "：" + update.Status;
                else automaticStatuses.Remove(update.Region.Id);
                automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                return;
            }
            if (update.Intent == AutoTranslationController.DisplayIntent.StatusOnly)
            {
                if (update.DisplayState == AutoTranslationController.DisplayIntent.SuspendTranslation) return;
                automaticStatuses[update.Region.Id] = update.Region.Name + "：" + update.Status;
                automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                if (automaticStatusOverlays.TryGetValue(update.Region.Id,out var status) && status.Visible)
                    status.UpdateStatus(status.Bounds, update.Status);
                if(update.HasText&&update.Lines==null&&update.WaitingForTranslation&&canAnchorPendingProgress&&IsMonitoringActivityStage(update.Status))
                    ShowMonitorProgress(true,update.Bounds,update.Region.Id,update.VisibilityEpoch,update.Revision,update.Status);
                else if(update.HasText&&update.Lines==null&&automaticActivityOwner==update.Region.Id)
                    ShowMonitorProgress(false,update.Bounds,update.Region.Id,update.VisibilityEpoch,update.Revision,null);
                // 狀態事件不含當幀原圖，不可取代正在準備的繪製快照。
                return;
            }
            if (update.Intent == AutoTranslationController.DisplayIntent.SuspendTranslation)
            {
                if (automaticOverlays.TryGetValue(update.Region.Id,out var suspended)) suspended.Hide();
                automaticStatuses[update.Region.Id] = update.Region.Name + "：" + update.Status;
                automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                return;
            }
            if (update.Intent == AutoTranslationController.DisplayIntent.ClearTranslation)
            {
                automaticDisplayed.Remove(update.Region.Id);
                automaticStatuses.Remove(update.Region.Id);
                automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                if(update.HasText&&update.WaitingForTranslation&&canAnchorPendingProgress&&update.Status=="等待文字穩定")
                    ShowMonitorProgress(true,update.Bounds,update.Region.Id,update.VisibilityEpoch,update.Revision,"等待文字穩定");
                return;
            }
            if (update.Intent == AutoTranslationController.DisplayIntent.GeometryOnly)
            {
                // Geometry攜帶的是目前頁快照；前頁尚未處理的Clear／Set不能讓舊句取得新幾何。
                if (automaticDisplayed.TryGetValue(update.Region.Id,out var accepted) && update.Lines != null &&
                    accepted.Revision==update.Revision && accepted.Lines?.SequenceEqual(update.Lines)==true &&
                    source.TryGetClientBounds(out var movedClient) && AutomaticUpdateFits(update, profile, movedClient) && source.IsRegionAvailable(update.Bounds) &&
                    automaticOverlays.TryGetValue(update.Region.Id,out var movedOverlay))
                {
                    if (!await ApplyAutomaticOverlay(session,source,profile,update,movedOverlay,accepted.Lines,true)) return;
                    return;
                }
                if (update.Lines == null) return;
            }
            if (update.CursorOnly)
            {
                try
                {
                    if (automaticDisplayed.TryGetValue(update.Region.Id, out var shown) && shown.Lines != null &&
                        source.TryGetClientBounds(out var cursorClient) && AutomaticUpdateFits(update, profile, cursorClient) &&
                        source.IsRegionAvailable(update.Bounds) && automaticOverlays.TryGetValue(update.Region.Id, out var cursorOverlay))
                        await ApplyAutomaticOverlay(session,source,profile,update,cursorOverlay,shown.Lines,true);
                }
                catch (Exception ex) { PauseAutomaticTranslation("浮窗無法顯示：" + ex.Message); }
                return;
            }
            string statusBeforePaint = update.Lines == null ? update.Status : "準備排版回貼";
            automaticStatuses[update.Region.Id] = update.Region.Name + "：" + statusBeforePaint;
            automaticStatus.Text = string.Join("　", automaticStatuses.Values);
            automaticOverlays.TryGetValue(update.Region.Id, out var overlay);
            automaticStatusOverlays.TryGetValue(update.Region.Id, out var statusOverlay);
            if (!update.HasText) { automaticVisibleStatusIds.Remove(update.Region.Id); automaticDisplayed.Remove(update.Region.Id); overlay?.Hide(); statusOverlay?.Hide(); return; }
            if (!source.TryGetClientBounds(out var client) ||
                !AutomaticUpdateFits(update, profile, client) ||
                !source.IsRegionAvailable(update.Bounds))
            {
                automaticVisibleStatusIds.Remove(update.Region.Id);
                DiagnosticLog.Write("translation.ui_discarded", new { reason = "window_or_geometry_unavailable" }, update.DiagnosticOperation);
                overlay?.Hide();
                statusOverlay?.Hide();
                if (update.Lines != null)
                {
                    ShowMonitorProgress(false, update.Bounds, update.Region.Id, update.VisibilityEpoch, update.Revision, null);
                    automaticStatuses[update.Region.Id] = update.Region.Name + "：譯文已收到｜回貼位置未確認";
                    automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                }
                return;
            }
            try
            {
                // 等待與失敗提示位在原框上方，保留遊戲原文；成功後提示可繼續操作。
                var viewport = ProfileGeometry.ToScreen(profile.Viewport, client);
                var outer = update.FrameBounds.IsEmpty ? ProfileGeometry.ToScreen(update.Region.Bounds, viewport) : update.FrameBounds;
                int width = Math.Min(viewport.Width, Math.Max(320, outer.Width));
                int y = outer.Top - 26 >= viewport.Top ? outer.Top - 26 : Math.Min(viewport.Bottom - 24, outer.Bottom + 2);
                var statusBounds = new Rectangle(Math.Min(outer.Left, viewport.Right - width), y, width, 24);
                statusOverlay ??= new RegionOverlayForm(statusBounds, Color.FromArgb(30, 30, 30));
                automaticStatusOverlays[update.Region.Id] = statusOverlay;
                string hint = update.Lines != null ? statusBeforePaint + "｜可繼續操作" :
                    (update.WaitingForTranslation ? "等待譯文（可跳過）｜" : "本頁不必等待｜") + update.Status;
                statusOverlay.UpdateStatus(statusBounds, hint);
                automaticVisibleStatusIds.Add(update.Region.Id);
                if (automaticHints.Checked && update.Lines==null) statusOverlay.Show();
                else statusOverlay.Hide();
                if(update.Lines!=null)
                    ShowMonitorProgress(true,update.Bounds,update.Region.Id,update.VisibilityEpoch,update.Revision,
                        (update.ResultOrigin=="provider"?update.SourceLines?.Any(line=>!string.IsNullOrWhiteSpace(line))==true
                            ? "已收到原文與譯文，" : "已收到譯文，" : "")+statusBeforePaint);
                if (update.Lines == null) { automaticDisplayed.Remove(update.Region.Id); overlay?.Hide(); return; }
                if (overlay == null || overlay.IsDisposed)
                {
                    overlay = new RegionOverlayForm(update.Bounds, Color.FromArgb(update.Region.Style.BackgroundArgb));
                    automaticOverlays[update.Region.Id] = overlay;
                }
                if (!await ApplyAutomaticOverlay(session,source,profile,update,overlay,update.Lines,false)) return;
                if (!automaticDisplayed.TryGetValue(update.Region.Id, out update)) return;
                OrderAutomaticOverlays();
                if (overlay.HasOverflow) automaticStatus.Text = update.Region.Name + "：超出覆蓋容量，全文見「翻譯」分頁";
                else if(overlay.PaintingDegraded)automaticStatus.Text=update.Region.Name+"：含未確認圖形，部分保持原畫面；全文見「翻譯」分頁";
                string text = string.Join(Environment.NewLine, update.TranslationLines ?? update.Lines).ReplaceLineEndings(Environment.NewLine);
                // 2026-11-30 Steve Peng：主視窗沿用已轉換原生換行的全文，避免回貼後覆寫成未分行文字。
                txtTranslation.Text = text;
                lblTranslationInfo.Text = update.Region.Name + " · " + update.Status;
                if (update.Status == "快取") AppendAutomaticLog("[快取] " + update.Region.Name + "：使用已存翻譯，未送出 LLM 請求。");
                RememberTranslation(text, update.ProviderName ?? "", update.ModelName ?? "", update.Bounds, update.SourceLines);
                // 原圖預覽與歷史只在當頁排版接受後更新。
                if (update.Status == "已翻譯" && SelectedProfileRegion?.Id == update.Region.Id)
                { profilePreviewRegionId = null; UpdateProfileRegionPreview(); }
                UpdateWorkflowActions();
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("overlay.failed", new { exception_type = ex.GetType().Name }, update.DiagnosticOperation);
                overlay?.Dispose();
                automaticOverlays.Remove(update.Region.Id);
                statusOverlay?.Dispose();
                automaticStatusOverlays.Remove(update.Region.Id);
                if (PresentationMode == TranslationPresentationMode.InPlaceFirst && update.TranslationCurrent)
                {
                    TrackReaderPaint(update, false);
                    automaticStatus.Text = "原位置無法顯示，請在獨立浮窗閱讀全文";
                }
                else PauseAutomaticTranslation("浮窗無法顯示：" + ex.Message);
            }
        }

        // 2026-10-10 Steve Peng：原本只在 UI 入口驗證，耗時排版中換頁仍會提交舊字。
        // 所有譯文、幾何及游標更新共用提交檢查；不重算同內容排版，不取消晚回覆保護。
        private bool AutomaticUpdateIsCurrent(long session,AutoTranslationController.Update update,string stage)
        {
            // 只有具備實際繪製版本的更新會使用專屬序號；初始或不帶繪製版本的舊入口仍用原序號。
            long sequence=0;
            bool hasSequence = false;
            if (update.Intent != AutoTranslationController.DisplayIntent.StatusOnly && automaticPaintUpdates != null &&
                automaticPaintUpdates.TryGetValue(update.Region.Id, out var newest))
            { hasSequence = true; sequence = newest.Sequence; }
            if(!hasSequence) hasSequence=automaticUpdateSequences.TryGetValue(update.Region.Id,out sequence);
            string reason=session!=Interlocked.Read(ref automaticSession)||automaticCancellation==null?"monitor_session_changed":
                automaticFocus is { } focus && !focus.CanPaint(update.VisibilityEpoch)?"visibility_epoch_changed":
                update.Intent is not AutoTranslationController.DisplayIntent.ClearTranslation and not AutoTranslationController.DisplayIntent.SuspendTranslation &&
                    IsAutomaticallyRetired(update.Region.Id, update.VisibilityEpoch, update.Revision) ? "confirmed_source_retired" :
                update.Intent is not AutoTranslationController.DisplayIntent.ClearTranslation and not AutoTranslationController.DisplayIntent.SuspendTranslation &&
                    Volatile.Read(ref automaticController)?.LatestForegroundBlocksPaint(update.Region.Id, update.VisibilityEpoch,
                        update.Revision, update.SourceCaptureId) == true ? "current_menu_foreground" :
                update.Intent is AutoTranslationController.DisplayIntent.SetTranslation or AutoTranslationController.DisplayIntent.GeometryOnly &&
                    Volatile.Read(ref automaticController)?.LatestRowsPermitPaint(update.Region.Id,update.VisibilityEpoch,update.Revision,update.SourceCaptureId,update.VisibleAssociatedLabel,update.Retirement?.AssociatedEdge) == false
                    ? "current_row_comparison_unverified" :
                update.Region.AutomaticallyDetected && update.Intent is not AutoTranslationController.DisplayIntent.ClearTranslation and not AutoTranslationController.DisplayIntent.SuspendTranslation &&
                    Volatile.Read(ref automaticController)?.IsAutomaticRegionAllowed(update.Region.Id) != true ? "automatic_region_not_selected" :
                !automaticRevisions.TryGetValue(update.Region.Id,out long revision)||revision!=update.Revision?"region_revision_changed":
                stage!="ui_entry"&&automaticDisplayStates.TryGetValue(update.Region.Id,out var displayIntent)&&
                    displayIntent is AutoTranslationController.DisplayIntent.ClearTranslation or AutoTranslationController.DisplayIntent.SuspendTranslation?"display_suspended":
                update.Sequence>0&&(!hasSequence||sequence!=update.Sequence)?"event_superseded":null;
            if(reason==null)return true;
            DiagnosticLog.Write("translation.ui_discarded",new {reason,stage,region_id=update.Region.Id,revision=update.Revision,update.Sequence},update.DiagnosticOperation);
            return false;
        }

        private static bool FollowsAutomaticPaint(AutoTranslationController.Update basis, AutoTranslationController.Update next) =>
            next.Intent == AutoTranslationController.DisplayIntent.GeometryOnly &&
            next.DisplayState == AutoTranslationController.DisplayIntent.SetTranslation && next.Region.Id == basis.Region.Id &&
            next.Revision == basis.Revision && next.VisibilityEpoch == basis.VisibilityEpoch && next.Lines != null && basis.Lines?.SequenceEqual(next.Lines) == true;

        // 內容相同可合併排版需求。重用已繪好的成品還須核對本機裁圖及所有繪製輸入，避免把舊孔或舊字貼到新畫面。
        internal static bool CanRebindAutomaticPaint(AutoTranslationController.Update basis, AutoTranslationController.Update next)
        {
            static bool Same<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) =>
                ReferenceEquals(a, b) || a != null && b != null && a.SequenceEqual(b);
            static bool SameMetrics(SourceTextMetrics a, SourceTextMetrics b) => ReferenceEquals(a, b) ||
                a != null && b != null && a.Version == b.Version && a.SourceWidth == b.SourceWidth && a.SourceHeight == b.SourceHeight &&
                a.Confidence == b.Confidence && Same(a.VisibleGlyphHeights, b.VisibleGlyphHeights) && Same(a.LinePitches, b.LinePitches);
            var a = basis.Region;
            var b = next.Region;
            return FollowsAutomaticPaint(basis, next) && basis.Bounds.Size == next.Bounds.Size &&
                basis.SourcePng != null && ReferenceEquals(basis.SourcePng, next.SourcePng) &&
                SameMetrics(basis.SourceMetrics, next.SourceMetrics) && ReferenceEquals(basis.PanelParts, next.PanelParts) &&
                ReferenceEquals(basis.Retirement?.AssociatedEdge,next.Retirement?.AssociatedEdge) &&
                basis.AutomaticRowCount == next.AutomaticRowCount && a.Kind == b.Kind &&
                a.AutomaticallyDetected == b.AutomaticallyDetected && a.PanelColorArgb == b.PanelColorArgb &&
                a.BackgroundTolerance == b.BackgroundTolerance && a.MinimumBackgroundFraction == b.MinimumBackgroundFraction &&
                a.CursorWidth == b.CursorWidth && a.BorderTemplate.Length == b.BorderTemplate.Length &&
                Same(a.RowEdges, b.RowEdges) && Same(a.ColumnEdges, b.ColumnEdges) && Same(a.IgnoreAreas, b.IgnoreAreas) &&
                Same(a.DetectorSafeAreas, b.DetectorSafeAreas) && Same(a.MatchedGraphics, b.MatchedGraphics) &&
                Same(a.ConfirmedPaintAreas, b.ConfirmedPaintAreas) && Same(a.CorroboratedPaintBounds, b.CorroboratedPaintBounds) &&
                Same(a.UnconfirmedSourceAreas, b.UnconfirmedSourceAreas) && basis.CursorAreas != null &&
                Same(basis.CursorAreas, next.CursorAreas) && Same(basis.TextAreas, next.TextAreas) && Same(basis.SafeAreas, next.SafeAreas) &&
                a.Style.BackgroundArgb == b.Style.BackgroundArgb && a.Style.ForegroundArgb == b.Style.ForegroundArgb &&
                a.Style.FontSize == b.Style.FontSize && a.Style.MinimumFontSize == b.Style.MinimumFontSize && a.Style.Padding == b.Style.Padding;
        }

        private async Task<bool> ApplyAutomaticOverlay(long session,WindowCaptureSource source,GameProfile profile,
            AutoTranslationController.Update update,RegionOverlayForm overlay,IReadOnlyList<string> lines,bool geometryOnly)
        {
            if (update.SourcePng == null || automaticCancellation == null) return false;
            string id = update.Region.Id;
            if (automaticPaintJobs.TryGetValue(id, out var previous))
            {
                if (FollowsAutomaticPaint(previous.Basis, update))
                {
                    DiagnosticLog.Write("overlay.prepare_coalesced", new {region_id=id,update.Sequence,previous_sequence=previous.Basis.Sequence},update.DiagnosticOperation);
                    return false;
                }
                previous.Cancel.Cancel();
            }
            using var job = CancellationTokenSource.CreateLinkedTokenSource(automaticCancellation.Token);
            automaticPaintJobs[id] = (job, update);
            var token = job.Token;
            int dpi = overlay.DeviceDpi;
            var priorFit = overlay.LastNativeFit;
            // 2026-11-16 Steve Peng：同文選單的擷取框可跟游標變動。已顯示且同頁的更新可沿用舊排字，仍須通過當幀畫權。
            bool preserveLayout = geometryOnly && update.Region.AutomaticallyDetected &&
                automaticDisplayed.TryGetValue(id, out var displayed) && displayed.Revision == update.Revision &&
                (update.Region.Kind == RegionKind.Dialogue ||
                    update.Region.Kind == RegionKind.Menu && overlay.Visible && FollowsAutomaticPaint(displayed, update));
            long queued = System.Diagnostics.Stopwatch.GetTimestamp();
            AutoTranslationController.Update committedUpdate = null;
            try
            {
                // 2026-11-08 Steve Peng：每區僅最新一件可等待；全監看共用一個排版工作者。
                // 背景工作獨占解碼圖及 GDI 資源，UI 只接收通過當前擷取／視窗／版本核對的成品。
                bool committed=await Task.Run(async () =>
                {
                    await automaticPainter.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        long started = System.Diagnostics.Stopwatch.GetTimestamp();
                        using var stream = new System.IO.MemoryStream(update.SourcePng, false);
                        using var image = new Bitmap(stream);
                        (Rectangle Bounds, Point[] Ink) eraseEdge = default;
                        if (update.Retirement?.AssociatedEdge is { } edge)
                        {
                            int dx=update.Retirement.Viewport.X-update.Bounds.X, dy=update.Retirement.Viewport.Y-update.Bounds.Y;
                            eraseEdge.Bounds=edge.Bounds;
                            eraseEdge.Bounds.Offset(dx,dy);
                            eraseEdge.Ink=edge.Ink.Select(point=>new Point(point.X+dx,point.Y+dy)).ToArray();
                        }
                        RegionOverlayForm.PreparedTranslation prepared;
                        using (NaturalActivity.Enter()) prepared = RegionOverlayForm.PrepareMonitoredTranslation(dpi,update.Region,update.Bounds,lines,
                            update.CursorAreas,update.TextAreas,update.SafeAreas,update.SourceMetrics,image,update.AutomaticRowCount,
                            update.PanelParts,priorFit,token,preserveLayout:preserveLayout,diagnosticOperation:update.DiagnosticOperation,
                            perColumnMenu:profile.MenuTransport==MenuTransportMode.PerColumn,sourceEraseEdge:eraseEdge);
                        long ready = System.Diagnostics.Stopwatch.GetTimestamp();
                        DiagnosticLog.Write("overlay.prepared",new {region_id=id,update.Sequence,update.Revision,update.GeometryVersion,
                            queue_ms=System.Diagnostics.Stopwatch.GetElapsedTime(queued,started).TotalMilliseconds,
                            prepare_ms=System.Diagnostics.Stopwatch.GetElapsedTime(started,ready).TotalMilliseconds,
                            geometry_only=geometryOnly,worker_thread=Environment.CurrentManagedThreadId},update.DiagnosticOperation);
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            return await InvokeAsync(() =>
                            {
                                using var commitActivity = NaturalActivity.Enter();
                                // 只有先取得成品的一方能釋放它，取消不能與 UI 正在接收的圖競爭。
                                using var payload = Interlocked.Exchange(ref prepared,null);
                                lock (automaticPaintGate)
                                {
                                    var current = update;
                                    if (automaticPaintUpdates.TryGetValue(id, out var newer) && newer.Sequence != update.Sequence)
                                    {
                                        if (!CanRebindAutomaticPaint(update, newer)) return false;
                                        current = newer;
                                    }
                                    if (payload==null || token.IsCancellationRequested || overlay.IsDisposed || overlay.DeviceDpi!=dpi ||
                                        !AutomaticUpdateIsCurrent(session,current,"layout_commit") || !source.TryGetClientBounds(out var client) ||
                                        !AutomaticUpdateFits(current,profile,client) || !source.IsRegionAvailable(current.Bounds)) return false;
                                    bool firstDisplay = !overlay.Visible || !automaticDisplayed.TryGetValue(id, out var last) || last.Revision != current.Revision;
                                    payload.Commit(overlay, current.Bounds);
                                    committedUpdate = automaticDisplayed[id] = current;
                                    // 空成品的視窗可以 Show，但實際沒有譯文字形。保留原文與翻譯分頁，等待新的合法回貼資料。
                                    bool hasPaintedText=HasMonitoredOverlayText(overlay);
                                    if (!automaticOriginalVisible && hasPaintedText && PresentationMode != TranslationPresentationMode.Reader) overlay.Show(); else overlay.Hide();
                                    TrackReaderPaint(current, hasPaintedText && !overlay.HasOverflow && !overlay.PaintingDegraded);
                                    ShowMonitorProgress(false,current.Bounds,id,current.VisibilityEpoch,current.Revision,null);
                                    DiagnosticLog.Write("overlay.committed", new {region_id=id, render_id=update.Sequence,
                                        current.Sequence, current.Revision, current.GeometryVersion, current.GraphicVersion, current.SourceCaptureId,
                                        rebound=current.Sequence!=update.Sequence, visible=overlay.Visible,has_painted_text=hasPaintedText,overflow=overlay.HasOverflow,
                                        prepare_to_commit_ms=System.Diagnostics.Stopwatch.GetElapsedTime(ready).TotalMilliseconds},update.DiagnosticOperation);
                                    if(automaticHints.Checked&&automaticStatusOverlays.TryGetValue(id,out var currentStatus))currentStatus.Show();
                                    // 2026-11-17 Steve Peng：排版完成但沒有文字可安全繪製時，回報停在回貼範圍核對。
                                    if (!hasPaintedText || overlay.HasOverflow || current.PaintLimitNotice != null || overlay.Visible && overlay.PaintingDegraded)
                                    {
                                        string partial = !hasPaintedText ? "譯文已收到｜沒有可安全回貼的文字範圍"
                                            : overlay.HasOverflow ? "可用範圍放不下完整譯文" :
                                                current.PaintLimitNotice ?? "部分範圍保留原畫面";
                                        automaticStatuses[id] = current.Region.Name + "：" + partial;
                                        automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                                        if (automaticStatusOverlays.TryGetValue(id, out var hint))
                                            hint.UpdateStatus(hint.Bounds, partial + "｜全文見翻譯分頁");
                                    }
                                    else if (firstDisplay && overlay.Visible)
                                    {
                                        string displayedStatus = current.ResultOrigin == null ? update.Status :
                                            current.ResultOrigin == "provider" ? "已翻譯" : "快取";
                                        automaticStatuses[id] = current.Region.Name + "：" + displayedStatus;
                                        automaticStatus.Text = string.Join("　", automaticStatuses.Values);
                                        if (automaticStatusOverlays.TryGetValue(id, out var hint))
                                            hint.UpdateStatus(hint.Bounds, displayedStatus + "｜可繼續操作");
                                        DiagnosticLog.Write("translation.display",new {region_id=id,revision=current.Revision,
                                        render_id=update.Sequence, current.Sequence, current.SourceCaptureId,
                                        source=current.ResultOrigin == null ? (update.Status=="快取"?"cache":"llm") :
                                            current.ResultOrigin=="provider"?"llm":"cache", current.ResultOrigin, visible=overlay.Visible,
                                        painting_degraded=overlay.PaintingDegraded,overlay_handle=overlay.Handle.ToInt64(),overlay_bounds=overlay.Bounds,
                                        display_timestamp=System.Diagnostics.Stopwatch.GetTimestamp(),stopwatch_frequency=System.Diagnostics.Stopwatch.Frequency,
                                        published_timestamp=update.PublishedTimestamp,
                                        ready_to_visible_ms=current.ResultReadyTimestamp>0 ?
                                            (double?)System.Diagnostics.Stopwatch.GetElapsedTime(current.ResultReadyTimestamp).TotalMilliseconds:null,
                                        ui_queue_ms=update.PublishedTimestamp>0?System.Diagnostics.Stopwatch.GetElapsedTime(update.PublishedTimestamp,queued).TotalMilliseconds:0,
                                        render_wall_ms=System.Diagnostics.Stopwatch.GetElapsedTime(queued).TotalMilliseconds},update.DiagnosticOperation);
                                    }
                                    return true;
                                }
                            }).WaitAsync(token).ConfigureAwait(false);
                        }
                        finally { Interlocked.Exchange(ref prepared,null)?.Dispose(); }
                    }
                    finally { automaticPainter.Release(); }
                },token);
                return committed && AutomaticUpdateIsCurrent(session,committedUpdate,"before_show");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DiagnosticLog.Write("overlay.prepare_cancelled",new {region_id=id,update.Sequence,update.Revision,
                    elapsed_ms=System.Diagnostics.Stopwatch.GetElapsedTime(queued).TotalMilliseconds},update.DiagnosticOperation);
                return false;
            }
            catch (InvalidOperationException) when (token.IsCancellationRequested || IsDisposed || Disposing) { return false; }
            catch (Exception ex)
            {
                DiagnosticLog.Write("overlay.failed",new {region_id=id,update.Sequence,exception_type=ex.GetType().Name},update.DiagnosticOperation);
                if (AutomaticUpdateIsCurrent(session,update,"paint_failure"))
                {
                    ShowMonitorProgress(false,update.Bounds,id,update.VisibilityEpoch,update.Revision,null);
                    overlay.Hide();
                    automaticDisplayed.Remove(id);
                    automaticStatus.Text="浮窗無法顯示："+ex.Message;
                }
                return false;
            }
            finally
            {
                if (automaticPaintJobs.TryGetValue(id,out var active) && ReferenceEquals(active.Cancel,job))
                {
                    automaticPaintJobs.Remove(id);
                    if (!token.IsCancellationRequested && automaticPaintUpdates.TryGetValue(id, out var latest) &&
                        latest.Sequence > (committedUpdate?.Sequence ?? update.Sequence) && FollowsAutomaticPaint(update, latest) &&
                        !IsDisposed && IsHandleCreated)
                        BeginInvoke(() => ApplyAutomaticUpdate(session, source, profile, latest));
                }
            }
        }

        // 2026-10-19 Steve Peng：桌面框選曾截入自動譯文；僅在同步拍攝期間暫藏本程式浮窗，監看與請求不停止。
        // callback 不可 await 或處理訊息；finally 恢復原先可見視窗，不建立額外影格或改錄影設定。
        // 2026-12-07 Steve Peng：遊戲 HWND 擷取原先沿用桌面排除流程，每 500ms 撤下閱讀窗。
        // 功能：僅用已綁定來源的 PrintWindow 擷取；不改 Reader 可見性、焦點或內容。
        // 輸入來源與螢幕座標仍由 CaptureManual 核對 HWND/PID/client；回傳 Bitmap 由呼叫端釋放。
        // 不支援或失效來源沿原流程拒絕，絕不退回桌面擷取；診斷只記最初三次與異常。
        private int gameWindowCaptureCount;
        private Bitmap CaptureGameWindow(WindowCaptureSource source, Rectangle region)
        {
            HideSelectedRegionHint("capture");
            DwmFlush();
            var reader = translationReader;
            bool wasVisible = reader is { IsDisposed: false, Visible: true };
            IntPtr hwnd = reader is { IsDisposed: false, IsHandleCreated: true } ? reader.Handle : IntPtr.Zero;
            int sequence = ++gameWindowCaptureCount;
            bool trace = sequence <= 3;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            if (trace) DiagnosticLog.Write("capture.begin", new { backend = "PrintWindow", sequence,
                source_hwnd = source.Handle.ToInt64(), source_pid = source.ProcessId, region,
                reader_hwnd = hwnd.ToInt64(), reader_visible = wasVisible, reader_hidden_for_capture = false });
            try { return source.CaptureManual(region); }
            catch (Exception ex)
            {
                DiagnosticLog.Write("capture.failed", new { backend = "PrintWindow", sequence, reason = ex.GetType().Name });
                throw;
            }
            finally
            {
                bool visible = reader is { IsDisposed: false, Visible: true };
                bool changed = visible != wasVisible || (hwnd != IntPtr.Zero &&
                    (reader.IsDisposed || !reader.IsHandleCreated || reader.Handle != hwnd));
                if (trace || changed) DiagnosticLog.Write("capture.end", new { backend = "PrintWindow", sequence,
                    elapsed_ms = watch.Elapsed.TotalMilliseconds, reader_hwnd = hwnd.ToInt64(),
                    reader_visible = visible, unexpected_reader_visibility_change = changed });
            }
        }

        private T CaptureWithoutAutomaticOverlays<T>(Func<T> capture)
        {
            // 2026-12-06 Steve Peng：範圍提示不屬於遊戲來源，擷取前隱藏且不自動恢復。
            HideSelectedRegionHint("capture");
            long epoch = automaticUiVisibilityEpoch;
            var visible = automaticOverlays.Values.Concat(automaticStatusOverlays.Values).Append(translationActivity).Cast<Form>().Append(translationReader)
                .Where(overlay => overlay != null && !overlay.IsDisposed && overlay.Visible).Distinct().ToArray();
            try
            {
                foreach (var overlay in visible) overlay.Hide();
                DwmFlush();
                return capture();
            }
            finally
            {
                foreach (var overlay in visible)
                    if (CanRestoreCapturedOverlay(overlay, epoch)) overlay.Show();
            }
        }

        // 2026-12-01 Steve Peng：手動截圖譯文不屬於自動畫權，原條件使手動單獨使用時拍攝後不恢復。
        // 只恢復仍標為擷取時內容的同一手動閱讀窗；其他浮窗仍依原當幀畫權，失效來源不會因此恢復。
        private bool CanRestoreCapturedOverlay(Form overlay, long epoch) =>
            overlay != null && !overlay.IsDisposed &&
            (ReferenceEquals(overlay, translationReader) && (manualReaderActive || journalReaderActive) && !translationReader.Current ||
             ReferenceEquals(overlay, translationActivity) && !translationActivityGameBound ||
             automaticFocus?.CanPaint(epoch) == true);

        private void ToggleAutomaticOriginal()
        {
            automaticOriginalVisible = !automaticOriginalVisible;
            DiagnosticLog.Write("overlay.visibility", new { visible = !automaticOriginalVisible, monitoring = automaticCancellation != null });
            foreach (var overlay in automaticOverlays.Values) overlay.Hide();
            RefreshReader();
            RestoreAutomaticOverlays();
        }

        // 模式切換與「暫看原文」沿用同一組當幀來源／畫權檢查，不因已有譯文就恢復過期覆蓋。
        private void RestoreAutomaticOverlays()
        {
            if (PresentationMode != TranslationPresentationMode.Reader && !automaticOriginalVisible && automaticCancellation != null && automaticSource != null && automaticProfile != null)
            {
                foreach (var pair in automaticDisplayed)
                    if (automaticFocus?.CanPaint(pair.Value.VisibilityEpoch) == true &&
                        automaticRevisions.TryGetValue(pair.Key, out long revision) && revision == pair.Value.Revision &&
                        (!pair.Value.Region.AutomaticallyDetected || Volatile.Read(ref automaticController)?.IsAutomaticRegionAllowed(pair.Key) == true) &&
                        Volatile.Read(ref automaticController)?.LatestRowsPermitPaint(pair.Key, pair.Value.VisibilityEpoch,
                            pair.Value.Revision, pair.Value.SourceCaptureId, pair.Value.VisibleAssociatedLabel,
                             pair.Value.Retirement?.AssociatedEdge) != false &&
                        (!automaticDisplayStates.TryGetValue(pair.Key,out var displayState)||displayState==AutoTranslationController.DisplayIntent.SetTranslation) &&
                        automaticSource.TryGetClientBounds(out var client) &&
                        AutomaticUpdateFits(pair.Value, automaticProfile, client) &&
                        automaticSource.IsRegionAvailable(pair.Value.Bounds) && automaticOverlays.TryGetValue(pair.Key, out var overlay) &&
                        HasMonitoredOverlayText(overlay) && PresentationWindowsEnabled) overlay.Show();
                OrderAutomaticOverlays();
                automaticStatus.Text = "已恢復譯文；持續確認原畫面";
            }
            else automaticStatus.Text = automaticOriginalVisible ? "暫看原文；仍在監看" : "已停止";
        }

        private static bool HasMonitoredOverlayText(RegionOverlayForm overlay) =>
            overlay.LastNativeFit?.Choices.Any(choice=>choice.Pieces?.Count>0)??true;

        private void AutomaticUi(Action action)
        {
            if (IsDisposed || Disposing) return;
            if (NaturalActivity.Instrumented)
            {
                var invoke = action;
                action = () => { using var activity = NaturalActivity.Enter(); invoke(); };
            }
            if (!InvokeRequired) { action(); return; }
            if (!IsHandleCreated) return;
            try { BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        // 2026-10-15 Steve Peng：提示條可關閉；真實請求另用 24px 圈圈表示，快取與等待穩定不顯示。
        // 2026-10-15 Steve Peng：原本固定在螢幕右上角；改用送出當時的翻譯區域左上角，不改焦點或擷取範圍。
        private static bool IsMonitoringActivityStage(string status) =>
            status is "等待原文字穩定" or "找到快取譯文，準備回貼" or "已收到譯文，正在確認目前畫面" ||
            status?.StartsWith("正在確認", StringComparison.Ordinal) == true ||
            status?.StartsWith("等待文字穩定", StringComparison.Ordinal) == true ||
            status?.StartsWith("正在擷取與處理截圖", StringComparison.Ordinal) == true ||
            status?.StartsWith("尚未送出｜", StringComparison.Ordinal) == true ||
            status?.StartsWith("翻譯中", StringComparison.Ordinal) == true ||
            status?.StartsWith("已送給 ", StringComparison.Ordinal) == true ||
            status?.StartsWith("等待限速", StringComparison.Ordinal) == true;

        // 沿用原圈圈。在監看的實際事件更新，不觸發擷取／排版或 LLM 呼叫。
        private void ShowMonitorProgress(bool busy,Rectangle area,string owner,long epoch,long revision,string stage)
        {
            if(busy&&(!translationActivityGameBound&&translationActivity?.Visible==true||
                automaticFocus?.CanPaint(epoch)!=true))return;
            if(!busy)
            {
                ShowTranslationActivity(false,area,owner,epoch,revision);
                return;
            }
            if(automaticSource==null||automaticProfile==null||!automaticSource.TryGetClientBounds(out var client))return;
            var viewport=ProfileGeometry.ToScreen(automaticProfile.Viewport,client);
            if(viewport.Width<24||viewport.Height<24)return;
            bool sameStage=automaticActivityOwner==owner&&automaticActivityEpoch==epoch&&automaticActivityRevision==revision&&
                automaticActivityStage==stage&&translationActivity?.Visible==true&&
                (translationActivity.Width>24)==automaticHints.Checked;
            int y=owner.Length==0?viewport.Top:area.Top>=viewport.Top+26?area.Top-26:Math.Min(viewport.Bottom-24,area.Bottom+2);
            if(area==translationActivity?.Bounds)y=area.Top; // 切換提示條開關時只改文字寬度。
            int width = automaticHints.Checked ? Math.Min(viewport.Width, RegionOverlayForm.StatusWidth(stage)) : 24;
            int x=owner.Length==0?viewport.Left:Math.Max(viewport.Left,Math.Min(area.Left,viewport.Right-width));
            area=new Rectangle(x,y,width,24);
            if(sameStage&&area==translationActivity.Bounds)return;
            automaticActivityStage=stage;
            automaticStatus.Text=stage;
            ShowTranslationActivity(true,area,owner,epoch,revision,automaticHints.Checked?stage:null);
            if(DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("monitor.activity",new {region_id=owner,epoch,revision,stage,bounds=area,show_text=automaticHints.Checked});
        }

        private void ShowTranslationActivity(bool busy, Rectangle area, string automaticOwner = null, long epoch = 0, long revision = 0,
            string stage = null)
        {
            if (!busy)
            {
                if (automaticActivityOwner == automaticOwner && automaticActivityEpoch == epoch && automaticActivityRevision == revision)
                {
                    translationActivity?.Hide();
                    automaticActivityOwner=null;
                }
                return;
            }
            // 2026-12-01 Steve Peng：外部閱讀與隱藏驗證不建立遊戲座標進度窗；完成通知仍可撤除既有提示。
            if (area.IsEmpty || !PresentationWindowsEnabled || PresentationMode == TranslationPresentationMode.Reader) return;
            automaticActivityOwner = automaticOwner;
            automaticActivityEpoch = epoch;
            automaticActivityRevision = revision;
            translationActivityGameBound = automaticOwner != null;
            var bounds = new Rectangle(area.Left, area.Top, stage==null?24:area.Width, 24);
            translationActivity ??= new RegionOverlayForm(bounds, Color.FromArgb(30, 30, 30));
            translationActivity.UpdateStatus(bounds, stage??"", busy: true);
            translationActivity.Show();
        }

        // 2026-10-04 Steve Peng：原本浮窗要求固定 TextBounds，外框定位後的實際裁切會被拒絕。
        private static bool ManualAspectChanged(GameProfile profile, Size client) =>
            !profile.AutoDetectRegions && Math.Abs((double)client.Width / client.Height / profile.ClientAspectRatio - 1) > .01;

        // 以本次擷取的選區確認視窗未移動，再確認實際文字仍在選區內；晚回覆不能落在舊位置。
        internal static bool AutomaticUpdateFits(AutoTranslationController.Update update, GameProfile profile, Rectangle client)
        {
            if (!ShopPanelLayout.IsAdaptive(update.Region) && ManualAspectChanged(profile, client.Size)) return false;
            var viewport = ProfileGeometry.ToScreen(profile.Viewport, client);
            if (!update.SourceViewport.IsEmpty && update.SourceViewport != viewport) return false;
            var selected = ProfileGeometry.ToScreen(update.Region.Bounds, viewport);
            return update.CaptureBounds.IsEmpty ? RegionBorderDetector.TextRectangle(update.Region, selected) == update.Bounds :
                update.CaptureBounds == selected && selected.Contains(update.Bounds);
        }

        private void OrderAutomaticOverlays()
        {
            // 自動區域由大到小排列；手動模式仍沿用清單順序，避免回應先後改變覆蓋位置。
            if (automaticProfile == null) return;
            var regions = automaticProfile.AutoDetectRegions ? automaticDisplayed.Values.Select(u => u.Region).OrderByDescending(r => r.Bounds.Width * r.Bounds.Height) : (IEnumerable<TranslationRegion>)automaticProfile.Regions;
            foreach (var region in regions)
                if (automaticOverlays.TryGetValue(region.Id, out var overlay) && overlay.Visible)
                    WindowCaptureSource.SetWindowPos(overlay.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
            foreach (var overlay in automaticStatusOverlays.Values.Where(o => o.Visible))
                WindowCaptureSource.SetWindowPos(overlay.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x13);
        }

        private void AppendAutomaticLog(string line)
        {
            if (txtResult.TextLength > 32000) txtResult.Text = txtResult.Text.Substring(txtResult.TextLength - 16000);
            txtResult.AppendText(line + Environment.NewLine);
        }
    }
}
