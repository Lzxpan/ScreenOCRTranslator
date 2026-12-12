using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private ControllerShortcutSettings controllerSettings = new();
        private readonly ControllerShortcutEdges controllerEdges = new();
        private readonly ControllerTriggerState controllerTriggers = new();
        private readonly System.Windows.Forms.Timer controllerPoll = new() { Interval = 40 };
        private readonly CheckBox controllerEnabled = new() { Text = "啟用控制器快捷操作", AutoSize = true };
        private readonly ComboBox controllerDevice = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
        private readonly Label controllerStatus = new() { AutoSize = true, Text = "只支援XInput；不攔截遊戲按鍵" };
        private readonly Button bindControllerNext = new() { AutoSize = true };
        private readonly Button bindControllerTranslate = new() { AutoSize = true };
        private readonly CheckBox showRegionHint = new() { Text = "切區顯示範圍框", AutoSize = true };
        private readonly NumericUpDown regionHintSeconds = new() { Minimum = 0.5m, Maximum = 5, DecimalPlaces = 1, Increment = 0.5m, Width = 58 };
        private int detectingController;
        private uint detectionMask;
        private bool detectionReleased, controllerConnected;
        private int controllerScan;
        private bool scanningControllers;
        private uint previousControllerButtons;
        private readonly PanelTranslationCache manualPanelCache = new();
        private bool forcePanelRequest;
        private string panelTrigger;
        // 2026-12-08 Steve Peng：原busy在擷取前丟棄B/C；現在先保存明示ROI，再由唯一drain重用原後端。
        // ponytail: 4筆人工等待、32MiB待處理影像及1筆最新自動候選；不建立持久排程或並行API。
        private const int SavedWorkCapacity = 4;
        private const long SavedWorkBytes = 32 * 1024 * 1024;
        private sealed record SavedPanelWork(Bitmap Image, ManualCaptureOrigin Origin, LlmCredential[] Credentials,
            string Prompt, string Category, string Trigger, bool Force, string RequestId, long SelectionEpoch,
            long AutoEpoch, long Sequence, int GeometryTolerancePx, string Key)
        { public bool CacheOnly { get; init; } }
        private readonly System.Collections.Generic.Queue<SavedPanelWork> savedManualWorks = new();
        private SavedPanelWork savedAutomaticWork, activeSavedWork;
        private bool savedWorkDraining;
        private long savedSelectionEpoch, savedWorkSequence, latestManualSequence;
        private long latestReaderResultSequence;
        private string rememberedUnpresentedContext;
        private DateTimeOffset manualReadingAfter;
        private bool SavedInteractionAllowed => activeSelector == null && !savingNamedRegion && (!isSelecting || activeSavedWork != null);

        private SavedPanelWork FreezeSavedWork(Bitmap image, ManualCaptureOrigin origin, string category, string trigger, bool force)
        {
            var credentials=BuildLlmCredentials().Select(c=>new LlmCredential{Provider=c.Provider,ApiKey=c.ApiKey,Model=c.Model,BaseUrl=c.BaseUrl,DisplayName=c.DisplayName}).ToArray();
            string prompt=PanelRequestPrompt(origin.GameId);
            using var png=new MemoryStream();image.Save(png,System.Drawing.Imaging.ImageFormat.Png);
            string key=Convert.ToHexString(SHA256.HashData(png.ToArray()))+PanelRequestContext(origin,image,credentials,prompt)+force;
            return new(image,origin,credentials,prompt,category,trigger,force,Guid.NewGuid().ToString("N"),savedSelectionEpoch,
                rememberedAutoEpoch,0,SavedGame?.GeometryTolerancePx??5,key);
        }
        // 功能：接管影像所有權；人工FIFO不淘汰，自動只保留尚未派送的最新一筆。
        // 已接受項目各自保存擷取時間、來源、設定與Force；重複／超限明確拒絕並釋放新影像。
        private bool EnqueueSavedWork(SavedPanelWork work, bool automatic)
        {
            if(IsDisposed){work.Image.Dispose();return false;}
            // 人工切回同區後的顯示意圖不能併入舊epoch，也不能併入可淘汰的自動候選。
            bool sameIntent(SavedPanelWork other)=>other!=null && other.Key==work.Key && other.SelectionEpoch==work.SelectionEpoch && other.Sequence==savedWorkSequence;
            if((automatic && (activeSavedWork?.Key==work.Key || savedAutomaticWork?.Key==work.Key || savedManualWorks.Any(w=>w.Key==work.Key))) ||
                (!automatic && (sameIntent(activeSavedWork) || savedManualWorks.Any(sameIntent))))
            {work.Image.Dispose();DiagnosticLog.Write("panel.work_merged",new{work.RequestId,work.Origin.CaptureId,reason="identical_pending",automatic});SafeStatus("相同影像已處理中，未重複加入");return false;}
            var cached=LookupPanelCache(work.Image,work.Origin,work.Credentials,work.Prompt,work.Force,
                work.GeometryTolerancePx,work.Category=="戰鬥",work.RequestId,work.Trigger);
            if(cached.Hit!=null)
            {
                work=work with{Sequence=++savedWorkSequence};
                if(!automatic){latestManualSequence=work.Sequence;if(!ManualSavedWorkPending)manualReadingAfter=DateTimeOffset.Now;}
                DiagnosticLog.Write("panel.work_cache_ready",new{work.RequestId,layer=cached.Hit.PanelCacheLayer,bypassed_api_queue=true,automatic});
                _=CompleteCachedSavedWork(work,cached.Hit);return true;
            }
            if(work.CacheOnly)
            {work.Image.Dispose();DiagnosticLog.Write("panel.work_rejected",new{work.RequestId,reason="re_presentation_cache_unavailable",sent_to_llm=false});return false;}
            long bytes=savedManualWorks.Sum(w=>(long)w.Image.Width*w.Image.Height*4)+(long)work.Image.Width*work.Image.Height*4;
            if(!automatic && (savedManualWorks.Count>=SavedWorkCapacity || bytes>SavedWorkBytes))
            {work.Image.Dispose();DiagnosticLog.Write("panel.work_rejected",new{work.RequestId,reason="queue_full",pending=savedManualWorks.Count});SafeStatus("待翻譯已滿，本次未接受；請稍後再按翻譯");return false;}
            work=work with{Sequence=++savedWorkSequence};
            if(automatic)
            {
                if(savedAutomaticWork is {} replaced){DiagnosticLog.Write("panel.work_dropped",new{replaced.RequestId,reason="newer_unsent_automatic_candidate",replaced.Origin.CaptureId});replaced.Image.Dispose();}
                savedAutomaticWork=work;
            }
            else {latestManualSequence=work.Sequence;savedManualWorks.Enqueue(work);}
            DiagnosticLog.Write("panel.work_accepted",new{work.RequestId,work.Origin.CaptureId,work.Origin.GameId,work.Origin.RegionId,
                work.Origin.SourceId,work.Origin.CapturedAt,work.Origin.ClientRegion,work.Category,work.Trigger,work.Force,automatic,pending=savedManualWorks.Count});
            translationReader?.ShowManualRefreshFailure("已擷取並排隊；下方仍為上次快照");
            _=DrainSavedWorks();return true;
        }
        private bool CaptureSavedWork(string trigger, bool force=false)
        {
            if(!SavedInteractionAllowed){SafeStatus("請先完成或取消框選");return false;}
            var foreground=ControllerForegroundSnapshot.Read(boundGameWindow,IsHandleCreated?Handle:IntPtr.Zero,
                translationReader is {IsHandleCreated:true,IsDisposed:false}?translationReader.Handle:IntPtr.Zero);
            if(!foreground.Allowed){SafeStatus("請回到已綁定遊戲或翻譯助手後再翻譯");DiagnosticLog.Write("panel.work_rejected",new{reason="unrelated_or_invalid_foreground",trigger,foreground});return false;}
            Bitmap image=null;
            try
            {
                var (source,client,area)=ResolveSavedRegion();var game=RequireSavedGame();var region=RequireSavedRegion();
                DateTimeOffset at=DateTimeOffset.Now;image=CaptureGameWindow(source,area);
                var origin=new ManualCaptureOrigin(at,game.Id,game.Name,region.Id,$"window:{source.Handle.ToInt64()}:{source.ProcessId}:{boundGameStarted}",area)
                    {ClientRegion=new Rectangle(area.X-client.X,area.Y-client.Y,area.Width,area.Height)};
                var work=FreezeSavedWork(image,origin,region.ManualContentType??"一般",trigger,force);image=null;
                return EnqueueSavedWork(work,false);
            }
            catch(Exception ex) when(ex is InvalidOperationException || ex is ArgumentException || ex is IOException || ex is System.ComponentModel.Win32Exception)
            {SafeStatus("未接受本次翻譯："+ex.Message);DiagnosticLog.Write("panel.work_rejected",new{reason=ex.GetType().Name,trigger});return false;}
            finally{image?.Dispose();}
        }
        private async Task DrainSavedWorks()
        {
            if(savedWorkDraining)return;savedWorkDraining=true;
            try
            {
                while(!IsDisposed && (savedManualWorks.Count!=0 || savedAutomaticWork!=null))
                {
                    var work=savedManualWorks.Count!=0?savedManualWorks.Dequeue():savedAutomaticWork;
                    if(ReferenceEquals(work,savedAutomaticWork))savedAutomaticWork=null;
                    if(work.Trigger.StartsWith("automatic_",StringComparison.Ordinal) && (!rememberedAuto.Checked || work.AutoEpoch!=rememberedAutoEpoch))
                    {work.Image.Dispose();DiagnosticLog.Write("panel.work_dropped",new{work.RequestId,reason="unneeded_automatic_candidate"});continue;}
                    activeSavedWork=work;panelTrigger=work.Trigger;forcePanelRequest=work.Force;lastCapturedRegion=work.Origin.Region;
                    DiagnosticLog.Write("panel.work_started",new{work.RequestId,queue_ms=(DateTimeOffset.Now-work.Origin.CapturedAt).TotalMilliseconds});
                    try{await HandleCapturedImageCore(work.Image,work.Trigger,true,captureOrigin:work.Origin);}
                    catch(Exception ex){DiagnosticLog.Write("panel.work_failed",new{work.RequestId,error=ex.GetType().Name});if(!IsDisposed)SafeStatus("本筆翻譯未完成；繼續處理已接受工作");}
                    finally{activeSavedWork=null;panelTrigger=null;forcePanelRequest=false;if(!work.Trigger.StartsWith("automatic_",StringComparison.Ordinal) && savedManualWorks.Count==0)manualReadingAfter=DateTimeOffset.Now;UpdateWorkflowActions();}
                }
            }
            catch(Exception ex){DiagnosticLog.Write("panel.work_failed",new{error=ex.GetType().Name});if(!IsDisposed)SafeStatus("翻譯工作未完成，請查看處理紀錄");}
            finally{savedWorkDraining=false;}
        }
        private bool SavedWorkCanPresent(SavedPanelWork work) => SavedWorkPresentationReason(work)==null;
        // 2026-12-10 Steve Peng：舊版將當前正文完全一致當作外部快照呈現資格，動畫或換句使有效結果只入歷史。
        // 外部快照只沿來源／閱讀意圖與較新有效結果核對；不授予原位或當前文字畫權，人工工作仍保留原選區限制。
        private string SavedWorkPresentationReason(SavedPanelWork work)
        {
            if(work==null)return null;
            if(IsDisposed || SavedGame?.Id!=work.Origin.GameId)return "game_changed_or_closed";
            if(IsAutomaticSavedWork(work))
            {
                if(!rememberedAuto.Checked || work.AutoEpoch!=rememberedAutoEpoch)return "automatic_stopped_or_epoch_changed";
                if(!SavedGame.Regions.Any(r=>r.Id==work.Origin.RegionId && r.Enabled))return "automatic_region_disabled_or_removed";
                if(ManualSavedWorkPending)return "manual_work_pending";
                if(work.Origin.CapturedAt<=manualReadingAfter)return "manual_reading_priority";
            }
            else if(work.SelectionEpoch!=savedSelectionEpoch || work.Origin.RegionId!=SavedRegion?.Id)return "manual_selection_changed";
            else if(work.Sequence!=latestManualSequence)return "newer_manual_intent";
            if(work.Sequence>0 && work.Sequence<latestReaderResultSequence)return "newer_reader_result";
            try{var source=CheckSavedWindow(out _);return work.Origin.SourceId==$"window:{source.Handle.ToInt64()}:{source.ProcessId}:{boundGameStarted}"?null:"source_identity_changed";}
            catch(Exception ex) when(ex is InvalidOperationException || ex is ArgumentException || ex is System.ComponentModel.Win32Exception){return "bound_source_invalid:"+ex.GetType().Name;}
        }
        private void SavedWorkHistoryOnly(SavedPanelWork work,string reason)
        {
            if(IsAutomaticSavedWork(work) && reason is "manual_work_pending" or "manual_reading_priority")
                rememberedUnpresentedContext=PanelContentContext(PanelRequestContext(work.Origin,work.Image,work.Credentials,work.Prompt));
            DiagnosticLog.Write("panel.work_history_only",new{work.RequestId,work.Origin.CaptureId,work.Origin.GameId,work.Origin.RegionId,
                reason,work.Sequence,latest_reader_result=latestReaderResultSequence,work.SelectionEpoch,current_selection_epoch=savedSelectionEpoch,
                work.AutoEpoch,current_auto_epoch=rememberedAutoEpoch,manual_pending=ManualSavedWorkPending},work.RequestId);
            DiagnosticLog.Write("translation.complete",new{success=true,displayed=false,reason},work.RequestId);
        }
        private void SavedWorkPresented(SavedPanelWork work)
        {
            if(work==null)return;
            latestReaderResultSequence=Math.Max(latestReaderResultSequence,work.Sequence);
            if(IsAutomaticSavedWork(work))rememberedUnpresentedContext=null;
        }
        private static bool IsAutomaticSavedWork(SavedPanelWork work)=>work.Trigger.StartsWith("automatic_",StringComparison.Ordinal);
        private bool ManualSavedWorkPending=>savedManualWorks.Count>0 || activeSavedWork!=null && !IsAutomaticSavedWork(activeSavedWork);
        private async Task CompleteCachedSavedWork(SavedPanelWork work,GeminiResult result)
        {
            try
            {
                var row=BeginMessageRecord(work.RequestId,work.Category,work.Origin.SourceId,work.Origin.CapturedAt,
                    work.Image,work.Origin.Region,gameId:work.Origin.GameId,gameName:work.Origin.GameName,regionId:work.Origin.RegionId,requestedAt:DateTimeOffset.Now);
                if(row!=null)row=row with{CacheLayer=result.PanelCacheLayer,CacheSourceKey=result.PanelCacheSourceKey,
                    CacheSourceRequestId=result.PanelCacheSourceRequestId,OriginalApiText=result.PanelCacheLayer=="L3"?result.PanelCacheOriginalText:null,CacheEvidence=result.PanelCacheEvidence};
                FinishMessageRecord(row,result.Text,"使用快取（"+result.PanelCacheLayer+"）");
                string rejected=SavedWorkPresentationReason(work);
                if(rejected!=null){SavedWorkHistoryOnly(work,rejected);return;}
                bool alreadyVisible=translationReader is {Visible:true,DisplayPaused:false} && gameTranslationRaw==result.Text &&
                    gameTranslationOrigin?.GameId==work.Origin.GameId && gameTranslationOrigin?.RegionId==work.Origin.RegionId &&
                    gameTranslationOrigin?.SourceId==work.Origin.SourceId && gameTranslationCategory==work.Category;
                if(alreadyVisible)
                {
                    SavedWorkPresented(work);
                    DiagnosticLog.Write("translation.complete",new{success=true,displayed=true,reader_unchanged=true,cache_layer=result.PanelCacheLayer,sent_to_llm=false},work.RequestId);
                    return;
                }
                SetGameCapture(work.Image,"使用相符快取");gameTranslationOrigin=work.Origin;gameTranslationCategory=work.Category;gameTranslationCacheLayer=result.PanelCacheLayer;
                SetGameTranslation(result.Text,work.Origin.CapturedAt,true);
                manualSourceCapturedAt=work.Origin.CapturedAt;lastManualReaderSourceId=work.Origin.SourceId;lastManualReaderCacheLayer=result.PanelCacheLayer;
                ShowManualReaderCore(result.Text,work.Origin.Region,work.Image,gameId:work.Origin.GameId,regionId:work.Origin.RegionId,category:work.Category,
                    originLabel:work.Trigger=="automatic_dialogue"?"自動對話":work.Trigger=="automatic_battle"?"自動戰鬥":"人工快照");
                SavedWorkPresented(work);
                DiagnosticLog.Write("translation.complete",new{mode="manual",success=true,displayed=translationReader is {Visible:true,DisplayPaused:false},
                    deferred_reader_pause=translationReader?.DisplayPaused==true,cache_layer=result.PanelCacheLayer,sent_to_llm=false},work.RequestId);
            }
            catch(Exception ex){DiagnosticLog.Write("panel.work_failed",new{work.RequestId,error=ex.GetType().Name});SafeStatus("快取已取得，呈現未完成；請查看處理紀錄");}
            finally{work.Image.Dispose();}
        }
        private void DropPendingSavedWorks()
        {
            int count=savedManualWorks.Count;while(savedManualWorks.TryDequeue(out var work))work.Image.Dispose();
            savedAutomaticWork?.Image.Dispose();savedAutomaticWork=null;
            DiagnosticLog.Write("panel.work_cancelled",new{reason="application_exit",pending=count});
        }
        private TabPage gameTranslationPage;
        private string gameTranslationRaw, gameTranslationCategory, gameTranslationInfoRaw, gameTranslationCacheLayer;
        private ManualCaptureOrigin gameTranslationOrigin;
        private readonly TextBox gameTranslationText = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical, WordWrap = true, BackColor = Color.White };
        private readonly PictureBox gameSourcePreview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.FromArgb(242,244,245) };
        private readonly Label gameTranslationInfo = new() { Dock = DockStyle.Fill, AutoEllipsis = true,
            Text = "先選擇遊戲並綁定視窗；區域選取不送API。" };
        private string ControllerSettingsFile => Path.Combine(Path.GetDirectoryName(profileStore.FilePath), "controller-shortcuts.json");

        // 2026-12-05 Steve Peng：只分開操作頁面，保留同一擷取、翻譯、設定、快取及歷史後端。
        private TabPage BuildGameTranslationPage()
        {
            gameTranslationPage = new TabPage("遊戲翻譯") { Name = "pageGameTranslation", BackColor = Color.White, Padding = new Padding(8) };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,108)); layout.RowStyles.Add(new RowStyle(SizeType.Absolute,36));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,28)); layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            var regions = BuildSavedRegionControls(BuildMessageJournalControls()); layout.Controls.Add(regions,0,0); layout.SetColumnSpan(regions,2);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            var open = new Button { Text = "開啟外部助手", Size = new Size(124,32) };
            open.Click += (_,_) => RunSavedRegionAction(() =>
            {
                CheckSavedWindow(out var client);
                if(gameTranslationRaw!=null && gameTranslationOrigin!=null)
                {
                    lastManualReaderSourceId=gameTranslationOrigin.SourceId;lastManualReaderCacheLayer=gameTranslationCacheLayer;
                    ShowManualReaderCore(gameTranslationRaw,gameTranslationOrigin.Region,gameSourcePreview.Image as Bitmap,
                        gameId:gameTranslationOrigin.GameId,regionId:gameTranslationOrigin.RegionId,category:gameTranslationCategory);
                }
                else ShowReader("選擇已記憶區域，再按翻譯鍵取得當前影像。",client,false,"遊戲翻譯｜上次快照");
                UpdateSavedRegionContext("上次快照／等待翻譯");
            });
            actions.Controls.Add(open);
            actions.Controls.Add(rememberedAuto);
            InitializeRememberedAuto();
            layout.Controls.Add(actions,0,1); layout.SetColumnSpan(actions,2);
            layout.Controls.Add(gameTranslationInfo,0,2); layout.Controls.Add(new Label { Text = "區域原畫／參考圖（保持比例）", Dock = DockStyle.Fill },1,2);
            gameTranslationText.Font = new Font("Microsoft JhengHei UI",12);
            TranslationReaderForm.AttachTranslationMenu(gameTranslationText,
                s=>RequestChineseCorrection(s,gameTranslationRaw,gameTranslationOrigin?.GameId,gameTranslationOrigin?.RegionId,gameTranslationCategory),
                s=>AddGlossaryTermFromEvidence(this,"",s,gameSourcePreview.Image as Bitmap,
                    profileDocument.Profiles.FirstOrDefault(p=>p.Id==gameTranslationOrigin?.GameId)));
            layout.Controls.Add(gameTranslationText,0,3); layout.Controls.Add(gameSourcePreview,1,3);
            gameTranslationPage.Controls.Add(layout);
            Disposed += (_,_) => { gameSourcePreview.Image?.Dispose(); gameTranslationText.Font.Dispose(); };
            return gameTranslationPage;
        }

        private void SetGameCapture(Image image, string status)
        {
            var old = gameSourcePreview.Image; gameSourcePreview.Image = image == null ? null : new Bitmap(image); old?.Dispose();
            gameTranslationRaw=null;gameTranslationOrigin=null;
            gameTranslationText.Clear(); gameTranslationInfo.Text = status;
        }
        private void SetGameTranslation(string text, DateTimeOffset capturedAt, bool cache)
        {
            gameTranslationRaw=text;
            string shown=PresentChinese(text,gameTranslationOrigin?.GameId,gameTranslationOrigin?.RegionId,gameTranslationCategory);
            gameTranslationText.Text = shown.ReplaceLineEndings(Environment.NewLine);
            string sourceRegion=profileDocument.Profiles.FirstOrDefault(p=>p.Id==gameTranslationOrigin?.GameId)?.Regions
                .FirstOrDefault(r=>r.Id==gameTranslationOrigin?.RegionId)?.Name;
            gameTranslationInfoRaw=$"{gameTranslationOrigin?.GameName}｜{sourceRegion}｜擷取 {capturedAt:HH:mm:ss} · 上次快照" + (cache ? " · 使用快取" : "");
            gameTranslationInfo.Text = gameTranslationInfoRaw+(shown!=text?" · 人工修正版":"");
        }
        private void ClearGameTranslation(string reason) => SetGameCapture(null,reason);

        private Control BuildControllerSettings()
        {
            var group = new GroupBox { Text = "控制器快捷鍵（XInput）", Dock = DockStyle.Top, Height = 280 };
            var rows = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(8) };
            rows.Controls.Add(controllerEnabled);
            controllerDevice.SelectedIndexChanged += (_, _) => { if (!scanningControllers) { controllerEdges.Reset(); controllerTriggers.Reset(); detectionReleased = false; detectionMask = 0; } };
            var deviceRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            deviceRow.Controls.Add(controllerDevice);
            var scan = new Button { Text = "重新偵測", AutoSize = true }; scan.Click += (_, _) => ScanControllers();
            deviceRow.Controls.Add(scan); rows.Controls.Add(deviceRow);
            void BindRow(string text, Button button, int action)
            {
                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
                row.Controls.Add(new Label { Text = text, Width = 130, Height = 28, TextAlign = ContentAlignment.MiddleLeft });
                button.Click += (_, _) => { detectingController = action; detectionMask = 0; detectionReleased = false;
                    controllerStatus.Text = "先放開按鍵，再按下要設定的單鍵或組合鍵並放開；設定中不送譯"; controllerEdges.Reset(); };
                row.Controls.Add(button);
                var clear = new Button { Text = "清除", AutoSize = true };
                clear.Click += (_, _) => { detectingController = 0; if (action == 1) controllerSettings.Next = 0; else controllerSettings.Translate = 0; RefreshControllerBindings(); };
                row.Controls.Add(clear); rows.Controls.Add(row);
            }
            BindRow("切換下一區域", bindControllerNext, 1); BindRow("翻譯目前區域", bindControllerTranslate, 2);
            var preview = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            preview.Controls.AddRange(new Control[] { showRegionHint, regionHintSeconds, new Label { Text = "秒（所有切區方式）", AutoSize = true, Margin = new Padding(3,6,0,0) } });
            showRegionHint.CheckedChanged += (_, _) => { controllerSettings.ShowRegionPreview = showRegionHint.Checked; if (!showRegionHint.Checked) HideSelectedRegionHint("disabled"); };
            regionHintSeconds.ValueChanged += (_, _) => controllerSettings.PreviewMilliseconds = (int)(regionHintSeconds.Value * 1000);
            rows.Controls.Add(preview);
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            var save = new Button { Text = "儲存控制器設定", AutoSize = true };
            save.Click += (_, _) =>
            {
                if (controllerSettings.Conflicts)
                { controllerStatus.Text = "兩組按鍵相同或互相包含，可能同時觸發；請改用不同組合"; return; }
                try { controllerSettings.Enabled = controllerEnabled.Checked; controllerSettings.Device = (uint)Math.Max(0, controllerDevice.SelectedIndex);
                    TestServiceSettings.WriteAtomic(ControllerSettingsFile, JsonConvert.SerializeObject(controllerSettings, Formatting.Indented));
                    controllerStatus.Text = "設定已保存；按鍵仍會傳給遊戲，請選擇不衝突的組合"; controllerEdges.Reset(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                { controllerStatus.Text = "設定未能保存：" + ex.GetType().Name; }
            };
            var cancel = new Button { Text = "取消偵測", AutoSize = true };
            cancel.Click += (_, _) => { detectingController = 0; controllerEdges.Reset(); controllerStatus.Text = "已取消按鍵偵測"; };
            actions.Controls.AddRange(new Control[] { save, cancel }); rows.Controls.Add(actions); rows.Controls.Add(controllerStatus);
            group.Controls.Add(rows); return group;
        }

        private void InitializeStage2()
        {
            try
            {
                if (File.Exists(ControllerSettingsFile)) controllerSettings = JsonConvert.DeserializeObject<ControllerShortcutSettings>(File.ReadAllText(ControllerSettingsFile)) ?? new();
                if (controllerSettings.Device > 3 || (controllerSettings.Next & ~0x3F3FFu) != 0 ||
                    (controllerSettings.Translate & ~0x3F3FFu) != 0 || controllerSettings.Conflicts)
                    throw new InvalidDataException();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            { controllerSettings = new(); SafeStatus("控制器設定未載入，原檔保留；請重新設定"); }
            controllerEnabled.Checked = controllerSettings.Enabled;
            showRegionHint.Checked = controllerSettings.ShowRegionPreview;
            regionHintSeconds.Value = Math.Clamp(controllerSettings.PreviewMilliseconds / 1000m, 0.5m, 5m);
            ScanControllers(); RefreshControllerBindings();
            controllerPoll.Tick += (_, _) => PollController(); controllerPoll.Start();
            Disposed += (_, _) => { controllerPoll.Dispose(); selectedRegionHint?.Dispose(); };
        }

        private void ScanControllers()
        {
            int selected = controllerDevice.SelectedIndex >= 0 ? controllerDevice.SelectedIndex : (int)controllerSettings.Device;
            scanningControllers = true;
            try
            {
                controllerDevice.Items.Clear();
                for (uint i = 0; i < 4; i++) controllerDevice.Items.Add($"控制器 {i + 1}｜{(ControllerInput.TryRead(i, out _) ? "已連接" : "未連接")}");
                controllerDevice.SelectedIndex = Math.Clamp(selected, 0, 3);
            }
            finally { scanningControllers = false; }
        }
        private void RefreshControllerBindings()
        { bindControllerNext.Text = ControllerInput.Describe(controllerSettings.Next); bindControllerTranslate.Text = ControllerInput.Describe(controllerSettings.Translate); controllerEdges.Reset(); }

        private void PollController()
        {
            if (++controllerScan % 50 == 0 && !controllerDevice.DroppedDown) ScanControllers();
            bool connected = ControllerInput.TryRead((uint)Math.Max(0, controllerDevice.SelectedIndex), out uint buttons, out byte left, out byte right);
            if (connected != controllerConnected)
            {
                controllerConnected = connected; controllerEdges.Reset(); controllerTriggers.Reset(); detectionReleased = false; detectionMask = 0;
                DiagnosticLog.Write("controller.connection", new { connected, device = controllerDevice.SelectedIndex });
            }
            if (!connected) { controllerEdges.Reset(); return; }
            ProcessControllerInput(buttons, left, right);
        }

        // 2026-12-06 Steve Peng：同一輸入處理供實際XInput輪詢與可重現按下／放開檢查；不注入遊戲。
        private void ProcessControllerInput(uint buttons, byte left, byte right)
        {
            buttons = controllerTriggers.Observe(buttons, left, right);
            if (detectingController != 0)
            {
                controllerEdges.Reset();
                if (!ContainsFocus) { detectionReleased = false; detectionMask = 0; return; }
                if (!detectionReleased) { detectionReleased = buttons == 0; return; }
                detectionMask |= buttons;
                if (buttons != 0 || detectionMask == 0) return;
                if (detectingController == 1) controllerSettings.Next = detectionMask; else controllerSettings.Translate = detectionMask;
                detectingController = 0; RefreshControllerBindings(); controllerStatus.Text = "已辨識，按「儲存控制器設定」保存"; return;
            }
            var foreground = ControllerForegroundSnapshot.Read(boundGameWindow, IsHandleCreated ? Handle : IntPtr.Zero,
                translationReader is { IsHandleCreated: true, IsDisposed: false } ? translationReader.Handle : IntPtr.Zero);
            bool allowed = controllerEnabled.Checked && SavedInteractionAllowed && !profileStoreLocked && SavedGame != null &&
                boundGameWindow != null && boundGameId == SavedGame.Id && foreground.Allowed;
            bool nextHeld = controllerSettings.Next != 0 && (buttons & controllerSettings.Next) == controllerSettings.Next;
            bool translateHeld = controllerSettings.Translate != 0 && (buttons & controllerSettings.Translate) == controllerSettings.Translate;
            if (buttons != previousControllerButtons && (nextHeld || translateHeld))
            {
                DiagnosticLog.Write("controller.foreground_check", new { foreground, allowed, buttons, left_trigger = left,
                    right_trigger = right, next_match = nextHeld, translate_match = translateHeld,
                    action = nextHeld && translateHeld ? "ambiguous" : nextHeld ? "next_region" : "translate_region" });
                if (!allowed) DiagnosticLog.Write("controller.ignored", new { device = controllerDevice.SelectedIndex,
                    game_id = SavedGame?.Id, region_id = SavedRegion?.Id,
                    reason = !controllerEnabled.Checked ? "disabled" : !SavedInteractionAllowed ? "selection_in_progress" : profileStoreLocked ? "profiles_unavailable" :
                        SavedGame == null ? "no_game" : boundGameWindow == null || boundGameId != SavedGame.Id ? "unbound_game" :
                        !foreground.SourceValid ? "source_invalid" : "unrelated_foreground" });
            }
            previousControllerButtons = buttons;
            var edge = controllerEdges.Observe(buttons, controllerSettings.Next, controllerSettings.Translate, allowed);
            if (edge.Next) { DiagnosticLog.Write("controller.trigger", new { action = "next_region", sent_to_llm = false }); RunSavedRegionAction(CycleSavedRegion); }
            if (edge.Translate) { DiagnosticLog.Write("controller.trigger", new { action = "translate_region" }); TranslateSelectedRegion("controller"); }
        }

        private void CycleSavedRegion()
        {
            CheckSavedWindow(out var client);
            var regions = RequireSavedGame().Regions.Where(region => region.Enabled && region.ManualClientWidth > 0).ToArray();
            if (regions.Length == 0) throw new InvalidOperationException("沒有可用區域，請先新增或啟用記憶區域。");
            int old = Array.FindIndex(regions, region => region.Id == SavedRegion?.Id);
            var next = regions[(old + 1) % regions.Length];
            if (regions.Length == 1 && SavedRegion?.Id == next.Id)
            { ActivateSavedRegion(); ShowSelectedRegionHint(); UpdateSavedRegionContext("唯一啟用區域，保持原譯文"); SafeStatus("只有一個啟用區域，保持「" + next.Name + "」，未送API"); return; }
            if (SavedRegion?.Id != next.Id) savedRegions.SelectedItem = next;
            else ActivateSavedRegion();
            ShowReader("已選取「" + next.Name + "」，按控制器翻譯鍵或「重新翻譯」取得當前內容。", client, false, "已選區域，尚未翻譯");
            UpdateSavedRegionContext("已選區域｜等待翻譯");
            SafeStatus("已切換「" + next.Name + "」，未送API");
            DiagnosticLog.Write("saved_region.selected", new { game_id = SavedGame.Id, region_id = next.Id, sent_to_llm = false });
        }

        private void TranslateSelectedRegion(string trigger)
        {
            CaptureSavedWork(trigger);
        }

        private void ForceTranslateSelectedRegion()
        {
            CaptureSavedWork("force_selected_region",true);
        }

        // 輸入當前完整面板與相同正式請求設定；成功才記快取，數值或設定變動會產生不同身分。
        private async Task<GeminiResult> TranslatePanelCachedAsync(Bitmap image, System.Collections.Generic.IReadOnlyList<LlmCredential> credentials,
            string prompt, CancellationToken token, Action<bool> activity)
        {
            var origin = lastCaptureOrigin;
            bool force = forcePanelRequest;
            if(activeSavedWork is {} work){origin=work.Origin;force=work.Force;credentials=work.Credentials;prompt=work.Prompt;}
            var profile=profileDocument.Profiles.FirstOrDefault(p=>p.Id==origin?.GameId);
            int geometryTolerancePx=activeSavedWork?.GeometryTolerancePx??profile?.GeometryTolerancePx??RememberedDialogueMonitor.MaxGeometryTolerancePx;
            bool battle=activeSavedWork!=null?activeSavedWork.Category=="戰鬥":profile?.Regions.FirstOrDefault(r=>r.Id==origin?.RegionId)?.ManualContentType=="戰鬥";
            var cached=LookupPanelCache(image,origin,credentials,prompt,force,geometryTolerancePx,battle,manualDiagnosticOperation,panelTrigger??"manual");
            if(cached.Hit!=null)return cached.Hit;
            var result = await SharedImageTranslationService.TranslateWithImageModeAsync(image, credentials, prompt, token,
                diagnosticOperation: manualDiagnosticOperation, outputTokenLimit: 4096, preserveImageResolution: true,
                requestStateChanged: activity,preserveOriginalRgb:false);
            token.ThrowIfCancellationRequested();
            if(cached.Allowed && result!=null)
            {
                result.PanelCacheSourceKey=cached.Key;result.PanelCacheSourceRequestId=manualDiagnosticOperation;
                result.PanelCacheOriginalText=result.Text;
                manualPanelCache.Put(cached.Key,result,cached.Context,image,cached.ContentContext,manualDiagnosticOperation,cached.Region);
            }
            return result;
        }

        // 2026-12-09 Steve Peng：快取只讀本筆快照；UI執行緒共用既有L1/L2/L3，命中不進網路FIFO。
        private (GeminiResult Hit,string Key,string Context,string ContentContext,Rectangle Region,bool Allowed) LookupPanelCache(
            Bitmap image,ManualCaptureOrigin origin,System.Collections.Generic.IReadOnlyList<LlmCredential> credentials,
            string prompt,bool force,int geometryTolerancePx,bool battle,string operation,string trigger)
        {
            using var png = new MemoryStream(); image.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            string content = Convert.ToHexString(SHA256.HashData(png.ToArray()));
            string context = PanelRequestContext(origin,image,credentials,prompt);
            string contentContext = PanelContentContext(context);
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context+"|"+content)));
            DiagnosticLog.Write("panel.content", new { game_id = origin?.GameId, region_id = origin?.RegionId,
                source_id = origin?.SourceId, capture_id = origin?.CaptureId, request_id = operation,
                image_sha256 = content, content_revision = (string)null, content_identity_status = "exact_image_then_aligned_complete_body",
                geometry_tolerance_px=geometryTolerancePx,
                captured_client_region=origin?.ClientRegion,
                trigger = trigger,
                captured_at = origin?.CapturedAt, region = origin?.Region, force = force }, operation);
            // 2026-12-08 Steve Peng：原守門將一般手動排除；快取來源與原彩色送圖分開。
            // 全手動沿既有window身分或桌面選區語境，不假造遊戲ID、不改原位呈現與送圖。
            bool gamePanel = origin is { GameId: not null, RegionId: not null };
            bool windowSnapshot=origin?.SourceId?.StartsWith("window:",StringComparison.Ordinal)==true &&
                (gamePanel || origin.Region.Size==image.Size);
            // 全手動跨視窗框選沒有遊戲ID；以明示桌面選區與實際完整裁圖管理，不假造window/game身分。
            bool desktopSnapshot=origin is {SourceId:"manual-screen-snapshot",GameId:null,RegionId:null} &&
                origin.Region.Size==image.Size && IsCaptureRegionAvailable(origin.Region,Screen.AllScreens.Select(s=>s.Bounds));
            bool cacheAllowed=windowSnapshot || desktopSnapshot;
            Rectangle cacheRegion = origin?.ClientRegion is {} relative && !relative.IsEmpty && relative.Size == image.Size
                ? relative : origin?.Region is {} screen && screen.Size == image.Size ? screen : Rectangle.Empty;
            if (cacheAllowed && !force && manualPanelCache.Get(key) is { } hit)
            {
                DiagnosticLog.Write("panel.cache_hit", new { sent_to_llm = false, exact_complete_panel = true,layer="L1" }, operation);
                SafeStatus("使用快取：當前擷取影像與相同來源、區域及翻譯設定一致"); return (hit,key,context,contentContext,cacheRegion,cacheAllowed);
            }
            if(cacheAllowed && !force)
            {
                var started=System.Diagnostics.Stopwatch.StartNew();
                if(battle &&
                    manualPanelCache.GetProvenBattleTemplate(key,contentContext,cacheRegion) is {} proven)
                {
                    DiagnosticLog.Write("panel.cache_hit",new{sent_to_llm=false,exact_complete_panel=false,layer="L3",
                        method="exact_current_image_of_proven_template",elapsed_ms=started.Elapsed.TotalMilliseconds},operation);
                    SafeStatus("使用戰鬥模板：相同已核對影像，動態數值以XXX表示");return (proven,key,context,contentContext,cacheRegion,cacheAllowed);
                }
                var variant=manualPanelCache.GetContentVariant(contentContext,image,geometryTolerancePx,
                    cacheRegion,out string reason);
                DiagnosticLog.Write("panel.fuzzy_reuse_checked",new{reason,reused=variant!=null,geometry_tolerance_px=geometryTolerancePx,elapsed_ms=started.Elapsed.TotalMilliseconds},operation);
                if(variant!=null)
                {
                    manualPanelCache.Put(key,variant);
                    DiagnosticLog.Write("panel.cache_hit",new{sent_to_llm=false,exact_complete_panel=false,layer="L2",method=variant.PanelCacheEvidence},operation);
                    SafeStatus("使用快取：已對齊核對當前完整正文，未送API");return (variant,key,context,contentContext,cacheRegion,cacheAllowed);
                }
                if(battle)
                {
                    started.Restart();
                    var template=manualPanelCache.GetBattleVariant(key,contentContext,image,geometryTolerancePx,
                        cacheRegion,out reason);
                    DiagnosticLog.Write("panel.battle_template_checked",new{reason,reused=template!=null,
                        elapsed_ms=started.Elapsed.TotalMilliseconds,geometry_tolerance_px=geometryTolerancePx},operation);
                    if(template!=null)
                    {
                        DiagnosticLog.Write("panel.cache_hit",new{sent_to_llm=false,exact_complete_panel=false,layer="L3",
                            raw_source_key=template.PanelCacheSourceKey,evidence=template.PanelCacheEvidence},operation);
                        SafeStatus("使用戰鬥模板：變動數值以XXX表示，未送API");return (template,key,context,contentContext,cacheRegion,cacheAllowed);
                    }
                }
            }
            DiagnosticLog.Write("panel.cache_miss", new { force = force }, operation);
            return (null,key,context,contentContext,cacheRegion,cacheAllowed);
        }

        private static string PanelContentContext(string exactContext)
        {
            var context=Newtonsoft.Json.Linq.JObject.Parse(exactContext);
            context.Remove("Width");context.Remove("Height");
            context.Remove("manual_region");
            return context.ToString(Newtonsoft.Json.Formatting.None);
        }

        // 2026-12-07 Steve Peng：監看與共用快取核對同一份來源及翻譯設定；金鑰只在記憶體取雜湊，不寫Log。
        private string PanelRequestContext(ManualCaptureOrigin origin,Bitmap image,
            System.Collections.Generic.IReadOnlyList<LlmCredential> credentials,string prompt)
        {
            var context=Newtonsoft.Json.Linq.JObject.FromObject(new { origin?.GameId,origin?.RegionId,origin?.SourceId,image.Width,image.Height,prompt,
                original_rgb=false, image_processing="native_gray_v1",
                providers=credentials.Select(c=>new{c.Provider,c.Model,c.BaseUrl,
                    credential=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.ApiKey??"")))}) });
            // 精確key保留手動ROI；L2再以同來源完整正文與5px Domain核對，不跨遠處區域。
            if(origin!=null && origin.GameId==null)
                context["manual_region"]=Newtonsoft.Json.Linq.JToken.FromObject(origin.ClientRegion.IsEmpty?origin.Region:origin.ClientRegion);
            return context.ToString(Newtonsoft.Json.Formatting.None);
        }

        private string PanelRequestPrompt(string gameId) => BuildRequestImagePrompt(gameId,GetSelectedTargetLanguageCode())+
            " Return only the translated text, without source text, labels, Markdown, or explanation.";

        private void UpdateSavedRegionContext(string status)
        {
            if (SavedGame == null || SavedRegion == null) { translationReader?.SetRegionContext("尚未選擇有效遊戲區域"); return; }
            var enabled = SavedGame.Regions.Where(region => region.Enabled && region.ManualClientWidth > 0).ToArray();
            int index = Array.FindIndex(enabled, region => region.Id == SavedRegion.Id);
            translationReader?.SetRegionContext($"{SavedGame.Name}｜{SavedRegion.Name}｜{index + 1}/{enabled.Length} · {status}");
        }

        private Control BuildLogTools()
        {
            var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
            var images = new CheckBox { Text = "暫時保存送圖（最多20張／20 MiB）", AutoSize = true };
            images.CheckedChanged += (_, _) => DiagnosticLog.Current.CaptureUploads = images.Checked;
            var export = new Button { Text = "匯出目前Log", AutoSize = true };
            export.Click += (_, _) =>
            {
                using var dialog = new SaveFileDialog { Title = "匯出輪替範圍內Log（不含原圖與金鑰）", Filter = "ZIP檔|*.zip", FileName = "ScreenOCRTranslator-Log-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip" };
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using var file = new FileStream(dialog.FileName, FileMode.CreateNew, FileAccess.Write);
                    using var zip = new ZipArchive(file, ZipArchiveMode.Create);
                    foreach (string log in Directory.GetFiles(DiagnosticLog.Current.DirectoryPath, "ScreenOCRTranslator-*.log"))
                        zip.CreateEntryFromFile(log, Path.GetFileName(log), CompressionLevel.Fastest);
                    SafeStatus("Log已匯出（原圖及金鑰未包含）");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { SafeStatus("Log匯出失敗：" + ex.GetType().Name); }
            };
            row.Controls.AddRange(new Control[] { chkDiagnosticLogging, images, export,
                new Label { Text = "一般Log：5 MiB × 10份，保留14天；圖片診斷預設關閉。", AutoSize = true } });
            return row;
        }

        private void ReaderNextRegion() => RunSavedRegionAction(CycleSavedRegion);
    }
}
