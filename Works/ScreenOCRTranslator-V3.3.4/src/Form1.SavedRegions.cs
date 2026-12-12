using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private readonly ComboBox savedGames = new() { Width = 160, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = "Name", AccessibleName = "目前遊戲設定" };
        private readonly ComboBox savedWindows = new() { Width = 250, DropDownWidth = 650, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "要綁定的遊戲視窗" };
        private readonly ComboBox savedRegions = new() { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = "Name", FormattingEnabled = true, AccessibleName = "已記憶區域；選取不送API" };
        private readonly Label savedRegionStatus = new() { AutoSize = true, Margin = new Padding(8, 7, 0, 0) };
        private Control savedRegionTools;
        private bool refreshingSavedRegions, savingNamedRegion, namedRegionActive;
        private string reframingRegionId, boundGameId;
        private WindowCaptureSource.Target boundGameWindow;
        private long boundGameStarted;
        private sealed record ManualCaptureOrigin(DateTimeOffset CapturedAt, string GameId, string GameName,
            string RegionId, string SourceId, Rectangle Region)
        {
            public string CaptureId { get; init; } = Guid.NewGuid().ToString("N");
            // 2026-12-08 Steve Peng：原紀錄只存桌面位置；新增擷取當時client-relative像素座標供幾何核對。
            // 不由目前移窗位置反推舊圖；未知為Empty，僅保留既有L1，不進L2/L3。
            public Rectangle ClientRegion { get; init; }
        }
        private ManualCaptureOrigin lastCaptureOrigin;
        private ManualCaptureOrigin CurrentManualCaptureOrigin(DateTimeOffset capturedAt) => new(capturedAt,
            namedRegionActive ? SavedGame?.Id : null, namedRegionActive ? SavedGame?.Name : null, namedRegionActive ? SavedRegion?.Id : null,
            manualWindowSource == null ? "manual-screen-snapshot" :
                $"window:{manualWindowSource.Handle.ToInt64()}:{manualWindowSource.ProcessId}:{manualWindowStarted}", lastCapturedRegion)
            {ClientRegion=manualWindowSource!=null?manualWindowRegion:Rectangle.Empty};
        private GameProfile SavedGame => savedGames.SelectedItem as GameProfile;
        private TranslationRegion SavedRegion => savedRegions.SelectedItem as TranslationRegion;
        private string RegionPreviewFile(string gameId, string regionId) => Path.Combine(Path.GetDirectoryName(profileStore.FilePath), "region-previews", gameId, regionId + ".png");

        // 2026-12-05 Steve Peng：重用既有遊戲／區域與原子保存，新增的只是手動面板操作入口。
        // 選取不送API；新增與重新框選仍走原SelectionForm，完整範圍不經自動分組或清底資格。
        private Control BuildSavedRegionControls(Control journal)
        {
            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var games = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            var regions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            Button ActionButton(string text, int width, Action action)
            {
                var button = new Button { Text = text, Width = width, Height = 28 };
                button.Click += (_, _) => RunSavedRegionAction(action);
                return button;
            }
            var gameMenu = new ContextMenuStrip();
            gameMenu.Items.Add("新建遊戲…", null, (_, _) => RunSavedRegionAction(NewSavedGame));
            var renameGame = gameMenu.Items.Add("更名目前遊戲…", null, (_, _) => RunSavedRegionAction(RenameSavedGame));
            var deleteGame = gameMenu.Items.Add("刪除目前遊戲設定…", null, (_, _) => RunSavedRegionAction(DeleteSavedGame));
            gameMenu.Items.Add(new ToolStripSeparator());
            gameMenu.Items.Add("解除視窗綁定", null, (_, _) => RunSavedRegionAction(() => ClearSavedBinding("已解除綁定；請選擇目前遊戲視窗")));
            gameMenu.Opening += (_, _) => renameGame.Enabled = deleteGame.Enabled = SavedGame != null;
            var manageGames = new Button { Text = "遊戲管理 ▾", Width = 100, Height = 28 };
            manageGames.Click += (_, _) => gameMenu.Show(manageGames, new Point(0, manageGames.Height));
            games.Controls.AddRange(new Control[] { savedGames,
                manageGames, savedWindows,
                ActionButton("重整視窗", 84, RefreshSavedWindows), ActionButton("綁定此視窗", 100, BindSavedWindow) });
            regions.Controls.AddRange(new Control[] { savedRegions, ActionButton("新增區域", 84, () => StartNamedRegionSelection(false)),
                ActionButton("下一區域", 84, CycleSavedRegion), ActionButton("翻譯此區域", 100, () => TranslateSelectedRegion("button")),
                ActionButton("強制重譯", 88, ForceTranslateSelectedRegion) });
            var management = new ContextMenuStrip();
            management.Items.Add("名稱與內容類型…", null, (_, _) => RunSavedRegionAction(EditSavedRegion));
            management.Items.Add("重新框選此區域…", null, (_, _) => RunSavedRegionAction(() => StartNamedRegionSelection(true)));
            management.Items.Add("啟用／停用此區域", null, (_, _) => RunSavedRegionAction(ToggleSavedRegion));
            management.Items.Add("刪除此區域…", null, (_, _) => RunSavedRegionAction(DeleteSavedRegion));
            var manage = new Button { Text = "區域管理 ▾", Width = 100, Height = 28 };
            manage.Click += (_, _) => management.Show(manage, new Point(0, manage.Height));
            regions.Controls.Add(manage);
            savedRegionTools = panel; panel.Controls.Add(games, 0, 0); panel.Controls.Add(regions, 0, 1); panel.Controls.Add(journal, 0, 2);
            savedRegionStatus.TextChanged += (_, _) => SafeStatus(savedRegionStatus.Text);
            toolTips.SetToolTip(savedGames, "由你選擇目前遊戲；同一模擬器換遊戲時，先切換設定再綁定視窗。不能只憑程序名稱猜測遊戲。");
            toolTips.SetToolTip(savedRegions, "選取只載入範圍及參考圖，不送API。按「翻譯此區域」才擷取當前影像並送譯。");
            savedRegions.Format += (_, e) => { if (e.ListItem is TranslationRegion region) e.Value = region.Name + (region.Enabled ? "" : "（停用）"); };
            savedGames.SelectedIndexChanged += (_, _) =>
            {
                if (refreshingSavedRegions) return;
                ClearSavedBinding("已切換遊戲，請選擇並綁定目前遊戲視窗");
                RefreshSavedRegionList(); RefreshMessageJournalForGame();
                RefreshGameGlossaryGames(SavedGame?.Id);
            };
            savedWindows.SelectedIndexChanged += (_, _) => { if (!refreshingSavedRegions) ClearSavedBinding("視窗尚未綁定；請按「綁定此視窗」"); };
            string previouslySelectedRegion = null;
            savedRegions.SelectedIndexChanged += (_, _) =>
            {
                if (refreshingSavedRegions) return;
                DiagnosticLog.Write("region.changed", new { game_id = SavedGame?.Id, previous_region_id = previouslySelectedRegion,
                    region_id = SavedRegion?.Id, sent_to_llm = false });
                previouslySelectedRegion = SavedRegion?.Id;
                PreferRememberedRegion();
                ClearManualRegionSnapshot("已切換區域；按翻譯取得當前影像");
                ShowSavedRegionPreview();
                if (boundGameWindow != null && SavedRegion != null) RunSavedRegionAction(() => { ActivateSavedRegion(); ShowSelectedRegionHint(); });
            };
            Disposed += (_, _) => { management.Dispose(); gameMenu.Dispose(); };
            return panel;
        }

        private void RunSavedRegionAction(Action action)
        {
            if (!SavedInteractionAllowed) { SafeStatus("請先完成或取消目前框選"); return; }
            try { action(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
            {
                savedRegionStatus.Text = "需要確認"; SafeStatus(ex.Message);
                gameTranslationInfo.Text = (lastCapture != null ? "上次快照｜" : "尚未取得當前影像｜") + ex.Message;
                translationReader?.ShowManualRefreshFailure(ex.Message);
                DiagnosticLog.Write("saved_region.action_failed", new { error = ex.GetType().Name, reason = ex.Message, sent_to_llm = false });
            }
        }

        private void InitializeSavedRegions()
        {
            RefreshSavedGames(); RefreshSavedWindows();
            savedRegionStatus.Text = "先選遊戲並綁定視窗";
        }
        private void RefreshSavedGames(string gameId = null, string regionId = null)
        {
            gameId ??= SavedGame?.Id;
            refreshingSavedRegions = true;
            try
            {
                savedGames.Items.Clear(); savedGames.Items.AddRange(profileDocument.Profiles.Cast<object>().ToArray());
                savedGames.SelectedItem = profileDocument.Profiles.FirstOrDefault(p => p.Id == gameId);
                if (savedGames.SelectedIndex < 0) { savedGames.Items.Insert(0, "選擇遊戲設定…"); savedGames.SelectedIndex = 0; }
                // 不自動選另一遊戲；重開後明確選擇，避免同模擬器誤用設定。
            }
            finally { refreshingSavedRegions = false; }
            RefreshSavedRegionList(regionId);
            RefreshGameGlossaryGames(gameId);
        }
        private void RefreshSavedRegionList(string id = null)
        {
            savedSelectionEpoch++;
            PauseRememberedAuto("區域設定已更新");
            refreshingSavedRegions = true;
            try
            {
                savedRegions.Items.Clear();
                if (SavedGame != null) savedRegions.Items.AddRange(SavedGame.Regions.Where(r => r.ManualClientWidth > 0).Cast<object>().ToArray());
                savedRegions.SelectedItem = savedRegions.Items.OfType<TranslationRegion>().FirstOrDefault(r => r.Id == id);
                if (savedRegions.SelectedIndex < 0) { savedRegions.Items.Insert(0, "選擇記憶區域…"); savedRegions.SelectedIndex = 0; }
            }
            finally { refreshingSavedRegions = false; }
        }
        private void RefreshSavedWindows()
        {
            ClearSavedBinding("請選擇目前遊戲視窗"); refreshingSavedRegions = true;
            try { savedWindows.Items.Clear(); savedWindows.Items.Add("選擇遊戲視窗…"); savedWindows.Items.AddRange(WindowCaptureSource.ListTargets().Cast<object>().ToArray()); savedWindows.SelectedIndex = 0; }
            finally { refreshingSavedRegions = false; }
        }

        private void ClearManualRegionSnapshot(string reason)
        {
            HideSelectedRegionHint(reason);
            namedRegionActive = false; manualWindowSource = null;
            lockCapture.Checked = false; lockCapture.Enabled = false;
            lastCapture?.Dispose(); lastCapture = null; lastCaptureOrigin = null;
            lastManualReaderText = null; txtTranslation.Clear(); ReplacePreview(null);
            lblTranslationInfo.Text = ""; toolTips?.SetToolTip(lblTranslationInfo, "");
            translationReader?.ShowManualRefreshFailure(reason); translationReader?.Hide();
            ClearGameTranslation(reason);
            UpdateWorkflowActions();
        }
        private void ClearSavedBinding(string reason)
        {
            savedSelectionEpoch++;
            PauseRememberedAuto(reason);
            boundGameWindow = null; boundGameId = null;
            ClearManualRegionSnapshot(reason); savedRegionStatus.Text = reason;
        }
        private GameProfile RequireSavedGame() => SavedGame ?? throw new InvalidOperationException("請先新建或選擇目前遊戲設定。");
        private TranslationRegion RequireSavedRegion() => SavedRegion ?? throw new InvalidOperationException("請先選擇已記憶區域，或按「新增區域」。");
        private WindowCaptureSource CheckSavedWindow(out Rectangle client)
        {
            var game = RequireSavedGame();
            if (boundGameWindow == null || boundGameId != game.Id) throw new InvalidOperationException("請選擇正確遊戲視窗，再按「綁定此視窗」。");
            var source = new WindowCaptureSource(boundGameWindow);
            if (!source.TryGetClientBounds(out client, false)) throw new InvalidOperationException("遊戲已關閉、最小化或來源失效，請重新綁定。");
            using var process = Process.GetProcessById((int)boundGameWindow.ProcessId);
            var current = WindowCaptureSource.Describe(source.Handle);
            if (process.StartTime.ToUniversalTime().Ticks != boundGameStarted || current.Title != boundGameWindow.Title)
                throw new InvalidOperationException("來源已改變；同一模擬器換遊戲後，請先切換遊戲設定並重新綁定。");
            return source;
        }
        private void BindSavedWindow()
        {
            PauseRememberedAuto("重新綁定遊戲視窗");
            var game = RequireSavedGame();
            var target = savedWindows.SelectedItem as WindowCaptureSource.Target ?? throw new InvalidOperationException("請選擇目前遊戲視窗。");
            var source = new WindowCaptureSource(target);
            if (!source.TryGetClientBounds(out _, false)) throw new InvalidOperationException("遊戲視窗無法擷取，請重新選擇。");
            using var process = Process.GetProcessById((int)target.ProcessId);
            boundGameWindow = target; boundGameStarted = process.StartTime.ToUniversalTime().Ticks; boundGameId = game.Id;
            savedRegionStatus.Text = "已綁定「" + game.Name + "」";
            DiagnosticLog.Write("saved_region.bound", new { game_id = game.Id, window = target.Handle.ToInt64(), process = target.ProcessId, automatic_game_identification = false });
            if (SavedRegion != null) ActivateSavedRegion();
        }
        private void SaveRegionDraft(ProfileDocument draft, string gameId, string regionId = null)
        {
            // 既有Store負責格式、外部修改及原子寫入；保存失敗不替換畫面中的有效資料。
            PersistGameProfiles(draft); profileDocument = draft; RefreshGameProfiles(); RefreshSavedGames(gameId, regionId);
        }
        private void NewSavedGame()
        {
            if (profileDocument.Profiles.Count >= 32) throw new InvalidOperationException("最多可保存32款遊戲設定。");
            string name = PromptProfileName("新建遊戲設定", "遊戲" + (profileDocument.Profiles.Count + 1).ToString("00")); if (name == null) return;
            var draft = ProfileStore.Copy(profileDocument); var game = new GameProfile { Name = name, AutoDetectRegions = false };
            draft.Profiles.Add(game); SaveRegionDraft(draft, game.Id); ClearSavedBinding("已新建，請選擇並綁定遊戲視窗");
        }
        private void RenameSavedGame()
        {
            var game = RequireSavedGame(); string name = PromptProfileName("遊戲設定改名", game.Name); if (name == null) return;
            var draft = ProfileStore.Copy(profileDocument); draft.Profiles.Single(p => p.Id == game.Id).Name = name;
            SaveRegionDraft(draft, game.Id, SavedRegion?.Id); RefreshMessageJournalForGame();
        }

        // 2026-12-10 Steve Peng：只刪所選遊戲設定；歷史、原圖與使用者詞彙不隨設定刪除。
        // 先原子保存成功，再解除綁定；失敗時維持原遊戲及來源，不操作舊隱藏頁的SelectedGameProfile。
        private void DeleteSavedGame()
        {
            var game = RequireSavedGame();
            if (MessageBox.Show(this, $"刪除「{game.Name}」的遊戲設定及{game.Regions.Count}個記憶區域？\r\n\r\n翻譯歷史、原圖與詞彙保留，不會刪除遊戲或存檔。",
                "刪除遊戲設定", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var draft = ProfileStore.Copy(profileDocument);
            draft.Profiles.RemoveAll(profile => profile.Id == game.Id);
            SaveRegionDraft(draft, game.Id);
            ClearSavedBinding("遊戲設定已刪除；歷史與詞彙仍保留");
            RefreshMessageJournalForGame(); RenderChineseRules();
            DiagnosticLog.Write("game.deleted", new { game_id = game.Id, history_preserved = true, glossary_preserved = true });
        }

        private void StartNamedRegionSelection(bool reframe)
        {
            // 2026-12-10 Steve Peng：背景翻譯中原會先設保存旗標，再被框選入口拒絕，導致完成後仍鎖住操作。
            // 沿用既有框選忙碌限制；未能開始框選時不改旗標、不取消已接受的翻譯。
            if (isSelecting)
            {
                SafeStatus("目前翻譯尚未完成，請完成或取消後再新增／重新框選區域");
                DiagnosticLog.Write("saved_region.selection_blocked", new { reframe, reason = "translation_in_progress", sent_to_llm = false });
                return;
            }
            PauseRememberedAuto("玩家重新框選優先");
            var game = RequireSavedGame(); var source = CheckSavedWindow(out var expectedClient);
            if (!reframe && game.Regions.Count >= ProfileStore.MaximumManualRegions) throw new InvalidOperationException("每款遊戲最多32個區域。");
            reframingRegionId = reframe ? RequireSavedRegion().Id : null;
            // 不能在後方遊戲被其他視窗遮住時開始桌面選取；重用既有設定框選的前景確認。
            ProfileSetForegroundWindow(source.Handle);
            if (!WaitForProfileWindowReady(source.Handle) || !source.TryGetClientBounds(out var foregroundClient) || foregroundClient != expectedClient)
                throw new InvalidOperationException("無法切到已綁定遊戲，請確認視窗可操作後重試。");
            WindowCaptureSource.DwmFlush();
            savingNamedRegion = true; preparingLockedRegion = true; StartSelectionOverlay();
        }

        // 功能：保存真正框選的完整面板與相對座標；即使沒有文字，也只保存，不送譯。
        // 圖片只保留每區一份參考圖，重新擷取時絕不從參考圖讀取。
        private void SaveNamedSelection(Bitmap image, Rectangle selected)
        {
            var game = RequireSavedGame(); var source = CheckSavedWindow(out var client);
            if (manualWindowSource?.Handle != source.Handle || manualWindowClient != client || !client.Contains(selected))
                throw new InvalidOperationException("遊戲位置或來源已變更，沒有保存；請在已綁定遊戲內重新框選。");
            Rectangle viewport = ProfileGeometry.ToScreen(game.Viewport, client);
            if (!viewport.Contains(selected)) throw new InvalidOperationException("請將完整選區放在此遊戲的有效擷取範圍內。");
            var draft = ProfileStore.Copy(profileDocument); var target = draft.Profiles.Single(p => p.Id == game.Id);
            var region = reframingRegionId == null ? new TranslationRegion() : target.Regions.Single(r => r.Id == reframingRegionId);
            region.Name = string.IsNullOrWhiteSpace(region.Name) ? "對話" + (target.Regions.Count + 1).ToString("00") : region.Name;
            region.ManualContentType ??= "對話";
            region.Bounds = ProfileGeometry.ToRelative(selected, viewport);
            region.ManualClientWidth = client.Width; region.ManualClientHeight = client.Height;
            region.ManualDpi = WindowCaptureSource.GetDpiForWindow(source.Handle);
            region.ManualSelectionWidth = selected.Width; region.ManualSelectionHeight = selected.Height;
            region.Enabled = true;
            if (reframingRegionId == null && !EditSavedRegionDialog(region)) return;
            if (reframingRegionId == null) target.Regions.Add(region);
            SaveRegionDraft(draft, game.Id, region.Id);
            ClearManualRegionSnapshot("已保存新範圍；按翻譯取得當前內容");
            string file = RegionPreviewFile(game.Id, region.Id); Directory.CreateDirectory(Path.GetDirectoryName(file));
            image.Save(file, ImageFormat.Png);
            ActivateSavedRegion();
            SafeStatus("已保存「" + region.Name + "」，未送API；按「翻譯此區域」取得當前影像");
            DiagnosticLog.Write("saved_region.saved", new { game_id = game.Id, region_id = region.Id, region.Bounds, client = client.Size, region.ManualDpi, reframe = reframingRegionId != null, sent_to_llm = false });
        }
        // 2026-12-06 Steve Peng：提示框與實際擷取共用同一份來源、尺寸及座標核對。
        // 回傳當前桌面座標；不擷取、不派送，尺寸或DPI改變仍要求重新框選。
        private (WindowCaptureSource Source, Rectangle Client, Rectangle Area) ResolveSavedRegion()
        {
            var game = RequireSavedGame(); var region = RequireSavedRegion();
            if (!region.Enabled) throw new InvalidOperationException("此區域已停用；請從「區域管理」啟用，或選擇其他區域。");
            var source = CheckSavedWindow(out var client);
            if (region.ManualClientWidth != client.Width || region.ManualClientHeight != client.Height || region.ManualDpi != WindowCaptureSource.GetDpiForWindow(source.Handle))
                throw new InvalidOperationException("遊戲尺寸或DPI已改變；請在「區域管理」重新框選此區域。");
            var mapped = ProfileGeometry.ToScreen(region.Bounds, ProfileGeometry.ToScreen(game.Viewport, client));
            if (!client.Contains(mapped)) throw new InvalidOperationException("記憶範圍不在目前遊戲內，請重新框選。");
            return (source, client, mapped);
        }
        private void ActivateSavedRegion()
        {
            var region = RequireSavedRegion();
            var (source, client, mapped) = ResolveSavedRegion();
            manualWindowSource = source; manualWindowClient = client;
            manualWindowRegion = new Rectangle(mapped.X - client.X, mapped.Y - client.Y, mapped.Width, mapped.Height);
            manualWindowStarted = boundGameStarted; manualWindowTitle = boundGameWindow.Title;
            namedRegionActive = true; lockCapture.Enabled = true; lockCapture.Checked = true;
            messageCategory.SelectedItem = region.ManualContentType ?? "一般";
            savedRegionStatus.Text = region.Name + "｜已就緒，選取不送API"; UpdateWorkflowActions();
        }

        private SelectedRegionHint selectedRegionHint;
        private void HideSelectedRegionHint(string reason)
        {
            if (selectedRegionHint?.Dismiss(reason) == false && reason == "capture")
                throw new InvalidOperationException("範圍提示尚未能隱藏，本次不擷取；請稍後重試。");
        }
        private void ShowSelectedRegionHint()
        {
            if (!controllerSettings.ShowRegionPreview || !PresentationWindowsEnabled) return;
            // 2026-12-07 Steve Peng：自動提示顯示當幀內框；刷新仍先擷取保存ROI，再同圖核對裁切。
            Rectangle HintArea()
            {
                var (_,client,mapped)=ResolveSavedRegion();
                if(rememberedAuto.Checked && rememberedConfirmedId==SavedRegion.Id && !rememberedConfirmedBounds.IsEmpty)
                {
                    var panel=rememberedConfirmedBounds;panel.Offset(client.Location);
                    if(!mapped.Contains(panel))throw new InvalidOperationException("自動面板已超出保存範圍。");
                    return panel;
                }
                return mapped;
            }
            var area=HintArea();
            var regions = SavedGame.Regions.Where(r => r.Enabled && r.ManualClientWidth > 0).ToArray();
            string id = SavedRegion.Id;
            selectedRegionHint ??= new SelectedRegionHint();
            selectedRegionHint.Display(area, $"{SavedRegion.Name} {Array.FindIndex(regions, r => r.Id == id) + 1}/{regions.Length}",
                Math.Clamp(controllerSettings.PreviewMilliseconds, 500, 5000), () =>
                {
                    if (SavedRegion?.Id != id) throw new InvalidOperationException("region_changed");
                    var foreground = ControllerForegroundSnapshot.Read(boundGameWindow, IsHandleCreated ? Handle : IntPtr.Zero,
                        translationReader is { IsHandleCreated: true, IsDisposed: false } ? translationReader.Handle : IntPtr.Zero);
                    if (!foreground.Allowed) throw new InvalidOperationException("foreground_changed");
                    return HintArea();
                });
        }

        // 2026-12-06 Steve Peng：範圍提示只畫於獨立透明視窗，不修改遊戲；擷取前明確隱藏。
        // 此元件擁有Timer及Font，關閉時一併釋放，不釋放父層字型。
        private sealed class SelectedRegionHint : Form
        {
            private readonly System.Windows.Forms.Timer timer = new() { Interval = 80 };
            private readonly Font labelFont = new("Microsoft JhengHei UI", 10);
            private Func<Rectangle> resolve;
            private long until;
            private Rectangle area;
            private string caption;
            private bool shown;
            private bool hideFailedLogged;
            [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
            private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool IsWindowVisible(IntPtr window);
            internal SelectedRegionHint()
            {
                FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
                AutoScaleMode = AutoScaleMode.None; BackColor = TransparencyKey = Color.Fuchsia;
                StartPosition = FormStartPosition.Manual; DoubleBuffered = true;
                timer.Tick += (_, _) =>
                {
                    if (Environment.TickCount64 >= until) { Dismiss("expired"); return; }
                    try { Place(resolve()); }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception || ex is ArgumentException)
                    { Dismiss("source_invalid"); }
                };
            }
            protected override bool ShowWithoutActivation => true;
            protected override CreateParams CreateParams
            // 沿用RegionOverlayForm：Form.TopMost會在建立Handle時主動啟用，故只設原生WS_EX_TOPMOST。
            { get { var p = base.CreateParams; p.ExStyle |= 0x8 | 0x08000000 | 0x80 | 0x20; return p; } }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x84) { m.Result = new IntPtr(-1); return; }
                if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; }
                base.WndProc(ref m);
            }
            internal void Display(Rectangle mapped, string text, int milliseconds, Func<Rectangle> resolver)
            {
                resolve = resolver; caption = text; until = Environment.TickCount64 + milliseconds;
                var foreground = WindowCaptureSource.GetForegroundWindow();
                var window = Handle;
                var afterCreate = WindowCaptureSource.GetForegroundWindow();
                // 2026-12-06 Steve Peng：實測首次Form.Show仍曾取得前景；以同一次原生定位／顯示明確指定NOACTIVATE。
                // 不透過SetForegroundWindow搶回焦點；此無子控制項視窗由父Form持有及釋放。
                shown = true; Place(mapped, true); Invalidate(); timer.Start();
                DiagnosticLog.Write("region.preview_shown", new { area = mapped, duration_ms = milliseconds, sent_to_llm = false,
                    window = window.ToInt64(), foreground_before = foreground.ToInt64(), foreground_after_create = afterCreate.ToInt64(),
                    foreground_after = WindowCaptureSource.GetForegroundWindow().ToInt64() });
            }
            private void Place(Rectangle mapped, bool display = false)
            {
                area = mapped;
                var bounds = new Rectangle(mapped.X - 2, mapped.Y - 24, mapped.Width + 4, mapped.Height + 26);
                if (Bounds != bounds || display)
                {
                    if (!SetWindowPos(Handle, new IntPtr(-1), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x10u | (shown ? 0x40u : 0u)))
                        throw new System.ComponentModel.Win32Exception();
                    Invalidate();
                }
            }
            internal bool Dismiss(string reason)
            {
                if (!shown) { timer.Stop(); return true; }
                if (IsHandleCreated && (!SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, 0x97) || IsWindowVisible(Handle)))
                {
                    until = 0; timer.Start();
                    if (!hideFailedLogged) DiagnosticLog.Write("region.preview_hide_failed", new { reason, error = System.Runtime.InteropServices.Marshal.GetLastWin32Error() });
                    hideFailedLogged = true; return false;
                }
                timer.Stop(); shown = false; hideFailedLogged = false;
                DiagnosticLog.Write("region.preview_hidden", new { reason });
                return true;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e); using var pen = new Pen(Color.Gold, 2);
                e.Graphics.DrawRectangle(pen, 2, 24, Math.Max(1, area.Width - 1), Math.Max(1, area.Height - 1));
                var size = TextRenderer.MeasureText(caption, labelFont);
                var label = new Rectangle(2, 1, Math.Min(Width - 4, size.Width + 8), 22);
                e.Graphics.FillRectangle(Brushes.Black, label);
                TextRenderer.DrawText(e.Graphics, caption, labelFont, label, Color.Gold, TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
            }
            protected override void Dispose(bool disposing)
            { if (disposing) { timer.Dispose(); labelFont.Dispose(); } base.Dispose(disposing); }
        }
        private void ShowSavedRegionPreview()
        {
            if (SavedGame == null || SavedRegion == null) return;
            string file = RegionPreviewFile(SavedGame.Id, SavedRegion.Id);
            if (File.Exists(file)) { using var image = Image.FromFile(file); SetGameCapture(image, SavedRegion.Name + "｜參考圖，尚未擷取目前內容"); }
        }
        private bool EditSavedRegionDialog(TranslationRegion region)
        {
            using var dialog = CreateProfileDialog("區域名稱與用途（保存不送API）", 164);
            var name = new TextBox { Text = region.Name, MaxLength = 80 };
            var category = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            category.Items.AddRange(MessageCategories); category.SelectedItem = region.ManualContentType ?? "對話";
            AddProfileDialogField(dialog, "區域名稱", name, 14); AddProfileDialogField(dialog, "內容類型", category, 53);
            AddProfileDialogButtons(dialog).Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Any(char.IsControl)) { name.Focus(); return; }
                region.Name = name.Text.Trim(); region.ManualContentType = category.SelectedItem as string ?? "一般";
                dialog.DialogResult = DialogResult.OK;
            };
            return dialog.ShowDialog(this) == DialogResult.OK;
        }
        private void EditSavedRegion()
        {
            var game = RequireSavedGame(); var region = RequireSavedRegion(); var draft = ProfileStore.Copy(profileDocument);
            var edited = draft.Profiles.Single(p => p.Id == game.Id).Regions.Single(r => r.Id == region.Id);
            if (EditSavedRegionDialog(edited))
            {
                SaveRegionDraft(draft, game.Id, region.Id); ShowSavedRegionPreview();
                savedRegionStatus.Text = edited.Name + "｜名稱與用途已保存";
            }
        }
        private void ToggleSavedRegion()
        {
            var game = RequireSavedGame(); var region = RequireSavedRegion(); var draft = ProfileStore.Copy(profileDocument);
            draft.Profiles.Single(p => p.Id == game.Id).Regions.Single(r => r.Id == region.Id).Enabled = !region.Enabled;
            SaveRegionDraft(draft, game.Id, region.Id); ClearManualRegionSnapshot("區域啟用狀態已變更，請重新選取"); ShowSavedRegionPreview();
        }
        private void DeleteSavedRegion()
        {
            var game = RequireSavedGame(); var region = RequireSavedRegion();
            if (MessageBox.Show(this, "刪除區域「" + region.Name + "」？已存歷史譯文不刪除。", "刪除記憶區域", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var draft = ProfileStore.Copy(profileDocument); draft.Profiles.Single(p => p.Id == game.Id).Regions.RemoveAll(r => r.Id == region.Id);
            SaveRegionDraft(draft, game.Id); ClearManualRegionSnapshot("區域已刪除，請選取其他區域");
        }
    }
}
