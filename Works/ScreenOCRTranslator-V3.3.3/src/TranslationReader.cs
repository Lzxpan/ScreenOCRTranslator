using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    internal enum TranslationPresentationMode { InPlace, Reader, InPlaceFirst }

    // 2026-11-30 Steve Peng：完整譯文原先只能經原位置繪製投影抵達 UI。
    // 此物件只保存當輪已驗證文字快照；不授予畫權、不送請求、不讀取遊戲內部資料。
    internal sealed class TranslationReaderState
    {
        internal sealed record Item(string Id, int Ordinal, RectangleF Area, string Source, string Translation,
            bool Valid, string SourceStatus = "回覆原文・未逐字覆核", string ValueStatus = "數值請對照原畫");
        internal sealed record Entry(string Owner, string Name, long Sequence, long Revision,
            long Epoch, long CaptureId, Rectangle Bounds, string[] Lines, string[] SourceLines,
            bool Current, bool NeedsReader, bool Expired,
            long Session = 0, string SourceId = null, long PreviewCaptureId = 0,
            DateTimeOffset CapturedAt = default, RegionKind Kind = RegionKind.Unclassified,
            byte[] SourcePng = null, Item[] Items = null, string SelectedItemId = null, string SelectionState = "未確認",
            bool PendingConfirmation = false, bool ManualSnapshot = false,
            Rectangle SourceViewport = default, Rectangle FrameBounds = default, string SourceName = null,
            string RequestId = null, DateTimeOffset ReceivedAt = default,
            string GameId = null, string RegionId = null, string Category = null)
        {
            internal string SnapshotOrigin { get; init; } = "人工快照";
            internal RectangleF RelativeBounds => !SourceViewport.IsEmpty && SourceViewport.Contains(Bounds)
                ? ProfileGeometry.ToRelative(Bounds, SourceViewport) : RectangleF.Empty;
        }
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        internal IReadOnlyList<Entry> Entries => entries.Values.ToArray();

        internal bool Accept(AutoTranslationController.Update update) => Accept(0, null, update);
        internal bool Accept(long session, string sourceId, AutoTranslationController.Update update) => Accept(session,sourceId,update,null);
        internal bool Accept(long session, string sourceId, AutoTranslationController.Update update, string sourceName)
        {
            if (update.ReaderHistoryOnly) return AcceptHistory(session, sourceId, update, sourceName);
            string owner = update.Region.Id;
            if (entries.TryGetValue(owner, out var prior) && update.Sequence <= prior.Sequence) return false;
            var full = update.TranslationLines;
            if (full == null || !full.Any(line => !string.IsNullOrWhiteSpace(line)))
            {
                if (update.ReaderPendingConfirmation && update.ReaderSourcePng != null && update.ReaderSourceCaptureId == update.SourceCaptureId)
                {
                    entries[owner] = new Entry(owner, update.Region.Name, update.Sequence, update.Revision,
                        update.VisibilityEpoch, update.SourceCaptureId, update.Bounds, Array.Empty<string>(), null,
                        false, true, false, session, sourceId, update.ReaderSnapshotCaptureId, DateTimeOffset.Now, update.Region.Kind,
                        update.ReaderSourcePng, Array.Empty<Item>(), PendingConfirmation: true,
                        SourceViewport:update.SourceViewport,FrameBounds:update.FrameBounds,SourceName:sourceName);
                    PruneExpired();
                    return true;
                }
                if (prior == null) return false;
                entries[owner] = prior with { Sequence = update.Sequence, Current = false, Expired = true, PendingConfirmation = false };
                return true;
            }
            bool partial = update.Lines == null || !full.SequenceEqual(update.Lines);
            long revision = update.TranslationRevision ?? update.Revision;
            long epoch = update.TranslationEpoch ?? update.VisibilityEpoch;
            bool mapped = update.TranslationCurrent && update.ReaderSourcePng != null &&
                update.ReaderSourceCaptureId == update.SourceCaptureId && update.ReaderAreas?.Count == full.Count &&
                update.ReaderAreas.All(a => a.IsEmpty || float.IsFinite(a.X) && float.IsFinite(a.Y) &&
                    float.IsFinite(a.Width) && float.IsFinite(a.Height) && a.Left >= 0 && a.Top >= 0 && a.Right <= 1.001f && a.Bottom <= 1.001f);
            var items = full.Select((line, index) => new Item(
                $"{session}/{sourceId}/{owner}/{revision}/{index + 1}", index + 1,
                mapped ? update.ReaderAreas[index] : RectangleF.Empty,
                update.TranslationSourceLines?.ElementAtOrDefault(index), line,
                !string.IsNullOrWhiteSpace(line))).ToArray();
            string selectedId = mapped && update.ReaderSelectedIndex is int selectedIndex && selectedIndex >= 0 && selectedIndex < items.Length
                ? items[selectedIndex].Id : null;
            string selectionState = selectedId != null ? "已確認" : update.TranslationCurrent && mapped && !update.ReaderHasSelectionEvidence &&
                prior?.SelectedItemId != null && prior.Revision == revision && prior.Epoch == epoch ? "暫時不可見" : "未確認";
            entries[owner] = new Entry(owner, update.Region.Name, update.Sequence, revision,
                update.TranslationEpoch ?? update.VisibilityEpoch, update.TranslationCaptureId ?? update.SourceCaptureId, update.Bounds, full.ToArray(),
                update.TranslationSourceLines?.ToArray(), update.TranslationCurrent,
                partial || prior?.NeedsReader == true && prior.Revision == update.Revision, false,
                session, sourceId, mapped ? update.ReaderSnapshotCaptureId : 0, DateTimeOffset.Now, update.Region.Kind,
                mapped ? update.ReaderSourcePng : null, items, selectedId, selectionState,
                SourceViewport:update.SourceViewport,FrameBounds:update.FrameBounds,SourceName:sourceName);
            PruneExpired();
            return true;
        }

        // 2026-12-01 Steve Peng：歷史另以原請求ID保存，不覆寫同owner的新頁，也不取得當前畫權。
        private bool AcceptHistory(long session, string sourceId, AutoTranslationController.Update update, string sourceName)
        {
            var lines = update.TranslationLines;
            if (string.IsNullOrWhiteSpace(update.ReaderRequestId) || update.TranslationCurrent ||
                lines?.Any(line => !string.IsNullOrWhiteSpace(line)) != true || update.ReaderSourcePng == null ||
                update.ReaderSourcePng.Length > 8 * 1024 * 1024 || update.ReaderSnapshotCaptureId <= 0 || update.SourceCaptureId <= 0 ||
                update.ReaderSourceCaptureId != update.SourceCaptureId || update.ReaderAreas?.Count != lines.Count ||
                update.ReaderAreas.Any(a => !a.IsEmpty && (!float.IsFinite(a.X) || !float.IsFinite(a.Y) ||
                    !float.IsFinite(a.Width) || !float.IsFinite(a.Height) || a.Width < 0 || a.Height < 0 ||
                    a.Left < 0 || a.Top < 0 || a.Right > 1.001f || a.Bottom > 1.001f)))
                return false;
            string key = "history/" + update.ReaderRequestId;
            if (entries.ContainsKey(key)) return false;
            var items = lines.Select((line, index) => new Item(
                $"{session}/{sourceId}/{update.Region.Id}/{update.Revision}/{index + 1}", index + 1,
                update.ReaderAreas[index], update.TranslationSourceLines?.ElementAtOrDefault(index), line,
                !string.IsNullOrWhiteSpace(line))).ToArray();
            entries[key] = new Entry(update.Region.Id, update.Region.Name, update.Sequence, update.Revision,
                update.VisibilityEpoch, update.SourceCaptureId, update.Bounds, lines.ToArray(), update.TranslationSourceLines?.ToArray(),
                false, true, true, session, sourceId, update.ReaderSnapshotCaptureId, update.ReaderCapturedAt,
                update.Region.Kind, update.ReaderSourcePng, items, SourceViewport: update.SourceViewport,
                SourceName: sourceName, RequestId: update.ReaderRequestId, ReceivedAt: update.ReaderReceivedAt);
            PruneExpired();
            return true;
        }

        private void PruneExpired()
        {
            foreach (var entry in entries.Where(e => !e.Value.Current && !e.Value.PendingConfirmation)
                .OrderByDescending(e => e.Value.Sequence).Skip(12).ToArray()) entries.Remove(entry.Key);
        }

        internal void PaintResult(AutoTranslationController.Update update, bool usable)
        {
            if (entries.TryGetValue(update.Region.Id, out var entry) && entry.Sequence == update.Sequence)
                entries[entry.Owner] = entry with { NeedsReader = !usable || update.Lines == null ||
                    !entry.Lines.SequenceEqual(update.Lines) };
        }

        internal void Expire()
        {
            foreach (string key in entries.Keys.ToArray()) entries[key] = entries[key] with { Current = false, Expired = true, PendingConfirmation = false };
        }
        internal void Clear() => entries.Clear();

        internal string Text(TranslationPresentationMode mode, out bool current)
        {
            var active = entries.Values.Where(entry => entry.Current).OrderBy(entry => entry.Bounds.Top)
                .ThenBy(entry => entry.Bounds.Left).ToArray();
            current = active.Length > 0;
            if (mode == TranslationPresentationMode.InPlaceFirst) active = active.Where(entry => entry.NeedsReader).ToArray();
            return string.Join(Environment.NewLine + Environment.NewLine, active.Select(entry =>
                entry.Name + Environment.NewLine + string.Join(Environment.NewLine, entry.Lines)));
        }
    }

    // 原生唯讀文字控制項提供選取、複製、換行與捲動；長譯文不再為塞入原框而縮小。
    internal sealed class TranslationReaderForm : Form
    {
        private readonly Label state = new() { Dock = DockStyle.Top, Height = 20, Padding = new Padding(8, 2, 8, 0), AutoEllipsis=true };
        private readonly TextBox body = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            WordWrap = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
            BackColor = Color.White, ForeColor = Color.FromArgb(28, 35, 39), AccessibleName = "完整繁體中文譯文" };
        private static readonly Color Background = Color.FromArgb(22, 25, 30), Surface = Color.FromArgb(34, 38, 45),
            PanelColor = Color.FromArgb(42, 48, 56), Ink = Color.FromArgb(241, 244, 248),
            Muted = Color.FromArgb(185, 196, 209), Accent = Color.FromArgb(255, 208, 120);
        // 2026-12-10 Steve Peng：Reader中文譯文由白色改為亮藍色；原生淺底項目按鈕使用可讀的藍色，字級及狀態色不變。
        private static readonly Color TranslationInk = Color.FromArgb(66, 165, 255), TranslationButtonInk = Color.FromArgb(0, 102, 204);
        private readonly TabControl tabs = new ReaderContentTabs() { Dock = DockStyle.Fill, AccessibleName = "譯文內容分頁" };
        // 2026-12-08 Steve Peng：內容分頁包含原生TextBox等子視窗，父層重畫暫停仍可能露出空白。
        // 只由Windows雙緩衝這一個子樹；不切換Visible，不更動Reader焦點／視窗樣式或擷取頻率。
        private sealed class ReaderContentTabs : TabControl
        {
            protected override CreateParams CreateParams
            {
                get { var value = base.CreateParams; value.ExStyle |= 0x02000000; return value; }
            }
        }
        private readonly TabPage pendingPage, recentPage, sourcePage, journalPage;
        private readonly FlowLayoutPanel currentPanel = Stack(), historyPanel = Stack(), sourcePanel = Stack(), pendingPanel = Stack();
        private readonly Label selected = new() { AutoSize = false, Dock = DockStyle.Top, Height = 22, Padding = new Padding(8, 1, 8, 1) };
        private readonly Button pause = ActionButton("凍結顯示", "只凍結顯示，背景翻譯仍繼續；不會停止API派送");
        private readonly Button manual = ActionButton("框選翻譯", "使用既有框選翻譯取得需要理解的內容");
        private readonly Button refreshPanel = ActionButton("重新翻譯", "重新翻譯鎖定區域；請先框選並鎖定遊戲區域");
        private readonly List<TranslationReaderState.Entry> history = new();
        private readonly TabControl messageJournalTabs = new() { Dock = DockStyle.Fill };
        private readonly Dictionary<string, TextBox> messageJournalViews = new(StringComparer.Ordinal);
        private MessageJournalRow[] journalRows = Array.Empty<MessageJournalRow>(), pendingJournalRows;
        private bool journalPagesCreated;
        private TranslationReaderState.Entry[] latest = Array.Empty<TranslationReaderState.Entry>();
        private bool paused, structured;
        internal bool DisplayPaused => paused;
        private string viewedItem;
        private TranslationReaderState.Entry viewedSource;
        private readonly Label regionContext = new() { Dock = DockStyle.Top, Height = 22, Padding = new Padding(8, 2, 8, 0), AutoEllipsis = true };
        internal void SetRegionContext(string value) { regionContext.Text = value; regionContext.AccessibleName = value; }
        internal event Action NextRegionRequested;
        private readonly Button nextRegion = ActionButton("下一區域", "依目前遊戲的啟用區域循環切換，不送API");
        internal void SetRegionNavigationAvailable(bool available) => nextRegion.Enabled = available;
        internal event Action ManualSelectionRequested;
        internal event Action ManualRefreshRequested;
        internal event Action ManualRetryRequested;
        internal event Action<MessageJournalRow, string> JournalGlossaryRequested;
        internal void SetManualRefreshAvailable(bool available) => refreshPanel.Enabled = available;
        internal void ShowManualRefreshFailure(string reason)
        {
            if (paused || !latest.Any(entry => entry.ManualSnapshot)) return;
            state.Text = "上次快照 · " + reason;
            state.AccessibleDescription = state.Text;
        }
        internal event Action<TranslationReaderState.Entry> CandidateTranslationRequested;
        internal int RenderCount { get; private set; }
        internal int ItemCount => latest.Where(e => e.Current).Sum(e => e.Items?.Length ?? 0);
        internal string SelectionStatus => selected.Text;
        internal IReadOnlyList<TranslationReaderState.Entry> CurrentEntries => latest;
        private string journalScope;
        internal void SetMessageJournal(IEnumerable<MessageJournalRow> records, string scope = null)
        {
            pendingJournalRows = records.OrderBy(row => row.Number).ToArray();
            // 2026-12-10 Steve Peng：凍結只延後同範圍背景回覆；明確換遊戲／範圍不能殘留上一遊戲歷史。
            // 未傳scope的舊呼叫維持原行為，不以內容反推遊戲歸屬。
            if (scope != null && !string.Equals(scope, journalScope, StringComparison.Ordinal))
            {
                journalScope = scope; journalRows = pendingJournalRows; pendingJournalRows = null;
                RenderMessageJournal(); return;
            }
            FlushMessageJournal();
        }
        private void FlushMessageJournal()
        {
            if (paused || pendingJournalRows == null) return;
            journalRows = pendingJournalRows; pendingJournalRows = null;
            RenderMessageJournal();
        }
        internal void OpenMessageJournal()
        {
            structured = true; tabs.Visible = true; body.Visible = false;
            Current = false; state.Text = "分類歷史 · 非即時資料";
            selected.Text = "依擷取時間保留；數值為當時的快照";
            tabs.SelectedTab = journalPage; EnsureMessageJournalPages(); RenderMessageJournal();
        }
        internal void SelectMessageJournalCategory(string category)
        {
            OpenMessageJournal();
            foreach (TabPage page in messageJournalTabs.TabPages)
                if (page.Text == category) { messageJournalTabs.SelectedTab = page; break; }
            RenderMessageJournal();
        }
        private void EnsureMessageJournalPages()
        {
            if (journalPagesCreated) return;
            foreach (string category in Form1.MessageCategories)
            {
                var text = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
                    ScrollBars = ScrollBars.Vertical, WordWrap = true, MaxLength = int.MaxValue,
                    BackColor = Surface, ForeColor = TranslationInk, BorderStyle = BorderStyle.None };
                var page = new TabPage(category) { BackColor = Background, ForeColor = Ink };
                var add = NativeActionButton(new Button { Text = "原文指定譯名…", Width=132, Height = 30,
                    AccessibleDescription = "先點選一筆紀錄；開啟原畫確認原文，不會自動送出API" });
                add.Click += (_, _) => RequestJournalGlossary(text);
                var chinese=NativeActionButton(new Button {Text="修正中文譯文",Width=132,Height=30});
                chinese.Click+=(_,_)=>RequestJournalSelection(text,true);
                var raw=new CheckBox {Text="原始譯文",Width=100,Height=30};
                journalOriginalViews[category]=raw;raw.CheckedChanged+=(_,_)=>RenderMessageJournal();
                var actions=new FlowLayoutPanel {Dock=DockStyle.Top,Height=34,WrapContents=false,Margin=Padding.Empty};
                actions.Controls.AddRange(new Control[]{chinese,add,raw});
                AttachTranslationMenu(text, _ => RequestJournalSelection(text,true), _ => RequestJournalGlossary(text));
                page.Controls.Add(text); page.Controls.Add(actions); messageJournalTabs.TabPages.Add(page); messageJournalViews[category] = text;
            }
            journalPagesCreated = true;
            messageJournalTabs.SelectedIndexChanged += (_, _) => RenderMessageJournal();
        }
        private void RenderMessageJournal()
        {
            // 2026-12-08 Steve Peng：凍結後首次開啟／切換分類仍須能閱讀既有資料。
            // 新回覆仍由FlushMessageJournal的paused守門暫存；此處只繪出凍結時的journalRows。
            if (!journalPagesCreated || messageJournalTabs.SelectedTab == null) return;
            string category = messageJournalTabs.SelectedTab.Text;
            var text = messageJournalViews[category];
            // ponytail: 單一分類以O(n)文字重建，沒有每筆控制項；長年大量紀錄時再加分頁，原檔不刪。
            var contentBuilder = new System.Text.StringBuilder("歷史快照；數值不代表目前狀態。回讀時可先凍結顯示。" + Environment.NewLine + Environment.NewLine +
                $"待翻譯：{journalRows.Count(row => row.Category == category && row.Status == "待翻譯")}筆" + Environment.NewLine);
            var ranges = new List<(int Start, int End, MessageJournalRow Row)>();
            foreach (var row in journalRows.Where(row => row.Category == category && row.Status != "待翻譯" &&
                !row.Status.StartsWith("同文觀察", StringComparison.Ordinal) && row.Status != "空白觀察"))
            {
                int start = contentBuilder.Length;
                bool original=journalOriginalViews[category].Checked;
                string display=original?(row.OriginalApiText??row.Text):ChineseText(row.Text,row.GameId,row.RegionId,row.Category);
                contentBuilder.Append($"#{row.Number}　{row.CapturedAt:MM/dd HH:mm:ss}　{row.GameName ?? "未分類"}　{row.Status}" + (!original&&display!=row.Text?"　人工修正版":"") +
                        (original&&row.CacheLayer=="L3"?"　原API來源快照，非當次數值":"") +
                        (row.RequestedAt != default && row.RequestedAt - row.CapturedAt > TimeSpan.FromSeconds(1)
                            ? $"　重試 {row.RequestedAt:HH:mm:ss}" : "") + Environment.NewLine + display.ReplaceLineEndings(Environment.NewLine));
                ranges.Add((start, contentBuilder.Length, row)); contentBuilder.AppendLine().AppendLine();
            }
            string content = contentBuilder.ToString();
            text.Tag = ranges;
            if (text.Text == content) return;
            text.Text = content; text.SelectionStart = text.TextLength; text.ScrollToCaret();
        }
        // 2026-12-06 Steve Peng：以目前文字範圍核對確切歷史ID，跨兩筆選取時拒絕，不能猜測原畫。
        private void RequestJournalGlossary(TextBox text)
            => RequestJournalSelection(text,false);
        private void RequestJournalSelection(TextBox text,bool chinese)
        {
            if (text.Tag is not List<(int Start, int End, MessageJournalRow Row)> ranges) return;
            var match = ranges.FirstOrDefault(r => text.SelectionStart >= r.Start && text.SelectionStart < r.End &&
                text.SelectionStart + text.SelectionLength <= r.End);
            if (match.Row == null) { selected.Text = "請先點選一筆歷史紀錄內文，再加入詞彙表"; return; }
            if(chinese)JournalChineseReplacementRequested?.Invoke(match.Row,text.SelectedText);
            else JournalGlossaryRequested?.Invoke(match.Row, text.SelectedText);
        }
        internal event Action<MessageJournalRow,string> JournalChineseReplacementRequested;
        internal event Action<TranslationReaderState.Entry,string> ChineseReplacementRequested;
        internal event Action<TranslationReaderState.Entry,string> OriginalGlossaryRequested;
        // 2026-12-06 Steve Peng：原先目前譯文沒有修正入口，歷史則以日文詞彙為首項。
        // 所有中文閱讀控制項共用明確的選取操作；只傳回來源與選字，不擷取、不呼叫API。
        internal static void AttachTranslationMenu(TextBox text,Action<string> chinese,Action<string> original)
        {
            text.HideSelection=false;
            var menu=new ContextMenuStrip();
            var copy=menu.Items.Add("複製",null,(_,_)=>text.Copy());
            var correction=menu.Items.Add("修正中文譯文…",null,(_,_)=>chinese(text.SelectedText));
            var glossary=menu.Items.Add("加入原文詞彙表…",null,(_,_)=>original(text.SelectedText));
            menu.Opening+=(_,_)=>copy.Enabled=correction.Enabled=glossary.Enabled=!string.IsNullOrWhiteSpace(text.SelectedText);
            text.ContextMenuStrip=menu;text.Disposed+=(_,_)=>menu.Dispose();
        }
        private readonly Dictionary<string,CheckBox> journalOriginalViews=new();
        private Func<string,string,string,string,string> chinesePresenter;
        private string ChineseText(string raw,string game,string region,string category) => chinesePresenter?.Invoke(raw,game,region,category)??raw;
        private string ChineseText(TranslationReaderState.Entry entry,string raw) => ChineseText(raw,entry.GameId,entry.RegionId,entry.Category);
        internal void SetChinesePresenter(Func<string,string,string,string,string> presenter,bool refresh=false,bool showCorrections=false)
        {
            // 2026-12-06 Steve Peng：保存修正後直接查看修正版，原始回覆仍可由核取方塊查閱。
            if(showCorrections)foreach(var original in journalOriginalViews.Values)original.Checked=false;
            if(Equals(chinesePresenter,presenter)&&!refresh)return;
            chinesePresenter=presenter;
            if(!paused){SetHeader();RenderEntries();RenderMessageJournal();}
        }
        internal event Action Dismissed;
        internal string DisplayText => body.Text;
        internal bool Current { get; private set; }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            // ShowWithoutActivation 保留自動開窗不搶焦點；移除永久 NOACTIVATE，允許玩家主動點選後使用鍵盤與複製。
            get { var parameters = base.CreateParams; parameters.ExStyle |= 0x80; return parameters; }
        }

        internal TranslationReaderForm()
        {
            Text = "遊戲翻譯助手"; Name = "translationReader"; AccessibleName = "遊戲畫面外的原文與譯文對照";
            ShowInTaskbar = false; TopMost = true; FormBorderStyle = FormBorderStyle.SizableToolWindow;
            StartPosition = FormStartPosition.Manual; AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            // 2026-12-01 Steve Peng：新助手的320px下限曾使舊版可用的288px上方留白失去資格。
            // 工具列與短選項精簡，允許320×180閱讀；自動放置仍保守採360×280，不覆蓋遊戲。
            // 2026-12-09 Steve Peng：原640px預設高度常留下大片空白；只改預設容器高度，原字級、捲動、原畫與生命週期不變。
            // 2026-12-09 Steve Peng：舊360px最小寬度截斷歷史操作；最低寬度改為現有預設456px，字級與預設大小不變。
            ClientSize = new Size(440, 480); MinimumSize = new Size(456, 288); BackColor = Background; ForeColor = Ink;
            Font = new Font("Microsoft JhengHei UI", 12, FontStyle.Regular);
            body.Font = new Font("Microsoft JhengHei UI", 12, FontStyle.Regular);
            state.Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 9, FontStyle.Regular);
            body.BackColor = Surface; body.ForeColor = TranslationInk; state.ForeColor = Muted;
            selected.Font = new Font("Microsoft JhengHei UI", 10, FontStyle.Regular); selected.ForeColor = Muted;
            var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(8, 2, 8, 2), WrapContents = false };
            refreshPanel.Enabled = false;
