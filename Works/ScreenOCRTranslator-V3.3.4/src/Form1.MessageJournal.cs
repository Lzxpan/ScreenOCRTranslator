using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Newtonsoft.Json;

namespace ScreenOCRTranslator
{
    internal sealed record MessageJournalRow(long Number, string Id, string Category, DateTimeOffset CapturedAt,
        DateTimeOffset ReceivedAt, string SourceId, string SourceImage, Rectangle Region, string Text, string Status,
        string GameId = null, string GameName = null, string RegionId = null, DateTimeOffset RequestedAt = default)
    {
        // 2026-12-08 Steve Peng：舊紀錄未保存層級，明記UNKNOWN；新模板不冒充本次API完整含數值回覆。
        public string CacheLayer { get; init; } = "UNKNOWN";
        public string CacheSourceKey { get; init; }
        public string CacheSourceRequestId { get; init; }
        public string OriginalApiText { get; init; }
        public string CacheEvidence { get; init; }
    }

    public partial class Form1
    {
        internal static readonly string[] MessageCategories = { "一般", "對話", "戰鬥", "選單", "物品／魔法", "人物狀態" };
        private readonly ComboBox messageCategory = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
        private readonly ComboBox journalGameScope = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 108, AccessibleName = "歷史遊戲範圍" };
        private readonly Dictionary<string, MessageJournalRow> messageJournal = new(StringComparer.Ordinal);
        private bool messageJournalLoaded;
        private string messageJournalWarning;
        private long messageNumber;
        private bool journalReaderActive;
        private string MessageJournalDirectory => Path.Combine(Path.GetDirectoryName(profileStore.FilePath), "訊息紀錄");
        private string MessageJournalFile => Path.Combine(MessageJournalDirectory, "messages.jsonl");
        private readonly ComboBox mainJournalScope = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 108, AccessibleName = "翻譯紀錄遊戲範圍" };
        private readonly ComboBox mainJournalCategory = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 108, AccessibleName = "翻譯紀錄分類" };
        private readonly CheckBox mainJournalRaw = new() { Text = "原始譯文", AutoSize = true };
        private readonly PictureBox mainJournalImage = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(242, 244, 245) };
        private readonly Label mainJournalStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        private bool refreshingMainJournal;
        private MessageJournalRow SelectedJournalRow => historyGrid.CurrentRow?.Tag as MessageJournalRow;

        private Control BuildMessageJournalControls()
        {
            var panel = new Panel { Dock = DockStyle.Fill };
            panel.Controls.Add(new Label { Text = "框選完整面板；可先按「預先框選」設定尚未出現的訊息位置。", Dock = DockStyle.Top, Height = 18 });
            var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 26, WrapContents = false };
            row.Controls.Add(new Label { Text = "紀錄分類", AutoSize = true, Margin = new Padding(0, 4, 6, 0) });
            messageCategory.Items.AddRange(MessageCategories); messageCategory.SelectedIndex = 0;
            row.Controls.Add(messageCategory);
            var view = new Button { Text = "查看紀錄", Width = 88, Height = 24 };
            view.Click += (_, _) =>
            {
                DiagnosticLog.Write("reader.history_requested",new {game_id=SavedGame?.Id,category=messageCategory.SelectedItem as string});
                Rectangle obstruction = manualWindowSource != null && manualWindowSource.TryGetClientBounds(out var client, false) ? client : Bounds;
                journalReaderActive = true; readerDismissed = false;
                ShowReader("", obstruction, false, "歷史紀錄 · 數值非即時", structuredContent: true);
                translationReader.SelectMessageJournalCategory(messageCategory.SelectedItem as string ?? "一般");
            };
            row.Controls.Add(view);
            journalGameScope.Items.AddRange(new object[] { "目前遊戲", "未分類", "全部遊戲" }); journalGameScope.SelectedIndex = 0;
            journalGameScope.SelectedIndexChanged += (_, _) => RefreshMessageJournalForGame();
            row.Controls.Add(journalGameScope);
            row.Controls.Add(new Label { Text = "保存即時擷取的快照", AutoSize = true, Margin = new Padding(8, 4, 0, 0) });
            panel.Controls.Add(row); return panel;
        }

        // 2026-12-02 Steve Peng：舊主窗50筆及閱讀窗12筆只是近期視圖，不能作為故事／戰鬥的永久紀錄。
        // 每個來源先記待處理，再以相同ID追加結果；原圖依檔案身分去重，僅供追溯，不以Hash判斷文字內容相同。
        private void LoadMessageJournal()
        {
            if (messageJournalLoaded) return;
            // 舊版歷史唯讀載入為未分類；只有預設新測試目錄讀取舊正本，診斷工作區不碰使用者歷史。
            string parent = Path.GetDirectoryName(Path.GetDirectoryName(profileStore.FilePath));
            string legacy = Path.Combine(parent, "Test-20261202", "訊息紀錄", "messages.jsonl");
            string stage1 = Path.Combine(parent, "Stage1-Test-20261205", "訊息紀錄", "messages.jsonl");
            bool defaultStageRoot = Path.GetFileName(Path.GetDirectoryName(profileStore.FilePath)) == "Stage2-Test";
            foreach (string file in (defaultStageRoot ? new[] { legacy, stage1, MessageJournalFile } : new[] { MessageJournalFile }).Where(File.Exists))
                foreach (string line in File.ReadLines(file))
                {
                    try
                    {
                        var row = JsonConvert.DeserializeObject<MessageJournalRow>(line);
                        if (row == null || string.IsNullOrWhiteSpace(row.Id) || !MessageCategories.Contains(row.Category)) continue;
                        messageJournal[row.Id] = row; messageNumber = Math.Max(messageNumber, row.Number);
                    }
                    catch (JsonException) { DiagnosticLog.Write("message.journal_unreadable_line", new { raw_file_preserved = true }); }
                }
            foreach (var row in messageJournal.Values.Where(row => row.Status == "待翻譯").ToArray())
                messageJournal[row.Id] = row with { Status = "上次未完成（未取得回覆）" };
            messageJournalLoaded = true;
        }

        private MessageJournalRow BeginMessageRecord(string id, string category, string sourceId,
            DateTimeOffset capturedAt, Bitmap image, Rectangle region, bool notify = true,
            string gameId = null, string gameName = null, string regionId = null, DateTimeOffset requestedAt = default)
        {
            try
            {
                LoadMessageJournal(); Directory.CreateDirectory(MessageJournalDirectory);
                using var buffer = new MemoryStream(); image.Save(buffer, ImageFormat.Png);
                byte[] png = buffer.ToArray(); string hash = Convert.ToHexString(SHA256.HashData(png));
                string file = Path.Combine(MessageJournalDirectory, hash + ".png");
                if (!File.Exists(file)) File.WriteAllBytes(file, png);
                var row = new MessageJournalRow(++messageNumber, id, category, capturedAt, default,
                    sourceId, file, region, "", "待翻譯", gameId, gameName, regionId, requestedAt);
                SaveMessageRecord(row, notify); return row;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.ExternalException)
            { messageJournalWarning = "訊息紀錄未能保存：" + ex.GetType().Name; SafeStatus(messageJournalWarning); return null; }
        }

        private void FinishMessageRecord(MessageJournalRow row, string text, string status, bool notify = true)
        {
            if (row == null || messageJournal.TryGetValue(row.Id, out var accepted) && accepted.Status != "待翻譯") return;
            var completed = row with { Text = text ?? "", Status = status, ReceivedAt = DateTimeOffset.Now };
            try { SaveMessageRecord(completed, notify); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                messageJournal[completed.Id] = completed;
                RefreshMessageJournalForGame();
                messageJournalWarning = "譯文已取得，但歷史未能寫入檔案：" + ex.GetType().Name;
                SafeStatus(messageJournalWarning);
            }
        }

        private void SaveMessageRecord(MessageJournalRow row, bool notify = true)
        {
            File.AppendAllText(MessageJournalFile, JsonConvert.SerializeObject(row) + Environment.NewLine, new UTF8Encoding(false));
            messageJournal[row.Id] = row;
            if (notify) RefreshMessageJournalForGame();
        }

        private void RestoreMessageJournal()
        {
            try { LoadMessageJournal(); RefreshMessageJournalForGame(); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { SafeStatus("無法讀取訊息紀錄，原檔保留：" + ex.GetType().Name); }
        }

        private void RefreshMessageJournalForGame()
        {
            int scope = Math.Max(0, journalGameScope.SelectedIndex);
            var rows = FilterMessageJournal(messageJournal.Values, scope, SavedGame?.Id).ToArray();
            string scopeId = scope == 2 ? "all" : scope == 1 || SavedGame == null ? "unclassified" : "game:" + SavedGame.Id;
            translationReader?.SetMessageJournal(rows, scopeId);
            RefreshMainMessageJournal(rows);
        }

        // 2026-12-10 Steve Peng：兩個歷史入口使用同一份永久資料與穩定GameId；未知資料維持未分類。
        internal static IEnumerable<MessageJournalRow> FilterMessageJournal(IEnumerable<MessageJournalRow> rows, int scope, string gameId)
            => scope == 2 ? rows : scope == 1 || string.IsNullOrEmpty(gameId)
                ? rows.Where(row => string.IsNullOrEmpty(row.GameId)) : rows.Where(row => row.GameId == gameId);

        private Control BuildPermanentHistoryPage()
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            layout.Controls.Add(mainJournalStatus, 0, 0);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            mainJournalScope.Items.AddRange(new object[] { "目前遊戲", "未分類", "全部遊戲" }); mainJournalScope.SelectedIndex = 0;
            mainJournalCategory.Items.Add("全部分類"); mainJournalCategory.Items.AddRange(MessageCategories); mainJournalCategory.SelectedIndex = 0;
            var copy = new Button { Text = "複製譯文", AutoSize = true, Height = 30 };
            var correction = new Button { Text = "修正中文譯文", AutoSize = true, Height = 30 };
            var glossary = new Button { Text = "原文指定譯名…", AutoSize = true, Height = 30 };
            copy.Click += (_, _) => CopyTranslation(txtHistoryTranslation.SelectedText.Length > 0 ? txtHistoryTranslation.SelectedText : txtHistoryTranslation.Text);
            correction.Click += (_, _) => CorrectSelectedJournal();
            glossary.Click += (_, _) => { if (SelectedJournalRow is { } row) ReaderJournalGlossary(row, txtHistoryTranslation.SelectedText); };
            actions.Controls.AddRange(new Control[] { mainJournalScope, mainJournalCategory, copy, correction, glossary, mainJournalRaw });
            layout.Controls.Add(actions, 0, 1);
            mainJournalScope.SelectedIndexChanged += (_, _) =>
            {
                if (refreshingMainJournal) return;
                journalGameScope.SelectedIndex = mainJournalScope.SelectedIndex;
                RefreshMessageJournalForGame();
            };
            mainJournalCategory.SelectedIndexChanged += (_, _) => RefreshMessageJournalForGame();
            mainJournalRaw.CheckedChanged += (_, _) => RenderSelectedJournal();
            historyGrid.Dock = DockStyle.Fill; historyGrid.ReadOnly = true;
            historyGrid.AllowUserToAddRows = historyGrid.AllowUserToDeleteRows = false;
            historyGrid.MultiSelect = false; historyGrid.RowHeadersVisible = false;
            historyGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            historyGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            historyGrid.BackgroundColor = Color.White;
            historyGrid.Columns.Add("Time", "擷取時間"); historyGrid.Columns.Add("Category", "分類");
            historyGrid.Columns.Add("Game", "遊戲"); historyGrid.Columns.Add("Cache", "來源");
            historyGrid.Columns.Add("Status", "狀態"); historyGrid.Columns.Add("Translation", "譯文");
            historyGrid.Columns[0].FillWeight = 90; historyGrid.Columns[1].FillWeight = 60;
            historyGrid.Columns[2].FillWeight = 95; historyGrid.Columns[3].FillWeight = 55;
            historyGrid.Columns[4].FillWeight = 110; historyGrid.Columns[5].FillWeight = 240;
            historyGrid.SelectionChanged += (_, _) => { if (!refreshingMainJournal) RenderSelectedJournal(); };
            layout.Controls.Add(historyGrid, 0, 2);
            var details = new TabControl { Dock = DockStyle.Fill };
            var translation = new TabPage("譯文"); translation.Controls.Add(txtHistoryTranslation);
            var image = new TabPage("原畫"); image.Controls.Add(mainJournalImage);
            var source = new TabPage("紀錄資料"); source.Controls.Add(txtHistorySource);
            details.TabPages.AddRange(new[] { translation, image, source }); layout.Controls.Add(details, 0, 3);
            TranslationReaderForm.AttachTranslationMenu(txtHistoryTranslation, _ => CorrectSelectedJournal(),
                selected => { if (SelectedJournalRow is { } row) ReaderJournalGlossary(row, selected); });
            layout.Disposed += (_, _) => { var original = mainJournalImage.Image; mainJournalImage.Image = null; original?.Dispose(); };
            return layout;
        }

        private void CorrectSelectedJournal()
        {
            if (SelectedJournalRow is not { } row) { SafeStatus("請先選取翻譯紀錄。"); return; }
            ReaderJournalChineseReplacement(row, txtHistoryTranslation.SelectedText);
            RenderSelectedJournal();
        }

        private void RefreshMainMessageJournal(MessageJournalRow[] rows)
        {
            if (historyGrid.Columns.Count == 0) return;
            string selectedId = SelectedJournalRow?.Id;
            refreshingMainJournal = true;
            try
            {
                mainJournalScope.SelectedIndex = Math.Max(0, journalGameScope.SelectedIndex);
                var shown = rows.Where(row => mainJournalCategory.SelectedIndex <= 0 || row.Category == mainJournalCategory.SelectedItem as string)
                    .OrderByDescending(row => row.Number).ToArray();
                // 保持同一ID的選取，晚回覆只更新自己的列，不把另一筆誤當選字來源。
                historyGrid.Rows.Clear();
                foreach (var row in shown)
                {
                    string game = string.IsNullOrEmpty(row.GameId) ? "未分類／文章" :
                        profileDocument.Profiles.FirstOrDefault(profile => profile.Id == row.GameId)?.Name ?? row.GameName ?? "已刪除遊戲設定";
                    int index = historyGrid.Rows.Add(row.CapturedAt.ToString("MM/dd HH:mm:ss"), row.Category, game,
                        row.CacheLayer, row.Status, (row.Text ?? "").ReplaceLineEndings(" "));
                    historyGrid.Rows[index].Tag = row;
                }
                var selectedRow = historyGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => (row.Tag as MessageJournalRow)?.Id == selectedId)
                    ?? historyGrid.Rows.Cast<DataGridViewRow>().FirstOrDefault();
                if (selectedRow != null) historyGrid.CurrentCell = selectedRow.Cells[0];
                mainJournalStatus.Text = (journalGameScope.SelectedIndex == 2 ? "全部遊戲" : journalGameScope.SelectedIndex == 1 || SavedGame == null
                    ? "未分類／一般文章" : "目前遊戲：" + SavedGame.Name) + $" · {shown.Length}筆永久紀錄 · 數值為擷取時快照";
            }
            finally { refreshingMainJournal = false; }
            RenderSelectedJournal();
        }

        private void RenderSelectedJournal()
        {
            var row = SelectedJournalRow;
            string raw = row == null ? "" : mainJournalRaw.Checked ? row.OriginalApiText ?? row.Text : row.Text;
            string text = row == null ? "" : mainJournalRaw.Checked ? raw : PresentChinese(raw, row.GameId, row.RegionId, row.Category);
            if (txtHistoryTranslation.Text != text) txtHistoryTranslation.Text = text ?? "";
            txtHistorySource.Text = row == null ? "尚無紀錄。" : $"擷取：{row.CapturedAt:yyyy/MM/dd HH:mm:ss.fff zzz}\r\n回覆：{row.ReceivedAt:yyyy/MM/dd HH:mm:ss.fff zzz}\r\n" +
                $"遊戲：{row.GameName ?? "未分類"}\r\nGameId：{row.GameId ?? "UNKNOWN"}\r\nRegionId：{row.RegionId ?? "UNKNOWN"}\r\n" +
                $"紀錄：{row.Id}\r\n來源：{row.SourceId}\r\n快取：{row.CacheLayer}\r\n狀態：{row.Status}\r\n" +
                (row.CacheLayer == "L3" && mainJournalRaw.Checked ? "這是最初建立戰鬥模板的譯文，數字不是目前的遊戲數值。\r\n" : "") +
                (text != raw ? "目前顯示人工修正版；原始紀錄未改寫。" : "原始紀錄保留，沒有重新呼叫API。");
            if (Equals(mainJournalImage.Tag, row?.SourceImage)) return;
            var old = mainJournalImage.Image; mainJournalImage.Image = null; mainJournalImage.Tag = row?.SourceImage; old?.Dispose();
            try
            {
                if (row != null && File.Exists(row.SourceImage) && new FileInfo(row.SourceImage).Length <= 8 * 1024 * 1024)
                {
                    using var stream = File.OpenRead(row.SourceImage); using var image = Image.FromStream(stream);
                    if ((long)image.Width * image.Height <= 25000000) mainJournalImage.Image = new Bitmap(image);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException)
            { SafeStatus("紀錄原圖無法讀取，原始檔與譯文仍保留。"); }
        }

        private void ReaderJournalGlossary(MessageJournalRow row, string selectedTranslation)
        {
            if (!messageJournal.TryGetValue(row.Id, out var accepted) || accepted != row) return;
            Bitmap original = null;
            try
            {
                if (File.Exists(row.SourceImage) && new FileInfo(row.SourceImage).Length <= 8 * 1024 * 1024)
                {
                    using var stream = File.OpenRead(row.SourceImage); using var image = Image.FromStream(stream);
                    if ((long)image.Width * image.Height <= 25000000) original = new Bitmap(image);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException)
            { SafeStatus("紀錄原圖無法讀取，請自行確認原詞；沒有送出API"); }
            try
            {
                // 中文是譯名的可編輯草稿，不能反向當成可信日文。
                // 編輯由主程式持有，讓一般輸入對話框具有清楚的焦點與關閉生命週期。
                AddGlossaryTermFromEvidence(this, "", selectedTranslation, original,
                    profileDocument.Profiles.FirstOrDefault(p => p.Id == row.GameId));
            }
            finally { original?.Dispose(); }
        }
    }
}
