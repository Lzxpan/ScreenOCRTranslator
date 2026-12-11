using Gma.System.MouseKeyHook;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using CancellationToken = System.Threading.CancellationToken;
using CancellationTokenSource = System.Threading.CancellationTokenSource;
using System.Threading.Tasks;
using System.Web;
using System.Windows.Forms;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    public partial class Form1 : Form
    {
        private IKeyboardMouseEvents globalHook;
        private Keys _activationKeyboardKey = Keys.Q;
        private MouseButtons _activationMouseButton = MouseButtons.Left;
        private bool isSelecting = false;
        private Rectangle lastCapturedRegion;
        private Form _overlay;
        private CursorHintForm _cursorHint;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private bool _allowExit = false;
        private DailyQuotaTracker _quotaTracker;
        private QuotaBoardForm _quotaBoard;
        private const string GeminiDefaultModel = "gemini-3.1-flash-lite";
        private const string MistralVisionDefaultModel = "ministral-8b-2512";
        private readonly ApiKeyStore apiKeyStore = new ApiKeyStore();
        private readonly ApiKeyStore openAiKeyStore;
        private readonly bool useExistingOpenAiForDialogueTrial;
        private readonly GraphicTemplateStore LocalGraphicTemplateStore = new GraphicTemplateStore();
        private bool apiKeysLoaded;

        public Form1() : this(null) { }

        // 2026-10-30 Steve Peng：實機驗證需使用資料副本；只改明確診斷啟動的儲存位置，實際 UI／翻譯路徑不變。
        internal Form1(string diagnosticDataRoot)
        {
            useExistingOpenAiForDialogueTrial = diagnosticDataRoot != null && DialogueTrialTranslation.Enabled;
#if PANEL_TEST_BUILD
            useExistingOpenAiForDialogueTrial = false;
#endif
            if (diagnosticDataRoot != null)
            {
                profileStore = new ProfileStore(Path.Combine(diagnosticDataRoot,"profiles.json"));
                apiKeyStore = new ApiKeyStore(Path.Combine(diagnosticDataRoot,"api-keys.dat"), diagnosticDataRoot);
                ProfilePreviewRoot = Path.Combine(diagnosticDataRoot,"translation-cache");
                LocalGraphicTemplateStore = new GraphicTemplateStore(Path.Combine(diagnosticDataRoot,"GraphicTemplates"));
            }
            if (TestServiceSettings.Root != null) apiKeyStore = new ApiKeyStore(Path.Combine(TestServiceSettings.Root, "api-keys.dat"), TestServiceSettings.Root);
            openAiKeyStore = apiKeyStore.OpenAiStore();
            InitializeComponent();
            var productAssembly = typeof(Form1).Assembly;
            var version = productAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? productAssembly.GetName().Version?.ToString();
            Text = $"ScreenOCRTranslator {version}";
            ConfigureToolLayout();
            if(diagnosticDataRoot!=null)Text += "（隔離實測）";
        }

        private static readonly Keys[] ActivationKeyboardKeys = new Keys[]
        {
            Keys.A, Keys.B, Keys.C, Keys.D, Keys.E, Keys.F, Keys.G, Keys.H, Keys.I, Keys.J, Keys.K, Keys.L, Keys.M,
            Keys.N, Keys.O, Keys.P, Keys.Q, Keys.R, Keys.S, Keys.T, Keys.U, Keys.V, Keys.W, Keys.X, Keys.Y, Keys.Z,
            Keys.D0, Keys.D1, Keys.D2, Keys.D3, Keys.D4, Keys.D5, Keys.D6, Keys.D7, Keys.D8, Keys.D9,
            Keys.F1, Keys.F2, Keys.F3, Keys.F4, Keys.F5, Keys.F6, Keys.F7, Keys.F8, Keys.F9, Keys.F10, Keys.F11, Keys.F12,
            Keys.Space, Keys.Tab, Keys.CapsLock, Keys.ControlKey, Keys.Menu, Keys.ShiftKey
        };

        private static readonly MouseButtons[] ActivationMouseButtons = new MouseButtons[]
        {
            MouseButtons.Left,
            MouseButtons.Middle,
            MouseButtons.XButton1,
            MouseButtons.XButton2
        };

        private void Form1_Load(object sender, EventArgs e)
        {
            // 2026-10-01 Steve Peng: 版號升級時沿用同一路徑下的上一版使用者設定。
            // 由 .NET Settings provider 搬移既有值，不重設 API key 或操作設定。
            if (Properties.Settings.Default.UpgradeRequired)
            {
                Properties.Settings.Default.Upgrade();
                Properties.Settings.Default.UpgradeRequired = false;
                Properties.Settings.Default.Save();
            }
            InitializeActivationKeyOptions();
            LoadModelOptions();
            loadingModels = true;

            // 2026-10-15 Steve Peng：金鑰改從固定的加密檔載入，模型仍使用原設定路徑。
            LoadApiKeys();
            LoadOpenAiKey();
            string savedModel = NormalizeGeminiModel(Properties.Settings.Default.ModelName);
            if (!string.IsNullOrEmpty(savedModel) && !unselectedModelProviders.Contains(nameof(LlmProvider.Gemini)))
            {
                int index = cmbModel.Items.IndexOf(savedModel);
                if (index >= 0)
                    cmbModel.SelectedIndex = index;
            }

            string savedMistralPixtralModel = NormalizeMistralVisionModel(Properties.Settings.Default.ModelName_MistralPixtral);
            if (!string.IsNullOrEmpty(savedMistralPixtralModel) && !unselectedModelProviders.Contains(nameof(LlmProvider.MistralPixtral)))
            {
                int index = cmbModel_MistralPixtral.Items.IndexOf(savedMistralPixtralModel);
                if (index >= 0)
                    cmbModel_MistralPixtral.SelectedIndex = index;
            }

            string savedLlama4Model = Properties.Settings.Default.ModelName_Llama4;
            if (!string.IsNullOrEmpty(savedLlama4Model) && !unselectedModelProviders.Contains(nameof(LlmProvider.GroqLlama4)))
            {
                int index = cmbModel_Llama4.Items.IndexOf(savedLlama4Model);
                if (index >= 0)
                    cmbModel_Llama4.SelectedIndex = index;
            }

            int openRouterIndex = cmbModel_OpenRouter.Items.IndexOf(Properties.Settings.Default.ModelName_OpenRouter);
            if (openRouterIndex >= 0 && !unselectedModelProviders.Contains(nameof(LlmProvider.OpenRouter))) cmbModel_OpenRouter.SelectedIndex = openRouterIndex;
            SelectOllamaModel(Properties.Settings.Default.ModelName_OllamaCloud);

            numOverlaySeconds.Value = Math.Max(numOverlaySeconds.Minimum,
                Math.Min(numOverlaySeconds.Maximum, Properties.Settings.Default.OverlaySeconds));
            LoadActivationKeySettings();
            LoadWorkflowSettings();
            RefreshModelHints();
            loadingModels = false;

            globalHook = Hook.GlobalEvents();
            globalHook.MouseDownExt += GlobalHook_MouseDownExt;
            globalHook.KeyDown += GlobalHook_KeyDown;
            linkLabel1.Links.Clear();
            linkLabel1.Links.Add(0, linkLabel1.Text.Length, "https://aistudio.google.com/api-keys"); // LinkData 存網址
            linkLabel_MistralPixtral.Links.Clear();
            linkLabel_MistralPixtral.Links.Add(0, linkLabel_MistralPixtral.Text.Length, "https://console.mistral.ai/api-keys/");
            linkLabel_Llama4.Links.Clear();
            linkLabel_Llama4.Links.Add(0, linkLabel_Llama4.Text.Length, "https://console.groq.com/keys");

            InitializeTrayIcon();

            _quotaTracker = DailyQuotaTracker.LoadOrCreate(Path.Combine(
#if PANEL_TEST_BUILD
                Path.GetDirectoryName(profileStore.FilePath),
#else
                Application.StartupPath,
#endif
                "usage_daily.json"));
            _quotaTracker.EnsureToday();
            InitializeAutomaticTranslation();
            InitializeSavedRegions();
            InitializeStage2();
#if PANEL_TEST_BUILD
            Text += "｜整合候選（尚未正式採用）";
            label3.Text = "遊戲翻譯：選擇遊戲、綁定視窗，再用記憶區域或控制器翻譯；譯文顯示於外部助手。";
            automaticHints.Checked = false;
            automaticHints.Enabled = false;
            foreach (TabPage page in toolPages.TabPages) if (page.Name == "pageAutomaticTranslation") page.Enabled = false;
#endif
            DiagnosticLog.RegisterSecrets(new[] { txtApiKey.Text, txtApiKey_MistralPixtral.Text, txtApiKey_Llama4.Text, txtApiKey_OpenRouter.Text, txtApiKey_OllamaCloud.Text.Trim(), txtApiKey_OpenAI.Text.Trim() });
            DiagnosticLog.Write("app.ready", new { target_language = GetSelectedTargetLanguageCode(), configured_providers = BuildAvailableCredentials().Count });
        }

        private Dictionary<string, TextBox> ApiKeyInputs() => new Dictionary<string, TextBox>(StringComparer.Ordinal)
        {
            ["ApiKey"] = txtApiKey,
            ["ApiKey_MistralPixtral"] = txtApiKey_MistralPixtral,
            ["ApiKey_Llama4"] = txtApiKey_Llama4,
            ["ApiKey_OpenRouter"] = txtApiKey_OpenRouter,
            ["ApiKey_OllamaCloud"] = txtApiKey_OllamaCloud
        };

        // 2026-10-15 Steve Peng：只在固定檔缺少時遷移舊設定；讀取失敗顯示錯誤並保留原檔。
        private void LoadApiKeys()
        {
            var inputs = ApiKeyInputs();
            try
            {
                var current = ApiKeyStore.KeyNames.ToDictionary(name => name, name => (string)Properties.Settings.Default[name]);
                var keys = apiKeyStore.Load(current);
                foreach (var input in inputs) input.Value.Text = keys[input.Key];
                apiKeysLoaded = true;
            }
            catch (Exception ex)
            {
                apiKeysLoaded = false;
                foreach (var input in inputs) input.Value.Clear();
                DiagnosticLog.Write("api_keys.load_failed", new { exception_type = ex.GetType().Name });
                const string message = "固定金鑰檔無法讀取或格式不相容，原檔已保留。請重新輸入需要使用的 API key 後儲存。";
                SafeStatus(message);
                MessageBox.Show(this, message, "API key 未載入", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void LoadOpenAiKey()
        {
            // 2026-11-22 Steve Peng：隔離試用缺金鑰時唯讀沿用此 Windows 帳號的原 OpenAI 設定。
            // 隔離設定有優先權。載入不遷移，儲存仍只使用隔離的金鑰檔。
            bool useExisting = useExistingOpenAiForDialogueTrial && !File.Exists(openAiKeyStore.FilePath);
            var store = useExisting ? new ApiKeyStore().OpenAiStore() : openAiKeyStore;
            try { txtApiKey_OpenAI.Text = store.Load(null, migrateMissing: false)[ApiKeyStore.OpenAiKeyName]; }
            catch (InvalidDataException)
            {
                SafeStatus("OpenAI 金鑰無法讀取，原檔已保留。");
                DiagnosticLog.Write("api_keys.openai_load_failed");
            }
        }

        // 2026-10-15 Steve Peng：各保存入口共用固定金鑰檔，不再把新輸入值寫回舊 user.config。
        private void SaveApiKeys()
        {
            var keys = ApiKeyInputs().ToDictionary(input => input.Key, input => input.Value.Text.Trim());
            if (!apiKeysLoaded && keys.Values.All(value => value.Length == 0))
                throw new ArgumentException("API key 尚未載入，已停止覆寫。請重新輸入需要使用的 API key 後儲存。");
            try
            {
                apiKeyStore.Save(keys);
                apiKeysLoaded = true;
                string openAiKey = txtApiKey_OpenAI.Text.Trim();
                if (openAiKey.Length > 0 || File.Exists(openAiKeyStore.FilePath))
                    openAiKeyStore.Save(new Dictionary<string, string> { [ApiKeyStore.OpenAiKeyName] = openAiKey });
            }
            catch (ArgumentException) { throw; }
            catch (Exception ex)
            {
                DiagnosticLog.Write("api_keys.save_failed", new { exception_type = ex.GetType().Name });
                throw new ArgumentException("API key 未儲存。請確認本機金鑰檔可寫入後再試一次。");
            }
        }

        private static string NormalizeGeminiModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return "";
            string trimmed = model.Trim();
            if (string.Equals(trimmed, "gemini-3.1-flash-lite-preview", StringComparison.OrdinalIgnoreCase))
                return GeminiDefaultModel;
            if (string.Equals(trimmed, "gemini-3-pro-preview", StringComparison.OrdinalIgnoreCase))
                return GeminiDefaultModel;
            return trimmed;
        }

        private static string NormalizeMistralVisionModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return "";
            string trimmed = model.Trim();
            if (string.Equals(trimmed, "pixtral-large-latest", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "pixtral-large-2411", StringComparison.OrdinalIgnoreCase))
            {
                return MistralVisionDefaultModel;
            }
            return trimmed;
        }

        private void InitializeActivationKeyOptions()
        {
            cmbActivationKeyboardKey.Items.Clear();
            foreach (var key in ActivationKeyboardKeys)
                cmbActivationKeyboardKey.Items.Add(GetKeyDisplayName(key));

            cmbActivationMouseButton.Items.Clear();
            foreach (var button in ActivationMouseButtons)
                cmbActivationMouseButton.Items.Add(GetMouseDisplayName(button));

            cmbActivationKeyboardKey.SelectedIndexChanged += (s, e) =>
            {
                _activationKeyboardKey = GetSelectedActivationKeyboardKey();
                UpdateActivationHint();
            };

            cmbActivationMouseButton.SelectedIndexChanged += (s, e) =>
            {
                _activationMouseButton = GetSelectedActivationMouseButton();
                UpdateActivationHint();
            };
        }

        private void LoadActivationKeySettings()
        {
            _activationKeyboardKey = ParseActivationKeyboardKey(Properties.Settings.Default.ActivationKeyboardKey);
            _activationMouseButton = ParseActivationMouseButton(Properties.Settings.Default.ActivationMouseButton);

            SelectActivationKeyboardKey(_activationKeyboardKey);
            SelectActivationMouseButton(_activationMouseButton);
            UpdateActivationHint();
        }

        private Keys GetSelectedActivationKeyboardKey()
        {
            int index = cmbActivationKeyboardKey.SelectedIndex;
            if (index >= 0 && index < ActivationKeyboardKeys.Length)
                return ActivationKeyboardKeys[index];
            return Keys.Q;
        }

        private MouseButtons GetSelectedActivationMouseButton()
        {
            int index = cmbActivationMouseButton.SelectedIndex;
            if (index >= 0 && index < ActivationMouseButtons.Length)
                return ActivationMouseButtons[index];
            return MouseButtons.Left;
        }

        private static Keys ParseActivationKeyboardKey(string saved)
        {
            switch (saved?.Trim().ToLowerInvariant())
            {
                case "caps": return Keys.CapsLock;
                case "ctrl": return Keys.ControlKey;
                case "alt": return Keys.Menu;
                case "shift": return Keys.ShiftKey;
            }
            if (!string.IsNullOrWhiteSpace(saved) &&
                Enum.TryParse(saved, true, out Keys key) &&
                ActivationKeyboardKeys.Contains(key))
            {
                return key;
            }
            return Keys.Q;
        }

        private static MouseButtons ParseActivationMouseButton(string saved)
        {
            if (!string.IsNullOrWhiteSpace(saved) &&
                Enum.TryParse(saved, true, out MouseButtons button) &&
                ActivationMouseButtons.Contains(button))
            {
                return button;
            }
            return MouseButtons.Left;
        }

        private void SelectActivationKeyboardKey(Keys key)
        {
            int index = Array.IndexOf(ActivationKeyboardKeys, key);
            cmbActivationKeyboardKey.SelectedIndex = index >= 0 ? index : Array.IndexOf(ActivationKeyboardKeys, Keys.Q);
        }

        private void SelectActivationMouseButton(MouseButtons button)
        {
            int index = Array.IndexOf(ActivationMouseButtons, button);
            cmbActivationMouseButton.SelectedIndex = index >= 0 ? index : Array.IndexOf(ActivationMouseButtons, MouseButtons.Left);
        }

        private static string GetKeyDisplayName(Keys key)
        {
            switch (key)
            {
                case Keys.D0: return "0";
                case Keys.D1: return "1";
                case Keys.D2: return "2";
                case Keys.D3: return "3";
                case Keys.D4: return "4";
                case Keys.D5: return "5";
                case Keys.D6: return "6";
                case Keys.D7: return "7";
                case Keys.D8: return "8";
                case Keys.D9: return "9";
                case Keys.Space: return "space";
                case Keys.CapsLock: return "caps";
                case Keys.ControlKey: return "ctrl";
                case Keys.Menu: return "alt";
                case Keys.ShiftKey: return "shift";
                default: return key.ToString().ToLowerInvariant();
            }
        }

        private static string GetMouseDisplayName(MouseButtons button)
        {
            switch (button)
            {
                case MouseButtons.Left: return "Left";
                case MouseButtons.Middle: return "Middle";
                case MouseButtons.XButton1: return "XButton1";
                case MouseButtons.XButton2: return "XButton2";
                default: return MouseButtons.Left.ToString();
            }
        }

        private void UpdateActivationHint()
        {
            label3.Text = $"框選：{GetKeyDisplayName(_activationKeyboardKey)} + {GetMouseDisplayName(_activationMouseButton)}    再翻譯：{GetKeyDisplayName(repeatKeyboardKey)} + {GetMouseDisplayName(_activationMouseButton)}";
        }

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            // 2026-12-02 Steve Peng：未指定擁有者的關閉確認可能被置頂閱讀窗遮住。
            // 讓確認窗歸屬目前可見的閱讀窗；不改關閉、常駐、取消及設定保存的原行為。
            IWin32Window dialogOwner = translationReader is { IsDisposed: false, Visible: true } ? translationReader : this;
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                var choice = MessageBox.Show(dialogOwner,
                    "請選擇：\n是(Y)：關閉程式\n否(N)：縮小到右下角常駐\n取消：維持目前視窗",
                    "關閉選項",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2);

                if (choice == DialogResult.Yes)
                {
                    _allowExit = true;
                }
                else if (choice == DialogResult.No)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                else
                {
                    e.Cancel = true;
                    return;
                }
            }

            if (detectorTraining?.CloseTrainingAfterSave(() => BeginInvoke(new Action(Close))) == true)
            {
                e.Cancel = true;
                return;
            }
            try { SaveToolSettings(); }
            catch (Exception ex)
            {
                DiagnosticLog.Write("settings.save_failed", new { exception_type = ex.GetType().Name });
                string message = "設定未儲存：" + (ex is ArgumentException ? ex.Message : ex.GetType().Name);
                if (MessageBox.Show(dialogOwner, message + "\n不儲存這次設定並結束程式？", "設定未儲存",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    _allowExit = false;
                    SafeStatus(message);
                    return;
                }
            }
            PauseAutomaticTranslation("程式結束");
            DropPendingSavedWorks();
            requestCancellation?.Cancel();
            activeSelector?.Close();
            CloseOverlay();
            lastCapture?.Dispose();
            ReplacePreview(null);
            _quotaTracker?.Save();
            globalHook?.Dispose();
            _cursorHint?.Dispose();
            _trayIcon?.Dispose();
            _trayMenu?.Dispose();
        }

        private void SaveToolSettings()
        {
            // 2026-10-13 Steve Peng：原先只有最大字級；保存前檢查最小字高，不改動任何既有 Settings 值。
            if (numOverlayMinFont.Value > numOverlayMaxFont.Value) throw new ArgumentException("最小字高不可大於最大字級。");
            if (repeatKeyboardKey == _activationKeyboardKey) throw new ArgumentException("框選與再翻譯的鍵盤按鍵不可相同");
            string glossaryJson = SerializeGlossary();
            SaveApiKeys();
            Properties.Settings.Default.ModelName = SelectedModelForSave(LlmProvider.Gemini, cmbModel);
            Properties.Settings.Default.ModelName_MistralPixtral = SelectedModelForSave(LlmProvider.MistralPixtral, cmbModel_MistralPixtral);
            Properties.Settings.Default.ModelName_Llama4 = SelectedModelForSave(LlmProvider.GroqLlama4, cmbModel_Llama4);
            Properties.Settings.Default.ModelName_OpenRouter = SelectedModelForSave(LlmProvider.OpenRouter, cmbModel_OpenRouter);
            Properties.Settings.Default.ModelName_OpenAI = SelectedModelForSave(LlmProvider.OpenAI, cmbModel_OpenAI);
            Properties.Settings.Default.ModelName_OllamaCloud = SelectedOllamaModel?.Id ?? "";
            Properties.Settings.Default.OllamaModelsJson = OllamaModels.Serialize(ollamaModels);
            Properties.Settings.Default.OverlaySeconds = (int)numOverlaySeconds.Value;
            Properties.Settings.Default.ActivationKeyboardKey = _activationKeyboardKey.ToString().ToLowerInvariant();
            Properties.Settings.Default.ActivationMouseButton = _activationMouseButton.ToString();
            Properties.Settings.Default.ModelCatalogJson = SerializeModelOptions();
            SaveWorkflowSettings(glossaryJson);
            Properties.Settings.Default.Save(); // 寫入設定
            DiagnosticLog.RegisterSecrets(new[] { txtApiKey.Text, txtApiKey_MistralPixtral.Text, txtApiKey_Llama4.Text, txtApiKey_OpenRouter.Text, txtApiKey_OllamaCloud.Text.Trim(), txtApiKey_OpenAI.Text.Trim() });
            DiagnosticLog.Write("settings.saved", new { target_language = GetSelectedTargetLanguageCode() });
        }

        private void btnQuotaBoard_Click(object sender, EventArgs e)
        {
            ShowQuotaBoard();
        }

        private void ShowQuotaBoard()
        {
            if (_quotaBoard == null || _quotaBoard.IsDisposed)
            {
                _quotaBoard = new QuotaBoardForm(RefreshQuotaBoard,
                    linkLabel1_LinkClicked, ShowOpenAiProjectLimitsAsync);
                _quotaBoard.FormClosed += (s, e) => _quotaBoard = null;
            }

            RefreshQuotaBoard();
            _quotaBoard.Show(this);
            _quotaBoard.BringToFront();
        }

        // 2026-10-05 Steve Peng：原本只顯示可用且啟用的供應商，刷新按鈕也未更新資料。
        // 功能：依目前順位刷新五家供應商與今日既有紀錄；不呼叫 API，不新增空模型用量、不保存設定或用量。
        // 由開啟、重新整理與既有翻譯結果回呼使用；未開啟視窗時不執行，API key 不傳入使用量視窗。
        private void RefreshQuotaBoard()
        {
            if (_quotaBoard == null || _quotaBoard.IsDisposed) return;
            var models = new Dictionary<LlmProvider, string>
            {
                [LlmProvider.Gemini] = cmbModel.SelectedItem?.ToString() ?? "",
                [LlmProvider.MistralPixtral] = cmbModel_MistralPixtral.SelectedItem?.ToString() ?? "",
                [LlmProvider.GroqLlama4] = cmbModel_Llama4.SelectedItem?.ToString() ?? "",
                [LlmProvider.OllamaCloud] = SelectedOllamaModel?.Id ?? "",
                [LlmProvider.OpenAI] = cmbModel_OpenAI.SelectedItem?.ToString() ?? ""
            };
            var providers = providerOrder.Select(provider => new LlmCredential
            {
                Provider = provider, Model = models[provider],
                DisplayName = ProviderLabel(provider)
            }).ToList();
            var enabled = providerEnabled.Where(x => x.Value.Checked).Select(x => x.Key).ToHashSet();
            var available = BuildAvailableCredentials().Select(x => x.Provider).ToHashSet();
            var rows = _quotaTracker?.GetSnapshot(null) ?? new List<DailyQuotaEntry>();
            var official = new Dictionary<string, OfficialQuotaSnapshot>();
            foreach (var credential in BuildAvailableCredentials())
            {
                var value = OfficialQuota.Get(credential);
                if (value != null) official[DailyQuotaTracker.MapProvider(credential.Provider, credential.Model) + "|" + credential.Model] = value;
            }
            _quotaBoard.UpdateRows(rows, providers, enabled, available, DateTime.Now, official);
        }

        private async Task ShowOpenAiProjectLimitsAsync()
        {
            string model = cmbModel_OpenAI.SelectedItem?.ToString();
            if (string.IsNullOrEmpty(model))
            {
                MessageBox.Show(_quotaBoard, "請先在 LLM 設定選擇 OpenAI 模型。", "OpenAI 專案額度");
                return;
            }
            using var dialog = new Form { Text = "OpenAI 專案額度", ClientSize = new Size(455, 180),
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false };
            using var project = new TextBox { Bounds = new Rectangle(133, 52, 308, 25), MaxLength = 125, AccessibleName = "OpenAI Project ID" };
            using var key = new TextBox { Bounds = new Rectangle(133, 87, 308, 25), MaxLength = 8192,
                UseSystemPasswordChar = true, AccessibleName = "OpenAI Admin API Key" };
            using var query = new Button { Text = "查詢", DialogResult = DialogResult.OK, Bounds = new Rectangle(277, 133, 76, 30) };
            using var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(365, 133, 76, 30) };
            dialog.Controls.AddRange(new Control[] {
                new Label { Text = "查詢 " + model + " 的專案限流上限。Admin API Key 只用於這次查詢。", Bounds = new Rectangle(14, 12, 427, 36) },
                new Label { Text = "Project ID", Bounds = new Rectangle(14, 53, 116, 24) },
                new Label { Text = "Admin API Key", Bounds = new Rectangle(14, 88, 116, 24) },
                project, key, query, cancel });
            dialog.AcceptButton = query;
            dialog.CancelButton = cancel;
            var board = _quotaBoard;
            if (dialog.ShowDialog(board) != DialogResult.OK) return;
            string adminKey = key.Text.Trim();
            key.Clear();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await OpenAiCompatibleClient.FetchOpenAiProjectLimitsAsync(project.Text.Trim(), adminKey, model, timeout.Token);
            if (board != null && !board.IsDisposed)
                MessageBox.Show(board, result.Error ?? OfficialQuota.Details(result, DateTimeOffset.Now), "OpenAI 專案額度");
        }

        private void InitializeTrayIcon()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("開啟主視窗", null, (s, e) => ShowFromTray());
            _trayMenu.Items.Add("上次範圍再翻譯", null, async (s, e) => await RepeatCaptureAsync(true));
            _trayMenu.Items.Add("重試上一張截圖", null, async (s, e) => await RepeatCaptureAsync(false));
            _trayMenu.Items.Add("取消", null, (s, e) => CancelCurrentOperation());
            _trayMenu.Items.Add("結束", null, (s, e) => ExitApplication());

            _trayIcon = new NotifyIcon
            {
                Text = "ScreenOCRTranslator",
                Icon = this.Icon,
                Visible = false,
                ContextMenuStrip = _trayMenu
            };

            _trayIcon.DoubleClick += (s, e) => ShowFromTray();
        }

        private void HideToTray()
        {
            ShowInTaskbar = false;
            Hide();

            if (_trayIcon != null)
            {
                _trayIcon.Visible = true;
                _trayIcon.ShowBalloonTip(1200, "ScreenOCRTranslator", "已縮小到右下角常駐。", ToolTipIcon.Info);
            }
        }

        private void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            ShowInTaskbar = true;
            Activate();

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
            }
        }

        // 2026-10-10 Steve Peng：原先只有系統匣選單可還原主視窗，第二次啟動無法喚回已隱藏視窗。
        // 由同一使用者工作階段的第二次啟動呼叫；程式正在結束或視窗已釋放時不重新顯示。
        internal void ActivateFromSecondaryLaunch()
        {
            if (_allowExit || IsDisposed || Disposing) return;
            ShowFromTray();
        }

        private void ExitApplication()
        {
            _allowExit = true;
            _trayIcon.Visible = false;
            Close();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);

            if (WindowState == FormWindowState.Minimized)
            {
                HideToTray();
            }
        }

        private void btnCapture_Click(object sender, EventArgs e) => StartSelectionOverlay();


        internal class DownscaleResult
        {
            public Bitmap Image;
            public int SrcW, SrcH;
            public Rectangle InkBounds;
            public int LineCount;
            public float EstLineH;
            public int EstGlyphH;
            public float Scale;
            public bool Cropped;
        }

        // 你呼叫 AI 前用這個縮圖（支援 Debug + 可裁切）
        internal static DownscaleResult DownscaleForAi(
            Bitmap src,
            int targetLinePx = 22,      // 想縮更小就降這個：18~24 建議
            int minLinePx = 14,         // 保護下限：多行小字不要縮到看不清
            bool cropToInk = true,      // ✅ 建議開：大量留白會被砍掉，縮圖會更有效
            int cropPadPx = 6,          // 裁切邊界留白
            int maxWidth = 1200,
            int maxHeight = 1200,
            int maxPixels = 350_000,    // 想更小就降：例如 250_000
            float minScaleHard = 0.12f  // 最低縮放保險（避免變太小）
        )
        {
            if (src == null) return null;
            // 2026-10-05 Steve Peng：不裁切且要求原尺寸時，略過兩次逐像素行高掃描。
            // Clone 保留像素並維持原本呼叫者可 Dispose 的獨立 Bitmap 生命週期。
            if (!cropToInk && minScaleHard >= 1 && maxWidth >= src.Width && maxHeight >= src.Height && (long)maxPixels >= (long)src.Width * src.Height)
                return new DownscaleResult { Image = (Bitmap)src.Clone(), SrcW = src.Width, SrcH = src.Height,
                    InkBounds = new Rectangle(Point.Empty, src.Size), LineCount = 1, EstLineH = src.Height, EstGlyphH = 0, Scale = 1, Cropped = false };

            var (inkBounds, lineCount, glyphHeight) = EstimateTextBoundsAndLineCount(src);

            // 估算單行行高（用 inkBounds，單行/少字會比較準）
            float estLineH = Math.Max(1f, (float)inkBounds.Height / Math.Max(1, lineCount));

            // 1) 先決定裁切矩形（可選）
            Rectangle cropRect = new Rectangle(0, 0, src.Width, src.Height);
            bool cropped = false;

            if (cropToInk && inkBounds.Width > 0 && inkBounds.Height > 0)
            {
                // 加 padding，避免切到筆畫
                int left = Math.Max(0, inkBounds.Left - cropPadPx);
                int top = Math.Max(0, inkBounds.Top - cropPadPx);
                int right = Math.Min(src.Width, inkBounds.Right + cropPadPx);
                int bottom = Math.Min(src.Height, inkBounds.Bottom + cropPadPx);
                cropRect = Rectangle.FromLTRB(left, top, right, bottom);

                // 避免裁太小（極端情況）
                if (cropRect.Width >= 20 && cropRect.Height >= 20)
                    cropped = true;
                else
                    cropRect = new Rectangle(0, 0, src.Width, src.Height);
            }

            // 2) 用行高決定縮放：希望縮到 targetLinePx，但不低於 minLinePx
            //    scaleWanted：把 estLineH 縮到 targetLinePx
            //    scaleMinByLine：保證縮完後行高 >= minLinePx
            float scaleWanted = targetLinePx / estLineH;
            float scaleMinByLine = minLinePx / estLineH;

            // 我們只做「縮小」，不放大，所以 clamp 到 <= 1
            float scaleByLine = Math.Min(1f, scaleWanted);

            // 但也不要縮到小於 minLinePx（縮太小 AI 反而看不清）
            scaleByLine = Math.Max(scaleByLine, Math.Min(1f, scaleMinByLine));

            // 3) 尺寸與像素上限保護（用裁切後的尺寸來算）
            int baseW = cropRect.Width;
            int baseH = cropRect.Height;

            float scaleByDim = Math.Min(1f, Math.Min((float)maxWidth / baseW, (float)maxHeight / baseH));

            long pixels = (long)baseW * baseH;
            float scaleByPixels = (pixels > maxPixels)
                ? (float)Math.Sqrt(maxPixels / (double)pixels)
                : 1f;

            // 最終縮放取最小（最嚴格）
            float scale = Math.Min(scaleByLine, Math.Min(scaleByDim, scaleByPixels));

            // 最低縮放保險
            scale = Math.Max(scale, minScaleHard);

            // 4) 先裁切，再縮放（都會產生新 bitmap）
            Bitmap working = CropBitmap(src, cropRect);     // 一律 new
            Bitmap resized = working;

            if (scale < 0.999f)
            {
                int newW = Math.Max(1, (int)Math.Round(working.Width * scale));
                int newH = Math.Max(1, (int)Math.Round(working.Height * scale));

                resized = ResizeBitmap(working, newW, newH);
                working.Dispose();
            }

            return new DownscaleResult
            {
                Image = resized,
                SrcW = src.Width,
                SrcH = src.Height,
                InkBounds = inkBounds,
                LineCount = Math.Max(1, lineCount),
                EstLineH = estLineH,
                EstGlyphH = glyphHeight,
                Scale = scale,
                Cropped = cropped
            };
        }

        // 2026-10-10 Steve Peng：原先手動框選縮至 16/14px，浮窗再依選框放大；細字筆畫容易流失，譯文大小也會脫離原字。
        // 2026-10-13 Steve Peng：保留較高字高送圖及來源定位資料；手動浮窗按框容量和設定上下限擬合，不以原字高限制字級。
        // 輸入 captured 由呼叫端管理；輸出為不裁切選框的獨立縮圖與來源尺寸資料。
        private static DownscaleResult PrepareManualTranslationImage(Bitmap captured) =>
            DownscaleForAi(captured, targetLinePx: 32, minLinePx: 28,
                cropToInk: false, cropPadPx: 6, maxPixels: 350_000);

        // 2026-10-11 Steve Peng：原先直接使用原圖投影，CRT 雜點及選單游標會放大字高；改用清理後筆畫遮罩再換回來源尺度。
        // 0 代表沒有可信文字列，浮窗沿用使用者設定上限。
        private static float GetManualSourceGlyphHeight(DownscaleResult result)
        {
            if (result?.Image == null || result.SrcW <= 0 || result.SrcH <= 0 || result.Scale <= 0 || !float.IsFinite(result.Scale))
                return 0;
            var region=new TranslationRegion { Kind=RegionKind.Dialogue,PanelColorArgb=SampleProfilePanelColor(result.Image).ToArgb() };
            var feature=RegionChangeDetector.Analyze(result.Image,region);
            var metrics=TextRegionMap.MeasureSourceText(result.Image,region,feature,0);
            if(metrics.Confidence<.6f||metrics.VisibleGlyphHeights?.Count!=1)return 0;
            float height=metrics.VisibleGlyphHeights[0]/result.Scale;
            return height>=6&&height<result.SrcH*.72f?height:0;
        }

        private static Bitmap CropBitmap(Bitmap src, Rectangle rect)
        {
            // rect 若剛好是全圖，也會 clone 一份，確保呼叫端可 Dispose
            var dst = new Bitmap(rect.Width, rect.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.DrawImage(src, new Rectangle(0, 0, rect.Width, rect.Height), rect, GraphicsUnit.Pixel);
            }
            return dst;
        }


        private static Bitmap ResizeBitmap(Bitmap src, int newW, int newH)
        {
            var dst = new Bitmap(newW, newH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.None;
                g.DrawImage(src, new Rectangle(0, 0, newW, newH));
            }
            return dst;
        }

        /// <summary>
        /// 會同時嘗試「深色字」與「淺色字」兩種 ink，選擇更像文字的那個（避免把黑底條當成文字）
        /// </summary>
        private static (Rectangle inkBounds, int lineCount, int glyphHeight) EstimateTextBoundsAndLineCount(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;

            // 背景亮度：取四邊取樣中位數
            List<int> samples = new List<int>();
            int stepEdgeX = Math.Max(1, w / 60);
            int stepEdgeY = Math.Max(1, h / 60);

            for (int x = 0; x < w; x += stepEdgeX)
            {
                samples.Add(Luma(bmp.GetPixel(x, 0)));
                samples.Add(Luma(bmp.GetPixel(x, h - 1)));
            }
            for (int y = 0; y < h; y += stepEdgeY)
            {
                samples.Add(Luma(bmp.GetPixel(0, y)));
                samples.Add(Luma(bmp.GetPixel(w - 1, y)));
            }
            samples.Sort();
            int bg = samples.Count > 0 ? samples[samples.Count / 2] : 255;

            int tol = 40; // 30~60 可調
            int step = Math.Max(1, Math.Min(w, h) / 350);

            // 兩種候選：darkInk(比背景暗) / lightInk(比背景亮)
            var candDark = MeasureInkCandidate(bmp, bg, tol, step, wantLightInk: false);
            var candLight = MeasureInkCandidate(bmp, bg, tol, step, wantLightInk: true);

            // 選「更像文字」的：ink 佔比要小（文字通常是少數），但不能太少到是雜訊
            InkCandidate best = ChooseBetterCandidate(candDark, candLight);

            if (!best.Valid)
                return (new Rectangle(0, 0, w, h), 1, 0);

            return (best.Bounds, Math.Max(1, best.Lines), best.GlyphHeight);
        }

        private struct InkCandidate
        {
            public bool Valid;
            public Rectangle Bounds;
            public int Lines;
            public int GlyphHeight;
            public double FillRatio; // 0~1
        }

        private static InkCandidate ChooseBetterCandidate(InkCandidate a, InkCandidate b)
        {
            // 合理文字佔比範圍（太大多半是背景塊，太小多半是雜訊）
            bool aOk = a.Valid && a.FillRatio >= 0.002 && a.FillRatio <= 0.45;
            bool bOk = b.Valid && b.FillRatio >= 0.002 && b.FillRatio <= 0.45;

            if (aOk && bOk) return (a.FillRatio <= b.FillRatio) ? a : b;
            if (aOk) return a;
            if (bOk) return b;

            // 退一步：至少挑一個 valid 的
            if (a.Valid && b.Valid) return (a.FillRatio <= b.FillRatio) ? a : b;
            if (a.Valid) return a;
            if (b.Valid) return b;
            return default;
        }

        private static InkCandidate MeasureInkCandidate(Bitmap bmp, int bg, int tol, int step, bool wantLightInk)
        {
            int w = bmp.Width, h = bmp.Height;

            int minX = w, minY = h, maxX = -1, maxY = -1;

            bool[] rowInk = new bool[h];
            long inkTotal = 0;
            long sampleTotal = 0;

            for (int y = 0; y < h; y += step)
            {
                int inkCountRow = 0;
                int sampleCountRow = 0;

                for (int x = 0; x < w; x += step)
                {
                    sampleCountRow++;
                    int l = Luma(bmp.GetPixel(x, y));

                    bool isInk = wantLightInk
                        ? (l > bg + tol)
                        : (l < bg - tol);

                    if (isInk)
                    {
                        inkCountRow++;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }

                inkTotal += inkCountRow;
                sampleTotal += sampleCountRow;

                if (sampleCountRow > 0 && inkCountRow > sampleCountRow * 0.02) // 2%
                    rowInk[y] = true;
            }

            if (maxX < 0 || sampleTotal == 0)
                return default;

            // 行數：rowInk 連續區塊
            int lines = 0;
            bool inLine = false;
            int gap = 0;
            int lineTop = -1, lastInkY = -1;
            var glyphRunHeights = new List<int>();
            int maxGap = Math.Max(2, 3 * step);

            for (int y = 0; y < h; y++)
            {
                bool has = rowInk[y];
                if (has)
                {
                    if (!inLine)
                    {
                        inLine = true;
                        lines++;
                        lineTop = y;
                    }
                    lastInkY = y;
                    gap = 0;
                }
                else if (inLine)
                {
                    gap++;
                    if (gap > maxGap)
                    {
                        glyphRunHeights.Add(lastInkY - lineTop + step);
                        inLine = false;
                    }
                }
            }
            if (inLine) glyphRunHeights.Add(lastInkY - lineTop + step);
            if (lines < 1) lines = 1;
            glyphRunHeights.Sort();

            var bounds = Rectangle.FromLTRB(
                Math.Max(0, minX - step * 3),
                Math.Max(0, minY - step * 3),
                Math.Min(w, maxX + step * 3),
                Math.Min(h, maxY + step * 3)
            );

            return new InkCandidate
            {
                Valid = bounds.Width > 0 && bounds.Height > 0,
                Bounds = bounds,
                Lines = lines,
                GlyphHeight = glyphRunHeights.Count == 0 ? 0 : glyphRunHeights[glyphRunHeights.Count / 2],
                FillRatio = inkTotal / (double)sampleTotal
            };
        }

        private static int Luma(Color c) => (c.R * 299 + c.G * 587 + c.B * 114) / 1000;

        private List<LlmCredential> BuildLlmCredentials() => OrderProviders(BuildAvailableCredentials(),
            PreferredProvider, providerEnabled.Where(x => x.Value.Checked).Select(x => x.Key), string.Join(",", providerOrder));

        private List<LlmCredential> BuildAvailableCredentials()
        {
            var list = new List<LlmCredential>();

            // 1) Gemini
            if (!string.IsNullOrWhiteSpace(txtApiKey.Text) && cmbModel.SelectedItem != null)
            {
                list.Add(new LlmCredential
                {
                    Provider = LlmProvider.Gemini,
                    ApiKey = txtApiKey.Text.Trim(),
                    Model = cmbModel.SelectedItem.ToString(),
                    BaseUrl = "",
                    DisplayName = "Gemini"
                });
            }

            // 2) Mistral Vision
            if (!string.IsNullOrWhiteSpace(txtApiKey_MistralPixtral.Text) && cmbModel_MistralPixtral.SelectedItem != null)
            {
                list.Add(new LlmCredential
                {
                    Provider = LlmProvider.MistralPixtral,
                    ApiKey = txtApiKey_MistralPixtral.Text.Trim(),
                    Model = cmbModel_MistralPixtral.SelectedItem.ToString(),
                    BaseUrl = "https://api.mistral.ai/v1",
                    DisplayName = "Mistral Vision"
                });
            }

            // 3) Groq Vision
            if (!string.IsNullOrWhiteSpace(txtApiKey_Llama4.Text) && cmbModel_Llama4.SelectedItem != null)
            {
                list.Add(new LlmCredential
                {
                    Provider = LlmProvider.GroqLlama4,
                    ApiKey = txtApiKey_Llama4.Text.Trim(),
                    Model = cmbModel_Llama4.SelectedItem.ToString(),
                    BaseUrl = "https://api.groq.com/openai/v1",
                    DisplayName = "Groq Vision"
                });
            }

            if (!string.IsNullOrWhiteSpace(txtApiKey_OpenAI.Text) && cmbModel_OpenAI.SelectedItem != null)
            {
                list.Add(new LlmCredential
                {
                    Provider = LlmProvider.OpenAI,
                    ApiKey = txtApiKey_OpenAI.Text.Trim(),
                    Model = cmbModel_OpenAI.SelectedItem.ToString(),
                    BaseUrl = OpenAiCompatibleClient.OpenAiApiBaseUrl,
                    DisplayName = "OpenAI"
                });
            }

            var ollama = BuildOllamaCredential();
            if (ollama != null) list.Add(ollama);
            return list;
        }

        private Task<GeminiResult> TranslateImageWithFallbackAsync(Bitmap image)
            => TranslateImageWithFallbackCoreAsync(image, showInPlaceActivity: true);

        private async Task<GeminiResult> TranslateImageWithFallbackCoreAsync(Bitmap image, bool showInPlaceActivity, string gameId = null)
        {
            var token = requestCancellation?.Token ?? CancellationToken.None;
            token.ThrowIfCancellationRequested();
            // 2026-10-19 Steve Peng：手動請求排隊時曾借用自動 flight 的位置；本次框選座標固定供同筆送出與完成通知使用。
            var activityBounds = lastCapturedRegion;
            // 2026-10-23 Steve Peng：原快速框選先二值化；灰字截圖驗證發現淺色筆畫遺失，改由共用上傳流程只轉原尺寸灰階。
            string prompt = PanelRequestPrompt(gameId);
            return await TranslatePanelCachedAsync(image, BuildLlmCredentials(), prompt, token,
                busy => { if (showInPlaceActivity) AutomaticUi(() => ShowTranslationActivity(busy, activityBounds)); });
        }

        // 2026-09-30 Steve Peng: 每張截圖只執行一條可取消的翻譯流程。
        // captured 由此函式接管並釋放；僅成功譯文進入記憶體紀錄，錯誤與取消不顯示 overlay。
        // 保留原有二參數入口及所有快捷鍵呼叫；只有明確確認快照的操作使用下方第三個參數。
        private Task HandleCapturedImage(Bitmap captured, string diagnosticTrigger = "manual_selection")
            => HandleCapturedImageCore(captured, diagnosticTrigger, false);

        private async Task HandleCapturedImageCore(Bitmap captured, string diagnosticTrigger, bool readerSnapshotOnly,
            TranslationReaderState.Entry snapshotContext = null, ManualCaptureOrigin captureOrigin = null)
        {
            // 2026-12-01 Steve Peng：失敗請求曾覆寫上一個有效快照的時間。
            // 本筆先保留接收時間，取得有效回覆後才更新已接受來源；既有Q＋左鍵入口及預設呈現不變。
            var requestStartedAt = DateTimeOffset.Now;
            captureOrigin ??= CurrentManualCaptureOrigin(requestStartedAt);
            bool gameRequest = captureOrigin.RegionId != null;
            // 記憶遊戲區域一律使用外部助手；一般局部框選沿用手動頁的原位／外窗選擇。
            readerSnapshotOnly |= captureOrigin.RegionId != null;
            var sourceReceivedAt = captureOrigin.CapturedAt;
            // 2026-10-05 Steve Peng：識別碼只串接記錄，不參與取消、快取或排程判斷。
            manualDiagnosticOperation = activeSavedWork?.RequestId??Guid.NewGuid().ToString("N");
            string journalCategory = activeSavedWork?.Category??(captureOrigin.GameId != null ? messageCategory.SelectedItem as string ?? "一般" : "一般");
            string journalSource = captureOrigin.SourceId;
            MessageJournalRow journalRow = null;
            bool journalAccepted = false;
            messageJournalWarning = null;
            isSelecting = true;
            requestCancellation = new CancellationTokenSource();
            var token = requestCancellation.Token;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            if (!gameRequest)
            {
                txtTranslation.Clear(); lblTranslationInfo.Text = "";
                toolTips.SetToolTip(lblTranslationInfo, "");
            }
            AppendAutomaticLog($"[{DateTime.Now:HH:mm:ss}] 開始完整面板翻譯");
            UpdateWorkflowActions();
            try
            {
                CloseOverlay();
                var previousCapture = lastCapture;
                lastCapture = (Bitmap)captured.Clone();
                lastCaptureOrigin = captureOrigin;
                DiagnosticLog.Write("translation.trigger", new { mode = "manual", reason = diagnosticTrigger,
                    source_id = captureOrigin.SourceId, capture_id = captureOrigin.CaptureId, request_id = manualDiagnosticOperation,
                    game_id = captureOrigin.GameId, region_id = captureOrigin.RegionId, captured_at = captureOrigin.CapturedAt,
                    capture_region = captureOrigin.Region,
                    width = lastCapture.Width, height = lastCapture.Height, cache_applicable = captureOrigin.SourceId?.StartsWith("window:",StringComparison.Ordinal)==true }, manualDiagnosticOperation);
                previousCapture?.Dispose();
                token.ThrowIfCancellationRequested();
                // 2026-12-05 Steve Peng：共用請求後端，結果只更新其所屬操作頁，避免遊戲快照冒充手動原圖。
                if (!gameRequest) ReplacePreview((Bitmap)captured.Clone());
                if (gameRequest && SavedWorkCanPresent(activeSavedWork)) SetGameCapture(captured, "已接受翻譯工作；快取查找／等待API，Reader仍為上次快照");
                journalRow = BeginMessageRecord(manualDiagnosticOperation, journalCategory, journalSource,
                    sourceReceivedAt, captured, captureOrigin.Region, gameId: captureOrigin.GameId,
                    gameName: captureOrigin.GameName, regionId: captureOrigin.RegionId, requestedAt: requestStartedAt);
                txtResult.AppendText($"[框選圖] {captured.Width}x{captured.Height}px\r\n[送出圖] {captured.Width}x{captured.Height}px（灰階）\r\n");
                ShowCursorHint("翻譯中...", Color.Gold);
                var result = await TranslateImageWithFallbackCoreAsync(captured, showInPlaceActivity: !readerSnapshotOnly, gameId: captureOrigin.GameId);
                token.ThrowIfCancellationRequested();
                if (IsDisposed) return;
                if (result == null || result.HttpStatus != 200 || !string.IsNullOrWhiteSpace(result.Error) || string.IsNullOrWhiteSpace(result.Text))
                {
                    FinishMessageRecord(journalRow, "", $"翻譯失敗（HTTP {result?.HttpStatus ?? 0}）");
                    DiagnosticLog.Write("translation.complete", new { mode = "manual", success = false, http_status = result?.HttpStatus ?? 0,
                        elapsed_ms = elapsed.ElapsedMilliseconds }, manualDiagnosticOperation);
                    txtResult.AppendText($"\r\n翻譯失敗（HTTP {result?.HttpStatus ?? 0}）：{result?.Error ?? "模型未回傳譯文"}");
                    if (result?.RetryAfterSeconds != null) txtResult.AppendText($"\r\n可在 {result.RetryAfterSeconds} 秒後重試。");
                    SafeStatus($"翻譯失敗 HTTP {result?.HttpStatus ?? 0}");
                    // 2026-12-02 Steve Peng：原先僅主窗報錯，外部舊快照沒有本次失敗狀態。
                    // 保留原快照的文字、影像及時間，只補充此次請求未成功，避免誤認已更新。
                    // 2026-12-10 Steve Peng：舊工作失敗不可替較新的快取快照標記失敗；錯誤仍保留原工作紀錄。
                    if(SavedWorkCanPresent(activeSavedWork))translationReader?.ShowManualRefreshFailure($"本次翻譯失敗（HTTP {result?.HttpStatus ?? 0}），可重新翻譯");
                    UpdateTokensUi(result?.Usage);
                    return;
                }
                string translated = result.Text.Trim();
                // 2026-12-08 Steve Peng：原紀錄只有使用快取；分別記錄L1/L2/L3及衍生稿來源，raw不覆寫。
                if(journalRow!=null)journalRow=journalRow with {CacheLayer=result.PanelCacheLayer,
                    CacheSourceKey=result.PanelCacheSourceKey,CacheSourceRequestId=result.PanelCacheSourceRequestId,
                    OriginalApiText=result.PanelCacheLayer=="L3"?result.PanelCacheOriginalText:null,CacheEvidence=result.PanelCacheEvidence};
                string cacheStatus=result.PanelCacheLayer=="L3"?"使用快取（L3戰鬥模板，動態數值以XXX表示）":
                    result.ReusedEffectiveRequest?$"使用快取（{result.PanelCacheLayer}）":"完成";
                FinishMessageRecord(journalRow, translated, cacheStatus);
                journalAccepted = true;
                if(activeSavedWork is {} completed && SavedWorkPresentationReason(completed) is {} rejected)
                {SavedWorkHistoryOnly(completed,rejected);return;}
                // 合法回覆仍保存到原遊戲歷史；來源已切換時不更新目前頁。
                if (captureOrigin.GameId != null && captureOrigin.GameId != SavedGame?.Id ||
                    activeSavedWork == null && captureOrigin.RegionId != null && captureOrigin.RegionId != SavedRegion?.Id) return;
                // 2026-12-10 Steve Peng：成功快照已保存原來源；以閱讀資格判斷呈現，不再重新取圖要求動畫／當前正文完全一致。
                // Reader既有來源原圖及擷取時間明示為快照，較新的有效Reader結果由SavedWorkPresentationReason保護。
                manualSourceCapturedAt = sourceReceivedAt;
                if (!gameRequest)
                {
                    txtTranslation.Text = translated.ReplaceLineEndings(Environment.NewLine);
                    lblTranslationInfo.Text = $"{result.ProviderName} / {result.ModelName}  {elapsed.Elapsed.TotalSeconds:F1} 秒";
                    toolTips.SetToolTip(lblTranslationInfo, lblTranslationInfo.Text);
                }
                RememberTranslation(translated, result.ProviderName, result.ModelName, captureOrigin.Region);
                UpdateTokensUi(result.Usage);
                SafeStatus(result.ReusedEffectiveRequest ? "翻譯完成（使用相符快取，未送API）" : "翻譯完成");
                if (gameRequest)
                {
                    gameTranslationOrigin=captureOrigin;gameTranslationCategory=journalCategory;
                    gameTranslationCacheLayer=result.PanelCacheLayer;
                    SetGameTranslation(translated, sourceReceivedAt, result.ReusedEffectiveRequest);
                    if(result.PanelCacheLayer=="L3")
                    {gameTranslationInfoRaw+=" · 戰鬥模板（動態數值以XXX表示）";gameTranslationInfo.Text+=" · 戰鬥模板（動態數值以XXX表示）";}
                }
                lastManualReaderCacheLayer=result.PanelCacheLayer;
                lastManualReaderSourceId=captureOrigin.SourceId;
                if (readerSnapshotOnly) ShowManualReaderCore(translated, captureOrigin.Region, captured, snapshotContext,
                    captureOrigin.GameId,captureOrigin.RegionId,journalCategory,
                    originLabel:panelTrigger=="automatic_dialogue"?"自動對話":panelTrigger=="automatic_battle"?"自動戰鬥":"人工快照");
                else DrawTranslatedText(translated, captureOrigin.Region, 0, sourceImage: captured, opaque: true);
                SavedWorkPresented(activeSavedWork);
                DiagnosticLog.Write("translation.complete", new { mode = "manual", success = true,
                    displayed = !readerSnapshotOnly || translationReader is {Visible:true,DisplayPaused:false},deferred_reader_pause=readerSnapshotOnly && translationReader?.DisplayPaused==true,
                    http_status = result.HttpStatus, cache_layer=result.PanelCacheLayer,
                    derived_without_dynamic_value=result.PanelCacheLayer=="L3", elapsed_ms = elapsed.ElapsedMilliseconds }, manualDiagnosticOperation);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                FinishMessageRecord(journalRow, "", "已取消");
                DiagnosticLog.Write("translation.complete", new { mode = "manual", success = false, reason = "cancelled",
                    elapsed_ms = elapsed.ElapsedMilliseconds }, manualDiagnosticOperation);
                if (!IsDisposed)
                {
                    txtResult.AppendText("\r\n已取消，不再切換其他供應商。");
                    SafeStatus("已取消翻譯");
                    if(SavedWorkCanPresent(activeSavedWork))translationReader?.ShowManualRefreshFailure("已取消本次翻譯");
                }
            }
            catch (Exception ex)
            {
                if (!journalAccepted) FinishMessageRecord(journalRow, "", "處理失敗：" + ex.GetType().Name);
                DiagnosticLog.Write("translation.complete", new { mode = "manual", success = false, exception_type = ex.GetType().Name,
                    elapsed_ms = elapsed.ElapsedMilliseconds }, manualDiagnosticOperation);
                txtResult.AppendText("\r\n翻譯失敗：" + ex.GetType().Name);
                SafeStatus(ex is ArgumentException ? ex.Message : "翻譯失敗：" + ex.GetType().Name);
                if(SavedWorkCanPresent(activeSavedWork))translationReader?.ShowManualRefreshFailure("本次翻譯失敗，可重新翻譯");
                UpdateTokensUi(null);
            }
            finally
            {
                captured?.Dispose();
                if (readerSnapshotOnly && !journalAccepted && SavedWorkCanPresent(activeSavedWork)) { gameTranslationInfo.Text = "本次未取得有效譯文，可重新翻譯；歷史快照仍保留。"; }
                requestCancellation.Dispose();
                requestCancellation = null;
                manualDiagnosticOperation = null;
                isSelecting = false;
                HideCursorHint();
                UpdateWorkflowActions();
                if (!string.IsNullOrWhiteSpace(messageJournalWarning)) SafeStatus(messageJournalWarning);
            }
        }

        private void ShowCursorHint(string text, Color backColor)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => ShowCursorHint(text, backColor)));
                return;
            }

            if (!automaticHints.Checked) { HideCursorHint(); return; }

            if (_cursorHint == null || _cursorHint.IsDisposed)
            {
                _cursorHint = new CursorHintForm();
            }

            _cursorHint.UpdateMessage(text, backColor, Cursor.Position);
            if (!_cursorHint.Visible)
            {
                _cursorHint.Show();
            }
        }

        private void HideCursorHint()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(HideCursorHint));
                return;
            }

            if (_cursorHint != null && !_cursorHint.IsDisposed)
            {
                _cursorHint.Hide();
            }
        }

        private async Task ShowCursorFailureThenHideAsync()
        {
            ShowCursorHint("翻譯失敗", Color.IndianRed);
            await Task.Delay(2000);
            HideCursorHint();
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        // 2026-09-30 Steve Peng: 原先依賴事件旗標，左右修飾鍵與漏掉的 KeyUp
        // 會造成誤判。只檢查實際按住狀態；Caps Lock 的切換狀態不算按住。
        private static bool IsActivationKeyDown(Keys key, Func<Keys, short> state)
        {
            switch (key)
            {
                case Keys.ControlKey:
                    return (state(Keys.LControlKey) & 0x8000) != 0 || (state(Keys.RControlKey) & 0x8000) != 0;
                case Keys.ShiftKey:
                    return (state(Keys.LShiftKey) & 0x8000) != 0 || (state(Keys.RShiftKey) & 0x8000) != 0;
                case Keys.Menu:
                    return (state(Keys.LMenu) & 0x8000) != 0 || (state(Keys.RMenu) & 0x8000) != 0;
                default:
                    return (state(key) & 0x8000) != 0;
            }
        }

        private void GlobalHook_MouseDownExt(object sender, MouseEventExtArgs e)
        {
            // ✅ 右鍵：若游標在 overlay 範圍內，立即關閉
            if (e.Button == MouseButtons.Right)
            {
                var ov = _overlay; // local snapshot
                if (ov != null && !ov.IsDisposed && ov.Visible)
                {
                    Point p = Cursor.Position;
                    if (ov.Bounds.Contains(p))
                    {
                        CloseOverlay();
                        e.Handled = true; // 避免右鍵穿透到底下程式彈選單
                        return;
                    }
                }
            }

            // 已記憶範圍的刷新可先擷取排隊；全手動框選快捷與優先順序維持原路。
            if(namedRegionActive && e.Button==_activationMouseButton &&
                !IsActivationKeyDown(_activationKeyboardKey,key=>GetAsyncKeyState((int)key)) &&
                IsActivationKeyDown(repeatKeyboardKey,key=>GetAsyncKeyState((int)key)))
            {CaptureSavedWork("repeat_shortcut");e.Handled=true;return;}
            if (!isSelecting && e.Button == _activationMouseButton)
            {
                if (IsActivationKeyDown(_activationKeyboardKey, key => GetAsyncKeyState((int)key)))
                {
                    StartSelectionOverlay();
                    e.Handled = true;
                }
                else if (IsActivationKeyDown(repeatKeyboardKey, key => GetAsyncKeyState((int)key)))
                {
                    _ = RepeatCaptureAsync(true);
                    e.Handled = true;
                }
            }
        }

        private void SafeStatus(string msg)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action(() => SafeStatus(msg))); return; }

            // 你已有 lblStatus 在用（監聽中/擷取中），這裡直接沿用
            lblStatus.Text = msg;
            toolTips?.SetToolTip(lblStatus, msg);
            AppendAutomaticLog($"[{DateTime.Now:HH:mm:ss}] {msg}");
            DiagnosticLog.Write("user.status", new { message = msg, game_id = SavedGame?.Id, region_id = SavedRegion?.Id });
        }

        private void StartSelectionOverlay()
        {
            if (isSelecting) return;
            PauseRememberedAuto("玩家框選優先");
            if (!savingNamedRegion) namedRegionActive = false;
            DiagnosticLog.Write("manual.selection_started");
            // 2026-10-18 Steve Peng：快捷框選原會永久停止自動監看；兩條流程保持獨立，選取視窗離開前景後沿原監看繼續。
            isSelecting = true;
            UpdateWorkflowActions();
            CloseOverlay();
            HideCursorHint();
            DwmFlush();
            SelectionForm selector;
            var selectionWindows = ManualSelectionWindows();
            try
            {
                selector = CaptureWithoutAutomaticOverlays(() =>
                {
                    if (!savingNamedRegion) return new SelectionForm(_activationMouseButton);
                    // 2026-12-05 Steve Peng：具名區域只框選已綁定遊戲的當前影像；沿用既有圖片選取器，不讀取其他桌面。
                    // 快捷鍵單次框選仍走原建構式；名稱讓輔助操作工具能辨識新區域選取視窗。
                    var source = CheckSavedWindow(out var client);
                    using var current = source.CaptureManual(client);
                    manualWindowSource = source; manualWindowClient = client;
                    manualWindowStarted = boundGameStarted; manualWindowTitle = boundGameWindow.Title;
                    return new SelectionForm(current, client) { Text = "記憶翻譯區域框選", AccessibleName = "框選目前遊戲內的翻譯區域；Esc取消" };
                });
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("manual.selection_failed", new { exception_type = ex.GetType().Name });
                isSelecting = false;
                preparingLockedRegion = false;
                savingNamedRegion = false; reframingRegionId = null;
                UpdateWorkflowActions();
                SafeStatus("無法框選：" + ex.GetType().Name);
                return;
            }
            activeSelector = selector;
            selector.OnSelectionCompleted += async (img, region) =>
            {
                try
                {
                    if (preparingLockedRegion)
                    {
                        using (img) PrepareLockedSelection(img, region, selectionWindows);
                        return;
                    }
                    RememberManualSelectionWindow(region, selectionWindows);
                    lastCapturedRegion = region;
                    await HandleCapturedImage(img);   // ✅ 等翻譯/流程跑完
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("manual.selection_failed", new { exception_type = ex.GetType().Name });
                    // 避免 async void 事件吃掉例外
                    SafeStatus($"處理失敗：{ex.Message}");
                }
                finally
                {
                    preparingLockedRegion = false;
                    savingNamedRegion = false; reframingRegionId = null;
                    isSelecting = false;
                    UpdateWorkflowActions();
                }
            };

            selector.FormClosed += (s, e) =>
            {
                activeSelector = null;
                if (selector.DialogResult != DialogResult.OK)
                {
                    DiagnosticLog.Write("manual.selection_cancelled", new { sent_to_llm = false });
                    preparingLockedRegion = false;
                    savingNamedRegion = false; reframingRegionId = null;
                    isSelecting = false;
                    SafeStatus("已取消框選");
                    UpdateWorkflowActions();
                }
            };

            selector.Show();
        }

        private void CloseOverlay()
        {
            // 如果 Form1 都快被關了，就不要做事
            if (this.IsDisposed) return;

            // 全域 hook 可能不在 UI thread：一律轉回 UI thread 做 Close/Dispose
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke(new Action(CloseOverlay)); }
                catch { /* 可能正在關閉程式，忽略 */ }
                return;
            }

            // 用 local snapshot，避免 _overlay 在中途被別的地方設成 null
            var ov = _overlay;
            if (ov == null) return;

            // 先把欄位清掉，避免 re-entrancy（例如 Close() 觸發 FormClosed 又來 CloseOverlay）
            _overlay = null;

            try
            {
                if (!ov.IsDisposed)
                {
                    ov.Close();   // 讓它正常走關閉流程
                }
            }
            catch
            {
                // close 途中被關/被 dispose 都可能，吞掉即可
            }
            finally
            {
                try { ov.Dispose(); } catch { }
            }
        }

        private void UpdateTokensUi(GeminiUsage usage)
        {
            if (IsDisposed) return;

            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => UpdateTokensUi(usage)));
                return;
            }

            if (lblTokens == null) return;

            if (usage == null)
            {
                lblTokens.Text = "Tokens: -";
                return;
            }

            string p = usage.PromptTokenCount?.ToString() ?? "-";
            string c = usage.CandidatesTokenCount?.ToString() ?? "-";
            string t = usage.TotalTokenCount?.ToString() ?? "-";

            string th = usage.ThoughtsTokenCount?.ToString();
            string tool = usage.ToolUsePromptTokenCount?.ToString();
            string cache = usage.CachedContentTokenCount?.ToString();

            var extra = new List<string>();
            if (!string.IsNullOrEmpty(th)) extra.Add($"thoughts={th}");
            if (!string.IsNullOrEmpty(tool)) extra.Add($"tool={tool}");
            if (!string.IsNullOrEmpty(cache)) extra.Add($"cache={cache}");

            lblTokens.Text = extra.Count == 0
                ? $"Tokens: prompt={p}, out={c}, total={t}"
                : $"Tokens: prompt={p}, out={c}, {string.Join(", ", extra)}, total={t}";
        }

        // 2026-10-11 Steve Peng：手動位置原本全部當對話；有重複列欄及獨立前導圖元時共用選單字級。
        // 輸入為同次 LLM 的完整位置及原圖；只回傳本機已證明的保護框，不改文字、位置或存檔種類。
        private static IReadOnlyList<RectangleF> ManualMenuLeadingGraphics(Bitmap source, IReadOnlyList<RectangleF> areas, Color panel, int tolerance)
        {
            var rows = new List<List<RectangleF>>();
            foreach (var area in areas.OrderBy(a => a.Y + a.Height / 2).ThenBy(a => a.X))
            {
                var row = rows.LastOrDefault();
                if (row == null || Math.Abs(area.Y + area.Height / 2 - row.Average(a => a.Y + a.Height / 2)) >
                    Math.Min(area.Height, row.Min(a => a.Height)) / 2)
                { row = new List<RectangleF>(); rows.Add(row); }
                row.Add(area);
            }
            if (rows.Count < 3 || rows.Count > 12) return Array.Empty<RectangleF>();
            int columns = rows[0].Count;
            if (columns < 1 || columns > 2 || rows.Any(row => row.Count != columns)) return Array.Empty<RectangleF>();
            rows = rows.Select(row => row.OrderBy(a => a.X).ToList()).ToList();
            float glyphWidth = areas.Select(a => a.Height * source.Height / source.Width).OrderBy(value => value).ElementAt(areas.Count / 2);
            var centers = rows.Select(row => row.Average(a => a.Y + a.Height / 2)).ToArray();
            var cells = new List<RectangleF>();
            for (int row = 0; row < rows.Count; row++)
            {
                float top = row == 0 ? Math.Max(0, rows[row].Min(a => a.Top) - (centers[1] - centers[0]) / 4) : (centers[row - 1] + centers[row]) / 2;
                float bottom = row == rows.Count - 1 ? Math.Min(1, rows[row].Max(a => a.Bottom) + (centers[row] - centers[row - 1]) / 4) : (centers[row] + centers[row + 1]) / 2;
                for (int column = 0; column < columns; column++)
                {
                    float left = column == 0 ? Math.Max(0, rows.Min(items => items[column].Left) - glyphWidth * 2) :
                        rows.Average(items => (items[0].Right + items[1].Left) / 2);
                    float right = column == columns - 1 ? Math.Min(1, rows.Max(items => items[column].Right) + glyphWidth) :
                        rows.Average(items => (items[0].Right + items[1].Left) / 2);
                    if (right <= left || bottom <= top) return Array.Empty<RectangleF>();
                    cells.Add(RectangleF.FromLTRB(left, top, right, bottom));
                }
            }
            return TextRegionMap.LeadingGraphics(source, cells, columns, panel, tolerance);
        }

        private void DrawTranslatedText(string translated, Rectangle region, float sourceGlyphHeight, MenuTranslation.LayoutResult layout = null,
            Bitmap sourceImage = null, bool opaque = false)
        {
            if (string.IsNullOrWhiteSpace(translated)) return;
            lastManualReaderText = translated; lastManualReaderRegion = region;
            // 2026-12-06 Steve Peng：文章原位入口沒有遊戲來源，記入新raw時清除前一筆遊戲快照歸屬。
            lastManualReaderGameId = lastManualReaderRegionId = lastManualReaderCategory = null;
            lastManualReaderContext = null; lastManualReaderPng = null;
            if (PresentationMode == TranslationPresentationMode.Reader)
            { CloseOverlay(); ShowManualReader(translated, region, sourceImage); return; }

            CloseOverlay(); // ✅ 統一用安全版

            int durationMs = GetOverlayDurationMs();
            if (layout == null)
                _overlay = new TranslationOverlayForm(translated, region, durationMs, btnOverlayTextColor.BackColor,
                    btnOverlayBackgroundColor.BackColor, opaque ? 1 : (double)numOverlayOpacity.Value / 100,
                    (float)numOverlayMaxFont.Value, (float)numOverlayMinFont.Value);
            else
            {
                // 2026-10-11 Steve Peng：手動譯文原本整區置中；沿用既有原位 renderer，不另建排版引擎。
                // 位置不完整時保留完整譯文及本機字高，回到單段顯示；不能猜缺失格子的位置。
                bool positioned = layout.Areas?.Count == layout.Lines.Count && layout.Areas.All(a => !a.IsEmpty);
                IReadOnlyList<RectangleF> areas = positioned ? layout.Areas : new[] { new RectangleF(0, 0, 1, 1) };
                IReadOnlyList<string> lines = positioned ? layout.Lines : new[] { translated };
                var descriptor = new TranslationRegion { Name = "手動翻譯", Bounds = new RectangleF(0, 0, 1, 1), Kind = RegionKind.Dialogue,
                    PanelColorArgb = sourceImage == null ? btnOverlayBackgroundColor.BackColor.ToArgb() : SampleProfilePanelColor(sourceImage).ToArgb(),
                    Style = new OverlayStyle { ForegroundArgb = btnOverlayTextColor.BackColor.ToArgb(), BackgroundArgb = btnOverlayBackgroundColor.BackColor.ToArgb(),
                        FontSize = (float)numOverlayMaxFont.Value, MinimumFontSize = (float)numOverlayMinFont.Value } };
                var leadingGraphics = positioned && sourceImage != null ? ManualMenuLeadingGraphics(sourceImage, areas,
                    Color.FromArgb(descriptor.PanelColorArgb), descriptor.BackgroundTolerance) : Array.Empty<RectangleF>();
                descriptor.MatchedGraphics = leadingGraphics;
                var heights = areas.Select((a, i) => positioned && layout.GlyphHeightFractions[i] * region.Height >= 6 &&
                    layout.GlyphHeightFractions[i] <= a.Height ? layout.GlyphHeightFractions[i] * region.Height : sourceGlyphHeight).ToArray();
                var pitches = areas.Select((a, i) => positioned && layout.LinePitchFractions[i] * region.Height >= heights[i] &&
                    layout.LinePitchFractions[i] <= a.Height ? layout.LinePitchFractions[i] * region.Height : 0).ToArray();
                var metrics = new SourceTextMetrics { SourceWidth = region.Width, SourceHeight = region.Height,
                    VisibleGlyphHeights = heights, LinePitches = pitches, Confidence = .7f };
                var overlay = new RegionOverlayForm(region, btnOverlayBackgroundColor.BackColor);
                overlay.Opacity = Math.Clamp((double)numOverlayOpacity.Value / 100, .2, 1);
                var sourceFeature = sourceImage == null ? null : TextRegionMap.Analyze(sourceImage, descriptor);
                var safe = sourceFeature?.HasText == true ? sourceFeature.SafeAreas ?? sourceFeature.TextAreas : null;
                overlay.UpdateTranslation(descriptor, region, lines, textAreas: areas, safeAreas: safe, sourceMetrics: metrics,
                    sourceImage: sourceImage, uniformMenuFont: leadingGraphics.Count > 0, fitManualToBox: true);
                _overlay = overlay;
                if (durationMs > 0)
                {
                    var timer = new Timer { Interval = durationMs };
                    timer.Tick += (_, _) => overlay.Close();
                    overlay.FormClosed += (_, _) => { timer.Stop(); timer.Dispose(); };
                    timer.Start();
                }
            }

            // 可選但建議：overlay 自己關閉後，把引用清掉，避免你後面判斷 _overlay 時卡在已 disposed 的物件
            _overlay.FormClosed += (s, e) =>
            {
                if (ReferenceEquals(_overlay, s)) _overlay = null;
            };

            if (PresentationMode == TranslationPresentationMode.InPlaceFirst &&
                (_overlay is RegionOverlayForm fitted && (fitted.HasOverflow || fitted.PaintingDegraded) ||
                 _overlay is TranslationOverlayForm simple && simple.HasOverflow))
                ShowManualReader(translated, region, sourceImage);
            else if (PresentationWindowsEnabled) _overlay.Show();
        }

        private int GetOverlayDurationMs()
        {
            if (chkOverlayPinned.Checked) return 0;
            int sec = 10;
            try { sec = (int)numOverlaySeconds.Value; } catch { }
            sec = Math.Max(1, sec);
            return sec * 1000;
        }

        private class TranslationOverlayForm : Form
        {
            private readonly string _text;
            private Font _font;

            private readonly int _padding = 12;
            private readonly int _durationMs; // 幾秒後自動消失（可調）
            private readonly Color _textColor;
            private readonly float _maxFontSize;
            private readonly float _minFontSize;
            private Timer _closeTimer;

            private const int WS_EX_TRANSPARENT = 0x20;
            private const int WS_EX_NOACTIVATE = 0x08000000;

            public TranslationOverlayForm(string text, Rectangle region, int durationMs, Color textColor,
                Color backgroundColor, double opacity, float maxFontSize, float minFontSize)
            {
                _text = text ?? "";
                _durationMs = durationMs == 0 ? 0 : Math.Max(200, durationMs);
                _textColor = textColor;
                // 2026-10-13 Steve Peng：原文高度曾限制手動字級；此處只保存使用者 pt 範圍，依完整選框搜尋。
                if (!float.IsFinite(maxFontSize) || !float.IsFinite(minFontSize) || minFontSize < 6F ||
                    minFontSize > maxFontSize || maxFontSize > 128F) throw new ArgumentException("手動字級範圍無效。");
                _maxFontSize = maxFontSize;
                _minFontSize = minFontSize;

                AutoScaleMode = AutoScaleMode.None;
                StartPosition = FormStartPosition.Manual;
                Bounds = region;

                FormBorderStyle = FormBorderStyle.None;
                TopMost = true;
                ShowInTaskbar = false;

                BackColor = backgroundColor;
                Opacity = Math.Clamp(opacity, 0.2, 1);

                // 視窗建立後再算字型（此時 ClientSize 才準）
                Shown += (s, e) =>
                {
                    UpdateFontToFit();
                    StartAutoCloseTimer();
                    Invalidate();
                };
            }

            // 更保險：不搶焦點
            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            private void StartAutoCloseTimer()
            {
                _closeTimer?.Stop();
                _closeTimer?.Dispose();

                if (_durationMs == 0) return;

                _closeTimer = new Timer();
                _closeTimer.Interval = _durationMs;
                _closeTimer.Tick += (s, e) =>
                {
                    _closeTimer.Stop();
                    Close();
                };
                _closeTimer.Start();
            }

            // 2026-11-30 Steve Peng：混合呈現只補救完整譯文放不下的情況，沿用原快捷量字與使用者最低字級。
            // 不改原位置模式的字級搜尋、來源裁區或鍵鼠入口；獨立視窗不授予原位置畫權。
            internal bool HasOverflow
            {
                get
                {
                    var area = new Size(Math.Max(1, ClientSize.Width - _padding * 2),
                        Math.Max(1, ClientSize.Height - _padding * 2));
                    using var minimum = new Font("Microsoft JhengHei", _minFontSize, FontStyle.Bold, GraphicsUnit.Point);
                    var measured = TextRenderer.MeasureText(_text, minimum, area,
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.TextBoxControl);
                    return measured.Width > area.Width || measured.Height > area.Height;
                }
            }

            private void UpdateFontToFit()
            {
                // 你可改字型：日文/中文建議微軟正黑體 / Meiryo / Yu Gothic
                string fontName = "Microsoft JhengHei";
                var style = FontStyle.Bold;

                var available = new Size(
                    Math.Max(1, ClientSize.Width - _padding * 2),
                    Math.Max(1, ClientSize.Height - _padding * 2)
                );

                float best = FindBestFontSize(_text, fontName, style, available,
                    min: _minFontSize, max: _maxFontSize);

                _font?.Dispose();
                _font = new Font(fontName, best, style, GraphicsUnit.Point);
            }

            private static float FindBestFontSize(string text, string fontName, FontStyle style, Size area, float min, float max)
            {
                if (string.IsNullOrWhiteSpace(text))
                    return min;

                // 用 1pt 精度即可（要更細可改 0.5）
                float low = min, high = max, best = min;

                var flags = TextFormatFlags.WordBreak
                          | TextFormatFlags.NoPadding
                          | TextFormatFlags.TextBoxControl;

                for (int i = 0; i < 12; i++) // 12 次二分搜尋很夠
                {
                    float mid = (low + high) / 2f;

                    using (var f = new Font(fontName, mid, style, GraphicsUnit.Point))
                    {
                        // MeasureText 會依 area 寬度自動換行，回傳需要的高度
                        Size measured = TextRenderer.MeasureText(text, f, area, flags);

                        bool fits = measured.Width <= area.Width && measured.Height <= area.Height;

                        if (fits)
                        {
                            best = mid;
                            low = mid;
                        }
                        else
                        {
                            high = mid;
                        }
                    }
                }

                return Math.Max(min, best);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);

                if (_font == null) return;

                var rect = Rectangle.Inflate(ClientRectangle, -_padding, -_padding);

                var flags = TextFormatFlags.HorizontalCenter
                          | TextFormatFlags.VerticalCenter
                          | TextFormatFlags.WordBreak
                          | TextFormatFlags.NoPadding
                          | TextFormatFlags.TextBoxControl;

                // 用 TextRenderer 畫字，跟 MeasureText 一致（避免你遇到「算得出來但畫不出來」的落差）
                TextRenderer.DrawText(e.Graphics, _text, _font, rect, _textColor, flags);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _font?.Dispose();
                    _closeTimer?.Stop();
                    _closeTimer?.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private class CursorHintForm : Form
        {
            private readonly Label _label;

            public CursorHintForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                Padding = new Padding(0);

                _label = new Label
                {
                    AutoSize = true,
                    ForeColor = Color.White,
                    BackColor = Color.IndianRed,
                    Font = new Font("Microsoft JhengHei", 10f, FontStyle.Bold),
                    Padding = new Padding(10, 6, 10, 6)
                };

                Controls.Add(_label);
            }

            protected override bool ShowWithoutActivation => true;

            public void UpdateMessage(string text, Color backColor, Point cursorPos)
            {
                _label.Text = text;
                _label.BackColor = backColor;
                Location = new Point(cursorPos.X + 14, cursorPos.Y + 14);
            }
        }

        private class QuotaBoardForm : Form
        {
            private readonly DataGridView _grid;
            private readonly Label _title;
            private readonly Label _summary;
            private readonly TextBox _details;
            private readonly Button _btnRefresh;
            private readonly LinkLabel _officialLink;
            private Dictionary<string, OfficialQuotaSnapshot> _official = new Dictionary<string, OfficialQuotaSnapshot>();

            // 2026-10-05 Steve Peng：保留原視窗大小，將舊估算上限改為本機紀錄及官方額度說明。
            // 輸入 refresh 刷新本機與支援的官方用量；openLink 沿用既有開瀏覽器事件，不讀官網帳號資料。
            public QuotaBoardForm(Action refresh, LinkLabelLinkClickedEventHandler openLink, Func<Task> queryOpenAi)
            {
                Text = "LLM 今日使用量";
                Width = 980;
                Height = 520;
                StartPosition = FormStartPosition.CenterParent;

                _title = new Label
                {
                    Bounds = new Rectangle(12, 12, 490, 24),
                    Text = "LLM 今日使用量"
                };

                _btnRefresh = new Button
                {
                    Text = "重新整理",
                    Width = 90,
                    Height = 24,
                    Location = new Point(860, 8)
                };
                _btnRefresh.Click += (s, e) => refresh();
                _officialLink = new LinkLabel { Bounds = new Rectangle(700, 12, 148, 24), Text = "官方用量網站", Enabled = false };
                _officialLink.LinkClicked += openLink;
                var openAiLimits = new Button { Text = "OpenAI 專案額度…", Bounds = new Rectangle(531, 10, 155, 27) };
                openAiLimits.Click += async (s, e) =>
                {
                    openAiLimits.Enabled = false;
                    try { await queryOpenAi(); }
                    finally { if (!openAiLimits.IsDisposed) openAiLimits.Enabled = true; }
                };

                var note = new Label
                {
                    Bounds = new Rectangle(12, 42, 940, 40),
                    Text = "本機紀錄只統計收到結果的翻譯嘗試；途中取消、快取及設定頁測試未計入。\r\nGroq 與 OpenAI 顯示最近回報的限流額度。"
                };
                _summary = new Label { Bounds = new Rectangle(12, 86, 940, 24) };

                _grid = new DataGridView
                {
                    Location = new Point(12, 116),
                    Width = 940,
                    Height = 238,
                    ReadOnly = true,
                    AllowUserToAddRows = false,
                    AllowUserToDeleteRows = false,
                    AllowUserToResizeRows = false,
                    RowHeadersVisible = false,
                    SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                    MultiSelect = false,
                    AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None
                };

                var columns = new (string Name, string Header, int Width)[]
                {
                    ("Priority", "順位", 45), ("Provider", "供應商", 104), ("State", "目前狀態", 112),
                    ("Model", "模型 ID", 158), ("RecordedRequests", "本機紀錄", 70),
                    ("UsedSuccessRequests", "成功", 52), ("UsedFailedRequests", "失敗", 52),
                    ("UsedTotalTokens", "總 Tokens", 92)
                };
                foreach (var column in columns)
                    _grid.Columns.Add(new DataGridViewTextBoxColumn
                    {
                        Name = column.Name, HeaderText = column.Header, Width = column.Width,
                        SortMode = DataGridViewColumnSortMode.NotSortable
                    });
                _grid.Columns["RecordedRequests"].ToolTipText = "本機今日收到結果的翻譯嘗試：成功加失敗。途中取消、快取及設定頁測試未計入。";
                _grid.Columns["Model"].Width += 134;
                _details = new TextBox
                {
                    Bounds = new Rectangle(12, 366, 940, 104), Multiline = true, ReadOnly = true,
                    ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window,
                    AccessibleName = "選定模型的本機用量明細"
                };
                _grid.SelectionChanged += (s, e) => UpdateSelectedDetails();
                Controls.AddRange(new Control[] { _title, _btnRefresh, _officialLink, openAiLimits, note, _summary, _grid, _details });
            }

            public void UpdateRows(List<DailyQuotaEntry> rows, List<LlmCredential> providers,
                HashSet<LlmProvider> enabled, HashSet<LlmProvider> available, DateTime now, Dictionary<string, OfficialQuotaSnapshot> official = null)
            {
                _official = official ?? new Dictionary<string, OfficialQuotaSnapshot>();
                string selected = _grid.SelectedRows.Count == 0 ? null :
                    UsageKey((DailyQuotaEntry)_grid.SelectedRows[0].Tag);
                _title.Text = $"LLM 今日使用量（{now:yyyy-MM-dd}；更新 {now:HH:mm:ss}）";
                _summary.Text = $"本機收到結果 {rows.Sum(r => (long)r.UsedSuccessRequests + r.UsedFailedRequests)} 次　" +
                    $"成功 {rows.Sum(r => (long)r.UsedSuccessRequests)}　失敗 {rows.Sum(r => (long)r.UsedFailedRequests)}　" +
                    $"總 Tokens {rows.Sum(r => (long)r.UsedTotalTokens)}　選取一列可查看輸入／輸出 Tokens 及最後錯誤。";
                _grid.Rows.Clear();

                for (int i = 0; i < providers.Count; i++)
                {
                    var provider = providers[i];
                    string id = DailyQuotaTracker.MapProvider(provider.Provider, provider.Model);
                    var current = rows.FirstOrDefault(r => SameUsage(r, id, provider.Model)) ??
                        new DailyQuotaEntry { Provider = id, Model = provider.Model };
                    string status = !enabled.Contains(provider.Provider) ? "停用" :
                        string.IsNullOrWhiteSpace(provider.Model) ? "啟用 · 未選模型" :
                        available.Contains(provider.Provider) ? "啟用 · 就緒" : "啟用 · 未就緒";
                    AddRow(current, (i + 1).ToString(), provider.DisplayName, status);
                    foreach (var earlier in rows.Where(r => string.Equals(r.Provider, id, StringComparison.OrdinalIgnoreCase) &&
                        !SameUsage(r, id, provider.Model) && (r.UsedSuccessRequests > 0 || r.UsedFailedRequests > 0)))
                        AddRow(earlier, "—", provider.DisplayName, "今日曾使用");
                }
                foreach (var legacy in rows.Where(r => !providers.Any(p =>
                    string.Equals(DailyQuotaTracker.MapProvider(p.Provider, p.Model), r.Provider, StringComparison.OrdinalIgnoreCase))))
                    AddRow(legacy, "—", legacy.Provider, "既有紀錄");
                _grid.ClearSelection();
                var row = _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => UsageKey((DailyQuotaEntry)r.Tag) == selected) ??
                    _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault();
                if (row != null) { _grid.CurrentCell = row.Cells[0]; row.Selected = true; }
                UpdateSelectedDetails();
            }

            private static bool SameUsage(DailyQuotaEntry entry, string provider, string model) =>
                string.Equals(entry.Provider?.Trim(), provider?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.Model?.Trim(), model?.Trim(), StringComparison.OrdinalIgnoreCase);

            private static string UsageKey(DailyQuotaEntry entry) => (entry.Provider + "|" + entry.Model).ToLowerInvariant();

            private void AddRow(DailyQuotaEntry entry, string priority, string provider, string status)
            {
                int index = _grid.Rows.Add(priority, provider, status,
                    string.IsNullOrWhiteSpace(entry.Model) ? "未選模型" : entry.Model,
                    (long)entry.UsedSuccessRequests + entry.UsedFailedRequests, entry.UsedSuccessRequests,
                    entry.UsedFailedRequests, entry.UsedTotalTokens);
                var row = _grid.Rows[index];
                row.Tag = entry;
                row.Cells["Model"].ToolTipText = entry.Model;
                row.Cells["State"].ToolTipText = status == "啟用 · 未就緒" ? "請在 LLM 設定檢查 API key 與所選模型是否可用。" : status;
                if (status == "停用" || priority == "—") row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
            }

            private void UpdateSelectedDetails()
            {
                if (_grid.SelectedRows.Count == 0 || _grid.SelectedRows[0].Tag is not DailyQuotaEntry entry)
                { _details.Text = "選取供應商或模型可查看明細。"; _officialLink.Enabled = false; return; }
                string url = OfficialQuota.WebUrl(entry.Provider);
                _officialLink.Links.Clear();
                _officialLink.Enabled = url != null;
                if (url != null) _officialLink.Links.Add(0, _officialLink.Text.Length, url);
                _details.Text = $"模型 ID：{(string.IsNullOrWhiteSpace(entry.Model) ? "未選模型" : entry.Model)}\r\n" +
                    $"輸入 Tokens：{entry.UsedPromptTokens}　輸出 Tokens：{entry.UsedOutputTokens}　總 Tokens：{entry.UsedTotalTokens}\r\n" +
                    $"最後錯誤：{(string.IsNullOrWhiteSpace(entry.LastError) ? "無" : entry.LastError)}\r\n" +
                    "Tokens 只累計成功結果中服務提供的數值；未回報的 Tokens 無法推算。";
                if (_official.TryGetValue(entry.Provider + "|" + entry.Model, out var quota))
                {
                    string official = OfficialQuota.Details(quota, DateTimeOffset.Now);
                    if (official.Length > 0) _details.AppendText("\r\n" + official);
                }
                if (entry.Provider == "openai")
                    _details.AppendText("\r\nOpenAI 的帳單與組織用量請查看「官方用量網站」。未收到限流標頭時，可先執行「測試翻譯」。");
            }
        }

        private void linkLabel1_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            string url = e.Link.LinkData as string ?? e.Link.ToString();
            if (string.IsNullOrWhiteSpace(url)) return;

            try
            {
                // 使用 ProcessStartInfo 確保以預設瀏覽器開啟
                var psi = new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true };
                System.Diagnostics.Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("無法開啟網址: " + ex.Message);
            }
        }
    }
}
