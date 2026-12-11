using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private TabControl toolPages;
        private ToolTip toolTips;
        private bool loadingModels;
        private readonly Dictionary<string, string> missingSavedModels = new Dictionary<string, string>();
        private readonly TextBox txtApiKey_OpenAI = new TextBox();
        private readonly ComboBox cmbModel_OpenAI = new ComboBox();
        private readonly TextBox txtApiKey_OpenRouter = new TextBox();
        private readonly ComboBox cmbModel_OpenRouter = new ComboBox();
        private HashSet<string> unselectedModelProviders = new HashSet<string>();
        private readonly Label dailyHttpUsage = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
            AccessibleName = "臺灣日期共用HTTP帳本用量" };
        private readonly System.Windows.Forms.Timer dailyHttpUsageTimer = new() { Interval = 3000 };

        private void RefreshDailyHttpUsage()
        {
            var value = Stage2DailyBudget.ReadSnapshot();
            string text = value.Used is int used
                ? $"臺灣 {value.Day}　HTTP {used}／{value.Limit} 次　剩餘 {value.Remaining} 次"
                : $"臺灣 {value.Day}　HTTP UNKNOWN／{value.Limit} 次　帳本尚未能讀取";
            if (dailyHttpUsage.Text != text) dailyHttpUsage.Text = text;
        }

        // 2026-10-04 Steve Peng：原本頁面缺少操作提示，手動與自動設定用途不明。
        // 保留控制項、事件及分頁順序，只補上用途說明並整理欄位與測試訊息位置。
        private void ConfigureToolLayout()
        {
            SuspendLayout();
            if (components == null) components = new System.ComponentModel.Container();
            toolTips = new ToolTip(components);
            Controls.Clear();
            Font = new Font("Microsoft JhengHei UI", 9F);
            BackColor = Color.FromArgb(246, 248, 249);
            ForeColor = Color.FromArgb(38, 46, 51);
            // 2026-12-09 Steve Peng：原960×640預設容器占用較多遊玩空間；只縮容器與空白，所有字級及操作事件沿用。
            ClientSize = new Size(820, 560);
            MinimumSize = new Size(816, 579);

            var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(10) };
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            var header = new Panel { Dock = DockStyle.Fill };
            header.Controls.Add(new Label { Text = "ScreenOCRTranslator", Font = new Font(Font.FontFamily, 15F, FontStyle.Bold),
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft });
            InitializePresentationControls(header);
            shell.Controls.Add(header, 0, 0);
            label3.AutoSize = false;
            label3.Dock = DockStyle.Fill;
            label3.TextAlign = ContentAlignment.MiddleLeft;
            shell.Controls.Add(label3, 0, 1);

            toolPages = new TabControl { Name = "toolPages", Dock = DockStyle.Fill, Padding = new Point(12, 6) };
            var translation = new TabPage("手動框選") { Name = "pageTranslation", BackColor = Color.White, Padding = new Padding(12) };
            var models = new TabPage("LLM 設定") { Name = "pageModels", BackColor = Color.White, Padding = new Padding(12), AutoScroll = true };
            var settings = new TabPage("操作設定") { Name = "pageSettings", BackColor = Color.White, Padding = new Padding(12), AutoScroll = true };
            var history = new TabPage("翻譯紀錄") { Name = "pageHistory", BackColor = Color.White, Padding = new Padding(12) };
            var glossary = new TabPage("詞彙表") { Name = "pageGlossary", BackColor = Color.White, Padding = new Padding(12) };
            toolPages.TabPages.AddRange(new[] { translation, history, models, settings, glossary });
            toolPages.TabPages.Add(BuildProfilesPage());
            ConfigureHistoryPage(history);
            ConfigureGlossaryPage(glossary);
#if PANEL_TEST_BUILD
            // 2026-12-05 Steve Peng：手動與遊戲各自入口；隱藏舊自動頁與低頻工具，保留其資料及程式。
            var automaticPage = toolPages.TabPages.Cast<TabPage>().First(page => page.Name == "pageAutomaticTranslation");
            foreach (var page in new[] { history, automaticPage }) toolPages.TabPages.Remove(page);
            toolPages.TabPages.Remove(models); toolPages.TabPages.Add(models);
            var more = new ContextMenuStrip();
            foreach (var page in new[] { history })
                more.Items.Add(page.Text, null, (_, _) => { if (!toolPages.TabPages.Contains(page)) toolPages.TabPages.Add(page); toolPages.SelectedTab = page; });
            var tools = new Button { Text = "其他工具 ▾", Size = new Size(108, 30), Dock = DockStyle.Right };
            tools.Click += (_, _) => more.Show(tools, new Point(0, tools.Height)); header.Controls.Add(tools);
            Disposed += (_, _) => { more.Dispose(); foreach (var page in new[] { history, glossary, automaticPage }) if (page.Parent == null) page.Dispose(); };
