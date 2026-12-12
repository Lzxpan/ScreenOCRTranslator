using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private readonly TextBox txtApiKey_OllamaCloud = new TextBox();
        private readonly ComboBox cmbModel_OllamaCloud = new ComboBox();
        private readonly TextBox txtOllamaModelName = new TextBox { Dock = DockStyle.Fill, MaxLength = 80,
            PlaceholderText = "顯示名稱", AccessibleName = "Ollama Cloud 模型顯示名稱" };
        private List<OllamaModelDefinition> ollamaModels = OllamaModels.BuiltIns();
        private string editingOllamaModelId;
        private Button ollamaModelAdd;
        private OllamaModelDefinition SelectedOllamaModel => cmbModel_OllamaCloud.SelectedItem as OllamaModelDefinition;

        // 2026-10-05 Steve Peng：沿用 AddProviderControls 的同一列、尺寸、保存與測試按鈕。
        // 只在 Ollama 的既有新增模型列補名稱與模型選項，不在 Form 內建立 API request。
        private void ConfigureOllamaModelControls(TableLayoutPanel area, TextBox idInput, Label status)
        {
            ollamaModelAdd = (Button)area.GetControlFromPosition(2, 3);
            area.Controls.Remove(idInput);
            var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            fields.Controls.Add(txtOllamaModelName, 0, 0); fields.Controls.Add(idInput, 1, 0);
            area.Controls.Add(fields, 1, 3);
            var options = new Button { Text = "模型選項", Dock = DockStyle.Fill, AccessibleName = "Ollama Cloud 模型選項" };
            var menu = new ContextMenuStrip(components);
            menu.Items.Add("編輯選定自訂模型…", null, (s, e) =>
            {
                var selected = SelectedOllamaModel;
                if (selected == null || selected.BuiltIn) { SetTestStatus(status, "只能編輯使用者新增的模型"); return; }
                editingOllamaModelId = selected.Id; txtOllamaModelName.Text = selected.DisplayName; idInput.Text = selected.Id;
                ollamaModelAdd.Text = "保存";
                SetTestStatus(status, "修改名稱或 ID 後按「保存」；移除或重新選模型可取消編輯");
                txtOllamaModelName.Focus();
            });
            menu.Items.Add("同步 Cloud 模型可用狀態", null, async (s, e) => await SyncOllamaModelsAsync(status));
            menu.Items.Add("恢復隱藏的內建模型", null, (s, e) =>
            {
                foreach (var item in ollamaModels.Where(m => m.BuiltIn)) item.Disabled = false;
                ReloadOllamaModelItems(SelectedOllamaModel?.Id); SaveSettingsFromUi();
                SetTestStatus(status, "已恢復內建清單；自訂模型保留");
            });
            options.Click += (s, e) => menu.Show(options, 0, options.Height);
            area.Controls.Add(options, 4, 3);
            toolTips.SetToolTip(options, "編輯自訂模型、同步 Cloud 可用狀態，或恢復隱藏的內建模型。同步不會送出翻譯圖片。");
            toolTips.SetToolTip(area.GetControlFromPosition(3, 3), "移除自訂模型；內建模型只隱藏，可從「模型選項」恢復。變更立即保存。");
            cmbModel_OllamaCloud.DisplayMember = nameof(OllamaModelDefinition.SelectionLabel);
            cmbModel_OllamaCloud.SelectedIndexChanged += (s, e) => { editingOllamaModelId = null; ollamaModelAdd.Text = "新增"; ShowOllamaModelHint(status); };
        }

        private void LoadOllamaModels()
        {
            try { ollamaModels = OllamaModels.Read(Properties.Settings.Default.OllamaModelsJson); }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException)
            { ollamaModels = OllamaModels.BuiltIns(); SafeStatus("Ollama 模型清單無法讀取，已載入內建值"); }
            ReloadOllamaModelItems(Properties.Settings.Default.ModelName_OllamaCloud);
        }

        private void ReloadOllamaModelItems(string selectedId)
        {
            bool wasLoading = loadingModels; loadingModels = true;
            cmbModel_OllamaCloud.Items.Clear();
            cmbModel_OllamaCloud.Items.AddRange(ollamaModels.Where(m => !m.Disabled).Cast<object>().ToArray());
            SelectOllamaModel(selectedId);
            loadingModels = wasLoading;
        }

        private void SelectOllamaModel(string id)
        {
            var selected = cmbModel_OllamaCloud.Items.Cast<OllamaModelDefinition>().FirstOrDefault(m => m.Id == id);
            cmbModel_OllamaCloud.SelectedItem = selected;
            if (selected == null) cmbModel_OllamaCloud.SelectedIndex = -1;
        }

        private LlmCredential BuildOllamaCredential(bool forTest = false)
        {
            var selected = SelectedOllamaModel;
            if (string.IsNullOrWhiteSpace(txtApiKey_OllamaCloud.Text) || selected == null ||
                (!forTest && (!selected.SupportsVision || selected.Availability == ModelAvailability.Unavailable))) return null;
            return new LlmCredential { Provider = LlmProvider.OllamaCloud, ApiKey = txtApiKey_OllamaCloud.Text.Trim(),
                Model = selected.Id, BaseUrl = OllamaCloudClient.ApiBaseUrl, DisplayName = "Ollama Cloud" };
        }

        private void ShowOllamaModelHint(Label status)
        {
            var selected = SelectedOllamaModel;
            if (selected == null) { status.Text = "尚未選取模型；請選擇模型後儲存設定。"; return; }
            string note = (selected.Recommended ? "建議 · " : "") + (selected.SupportsVision ? "Vision · " : "圖片支援尚未確認 · ") +
                (selected.FreeTierStatus == ModelFreeTierStatus.FreeStarter ? "Free Starter（額度有限）" : "可能需要 credits；免費額度未確認") + " · ID：" + selected.Id;
            if (selected.Availability == ModelAvailability.Unavailable) note = "Cloud 清單未列出此 ID，自動翻譯會略過；可用「測試翻譯」確認。 " + note;
            status.Text = note;
            toolTips.SetToolTip(status, note + "\r\n" + selected.Description);
        }

        private void SaveOllamaModel(TextBox idInput, Label status)
        {
            try
            {
                string id = idInput.Text.Trim();
                OllamaModels.AddOrEdit(ollamaModels, editingOllamaModelId, txtOllamaModelName.Text.Trim(), id);
                ReloadOllamaModelItems(id); txtOllamaModelName.Clear(); idInput.Clear(); editingOllamaModelId = null;
                SaveSettingsFromUi(); ShowOllamaModelHint(status);
            }
            catch (ArgumentException ex) { SetTestStatus(status, ex.Message); }
        }

        private void RemoveOllamaModel(Label status)
        {
            if (SelectedOllamaModel == null) return;
            bool builtIn = SelectedOllamaModel.BuiltIn;
            OllamaModels.Remove(ollamaModels, SelectedOllamaModel.Id);
            editingOllamaModelId = null; txtOllamaModelName.Clear();
            ReloadOllamaModelItems(null); SaveSettingsFromUi();
            SetTestStatus(status, builtIn ? "內建模型已隱藏；可從「模型選項」恢復" : "自訂模型已移除");
        }

        // 輸入為既有狀態列；只由 adapter 取得 IDs，再合併狀態。取消、測試忙碌與保存沿用既有流程。
        private async Task SyncOllamaModelsAsync(Label status)
        {
            if (isSelecting) { SetTestStatus(status, "請先完成或取消目前操作"); return; }
            if (string.IsNullOrWhiteSpace(txtApiKey_OllamaCloud.Text)) { SetTestStatus(status, "請輸入 API key"); txtApiKey_OllamaCloud.Focus(); return; }
            isSelecting = true; PauseAutomaticTranslation("已切換模型同步");
            requestCancellation = new CancellationTokenSource(); var token = requestCancellation.Token;
            UpdateWorkflowActions(); SetTestStatus(status, "同步 Cloud 模型可用狀態中...");
            try
            {
                await automaticTask;
                var result = await new OllamaCloudClient(txtApiKey_OllamaCloud.Text.Trim(), SelectedOllamaModel?.Id ?? OllamaModels.DefaultModelId).FetchModelsAsync(token);
                if (result.Error != null || result.ModelIds == null) { SetTestStatus(status, result.Error ?? "模型清單無法讀取；原設定保留"); return; }
                string selected = SelectedOllamaModel?.Id;
                OllamaModels.ApplyAvailability(ollamaModels, result.ModelIds); ReloadOllamaModelItems(selected); SaveSettingsFromUi();
                int unknown = result.ModelIds.Count(id => !ollamaModels.Any(m => m.Id == id));
                SetTestStatus(status, "可用狀態已同步；未列出的模型保留並標示不可用。" + (unknown > 0 ? "另有 " + unknown + " 個未收錄 ID，可確認圖片支援後手動新增。" : ""));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { SetTestStatus(status, "已取消同步；原設定保留"); }
            catch (Exception ex) { DiagnosticLog.Write("models.sync_failed", new { provider = "OllamaCloud", exception_type = ex.GetType().Name }); SetTestStatus(status, "同步失敗；原設定保留"); }
            finally { requestCancellation.Dispose(); requestCancellation = null; isSelecting = false; UpdateWorkflowActions(); }
        }
    }
}