#if PANEL_TEST_BUILD
            refreshPanel.Text = "翻譯此區域";
            var more = ActionButton("更多 ▾", "單次框選、顯示凍結及其他操作");
            var menu = new ContextMenuStrip();
            menu.Items.Add("手動框選翻譯（依手動頁顯示設定）…", null, (_, _) => ManualSelectionRequested?.Invoke());
            var retry = menu.Items.Add("重試上次原圖（不重新擷取）", null, (_, _) => ManualRetryRequested?.Invoke());
            menu.Opening += (_, _) => retry.Enabled = !paused && structured && latest.Any(entry => entry.ManualSnapshot && entry.SourcePng?.Length > 0);
            menu.Items.Add("凍結／恢復顯示（背景翻譯仍繼續）", null, (_, _) => ToggleDisplayPause());
            more.Click += (_, _) => menu.Show(more, new Point(0, more.Height));
            nextRegion.Click += (_, _) => NextRegionRequested?.Invoke();
            actions.Controls.AddRange(new Control[] { nextRegion, refreshPanel, more });
            Disposed += (_, _) => { menu.Dispose(); more.Font.Dispose(); };
#else
            actions.Controls.AddRange(new Control[] { pause, manual, refreshPanel });
#endif
            foreach (var pair in new[] { ("目前畫面", currentPanel), ("待確認", pendingPanel), ("翻譯紀錄", historyPanel), ("原畫對照", sourcePanel) })
            {
                var page = new TabPage(pair.Item1) { BackColor = Background, ForeColor = Ink, Padding = new Padding(2) };
                page.Controls.Add(pair.Item2); tabs.TabPages.Add(page);
            }
            pendingPage = tabs.TabPages[1]; recentPage = tabs.TabPages[2]; sourcePage = tabs.TabPages[3];
            journalPage = new TabPage("分類紀錄") { BackColor = Background, ForeColor = Ink };
            journalPage.Controls.Add(messageJournalTabs); tabs.TabPages.Add(journalPage);
            var inset = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 2, 6, 2) };
            inset.Controls.Add(body); inset.Controls.Add(tabs); tabs.Visible = false;
            Controls.Add(inset); Controls.Add(selected); Controls.Add(actions); Controls.Add(regionContext); Controls.Add(state);
            selected.Text = "選取位置未確認";
            pause.Click += (_, _) => ToggleDisplayPause();
            manual.Click += (_, _) => ManualSelectionRequested?.Invoke();
            refreshPanel.Click += (_, _) => ManualRefreshRequested?.Invoke();
            currentPanel.SizeChanged += (_, _) => SizeGroups(currentPanel);
            historyPanel.SizeChanged += (_, _) => SizeGroups(historyPanel);
            sourcePanel.SizeChanged += (_, _) => SizeGroups(sourcePanel);
            pendingPanel.SizeChanged += (_, _) => SizeGroups(pendingPanel);
            tabs.SelectedIndexChanged += (_, _) =>
            { if (tabs.SelectedTab == journalPage) { EnsureMessageJournalPages(); RenderMessageJournal(); return; }
                if (tabs.SelectedIndex == 0) viewedSource = null;
                if (!structured || paused) return; if (tabs.SelectedTab == recentPage) RenderHistory(); else if (tabs.SelectedTab == sourcePage) RenderSources(); };
            ResizeEnd += (_, _) => { if (structured && !paused) RenderEntries(preserveScroll: true); };
            SetContent("等待取得譯文。可繼續操作遊戲。", false);
        }

        private void ToggleDisplayPause()
        {
 if (!paused && structured) { RenderHistory(); RenderSources(); }
                paused = !paused; pause.Text = paused ? "恢復更新" : "凍結顯示";
                if (paused) { Current = false; state.Text = "顯示已凍結 · 背景翻譯仍繼續"; }
                else if (structured)
                {
                    tabs.Visible = true; body.Visible = false;
                    if (latest is [{ ManualSnapshot: true } snapshot]) body.Text = string.Join(Environment.NewLine, snapshot.Lines);
                    RenderEntries();
                }
                else SetContent(body.Text, false, "擷取時譯文 · 等待目前來源");
                FlushMessageJournal();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            { ClearPanel(currentPanel); ClearPanel(historyPanel); ClearPanel(sourcePanel); ClearPanel(pendingPanel);
                foreach (var button in new[] { pause, manual, refreshPanel, nextRegion })
                { button.Font.Dispose(); if (button.Parent == null) button.Dispose(); }
                if (pendingPage?.Parent == null) pendingPage?.Dispose();
                if (recentPage?.Parent == null) recentPage?.Dispose();
                body.Font.Dispose(); state.Font.Dispose(); selected.Font.Dispose(); Font.Dispose(); }
            base.Dispose(disposing);
        }

        internal void SetContent(string text, bool current, string status = null)
        {
            if (paused) return;
            // 2026-11-30 Steve Peng：原始回覆可使用 LF；Win32 多行欄位需 CRLF 才會實際分行。
            // 僅轉換顯示字串，原始回覆、快取及來源身分不變。
            text = text?.ReplaceLineEndings(Environment.NewLine);
            Current = current; state.Text = status ?? (current ? "目前譯文" : "上一頁譯文（已過期）");
            state.ForeColor = Muted;
            if (body.Text != text) body.Text = text ?? "";
            structured = false; tabs.Visible = false; body.Visible = true;
            selected.Text = current ? "選取位置未確認" : "擷取時內容 · 非即時狀態";
        }

        private static FlowLayoutPanel Stack() => new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, BackColor = Background, Padding = new Padding(0, 2, 0, 2) };
        // 2026-12-10 Steve Peng：深底Flat按鈕的原生停用文字不可讀；改用完整原生按鈕狀態。
        // 保留Enabled、字級、焦點與點選行為，Hover／Pressed／Disabled交由Windows主題繪製。
        private static Button NativeActionButton(Button button)
        {
            button.FlatStyle = FlatStyle.Standard; button.BackColor = SystemColors.Control;
            button.ForeColor = SystemColors.ControlText; button.UseVisualStyleBackColor = true;
            return button;
        }
        private static Button ActionButton(string text, string name) => NativeActionButton(new Button { Text = text, AccessibleName = name,
            AutoSize = true, MinimumSize = new Size(84, 32), Font = new Font("Microsoft JhengHei UI", 10),
            Margin = new Padding(0, 0, 6, 0) });
        private static Label TextLabel(string text, float points = 10, Color? color = null) => new() { Text = text,
            AutoSize = true, MaximumSize = new Size(392, 0), ForeColor = color ?? Ink,
            Font = new Font("Microsoft JhengHei UI", points), Margin = new Padding(0, 3, 0, 5) };
        private static void ClearPanel(Control panel, Control[] children = null)
        {
            // 2026-12-01 Steve Peng：舊做法釋放了確認按鈕繼承的 Form.Font，下一次 GDI+ 繪字失敗。
            // 先記錄明確由子控制項持有的資源，整個子樹離開版面並 Dispose 後才釋放；不釋放繼承字型。
            children ??= panel.Controls.Cast<Control>().ToArray();
            static System.Collections.Generic.IEnumerable<Control> Walk(Control root)
            { yield return root; foreach(Control child in root.Controls) foreach(var nested in Walk(child)) yield return nested; }
            var all=children.SelectMany(Walk).ToArray();
            var fonts=all.Where(c=>c.Parent!=null && !ReferenceEquals(c.Font,c.Parent.Font))
                .Select(c=>c.Font).Distinct<Font>(System.Collections.Generic.ReferenceEqualityComparer.Instance).ToArray();
            var pictures=all.OfType<PictureBox>().ToArray();
            var images=pictures.Select(p=>p.Image).Where(i=>i!=null).Distinct<Image>(System.Collections.Generic.ReferenceEqualityComparer.Instance).ToArray();
            panel.SuspendLayout();
            try
            { foreach(var child in children) panel.Controls.Remove(child); foreach(var picture in pictures) picture.Image=null;
                foreach(var child in children) child.Dispose();
                foreach(var image in images) image.Dispose(); foreach(var font in fonts) font.Dispose(); }
            finally { panel.ResumeLayout(false); }
        }
        private static void SizeGroups(FlowLayoutPanel panel)
        {
            int width = Math.Max(80, panel.Width - panel.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4);
            foreach (Control group in panel.Controls)
            { group.MaximumSize = new Size(width, 0); group.Width = width; }
        }

        // 2026-12-01 Steve Peng：輸入為同一共用核心已核對的完整結果；只呈現，不派送、不操作遊戲。
        // ponytail: 最多保留12個來源版本；需要長期歷史時再接既有磁碟快取，不在浮窗儲存遊戲影格串流。
        // 2026-12-01 Steve Peng：手動快照原先攔住整個閱讀更新，合法晚回覆雖保存卻無法查看。
        // 輸入為共用來源核對後的歷史項目；只更新既有12筆歷史，不改目前項目、來源或凍結畫面。
        internal void AddHistoryEntries(IEnumerable<TranslationReaderState.Entry> entries)
        {
            bool changed=false;
            foreach(var entry in entries ?? Array.Empty<TranslationReaderState.Entry>())
            {
                if(entry==null||entry.Current||entry.PendingConfirmation||entry.ManualSnapshot||string.IsNullOrWhiteSpace(entry.RequestId))continue;
                if(history.Any(e=>e.Session==entry.Session&&e.SourceId==entry.SourceId&&e.RequestId==entry.RequestId))continue;
                history.Insert(0,entry);changed=true;
            }
            if(history.Count>12)history.RemoveRange(12,history.Count-12);
            if(changed&&!paused&&tabs.SelectedTab==recentPage)RenderHistory();
        }

        internal void SetEntries(IReadOnlyList<TranslationReaderState.Entry> entries)
        {
            var incoming = entries?.ToArray() ?? Array.Empty<TranslationReaderState.Entry>();
            // 2026-12-02 Steve Peng：原先只保存自動當前項目，前一份手動面板因此無法在外部歷史查看。
            // 同一快照重畫不新增歷史；新快照取代時沿用原12筆上限與來源身分。
            foreach (var prior in latest.Where(e => (e.Current || e.ManualSnapshot) && incoming.All(n => n.Session != e.Session || n.SourceId != e.SourceId || n.Owner != e.Owner || n.Revision != e.Revision || n.Epoch != e.Epoch || (e.ManualSnapshot ? !n.ManualSnapshot : !n.Current))))
                if (!history.Any(h => h.Session == prior.Session && h.SourceId == prior.SourceId && h.Owner == prior.Owner && h.Epoch == prior.Epoch && h.Revision == prior.Revision))
                    history.Insert(0, prior with { Current = false, Expired = true });
            if (history.Count > 12) history.RemoveRange(12, history.Count - 12);
            var shownBefore = latest.Where(e => e.Current || e.PendingConfirmation || e.ManualSnapshot).ToArray();
            var shownAfter = incoming.Where(e => e.Current || e.PendingConfirmation || e.ManualSnapshot).ToArray();
            bool same = shownBefore.Length == shownAfter.Length && shownBefore.Zip(shownAfter).All(pair =>
                pair.First.Session == pair.Second.Session && pair.First.SourceId == pair.Second.SourceId && pair.First.Owner == pair.Second.Owner &&
                pair.First.Revision == pair.Second.Revision && pair.First.Epoch == pair.Second.Epoch &&
                pair.First.GameId==pair.Second.GameId && pair.First.RegionId==pair.Second.RegionId && pair.First.Category==pair.Second.Category &&
                pair.First.Current == pair.Second.Current && pair.First.Lines.SequenceEqual(pair.Second.Lines) &&
                pair.First.PendingConfirmation == pair.Second.PendingConfirmation && pair.First.ManualSnapshot == pair.Second.ManualSnapshot &&
                (pair.First.SourcePng == null) == (pair.Second.SourcePng == null) &&
                (pair.First.Items ?? Array.Empty<TranslationReaderState.Item>()).SequenceEqual(pair.Second.Items ?? Array.Empty<TranslationReaderState.Item>()));
            latest = incoming; structured = true;
            // 2026-12-01 Steve Peng：暫停仍接收最新有效來源，但不切換或重建玩家正在看的內容。
            // 恢復時重用既有 latest 呈現，不重送翻譯、不沿用舊畫格畫權。
            if (!paused) { tabs.Visible = true; body.Visible = false; }
            if (viewedItem != null && !latest.Where(e => e.Current).SelectMany(e => e.Items ?? Array.Empty<TranslationReaderState.Item>()).Any(i => i.Id == viewedItem)) viewedItem = null;
            if (!paused) SetHeader();
            if (!paused && !same) RenderEntries();
            else if (!paused)
            {
                // 2026-12-01 Steve Peng：游標只更新既有項目的箭頭及邊框，不重建整組、裁圖與捲動位置。
                foreach (var entry in latest.Where(e => e.Current))
                    foreach (var item in entry.Items ?? Array.Empty<TranslationReaderState.Item>())
                    {
                        bool active = entry.SelectedItemId == item.Id;
                        foreach (var button in currentPanel.Controls.Find("translation:" + item.Id, true).OfType<Button>())
                        { button.ForeColor = item.Valid ? TranslationButtonInk : SystemColors.ControlText; button.FlatAppearance.BorderColor = active ? Accent : Ink;
                            button.FlatAppearance.BorderSize = active ? 2 : 1; }
                        foreach (var label in currentPanel.Controls.Find("position:" + item.Id, true).OfType<Label>())
                        { label.Text = (active ? "▶" : "") + item.Ordinal.ToString("00"); label.ForeColor = active ? Accent : Muted; }
                    }
                if (tabs.SelectedTab == sourcePage) RenderSources();
                else if (tabs.SelectedTab == recentPage) RenderHistory();
            }
        }

        private void SetHeader()
        {
            if (paused) return;
            Current = latest.Any(e => e.Current);
            if (Current || latest.Any(e=>e.ManualSnapshot))
            {
                var text = string.Join(Environment.NewLine + Environment.NewLine, latest.Where(e => e.Current || e.ManualSnapshot)
                    .OrderBy(e => e.Bounds.Top).ThenBy(e => e.Bounds.Left)
                    // 2026-12-06 Steve Peng：手動快照維持既有純譯文契約；中文修正不附加來源標題。
                    .Select(e => (e.ManualSnapshot ? "" : e.Name + Environment.NewLine) + ChineseText(e,string.Join(Environment.NewLine, e.Lines))));
                if (body.Text != text) body.Text = text;
            }
            state.Text = Current ? "目前譯文 · 點選項目僅供對照" : "目前沒有有效譯文 · 上一頁請看翻譯紀錄";
            int pending=latest.Count(e=>e.PendingConfirmation);
            if (pending>0) state.Text = Current ? $"目前譯文 · 另有{pending}區待確認" : "候選文字需確認 · 按翻譯此快照才會送譯";
            if (latest.FirstOrDefault(e => e.ManualSnapshot) is { } snapshot) state.Text = snapshot.SnapshotOrigin + "譯文 · 擷取時快照，非即時狀態";
            if(latest.Any(e=>ChineseText(e,string.Join(Environment.NewLine,e.Lines))!=string.Join(Environment.NewLine,e.Lines)))state.Text+=" · 人工修正版";
            var item = latest.Where(e => e.Current).SelectMany(e => e.Items ?? Array.Empty<TranslationReaderState.Item>()).FirstOrDefault(i => i.Id == viewedItem);
            var confirmed = latest.Where(e => e.Current && e.SelectedItemId != null).ToArray();
            var selectedItem = confirmed.Length == 1 ? confirmed[0].Items?.FirstOrDefault(i => i.Id == confirmed[0].SelectedItemId) : null;
            // 2026-12-01 Steve Peng：單段閱讀沒有游標項目，原48px提示擠走短視窗的中文。
            // 選單及多項來源保留選取／未知提示；手動快照與單段文字先讓出閱讀空間。
            selected.Visible = ClientSize.Height >= 300 &&
                (item != null || selectedItem != null || latest.Any(e => e.Current && e.SelectionState == "暫時不可見"));
            if (Current && !selected.Visible && latest.Any(e => e.Current && (e.Items?.Length ?? 0) > 1))
                state.Text += " · 選取未確認";
            selected.Text = item != null ? "◇ 手動查看 · " + item.Translation : selectedItem != null ? "▶ 遊戲選取 · " + selectedItem.Translation :
                latest.Any(e => e.Current && e.SelectionState == "暫時不可見") ? "選取標記暫時不可見 · 譯文持續保留" : "選取位置未確認 · 可手動查看對照";
        }

        // 2026-12-01 Steve Peng：縮放只重新排列同源內容，保存既有閱讀捲動位置；新內容仍從頂端開始。
        private void RenderEntries(bool preserveScroll = false)
        {
            var scroll = currentPanel.AutoScrollPosition;
            RenderCount++; SetHeader();
            // 2026-12-01 Steve Peng：隱藏視窗初次呈現時，Dock子容器仍為預設200px，短詞因此誤排為兩層。
            // 先讓原生版面取得當前客戶區，再按實際可用寬度建立項目；不使用遊戲固定座標。
            _ = Handle; PerformLayout();
            _ = tabs.Parent.Handle; tabs.Parent.PerformLayout();
            _ = tabs.Handle; tabs.PerformLayout();
            foreach (TabPage page in tabs.TabPages) { _ = page.Handle; page.PerformLayout(); }
            // 2026-12-08 Steve Peng：先清除舊卡片會暴露短暫空白；新卡片先在未顯示容器建立。
            // 完整新內容加入後才移除舊內容；只更換內容子樹，不改Reader可見性、HWND或焦點。
            using var staged=Stack();staged.Size=currentPanel.ClientSize;staged.Font=currentPanel.Font;
            try
            {
            state.ForeColor = Muted;
            ClearPanel(historyPanel); ClearPanel(sourcePanel); ClearPanel(pendingPanel);
            var active = latest.Where(e => e.Current || e.PendingConfirmation || e.ManualSnapshot).OrderBy(e => e.Bounds.Top).ThenBy(e => e.Bounds.Left).ToArray();
            // 2026-12-01 Steve Peng：待確認裁區原先擠走已取得的中文；分頁呈現，不改來源順序或自動送譯條件。
            foreach (var entry in active) AddEntry(entry.PendingConfirmation ? pendingPanel : staged, entry, false);
            pendingPage.Text = $"待確認 ({active.Count(e => e.PendingConfirmation)})";
            if (tabs.SelectedTab == recentPage) RenderHistory();
            if (tabs.SelectedTab == sourcePage) RenderSources();
            if (staged.Controls.Count == 0) staged.Controls.Add(TextLabel("等待目前畫面的有效譯文。\n可繼續遊戲，或使用「待確認」及「框選翻譯」。", 12, Muted));
            if (pendingPanel.Controls.Count == 0) pendingPanel.Controls.Add(TextLabel("目前沒有需要確認的文字裁區。", 11, Muted));
            if (historyPanel.Controls.Count == 0) historyPanel.Controls.Add(TextLabel("尚無上一頁譯文。", 11, Muted));
            SizeGroups(staged);
            var previous=currentPanel.Controls.Cast<Control>().ToArray();
            currentPanel.SuspendLayout();
            try
            {
                currentPanel.Controls.AddRange(staged.Controls.Cast<Control>().ToArray());
                ClearPanel(currentPanel,previous);
            }
            finally { currentPanel.ResumeLayout(false); }
            SizeGroups(currentPanel); SizeGroups(historyPanel); SizeGroups(sourcePanel); SizeGroups(pendingPanel);
            currentPanel.PerformLayout();
            if (preserveScroll) currentPanel.AutoScrollPosition = new Point(-scroll.X, -scroll.Y);
            }
            finally { ClearPanel(staged); }
        }

        // 2026-12-01 Steve Peng：未開啟的12筆歷史曾隨每次當前更新重建，64次控制項觀察耗時56秒。
        // 僅在查看歷史、已開啟歷史收到更新或準備暫停時建立控制項；資料及暫停快照仍完整保留。
        private void RenderHistory()
        {
            ClearPanel(historyPanel);
            foreach (var entry in history.Concat(latest.Where(e => !e.Current && !e.PendingConfirmation && !e.ManualSnapshot && e.Lines.Length > 0)).GroupBy(e => (e.Session, e.SourceId, e.Owner, e.Epoch, e.Revision,e.RequestId)).Select(g => g.First()).Take(12))
                AddEntry(historyPanel, entry, true);
            if (historyPanel.Controls.Count == 0) historyPanel.Controls.Add(TextLabel("尚無上一頁譯文。", 11, Muted));
            SizeGroups(historyPanel);
        }

        // 2026-12-05 Steve Peng：目前隔離版只有具名區域／手動快照；隱藏未啟用的自動候選及重複近期頁。
        // 永久分類紀錄仍沿用原資料與控制項，原畫查看不再依賴會因隱藏頁而改變的索引。
        internal void UseSnapshotNavigation()
        {
            tabs.TabPages.Remove(pendingPage); tabs.TabPages.Remove(recentPage);
            journalPage.Text = "翻譯紀錄";
        }

        private void RenderSources()
        {
            ClearPanel(sourcePanel);
            // 歷史查看必須沿用點選那筆的原圖，不以目前頁圖片代替。
            var sources = viewedSource == null ? latest.Where(e => e.Current || e.PendingConfirmation || e.ManualSnapshot) : new[] { viewedSource };
            foreach (var entry in sources) AddSource(sourcePanel, entry);
            if (sourcePanel.Controls.Count == 0) sourcePanel.Controls.Add(TextLabel("取得當前來源裁圖後會顯示於此。", 11, Muted));
            SizeGroups(sourcePanel);
        }

        private void AddEntry(FlowLayoutPanel panel, TranslationReaderState.Entry entry, bool past)
        {
            int groupWidth = Math.Max(96, panel.Width - panel.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4), contentWidth = groupWidth - 4;
            var group = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = groupWidth, MaximumSize = new Size(groupWidth, 0),
                Padding = new Padding(2), Margin = new Padding(0, 0, 0, 6), BackColor = Surface };
            if (past || entry.PendingConfirmation || entry.ManualSnapshot && ClientSize.Height >= 220 || latest.Count(e => e.Current) > 1)
            {
                var caption = TextLabel(SnapshotCaption(entry, past), 9, Muted);
                if (entry.ManualSnapshot) caption.Name = "snapshotOrigin";
                group.Controls.Add(caption);
            }
            if (past && entry.ReceivedAt != default)
                group.Controls.Add(TextLabel($"晚回覆 · 原事件 {entry.CapturedAt.ToLocalTime():HH:mm:ss} · 收到 {entry.ReceivedAt.ToLocalTime():HH:mm:ss}", 9, Muted));
            // 2026-12-01 Steve Peng：Capture 等追溯資料留在原畫對照頁，主畫面先顯示譯文。
            var items = entry.Items ?? entry.Lines.Select((line, i) => new TranslationReaderState.Item(
                entry.Owner + "/" + i, i + 1, RectangleF.Empty, entry.SourceLines?.ElementAtOrDefault(i), line, !string.IsNullOrWhiteSpace(line))).ToArray();
            using var original = Decode(entry.SourcePng);
            if (entry.PendingConfirmation)
            {
                if (original != null) group.Controls.Add(new PictureBox { Image = new Bitmap(original), SizeMode = PictureBoxSizeMode.Zoom,
                    Width = contentWidth, Height = Math.Clamp(original.Height * contentWidth / Math.Max(1, original.Width), 80, 260),
                    AccessibleName = "待確認的原畫文字候選裁圖", BackColor = Background });
                group.Controls.Add(TextLabel("尚未取得有效自動譯文。請核對裁圖包含所需文字，再決定是否翻譯這份快照。", 11, Muted));
                var confirm = ActionButton("翻譯此快照", "確認此候選裁圖，透過既有手動流程翻譯；不是遊戲操作");
                confirm.Click += (_, _) => CandidateTranslationRequested?.Invoke(entry);
                group.Controls.Add(confirm); panel.Controls.Add(group); return;
            }
            var bands = new List<List<TranslationReaderState.Item>>();
            foreach (var item in items.Where(i => !i.Area.IsEmpty).OrderBy(i => i.Area.Top).ThenBy(i => i.Area.Left))
            {
                var band = bands.LastOrDefault();
                if (band == null || item.Area.Top >= band.Min(i => i.Area.Bottom)) bands.Add(new() { item });
                else band.Add(item);
            }
            bool spatial = items.Length > 1 && items.All(item => !item.Area.IsEmpty);
            // 2026-12-01 Steve Peng：原先一個空白槽沒有座標，就將整組雙欄選單排成直列。
            // 僅當現有幾何與全部來源序號共同證明完整行列時，保留空槽的呈現位置；
            // 不建立虛構裁圖、修改 Item ID 或推定未知文字的位置。證據不足仍用原畫編號對照。
            if (!spatial && bands.Count > 0 && items.Where(i => i.Area.IsEmpty).All(i => !i.Valid && string.IsNullOrWhiteSpace(i.Source) && string.IsNullOrWhiteSpace(i.Translation)))
            {
                var columns = bands.OrderByDescending(b => b.Count).First().OrderBy(i => i.Area.Left).ToArray();
                var cells = new Dictionary<TranslationReaderState.Item, (int Row, int Column)>();
                bool aligned = bands.Count * columns.Length == items.Length
                    && items.Select(i => i.Ordinal).OrderBy(i => i).SequenceEqual(Enumerable.Range(1, items.Length));
                for (int r = 0; aligned && r < bands.Count; r++)
                {
                    foreach (var item in bands[r])
                    {
                        var matching = Enumerable.Range(0, columns.Length).Where(c => item.Area.Left < columns[c].Area.Right && item.Area.Right > columns[c].Area.Left).ToArray();
                        if (matching.Length != 1 || cells.Values.Contains((r, matching[0]))) { aligned = false; break; }
                        cells.Add(item, (r, matching[0]));
                    }
                }
                bool rowMajor = aligned && cells.All(p => p.Key.Ordinal - 1 == p.Value.Row * columns.Length + p.Value.Column);
                bool columnMajor = aligned && cells.All(p => p.Key.Ordinal - 1 == p.Value.Column * bands.Count + p.Value.Row);
                if (rowMajor || columnMajor)
                {
                    var ordered = items.OrderBy(i => i.Ordinal).ToArray();
                    for (int r = 0; r < bands.Count; r++)
                        bands[r] = Enumerable.Range(0, columns.Length).Select(c => ordered[rowMajor ? r * columns.Length + c : c * bands.Count + r]).ToList();
                    spatial = true;
                }
            }
            if (spatial)
            {
                // 只重排呈現座標，不改回覆槽或項目ID；空槽保留經驗證的行列順序。
                foreach (var band in bands)
                {
                    var row = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                        Width = contentWidth, ColumnCount = band.Count, RowCount = 1, Margin = new Padding(0, 1, 0, 1) };
                    var ordered = band.Any(i => i.Area.IsEmpty) ? band.ToArray() : band.OrderBy(i => i.Area.Left).ToArray();
                    for (int i = 0; i < ordered.Length; i++)
                    { row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / ordered.Length));
                        row.Controls.Add(ItemCard(entry, ordered[i], original, Math.Max(72, contentWidth / ordered.Length - 4), past, ordered[i].Area.IsEmpty), i, 0); }
                    group.Controls.Add(row);
                }
            }
            else foreach (var item in items) group.Controls.Add(ItemCard(entry, item, original, contentWidth, past));
            foreach (var label in group.Controls.OfType<Label>()) label.MaximumSize = new Size(contentWidth, 0);
            panel.Controls.Add(group);
        }

        private Control ItemCard(TranslationReaderState.Entry entry, TranslationReaderState.Item item, Bitmap original, int width, bool past, bool knownEmpty = false)
        {
            if(item.Valid)item=item with {Translation=ChineseText(entry,item.Translation)};
            if ((entry.Items?.Length ?? entry.Lines.Length) > 1)
                return CompactItem(entry, item, original, width, knownEmpty);
            // 2026-12-01 Steve Peng：180px短窗僅44px內容高度，重複快照標題與內距曾擠掉全部中文。
            // 短窗維持13pt，先呈現段落；完整來源及記錄時間保留於原畫對照，不改原資料或遊戲畫面。
            bool compactParagraph = ClientSize.Height < 220;
            var card = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = width, MaximumSize = new Size(width, 0),
                Padding = new Padding(compactParagraph ? 2 : 8), Margin = new Padding(0, 2, 6, 6), BackColor = PanelColor,
                AccessibleName = $"第{item.Ordinal}項，{(item.Valid ? item.Translation : "譯文待確認")}" };
            if (!compactParagraph && original != null && !item.Area.IsEmpty)
            {
                var crop = Rectangle.Intersect(new Rectangle(Point.Empty, original.Size), ProfileGeometry.ToScreen(item.Area, new Rectangle(Point.Empty, original.Size)));
                if (!crop.IsEmpty)
                { var image = original.Clone(crop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    card.Controls.Add(new PictureBox { Image = image, SizeMode = PictureBoxSizeMode.Zoom,
                        Width = width - 16, Height = Math.Clamp(crop.Height, 34, 90), BackColor = Background,
                        AccessibleName = $"第{item.Ordinal}項原始文字裁圖" }); }
            }
            // 2026-12-01 Steve Peng：原卡片直接把 LF 寫入 Win32 TextBox，技能與段落會黏成一行。
            // 僅將顯示副本轉為 Windows 換行；原始回覆、項目內容及快取保持不變。
            var translation = new TextBox { Text = (item.Valid ? item.Translation : "譯文待確認")?.ReplaceLineEndings(Environment.NewLine), Multiline = true, ReadOnly = true,
                WordWrap = true, BorderStyle = BorderStyle.None, Width = width - 16, BackColor = PanelColor,
                ForeColor = item.Valid ? TranslationInk : Muted, Font = new Font("Microsoft JhengHei UI", 13),
                AccessibleName = $"第{item.Ordinal}項完整繁體中文，可選取與複製" };
            int needed = TextRenderer.MeasureText(translation.Text, translation.Font, new Size(width - 20, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height + 8;
            translation.Height = Math.Max(32, needed);
            translation.ScrollBars = ScrollBars.None;
            AttachTranslationMenu(translation,s=>ChineseReplacementRequested?.Invoke(entry,s),s=>OriginalGlossaryRequested?.Invoke(entry,s));
            card.Controls.Add(translation);
            // 單段先讀譯文，原畫仍在卡片下方及原畫分頁；不縮小字級、不改來源或遊戲畫面。
            card.Controls.SetChildIndex(translation, 0);
            if (!compactParagraph && !string.IsNullOrWhiteSpace(item.Source))
            { var source = TextLabel(item.Source, 10, Muted); source.MaximumSize = new Size(width - 16, 0); card.Controls.Add(source); }
            var view = ActionButton("查看對照", $"查看第{item.Ordinal}項原畫與譯文，不操作遊戲");
            view.MinimumSize = new Size(Math.Min(116, width - 16), 38); view.Font = new Font("Microsoft JhengHei UI", 10);
            view.Click += (_, _) => { viewedItem = item.Id; viewedSource = entry; selected.Text = "◇ 手動查看 · " + (item.Valid ? item.Translation : "譯文待確認"); tabs.SelectedTab = sourcePage; };
            card.Controls.Add(view);
            return card;
        }

        // 2026-12-01 Steve Peng：短項原有重複標題與大卡片，六項需900px才完整可見。
        // 保留真實項目ID、順序、裁圖與中文；單欄同列，多欄兩列，列高依中文字實際換行增長。
        private Control CompactItem(TranslationReaderState.Entry entry, TranslationReaderState.Item item, Bitmap original, int width, bool knownEmpty)
        {
            bool condensed = ClientSize.Height < 220;
            bool sideBySide = width >= 240 || condensed;
            bool gameSelected = entry.Current && entry.SelectedItemId == item.Id;
            int numberWidth = 36, pictureHeight = 28;
            var card = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = width, MaximumSize = new Size(width, 0),
                Padding = new Padding(2), Margin = new Padding(0, 0, 2, 2), BackColor = Surface,
                AccessibleName = $"第{item.Ordinal}項，{(item.Valid ? item.Translation : "譯文待確認")}" };
            int usable = Math.Max(60, width - 4);
            var row = new TableLayoutPanel { Width = usable, ColumnCount = sideBySide ? 3 : 2,
                RowCount = sideBySide ? 1 : 2, Margin = Padding.Empty, Padding = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, numberWidth));
            if(sideBySide)
            {
                row.ColumnStyles.Add(condensed ? new ColumnStyle(SizeType.Absolute, 0) : new ColumnStyle(SizeType.Percent, 44));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, condensed ? 100 : 56));
            }
            else row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var position = TextLabel((gameSelected ? "▶" : "") + item.Ordinal.ToString("00"), 9, gameSelected ? Accent : Muted);
            position.Name = "position:" + item.Id;
            position.AutoSize = false; position.Dock = DockStyle.Fill; position.Margin = Padding.Empty;
            position.TextAlign = ContentAlignment.MiddleLeft;
            row.Controls.Add(position, 0, 0);
            var picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
                Margin = new Padding(0, 1, sideBySide ? 6 : 0, 1), BackColor = Background,
                AccessibleName = $"第{item.Ordinal}項原始文字裁圖" };
            if (original != null && !item.Area.IsEmpty)
            {
                var crop = Rectangle.Intersect(new Rectangle(Point.Empty, original.Size), ProfileGeometry.ToScreen(item.Area, new Rectangle(Point.Empty, original.Size)));
                if (!crop.IsEmpty) picture.Image = original.Clone(crop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            }
            row.Controls.Add(picture, 1, 0);
            string text = item.Valid ? item.Translation : knownEmpty ? "空位" : item.Area.IsEmpty ? "位置待確認" : "譯文待確認";
            var view = ActionButton(text, $"查看第{item.Ordinal}項原畫與譯文，不操作遊戲");
            view.Name = "translation:" + item.Id;
            view.Dock = DockStyle.Fill; view.AutoSize = false; view.MinimumSize = Size.Empty; view.Margin = Padding.Empty;
            view.Font = new Font("Microsoft JhengHei UI", 13); view.TextAlign = ContentAlignment.MiddleLeft;
            int textWidth = sideBySide ? Math.Max(40, (usable - numberWidth) * (condensed ? 100 : 56) / 100 - 8) : usable - 8;
            int needed = TextRenderer.MeasureText(text, view.Font, new Size(textWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height + 8;
            int textHeight = Math.Max(32, needed);
            row.Height = sideBySide ? Math.Max(condensed ? 36 : 38, textHeight) : pictureHeight + textHeight;
            if (sideBySide) row.RowStyles.Add(new RowStyle(SizeType.Absolute, row.Height));
            else { row.RowStyles.Add(new RowStyle(SizeType.Absolute, pictureHeight)); row.RowStyles.Add(new RowStyle(SizeType.Absolute, textHeight)); }
            picture.Visible = !condensed;
            if (item.Valid) view.ForeColor = TranslationButtonInk;
            if (gameSelected) { view.FlatAppearance.BorderColor = Accent; view.FlatAppearance.BorderSize = 2; }
            view.Click += (_, _) => { viewedItem = item.Id; SetHeader(); };
            picture.Click += (_, _) => { viewedItem = item.Id; viewedSource = entry; SetHeader(); tabs.SelectedTab = sourcePage; };
            if(sideBySide) row.Controls.Add(view, 2, 0);
            else { row.Controls.Add(view, 0, 1); row.SetColumnSpan(view, 2); }
            card.Controls.Add(row); return card;
        }

        internal static Bitmap Decode(byte[] png)
        {
            if (png == null || png.Length > 8 * 1024 * 1024) return null;
            try { using var stream = new MemoryStream(png, false); using var image = Image.FromStream(stream);
                return image.Width > 4096 || image.Height > 4096 ? null : new Bitmap(image); }
            catch (ArgumentException) { return null; }
        }
        private void AddSource(FlowLayoutPanel panel, TranslationReaderState.Entry entry)
        {
            panel.Controls.Add(TextLabel(entry.Name + (entry.Expired ? " · 歷史來源快照" : " · 文字來源快照"), 11, Accent));
            panel.Controls.Add(TextLabel($"來源 {entry.SourceName ?? entry.SourceId ?? "未記錄"}\nSession {entry.Session} · 內容版次 {entry.Revision}\n裁圖 Capture {entry.PreviewCaptureId} · 有效回覆 Capture {entry.CaptureId}" +
                (entry.CapturedAt == default ? "" : $"\n來源記錄 {entry.CapturedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss}"),9,Muted));
            var original = Decode(entry.SourcePng);
            if (original == null) { panel.Controls.Add(TextLabel("此結果沒有可核對的原畫裁圖。保留譯文，不猜測位置。", 11, Muted)); return; }
            using (var graphics = Graphics.FromImage(original))
            using (var pen = new Pen(Accent, Math.Max(1, original.Width / 320f)))
            using (var font = new Font("Microsoft JhengHei UI", Math.Max(8, original.Width / 28f), GraphicsUnit.Pixel))
                foreach (var item in entry.Items ?? Array.Empty<TranslationReaderState.Item>())
                { if (item.Area.IsEmpty) continue; var box = ProfileGeometry.ToScreen(item.Area, new Rectangle(Point.Empty, original.Size));
                    graphics.DrawRectangle(pen, box); graphics.DrawString(item.Ordinal.ToString(), font, Brushes.Gold, box.Location); }
            // 2026-12-02 Steve Peng：原畫直接置於TopDown容器時曾被壓為0px高；保留同一比例高度下限，避免對照頁缺圖。
            int pictureHeight = Math.Clamp(original.Height * 392 / Math.Max(1, original.Width), 100, 420);
            panel.Controls.Add(new PictureBox { Image = original, SizeMode = PictureBoxSizeMode.Zoom,
                Width = 392, Height = pictureHeight, MinimumSize = new Size(0, pictureHeight), BackColor = Surface,
                AccessibleName = entry.Name + "原畫文字區域與項目編號" });
            panel.Controls.Add(TextLabel("裁圖是文字來源快照；HP／MP等即時數值請看遊戲畫面。回覆中的日文尚未逐字覆核。", 10, Muted));
        }

        internal void SetManualSnapshot(string text, byte[] png, Rectangle bounds, DateTimeOffset capturedAt,
            TranslationReaderState.Entry context = null)
            => SetManualSnapshotCore(text,png,bounds,capturedAt,context);
        private string manualSnapshotKind,manualSnapshotSourceId,manualSnapshotOrigin = "人工快照";
        internal void SetManualSnapshotKind(string cacheLayer,string sourceId=null,string originLabel="人工快照")
        {manualSnapshotKind=cacheLayer;manualSnapshotSourceId=sourceId;manualSnapshotOrigin=string.IsNullOrWhiteSpace(originLabel)?"人工快照":originLabel;}
        private static string SnapshotCaption(TranslationReaderState.Entry entry, bool past)
            => entry.Name + (entry.PendingConfirmation ? " · 待確認" : entry.ManualSnapshot ? " · " + entry.SnapshotOrigin : past ? " · 已過期" : "") +
                (entry.ManualSnapshot && entry.CapturedAt != default ? " · 來源記錄 " + entry.CapturedAt.ToLocalTime().ToString("HH:mm:ss") : "");

        // 2026-12-10 Steve Peng：自動結果共用快照Reader，來源標示不能一律稱為人工。
        // 只更新既有標題；同模板重用不重建正文、不改Visible或焦點，凍結時延後呈現。
        private void RefreshSnapshotOriginLabel(string originLabel)
        {
            latest = latest.Select(entry => entry.ManualSnapshot ? entry with { SnapshotOrigin = originLabel } : entry).ToArray();
            if (paused) return;
            SetHeader();
            if (latest.FirstOrDefault(entry => entry.ManualSnapshot) is { } current)
                foreach (var label in currentPanel.Controls.Find("snapshotOrigin", true).OfType<Label>()) label.Text = SnapshotCaption(current, false);
        }
        internal void SetManualSnapshotCore(string text, byte[] png, Rectangle bounds, DateTimeOffset capturedAt,
            TranslationReaderState.Entry context = null,string gameId=null,string regionId=null,string category=null)
        {
            string sourceId=context?.SourceId??manualSnapshotSourceId??"manual-snapshot";
            // 2026-12-08 Steve Peng：相同戰鬥模板與相同原圖重讀，不重建玩家正在看的內容。
            // 新原畫／不同來源仍更新；每次擷取的歷史由Journal另存，這裡保留已展示快照的真實時間。
            if(manualSnapshotKind=="L3" && sourceId!="manual-snapshot" && latest is [{ManualSnapshot:true} previous] &&
                previous.Name=="戰鬥模板（省略動態數值）" && previous.Bounds==bounds &&
                previous.SourceId==sourceId && previous.Session==(context?.Session??0) &&
                previous.GameId==gameId && previous.RegionId==regionId && previous.Category==category &&
                previous.Lines.SequenceEqual(new[]{text}) && png!=null && previous.SourcePng?.SequenceEqual(png)==true)
            { RefreshSnapshotOriginLabel(manualSnapshotOrigin); return; }
            string id = "manual/" + capturedAt.UtcTicks;
            var item = new TranslationReaderState.Item(id + "/1", 1, png == null ? RectangleF.Empty : new RectangleF(0,0,1,1), null, text, true);
            // 2026-12-01 Steve Peng：候選確認沿用原來源的可追溯身分，仍明示為快照，不授予當前畫權。
            SetEntries(new[] { new TranslationReaderState.Entry(context?.Owner ?? id,
                manualSnapshotKind=="L3"?"戰鬥模板（省略動態數值）":manualSnapshotOrigin=="人工快照"?"手動翻譯":manualSnapshotOrigin+"翻譯", 1, context?.Revision ?? 1, 0, context?.CaptureId ?? 0, bounds,
                new[] { text }, null, false, true, false, Session:context?.Session ?? 0, SourceId:sourceId, CapturedAt:context?.CapturedAt ?? capturedAt,
                PreviewCaptureId:context?.PreviewCaptureId ?? 0, SourcePng:png, Items:new[] { item }, ManualSnapshot:true,
                SourceViewport:context?.SourceViewport ?? default, FrameBounds:context?.FrameBounds ?? default, SourceName:context?.SourceName,
                GameId:gameId??context?.GameId,RegionId:regionId??context?.RegionId,Category:category??context?.Category)
                { SnapshotOrigin = manualSnapshotOrigin } });
            if (!paused) tabs.SelectedIndex = 0;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); Dismissed?.Invoke(); }
            base.OnFormClosing(e);
        }

        // 輸入是目前遊戲完整客戶區與所在螢幕工作區。找不到畫面外空間即拒絕自動放置。
        internal static bool TryPlace(Rectangle game, Rectangle work, Size wanted, out Rectangle result)
        {
            result = Rectangle.Empty;
            if (game.Width <= 0 || game.Height <= 0 || work.Width <= 0 || work.Height <= 0) return false;
            const int gap = 12;
            var spaces = new[] {
                Rectangle.FromLTRB(Math.Max(work.Left, game.Right + gap), work.Top, work.Right, work.Bottom),
                Rectangle.FromLTRB(work.Left, work.Top, Math.Min(work.Right, game.Left - gap), work.Bottom),
                Rectangle.FromLTRB(work.Left, Math.Max(work.Top, game.Bottom + gap), work.Right, work.Bottom),
                Rectangle.FromLTRB(work.Left, work.Top, work.Right, Math.Min(work.Bottom, game.Top - gap)) };
            foreach (var space in spaces)
            {
                if (space.Width < 360 || space.Height < 280) continue;
                var box = new Rectangle(space.Left, Math.Clamp(game.Top, space.Top, space.Bottom - Math.Min(wanted.Height, space.Height)),
                    Math.Min(Math.Max(360, wanted.Width), space.Width), Math.Min(Math.Max(280, wanted.Height), space.Height));
                if (!work.Contains(box) || game.IntersectsWith(box)) continue;
                result = box; return true;
            }
            return false;
        }

        internal static bool TryPlace(Rectangle game, IReadOnlyList<Rectangle> workAreas, Size wanted, out Rectangle result)
        {
            foreach (var work in workAreas)
                if (TryPlace(game, work, wanted, out result)) return true;
            result = Rectangle.Empty; return false;
        }
    }
}