#endif
            shell.Controls.Add(toolPages, 0, 2);

            var resultLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4 };
            resultLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
            resultLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
            resultLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 108));
            resultLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            resultLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            resultLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            btnCapture.Visible = true;
            btnCapture.Text = "框選翻譯";
            btnCapture.Size = new Size(116, 32);
            btnCapture.BackColor = Color.FromArgb(17, 110, 119);
            btnCapture.ForeColor = Color.White;
            btnCapture.FlatStyle = FlatStyle.Flat;
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            btnRepeat.Click += async (s, e) => await RepeatCaptureAsync(true);
            btnRetry.Click += async (s, e) => await RepeatCaptureAsync(false);
            btnCopyTranslation.Click += (s, e) => CopyTranslation(txtTranslation.Text);
            actions.Controls.AddRange(new Control[] { btnCapture, btnRepeat, btnRetry, btnCopyTranslation });
            btnQuotaBoard.Text = "今日使用量";
            btnQuotaBoard.Size = new Size(116, 32);
            btnQuotaBoard.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            actions.Controls.Add(btnQuotaBoard);
            InitializeLockedCapture(actions);
#if PANEL_TEST_BUILD
            // 單次與記憶區域分開：常用按鈕直接顯示，重試／複製／用量及暫存預框集中於更多操作。
            btnCapture.Text = "框選翻譯";
            btnRetry.Visible = false; btnCopyTranslation.Visible = false; btnQuotaBoard.Visible = false; prepareLockedRegion.Visible = false;
            var captureMore = new Button { Text = "更多操作 ▾", Size = new Size(112, 32) };
            var captureMenu = new ContextMenuStrip();
            var retry = captureMenu.Items.Add("重試上一張原圖（不重新擷取）", null, async (_, _) => await RepeatCaptureAsync(false));
            var copy = captureMenu.Items.Add("複製目前譯文", null, (_, _) => CopyTranslation(txtTranslation.Text));
            captureMenu.Items.Add("今日API使用量", null, (_, _) => ShowQuotaBoard());
            var prepare = captureMenu.Items.Add("預先框選暫存區域（不送譯）", null, (_, _) =>
            { if (isSelecting) return; preparingLockedRegion = true; StartSelectionOverlay(); });
            captureMenu.Opening += (_, _) => { retry.Enabled = btnRetry.Enabled; copy.Enabled = btnCopyTranslation.Enabled; prepare.Enabled = !isSelecting; };
            captureMore.Click += (_, _) => captureMenu.Show(captureMore, new Point(0, captureMore.Height));
            actions.Controls.Add(captureMore); Disposed += (_, _) => captureMenu.Dispose();
#endif
            // 2026-12-05 Steve Peng：手動框選恢復工具用途；遊戲設定移至專用頁，翻譯後端共用。
            manualPresentationBar.Parent.Controls.Remove(manualPresentationBar);
            manualPresentationBar.Dock = DockStyle.Fill;
            resultLayout.RowStyles[0].Height = 40;
            resultLayout.Controls.Add(manualPresentationBar, 0, 0);
            resultLayout.SetColumnSpan(manualPresentationBar, 2);
            resultLayout.Controls.Add(actions, 0, 1);
            resultLayout.SetColumnSpan(actions, 2);
            resultLayout.Controls.Add(lblTranslationInfo, 0, 2);
            resultLayout.Controls.Add(new Label { Text = "手動擷取預覽（保持原比例）", Dock = DockStyle.Fill }, 1, 2);
            toolTips.SetToolTip(btnRepeat, "重新擷取上次框選的螢幕位置；畫面內容可不同。位置移動後請重新框選。");
            toolTips.SetToolTip(btnRetry, "重送上一張原始截圖，不擷取目前畫面。");
            txtResult.Dock = DockStyle.Fill;
            txtResult.BackColor = Color.White;
            txtResult.ForeColor = ForeColor;
            txtResult.Font = Font;
            picturePreview.Dock = DockStyle.Fill;
            picturePreview.BackColor = Color.FromArgb(242, 244, 245);
            picturePreview.SizeMode = PictureBoxSizeMode.Zoom;
            var resultPages = new TabControl { Dock = DockStyle.Fill };
            var translatedPage = new TabPage("譯文");
            txtTranslation.Font = Font;
            translatedPage.Controls.Add(txtTranslation);
            resultPages.TabPages.Add(translatedPage);
            resultLayout.Controls.Add(resultPages, 0, 3);
            resultLayout.Controls.Add(picturePreview, 1, 3);
            translation.Controls.Add(resultLayout);
            toolPages.TabPages.Insert(1, BuildGameTranslationPage());
            toolPages.TabPages.Remove(glossary); toolPages.TabPages.Insert(2, glossary);
            var processing = new TabPage("處理紀錄") { Name = "pageProcessingLog", BackColor = Color.White, Padding = new Padding(12) };
            processing.Controls.Add(txtResult); toolPages.TabPages.Add(processing);
            toolPages.SelectedTab = gameTranslationPage;
            toolPages.SelectedIndexChanged += (_, _) =>
            { label3.Text = toolPages.SelectedTab == translation ? "手動框選：選取局部文章，翻譯後回貼原位置；快捷鍵沿用已保存設定。" :
                toolPages.SelectedTab == gameTranslationPage ? "遊戲翻譯：選擇遊戲、綁定視窗，再用記憶區域或控制器翻譯；譯文顯示於外部助手。" : "設定與工具共用同一翻譯後端。"; };

            var providerLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 8 };
            providerLayout.Controls.Add(new Label { Text = "填入至少一家 API key、選擇圖片模型，再按「儲存設定」。只使用已勾選「啟用」的供應商。\r\n「測試翻譯」會送出文字及圖片請求，可能計入用量；各家需分別測試。下方還有其他供應商，可捲動查看。", Dock = DockStyle.Top, Height = 44 }, 0, 0);
            // 2026-12-10 Steve Peng：HTTP以共用日帳為準；Token仍由既有模型用量視窗另列，不另算請求次數。
            var usage = new Panel { Dock = DockStyle.Top, Height = 34 };
            var tokens = new Button { Text = "模型／Token用量", Dock = DockStyle.Right, Width = 138, Height = 28 };
            tokens.Click += (_, _) => ShowQuotaBoard();
            usage.Controls.Add(dailyHttpUsage); usage.Controls.Add(tokens); providerLayout.Controls.Add(usage, 0, 1);
            toolTips.SetToolTip(dailyHttpUsage, "唯讀共用HTTP帳本，包含失敗、逾時及測試；只更新顯示，不會發出API請求。");
            RefreshDailyHttpUsage();
            toolPages.SelectedIndexChanged += (_, _) => { if (toolPages.SelectedTab == models) RefreshDailyHttpUsage(); };
            dailyHttpUsageTimer.Tick += (_, _) => { if (toolPages.SelectedTab == models) RefreshDailyHttpUsage(); };
            dailyHttpUsageTimer.Start();
            Disposed += (_, _) => { dailyHttpUsageTimer.Stop(); dailyHttpUsageTimer.Dispose(); };
            var preference = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, WrapContents = false };
            preference.Controls.Add(new Label { Text = "首選供應商", Width = 100, Height = 28, TextAlign = ContentAlignment.MiddleLeft });
            cmbPreferredProvider.Items.AddRange(SelectableProviders.Select(p => (object)ProviderLabel(p)).ToArray());
            cmbPreferredProvider.SelectedIndex = Array.IndexOf(SelectableProviders, LlmProvider.OpenAI);
            cmbPreferredProvider.Width = 240;
            preference.Controls.Add(cmbPreferredProvider);
            cmbPreferredProvider.SelectedIndexChanged += (s, e) =>
            {
                if (cmbPreferredProvider.SelectedIndex < 0) return;
                var preferred = PreferredProvider;
                providerOrder.Remove(preferred); providerOrder.Insert(0, preferred);
                RefreshProviderInputOrder();
            };
            toolTips.SetToolTip(cmbPreferredProvider, "首選就是第 1 順位；更換首選會將它移至第一，其餘順序保持。失敗時依完整順位切換。");
            var orderButton = new Button { Text = "調整使用順序", Width = 132, Height = 28, AccessibleName = "調整供應商使用順序" };
            orderButton.Click += (s, e) => { using var dialog = CreateProviderOrderDialog(); dialog.ShowDialog(this); };
            preference.Controls.Add(orderButton);
            var modelManagement = new CheckBox { Text = "顯示模型管理", AutoSize = true, Margin = new Padding(8, 7, 0, 0) };
            preference.Controls.Add(modelManagement);
            providerLayout.Controls.Add(preference, 0, 2);
            AddProviderControls(providerLayout, 3, "Gemini", LlmProvider.Gemini, txtApiKey, cmbModel, linkLabel1);
            AddProviderControls(providerLayout, 4, "Mistral Vision", LlmProvider.MistralPixtral, txtApiKey_MistralPixtral, cmbModel_MistralPixtral, linkLabel_MistralPixtral);
            AddProviderControls(providerLayout, 5, "Groq Vision", LlmProvider.GroqLlama4, txtApiKey_Llama4, cmbModel_Llama4, linkLabel_Llama4);
            var ollamaLink = new LinkLabel();
            AddProviderControls(providerLayout, 6, "Ollama Cloud", LlmProvider.OllamaCloud, txtApiKey_OllamaCloud, cmbModel_OllamaCloud, ollamaLink);
            ollamaLink.Links.Add(0, ollamaLink.Text.Length, OllamaCloudClient.ApiKeyUrl);
            ollamaLink.LinkClicked += linkLabel1_LinkClicked;
            var openAiLink = new LinkLabel();
            AddProviderControls(providerLayout, 7, "OpenAI", LlmProvider.OpenAI, txtApiKey_OpenAI, cmbModel_OpenAI, openAiLink);
            openAiLink.Links.Add(0, openAiLink.Text.Length, "https://platform.openai.com/api-keys");
            openAiLink.LinkClicked += linkLabel1_LinkClicked;
            // 2026-11-15 Steve Peng：保留選模型、測試和保存，讓低頻的清單維護預設收起。
            void ShowModelManagement()
            {
                foreach (var area in providerLayout.Controls.OfType<TableLayoutPanel>())
                    SetOptionRows(area, 3, 3, 32, modelManagement.Checked, 128);
            }
            ShowModelManagement();
            modelManagement.CheckedChanged += (_, _) => ShowModelManagement();
            models.Controls.Add(providerLayout);
            RefreshProviderInputOrder();

            var operation = new TableLayoutPanel { Dock = DockStyle.Top, Height = 360, ColumnCount = 3, RowCount = 13 };
            operation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
            operation.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            operation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            cmbTargetLanguage.Items.AddRange(TargetLanguages.Select(x => (object)x.DisplayName).ToArray());
            cmbTargetLanguage.SelectedIndex = 0;
            AddSettingRow(operation, 0, "翻譯目標語言", cmbTargetLanguage, "手動與自動翻譯共用；變更後按「儲存設定」。");
            AddSettingRow(operation, 1, "手動框選鍵盤", cmbActivationKeyboardKey, "按住此鍵，再按下方設定的滑鼠鍵，啟動框選。");
            AddSettingRow(operation, 2, "搭配滑鼠鍵", cmbActivationMouseButton, "Left＝左鍵；Middle＝中鍵；XButton1／2＝側鍵。");
            cmbRepeatKeyboardKey.Items.AddRange(ActivationKeyboardKeys.Select(x => (object)GetKeyDisplayName(x)).ToArray());
            cmbRepeatKeyboardKey.SelectedIndex = Array.IndexOf(ActivationKeyboardKeys, Keys.F8);
            cmbRepeatKeyboardKey.SelectedIndexChanged += (s, e) =>
            {
                if (cmbRepeatKeyboardKey.SelectedIndex >= 0) repeatKeyboardKey = ActivationKeyboardKeys[cmbRepeatKeyboardKey.SelectedIndex];
                UpdateActivationHint();
            };
            AddSettingRow(operation, 3, "再翻譯鍵盤", cmbRepeatKeyboardKey, "搭配同一滑鼠鍵，重新擷取上次位置；不可與框選鍵相同。");
            AddSettingRow(operation, 4, "譯文顯示秒數", numOverlaySeconds, "以下顯示設定只用於手動浮動譯文。");
            AddSettingRow(operation, 5, "浮動譯文", chkOverlayPinned, "勾選後不會自動消失；在譯文上按右鍵可關閉。");
            chkOverlayPinned.CheckedChanged += (s, e) => numOverlaySeconds.Enabled = !chkOverlayPinned.Checked;
            AddSettingRow(operation, 6, "log 檔案紀錄", chkDiagnosticLogging, "切換後立即生效；按「儲存設定」後，下次啟動沿用。");
            chkDiagnosticLogging.CheckedChanged += (_, _) =>
            {
                DiagnosticLog.Current.Enabled = chkDiagnosticLogging.Checked;
                try { Properties.Settings.Default.EnableDiagnosticLog = chkDiagnosticLogging.Checked; Properties.Settings.Default.Save(); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is System.Configuration.ConfigurationErrorsException)
                { SafeStatus("Log開關本次已生效，但設定未保存：" + ex.GetType().Name); }
            };
            var advancedAppearance = new CheckBox { Text = "顯示進階外觀" };
            AddSettingRow(operation, 7, "", advancedAppearance, "需要微調手動浮窗時展開。");
            AddSettingRow(operation, 8, "最大字級（pt）", numOverlayMaxFont, "文字會依框選大小縮小，這裡設定字級上限。");
            AddSettingRow(operation, 9, "最小字高（pt）", numOverlayMinFont, "在最大字級內盡量放大；此值不可大於最大字級。放不下時，完整譯文仍可在主視窗查看。");
            AddSettingRow(operation, 10, "不透明度（%）", numOverlayOpacity, "100 為完全不透明。");
            var colors = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            btnOverlayTextColor.AccessibleName = "文字顏色";
            btnOverlayBackgroundColor.AccessibleName = "背景顏色";
            toolTips.SetToolTip(btnOverlayTextColor, "文字顏色");
            toolTips.SetToolTip(btnOverlayBackgroundColor, "背景顏色");
            btnOverlayTextColor.Click += (s, e) => ChooseOverlayColor(btnOverlayTextColor);
            btnOverlayBackgroundColor.Click += (s, e) => ChooseOverlayColor(btnOverlayBackgroundColor);
            colors.Controls.AddRange(new Control[] { new Label { Text = "字", Width = 20, Height = 28, TextAlign = ContentAlignment.MiddleLeft }, btnOverlayTextColor,
                new Label { Text = "底", Width = 20, Height = 28, TextAlign = ContentAlignment.MiddleLeft }, btnOverlayBackgroundColor });
            AddSettingRow(operation, 11, "文字 / 背景顏色", colors, "點色塊選色；自動譯文請到各區域的「改名／顯示設定」。");
            var save = new Button { Text = "儲存設定", Size = new Size(116, 32) };
            save.Click += (s, e) => SaveSettingsFromUi();
            operation.Controls.Add(save, 1, 12);
            foreach (Control control in operation.Controls) if (operation.GetRow(control) == 6) control.Visible = false;
            operation.RowStyles[6].Height = 0; chkDiagnosticLogging.Visible = true;
            SetOptionRows(operation, 8, 11, 40, false, 320);
            advancedAppearance.CheckedChanged += (_, _) => SetOptionRows(operation, 8, 11, 40, advancedAppearance.Checked, 320);
            var settingsLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 3 };
            settingsLayout.Controls.Add(new Label { Text = "控制器：切換區域不送譯，翻譯鍵才擷取新影像。\r\n鍵盤快捷鍵沿用已保存設定；只有送出新請求才使用API。", Dock = DockStyle.Top, Height = 38 }, 0, 0);
            settingsLayout.Controls.Add(BuildControllerSettings(), 0, 1);
            settingsLayout.Controls.Add(operation, 0, 2);
            settings.Controls.Add(settingsLayout);
            processing.Controls.Add(BuildLogTools());

            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
            lblStatus.Visible = true;
            lblStatus.Dock = DockStyle.Fill;
            lblStatus.Text = "就緒";
            lblStatus.ForeColor = Color.FromArgb(66, 77, 83);
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblStatus.AutoEllipsis = true;
            lblTokens.AutoSize = false;
            lblTokens.Dock = DockStyle.Fill;
            lblTokens.TextAlign = ContentAlignment.MiddleRight;
            footer.Controls.Add(lblStatus, 0, 0);
            footer.Controls.Add(lblTokens, 1, 0);
            btnCancelRequest.Click += (s, e) => CancelCurrentOperation();
            footer.Controls.Add(btnCancelRequest, 2, 0);
            shell.Controls.Add(footer, 0, 3);
            Controls.Add(shell);
            ResumeLayout(true);
        }

        // 2026-11-15 Steve Peng：只切換控制項與列高，載入、保存及執行時仍使用原控制項中的值。
        private static void SetOptionRows(TableLayoutPanel table, int first, int last, int rowHeight, bool expanded, int compactHeight)
        {
            table.SuspendLayout();
            foreach (Control control in table.Controls)
            {
                int row = table.GetRow(control);
                if (row >= first && row <= last) control.Visible = expanded;
            }
            for (int row = first; row <= last; row++)
                table.RowStyles[row].Height = expanded ? rowHeight : 0;
            table.Height = compactHeight + (expanded ? (last - first + 1) * rowHeight : 0);
            table.ResumeLayout(true);
        }

        private void AddSettingRow(TableLayoutPanel table, int row, string label, Control input, string explanation)
        {
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            table.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
            input.Size = new Size(200, 28);
            input.TabStop = true;
            table.Controls.Add(input, 1, row);
            table.Controls.Add(new Label { Text = explanation, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 2, row);
        }

        private void AddProviderControls(TableLayoutPanel table, int row, string title, LlmProvider provider, TextBox key, ComboBox model, LinkLabel link)
        {
            var area = new TableLayoutPanel { Dock = DockStyle.Top, Height = 160, ColumnCount = 5, RowCount = 5, Margin = new Padding(0, 0, 0, 8), Tag = provider };
            area.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
            area.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            area.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
            area.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
            area.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
            for (int i = 0; i < 4; i++) area.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            area.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            var heading = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            heading.Controls.Add(new Label { Text = title, Font = new Font(Font, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, 7, 12, 0) });
            var enabled = new CheckBox { Text = "啟用", AutoSize = true, Checked = true, Margin = new Padding(0, 5, 0, 0), AccessibleName = title + " 啟用" };
            providerEnabled.Add(provider, enabled);
            heading.Controls.Add(enabled);
            area.Controls.Add(heading, 0, 0);
            area.SetColumnSpan(area.GetControlFromPosition(0, 0), 2);
            link.Dock = DockStyle.Fill;
            link.AutoSize = false;
            link.Font = Font;
            link.Text = "取得 API key";
            link.TextAlign = ContentAlignment.MiddleRight;
            area.Controls.Add(link, 2, 0);
            area.SetColumnSpan(link, 3);
            area.Controls.Add(new Label { Text = "API key", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 1);
            key.UseSystemPasswordChar = true;
            key.Dock = DockStyle.Fill;
            key.TabStop = true;
            area.Controls.Add(key, 1, 1);
            area.SetColumnSpan(key, 3);
            var save = new Button { Text = "儲存設定", Dock = DockStyle.Fill };
            toolTips.SetToolTip(save, "保存所有供應商、操作設定及詞彙表，不會送出翻譯請求。");
            save.Click += (s, e) => SaveSettingsFromUi();
            area.Controls.Add(save, 4, 1);
            area.Controls.Add(new Label { Text = "使用模型", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 2);
            model.DropDownStyle = ComboBoxStyle.DropDownList;
            model.Dock = DockStyle.Fill;
            model.TabStop = true;
            var status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            model.SelectedIndexChanged += (s, e) =>
            {
                status.Text = "";
                toolTips.SetToolTip(status, "");
                if (provider == LlmProvider.OllamaCloud) ShowOllamaModelHint(status);
                else
                {
                    if (!loadingModels && model.SelectedIndex >= 0) unselectedModelProviders.Remove(provider.ToString());
                    if (model.SelectedIndex >= 0) missingSavedModels.Remove(provider.ToString());
                    status.Text = ModelHint(provider, model);
                    toolTips.SetToolTip(status, status.Text);
                }
                if (!loadingModels) lblStatus.Text = "模型設定尚未儲存";
            };
            key.TextChanged += (s, e) =>
            {
                status.Text = "";
                toolTips.SetToolTip(status, "");
                if (!loadingModels) lblStatus.Text = "API key 尚未儲存";
            };
            area.Controls.Add(model, 1, 2);
            area.SetColumnSpan(model, 3);
            var test = new Button { Text = "測試翻譯", Dock = DockStyle.Fill };
            test.Click += async (s, e) =>
            {
                if (isSelecting) { SetTestStatus(status, "請先完成或取消目前操作"); return; }
                area.Enabled = false;
                try { await TestProviderAsync(provider, model, key, status); }
                finally { area.Enabled = true; }
            };
            area.Controls.Add(test, 4, 2);
            area.Controls.Add(new Label { Text = "新增模型", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 3);
            var input = new TextBox { Dock = DockStyle.Fill, MaxLength = 160, PlaceholderText = "輸入支援圖片的模型 ID", AccessibleName = title + " 新增模型名稱" };
            area.Controls.Add(input, 1, 3);
            var add = new Button { Text = "新增", Dock = DockStyle.Fill, AccessibleName = title + " 新增模型" };
            var remove = new Button { Text = "移除", Dock = DockStyle.Fill, AccessibleName = title + " 刪除選定模型" };
            toolTips.SetToolTip(add, "新增模型");
            toolTips.SetToolTip(remove, "從清單移除目前選定模型；不會刪除 API key，變更會立即保存。");
            add.Click += (s, e) =>
            {
                if (provider == LlmProvider.OllamaCloud) { SaveOllamaModel(input, status); return; }
                string name = input.Text.Trim();
                if (!IsValidModelName(name)) { status.Text = "模型名稱格式不正確"; return; }
                if (model.Items.Cast<string>().Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase)))
                { status.Text = "模型名稱已存在"; return; }
                model.Items.Add(name);
                model.SelectedItem = name;
                input.Clear();
                SaveSettingsFromUi();
            };
            remove.Click += (s, e) =>
            {
                if (provider == LlmProvider.OllamaCloud) { RemoveOllamaModel(status); return; }
                int index = model.SelectedIndex;
                if (index < 0) return;
                model.Items.RemoveAt(index);
                missingSavedModels.Remove(provider.ToString());
                unselectedModelProviders.Add(provider.ToString());
                model.SelectedIndex = -1;
                SaveSettingsFromUi();
            };
            area.Controls.Add(add, 2, 3);
            area.Controls.Add(remove, 3, 3);
            if (provider == LlmProvider.OpenAI)
            {
                var query = new Button { Text = "查詢帳號模型", Dock = DockStyle.Fill };
                toolTips.SetToolTip(query, "只查詢此 API key 可見的模型 ID；不送圖片或翻譯請求。");
                query.Click += async (_, _) =>
                {
                    query.Enabled = false;
                    try { await QueryOpenAiModelsAsync(key, input, status); }
                    finally { if (!query.IsDisposed) query.Enabled = true; }
                };
                area.Controls.Add(query, 4, 3);
            }
            area.Controls.Add(status, 0, 4);
            area.SetColumnSpan(status, 5);
            if (provider == LlmProvider.OllamaCloud) ConfigureOllamaModelControls(area, input, status);
            table.Controls.Add(area, 0, row);
        }

        private async Task QueryOpenAiModelsAsync(TextBox key, TextBox input, Label status)
        {
            string requestedKey = key.Text.Trim();
            if (requestedKey.Length == 0)
            {
                SetTestStatus(status, "請輸入 OpenAI API key。");
                key.Focus();
                return;
            }
            SetTestStatus(status, "正在查詢 OpenAI 帳號模型…");
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            var client = new OpenAiCompatibleClient(OpenAiCompatibleClient.OpenAiApiBaseUrl, requestedKey, "", "OpenAI");
            var result = await client.FetchOpenAiModelsAsync(timeout.Token);
            if (IsDisposed || Disposing || key.Text.Trim() != requestedKey) return;
            if (result.Error != null || result.Ids.Length == 0)
            {
                SetTestStatus(status, result.Error ?? "此 API key 未回報可見模型。");
                return;
            }
            SetTestStatus(status, "OpenAI 回報 " + result.Ids.Length + " 個模型 ID。");
            using var dialog = new Form { Text = "OpenAI 帳號模型", ClientSize = new Size(535, 360),
                StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
                FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false };
            using var help = new Label { Text = "清單顯示此金鑰可見的模型 ID。圖片翻譯需要支援圖片輸入與 Chat Completions。",
                Bounds = new Rectangle(12, 12, 511, 42) };
            using var models = new ListBox { Bounds = new Rectangle(12, 58, 511, 250),
                AccessibleName = "OpenAI 帳號可見模型 ID", HorizontalScrollbar = true };
            models.Items.AddRange(result.Ids);
            using var use = new Button { Text = "填入新增模型", Bounds = new Rectangle(306, 319, 112, 29),
                DialogResult = DialogResult.OK, Enabled = false };
            using var cancel = new Button { Text = "關閉", Bounds = new Rectangle(430, 319, 93, 29), DialogResult = DialogResult.Cancel };
            models.SelectedIndexChanged += (_, _) => use.Enabled = models.SelectedIndex >= 0;
            dialog.Controls.AddRange(new Control[] { help, models, use, cancel });
            dialog.AcceptButton = use;
            dialog.CancelButton = cancel;
            if (dialog.ShowDialog(this) == DialogResult.OK && models.SelectedItem is string id)
            {
                input.Text = id;
                input.Focus();
            }
        }

        private void SaveSettingsFromUi()
        {
            try { SaveToolSettings(); SafeStatus("設定已儲存"); }
            catch (ArgumentException ex) { SafeStatus(ex.Message); }
            catch (Exception ex) { SafeStatus("儲存失敗：" + ex.GetType().Name); }
        }

        private static bool IsValidModelName(string model)
        {
            return model != null && model.Length <= 160 && Regex.IsMatch(model, @"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*\z");
        }

        private static Dictionary<string, List<string>> ReadModelCatalog(string json)
        {
            return ProviderModels.ReadCatalog(json);
        }

        private void LoadModelOptions()
        {
            Dictionary<string, List<string>> catalog;
            try
            {
                catalog = ReadModelCatalog(Properties.Settings.Default.ModelCatalogJson);
                unselectedModelProviders = ProviderModels.ReadUnselected(Properties.Settings.Default.ModelCatalogJson);
            }
            catch (JsonException) { catalog = ReadModelCatalog(""); unselectedModelProviders.Clear(); lblStatus.Text = "模型清單無法讀取，已載入預設值"; }
            loadingModels = true;
            missingSavedModels.Clear();
            foreach (var pair in ModelControls())
            {
                pair.Value.Items.Clear();
                pair.Value.Items.AddRange(catalog[pair.Key].Cast<object>().ToArray());
                string selected = pair.Key switch
                {
                    "Gemini" => NormalizeGeminiModel(Properties.Settings.Default.ModelName),
                    "MistralPixtral" => NormalizeMistralVisionModel(Properties.Settings.Default.ModelName_MistralPixtral),
                    "GroqLlama4" => Properties.Settings.Default.ModelName_Llama4,
                    nameof(LlmProvider.OpenAI) => Properties.Settings.Default.ModelName_OpenAI,
                    _ => Properties.Settings.Default.ModelName_OpenRouter
                };
                pair.Value.SelectedIndex = unselectedModelProviders.Contains(pair.Key) ? -1 :
                    string.IsNullOrEmpty(selected) ? (pair.Value.Items.Count == 0 ? -1 : 0) : pair.Value.Items.IndexOf(selected);
                if (!string.IsNullOrEmpty(selected) && pair.Value.SelectedIndex < 0)
                { unselectedModelProviders.Add(pair.Key); missingSavedModels[pair.Key] = selected; }
            }
            loadingModels = false;
            LoadOllamaModels();
            RefreshModelHints();
        }

        // 2026-10-05 Steve Peng：載入 key 或空模型會清掉原狀態文字；載入完成後顯示目前模型資訊。
        // 不改選中 ID、測試流程或 layout；自訂模型與帳號存取權仍需實際測試確認。
        private void RefreshModelHints()
        {
            foreach (var pair in ModelControls())
            {
                if (pair.Value.Parent is not TableLayoutPanel layout) continue;
                var status = (Label)layout.GetControlFromPosition(0, 4);
                status.Text = ModelHint(Enum.Parse<LlmProvider>(pair.Key), pair.Value);
                toolTips.SetToolTip(status, status.Text);
            }
            ShowOllamaModelHint((Label)((TableLayoutPanel)cmbModel_OllamaCloud.Parent).GetControlFromPosition(0, 4));
        }

        // 已保存但不在清單的 ID 只供狀態及再次保存使用，不送出翻譯；使用者明確選擇/移除時才清除。
        private string ModelHint(LlmProvider provider, ComboBox model) => model.SelectedIndex < 0 && missingSavedModels.TryGetValue(provider.ToString(), out var saved) ?
            "已儲存模型 " + saved + " 不在目前清單；請加入此 ID 或另選模型後儲存設定。" : ProviderModels.Hint(provider, model.SelectedItem?.ToString());

        private string SelectedModelForSave(LlmProvider provider, ComboBox model) => model.SelectedItem?.ToString() ??
            (missingSavedModels.TryGetValue(provider.ToString(), out var saved) ? saved : "");

        private Dictionary<string, ComboBox> ModelControls() => new Dictionary<string, ComboBox>
        {
            [nameof(LlmProvider.Gemini)] = cmbModel,
            [nameof(LlmProvider.MistralPixtral)] = cmbModel_MistralPixtral,
            [nameof(LlmProvider.GroqLlama4)] = cmbModel_Llama4,
            [nameof(LlmProvider.OpenRouter)] = cmbModel_OpenRouter,
            [nameof(LlmProvider.OpenAI)] = cmbModel_OpenAI
        };

        private string SerializeModelOptions() => ProviderModels.Serialize(
            ModelControls().ToDictionary(x => x.Key, x => x.Value.Items.Cast<string>().ToList()), unselectedModelProviders);

        private async Task TestProviderAsync(LlmProvider provider, ComboBox model, TextBox key, Label status)
        {
            if (isSelecting) { DiagnosticLog.Write("provider_test.not_sent", new { reason = "busy", provider = provider.ToString() }); status.Text = "請先完成或取消目前操作"; return; }
            if (string.IsNullOrWhiteSpace(key.Text)) { DiagnosticLog.Write("provider_test.not_sent", new { reason = "missing_key", provider = provider.ToString() }); status.Text = "請輸入 API key"; key.Focus(); return; }
            if (model.SelectedItem == null) { DiagnosticLog.Write("provider_test.not_sent", new { reason = "missing_model", provider = provider.ToString() }); status.Text = "請新增模型"; return; }
            var credential = provider == LlmProvider.OllamaCloud ? BuildOllamaCredential(true) : BuildAvailableCredentials().First(x => x.Provider == provider);
            string operation = Guid.NewGuid().ToString("N");
            DiagnosticLog.RegisterSecrets(new[] { credential.ApiKey });
            DiagnosticLog.Write("provider_test.start", new { provider = provider.ToString(), model = credential.Model }, operation);
            status.Text = "測試中...";
            isSelecting = true;
            PauseAutomaticTranslation("已切換模型測試");
            requestCancellation = new System.Threading.CancellationTokenSource();
            var token = requestCancellation.Token;
            UpdateWorkflowActions();
            try
            {
                await automaticTask;
                var gemini = new GeminiClient(credential.ApiKey, credential.Model);
                var compatible = new OpenAiCompatibleClient(credential.BaseUrl, credential.ApiKey, credential.Model, credential.DisplayName);
                var ollama = provider == LlmProvider.OllamaCloud ? new OllamaCloudClient(credential.ApiKey, credential.Model) : null;
                var text = provider == LlmProvider.Gemini
                    ? await gemini.TranslateTextEx("Translate Hello world into Traditional Chinese. Output only the translation.", token, operation)
                    : provider == LlmProvider.OllamaCloud ? await ollama.TranslateTextEx("Translate Hello world into Traditional Chinese. Output only the translation.", token, operation)
                    : await compatible.TranslateTextEx("Translate Hello world into Traditional Chinese. Output only the translation.", token, operation);
                DiagnosticLog.Write("provider_test.result", new { provider = provider.ToString(), kind = "text", success = IsSuccessfulTest(text), http_status = text?.HttpStatus ?? 0 }, operation);
                if (!IsSuccessfulTest(text))
                {
                    SetTestStatus(status, !string.IsNullOrWhiteSpace(text?.Error) ? "文字失敗：" + text.Error : "文字內容未通過");
                    return;
                }
                using (var image = new Bitmap(320, 90))
                using (var graphics = Graphics.FromImage(image))
                using (var font = new Font("Arial", 28F))
                {
                    graphics.Clear(Color.White);
                    graphics.DrawString("Hello world", font, Brushes.Black, 8, 16);
                    var vision = provider == LlmProvider.Gemini
                        ? await gemini.SendImageForOCRAndTranslateEx(image, token, diagnosticOperation: operation)
                        : provider == LlmProvider.OllamaCloud ? await ollama.SendImageForOCRAndTranslateEx(image, token, diagnosticOperation: operation)
                        : await compatible.SendImageForOCRAndTranslateEx(image, token, diagnosticOperation: operation);
                    DiagnosticLog.Write("provider_test.result", new { provider = provider.ToString(), kind = "image", success = IsSuccessfulTest(vision), http_status = vision?.HttpStatus ?? 0 }, operation);
                    SetTestStatus(status, IsSuccessfulTest(vision) ? "文字 / 圖像通過" :
                        !string.IsNullOrWhiteSpace(vision?.Error) ? "圖像失敗：" + vision.Error : "圖像內容未通過");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { DiagnosticLog.Write("provider_test.cancelled", null, operation); SetTestStatus(status, "已取消測試"); }
            catch (Exception ex) { DiagnosticLog.Write("provider_test.failed", new { exception_type = ex.GetType().Name }, operation); SetTestStatus(status, "測試失敗：" + ex.GetType().Name); }
            finally
            {
                requestCancellation.Dispose();
                requestCancellation = null;
                isSelecting = false;
                UpdateWorkflowActions();
            }
        }

        private void SetTestStatus(Label status, string text)
        {
            status.Text = text;
            toolTips.SetToolTip(status, text);
            lblStatus.Text = text;
        }

        private static bool IsSuccessfulTest(GeminiClient.GeminiResult result) => result != null &&
            result.HttpStatus == 200 && string.IsNullOrWhiteSpace(result.Error) &&
            result.Text?.Contains("世界") == true && result.Text.IndexOf("Hello", StringComparison.OrdinalIgnoreCase) < 0;
    }
}
