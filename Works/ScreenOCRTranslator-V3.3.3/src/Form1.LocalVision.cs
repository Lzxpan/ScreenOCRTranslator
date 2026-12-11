using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    public partial class Form1
    {
        private string detectorStatusGame, detectorStatus;
        private DetectionTraining.TrainingWindow detectorTraining;

        private void ReportDetectorLoad(long session, string game, string message) => AutomaticUi(() =>
        {
            if (session != automaticSession) return;
            detectorStatusGame = game;
            detectorStatus = message;
            AppendAutomaticLog("[偵測] " + message);
        });

        private void OpenDetectorTraining()
        {
            if (detectorTraining is { IsDisposed: false }) { detectorTraining.Activate(); return; }
            detectorTraining = new DetectionTraining.TrainingWindow(DetectorBundleStore.RootForProfile(profileStore.FilePath),
                initialWindow: SelectedGameWindow, initialGameId: SelectedGameProfile?.DetectorGameId ?? SelectedGameProfile?.Id,
                monitoringTarget: handle => automaticCancellation != null && automaticSource?.Handle == handle,
                scheduleTrial: SetDetectorTrial, selectedModelGame: () => SelectedGameProfile?.DetectorGameId,
                prepareManualTraining: PrepareDetectorTrainingAsync,
                suggestDetector: OpenAnnotationDetector,
                initialModel: SelectedGameProfile?.Detector.Backend == DetectorBackend.CpuPpOcrV5
                    ? DetectorBundleStore.V5Family : DetectorBundleStore.V3Family);
            detectorTraining.Show(this);
        }

        // 2026-11-21 Steve Peng：標註建議使用目前遊戲的偵測設定，每次預測持有獨立 detector。
        private DetectionTraining.TrainingWindow.AnnotationDetector OpenAnnotationDetector()
        {
            var game = RequireGameProfile();
            var store = DetectorBundleStore.RootForGame(DetectorBundleStore.RootForProfile(profileStore.FilePath), game.DetectorGameId);
            return new(DetectorTrial.Load(game, store, out string fallback), game.DetectorGameId ?? game.Id, fallback);
        }

        // 2026-11-21 Steve Peng：按下訓練先撤下監看，等舊擷取和已送翻譯依原流程收尾。
        private async Task PrepareDetectorTrainingAsync()
        {
            PauseAutomaticTranslation("訓練中，自動翻譯已暫停。訓練結束後請按「開始翻譯」。");
            await automaticTask;
        }

        private async Task<string> SetDetectorTrial(string receipt)
        {
            var game = RequireGameProfile();
            if (receipt != null && (!game.AutoDetectRegions || game.Detector.Backend != DetectorBackend.OpenCvPpOcrV3))
                throw new InvalidOperationException("此試用適用啟用自動偵測及 V3 的遊戲設定。");
            string store = DetectorBundleStore.RootForGame(DetectorBundleStore.RootForProfile(profileStore.FilePath), game.DetectorGameId);
            string sha = receipt == null ? null : await Task.Run(() => DetectorTrial.ReadReady(receipt, game.DetectorGameId, store));
            var draft = ProfileStore.Copy(profileDocument);
            var target = draft.Profiles.Single(p => p.Id == game.Id);
            if (target.DetectorGameId != game.DetectorGameId)
                throw new InvalidOperationException("協作遊戲 ID 已變更，請重新選取驗收檔。");
            if (receipt == null && target.ValidatedDetectorTrial == null && target.PreviousGoodDetector != null)
                DetectorTrial.SaveSelection(target, target.PreviousGoodDetector, target.DetectorGameId);
            target.ValidatedDetectorTrial = sha;
            CommitProfileDraft(draft, game.Id, SelectedProfileRegion?.Id);
            return sha == null ? "下次開始監看使用上次模型。" : "下次開始監看試用 · " + sha;
        }

        // 2026-10-27 Steve Peng：原固定模型參數沒有設定入口；只編輯目前遊戲的監看快照。
        // 保存後沿原流程停止監看，下次啟動才整份載入；不更動一次性快捷框選或正式預設。
        private void EditLocalVisionOptions()
        {
            var profile = RequireGameProfile();
            string diagnostic = detectorStatusGame == profile.Id ? detectorStatus + "\r\n" : "";
            if (automaticController != null) diagnostic += automaticController.LocalVisionDiagnostic;
            using var dialog = new LocalVisionOptionsForm(profile, diagnostic, DetectorBundleStore.RootForProfile(profileStore.FilePath));
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var draft = ProfileStore.Copy(profileDocument);
            var target = draft.Profiles.Single(p => p.Id == profile.Id);
            DetectorTrial.SaveSelection(target, dialog.Detector, dialog.DetectorGameId);
            target.GraphicProcessing = dialog.GraphicOptions;
            target.AutomaticRegionPolicyVersion = dialog.RegionPolicyVersion;
            CommitProfileDraft(draft, profile.Id, SelectedProfileRegion?.Id);
            profileHint.Text = "本機設定已保存；按「開始翻譯」載入完整新快照。";
        }

        private async void SaveLocalGraphicTemplate()
        {
            if (isSelecting) return;
            bool hidden = false;
            try
            {
                var profile = RequireGameProfile();
                var viewport = GetProfileViewportBounds(out _);
                var source = new WindowCaptureSource(SelectedGameWindow);
                isSelecting = true; UpdateWorkflowActions(); CloseOverlay(); HideCursorHint();
                ProfileSetForegroundWindow(source.Handle);
                if (!WaitForProfileWindowReady(source.Handle)) throw new InvalidOperationException("請先讓遊戲畫面可擷取。");
                Hide(); hidden = true; WindowCaptureSource.DwmFlush();
                using var frame = await Task.Run(() => source.Capture(viewport));
                using var selection = new SelectionForm(frame, viewport) { Text = "框住完整非文字圖元；不能包含姓名、數字或要翻譯的文字", ShowInTaskbar = true };
                Rectangle chosen = Rectangle.Empty;
                selection.OnSelectionCompleted += (image, bounds) => { image.Dispose(); chosen = bounds; };
                activeSelector = selection; selection.ShowDialog(); activeSelector = null;
                if (chosen.IsEmpty) return;
                var crop = new Rectangle(chosen.X - viewport.X, chosen.Y - viewport.Y, chosen.Width, chosen.Height);
                if (!new Rectangle(Point.Empty, frame.Size).Contains(crop)) throw new ArgumentException("圖元必須完整位於遊戲畫面內。");
                using var patch = frame.Clone(crop, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                Show(); hidden = false;
                using var setup = new LocalTemplateSetupForm(patch, profile.Name, profile.GraphicProcessing, LocalGraphicTemplateStore);
                if (setup.ShowDialog(this) != DialogResult.OK) return;
                var store = LocalGraphicTemplateStore;
                var template = store.Create(patch, profile.Id, setup.TemplateName, frame.Size,
                    setup.LimitToSelection ? ProfileGeometry.ToRelative(crop, new Rectangle(Point.Empty, frame.Size)) : null,
                    setup.Metric, setup.BinaryMode, setup.GrayThreshold, confirmedNoText: true);
                template.ForegroundPolarity = setup.Polarity;
                template.MetricThreshold = setup.MetricThreshold;
                template.IsAmbiguousTextShape = setup.Ambiguous;
                template.HasExplicitUiScope = setup.ExplicitGraphic;
                // 新樣本只供Observe；Apply驗證資格與啟用狀態在模板管理中分開設定。
                template.ValidatedForApply = false;
                store.Save(template);
                profileHint.Text = "已保存本遊戲模板（Observe）；下次監看載入。模板目錄：" + store.Root;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is IOException || ex is System.Runtime.InteropServices.ExternalException)
            { if (!IsDisposed) MessageBox.Show(this, ex.Message, "模板未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally
            {
                activeSelector = null; isSelecting = false;
                if (!IsDisposed) { UpdateWorkflowActions(); if (hidden) Show(); }
            }
        }

        private void ImportLocalGraphicTemplate()
        {
            var profile = RequireGameProfile();
            using var open = new OpenFileDialog { Title = "匯入本遊戲的非文字模板", Filter = "模板 JSON|*.json", CheckFileExists = true };
            if (open.ShowDialog(this) != DialogResult.OK) return;
            var store = LocalGraphicTemplateStore;
            var template = store.Import(open.FileName, profile.Id);
            store.Save(template);
            profileHint.Text = "已匯入「" + template.Name + "」；下次監看載入，現有設定與其他遊戲模板保留。";
        }

        private void ManageLocalGraphicTemplates()
        {
            var profile = RequireGameProfile();
            var store = LocalGraphicTemplateStore;
            using var dialog = new Form { Text = "灰階／二值模板：" + profile.Name, ClientSize = new Size(710, 450),
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false };
            var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, Bounds = new Rectangle(12, 12, 450, 340) };
            list.Columns.Add("名稱", 158); list.Columns.Add("度量／門檻", 170); list.Columns.Add("啟用", 50); list.Columns.Add("Apply", 55);
            var preview = new PictureBox { Bounds = new Rectangle(474, 12, 224, 200), SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle };
            var detail = new Label { Bounds = new Rectangle(474, 220, 224, 132) };
            var toggle = new Button { Text = "啟用／停用", Bounds = new Rectangle(12, 368, 125, 30) };
            var validate = new Button { Text = "設定 Apply 驗證資格", Bounds = new Rectangle(145, 368, 175, 30) };
            var compare = new Button { Text = "比較／避讓預覽", Bounds = new Rectangle(328, 368, 134, 30) };
            var undo = new Button { Text = "撤銷上一筆變更", Bounds = new Rectangle(12, 408, 150, 30), Enabled = false };
            (string Id, bool Enabled, bool Validated, RectangleF? ProtectedText)? previous = null;
            var close = new Button { Text = "關閉", Bounds = new Rectangle(608, 408, 90, 30), DialogResult = DialogResult.Cancel };
            GraphicTemplateDefinition Selected() => list.SelectedItems.Count == 1 ? list.SelectedItems[0].Tag as GraphicTemplateDefinition : null;
            void RefreshItems()
            {
                list.Items.Clear(); var snapshot = store.Load(profile.Id);
                foreach (var t in snapshot.Templates) list.Items.Add(new ListViewItem(new[] { t.Name, t.Metric + " " + t.MetricThreshold.ToString("0.00"), t.Enabled ? "是" : "否", t.ValidatedForApply ? "是" : "否" }) { Tag = t });
                detail.Text = string.Join("\r\n", snapshot.Warnings);
            }
            list.SelectedIndexChanged += (_, __) =>
            {
                var old = preview.Image; preview.Image = null; old?.Dispose();
                var t = Selected(); if (t == null) return;
                using var bytes = new MemoryStream(t.ImagePng, false); using var image = new Bitmap(bytes); preview.Image = new Bitmap(image);
                detail.Text = $"{t.SourceWidth} × {t.SourceHeight}\r\n{t.Metric}：{t.MetricThreshold:0.00}\r\n{t.BinaryMode}／{t.ForegroundPolarity}\r\n已確認無文字：{t.Confirmed}\r\nApply 資格：{t.ValidatedForApply}";
            };
            void Change(Action action)
            {
                try { action(); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
                { MessageBox.Show(dialog, ex.Message, "模板未變更", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
            // 2026-11-03 Steve Peng：只保存這個管理視窗上一筆狀態；撤銷不改圖像檔、不影響其他模板或遊戲。
            void Remember(GraphicTemplateDefinition t) { previous = (t.Id, t.Enabled, t.ValidatedForApply,t.ProtectedTextArea); undo.Enabled = true; }
            toggle.Click += (_, __) => Change(() => { var t = Selected(); if (t != null) { store.SetEnabled(profile.Id, t.Id, !t.Enabled); Remember(t); RefreshItems(); } });
            compare.Click += (_, __) => Change(() =>
            {
                var t=Selected(); if(t==null)return;
                var original=t.ProtectedTextArea;
                if(!LocalTemplateSetupForm.ShowMaskPreview(dialog,t,editProtection:true)||t.ProtectedTextArea==original)return;
                var updated=t.ProtectedTextArea;t.ProtectedTextArea=original;Remember(t);
                t.ProtectedTextArea=updated;t.ValidatedForApply=false;store.Save(t);RefreshItems();
            });
            undo.Click += (_, __) => Change(() =>
            {
                if (previous is not { } old) return;
                var t = store.Load(profile.Id).Templates.Single(x => x.Id == old.Id);
                t.Enabled = old.Enabled; t.ValidatedForApply = old.Validated; t.ProtectedTextArea=old.ProtectedText; store.Save(t);
                previous = null; undo.Enabled = false; RefreshItems();
            });
            validate.Click += (_, __) => Change(() =>
            {
                var t = Selected(); if (t == null) return;
                if (!t.ValidatedForApply && !LocalTemplateSetupForm.ShowMaskPreview(dialog, t)) return;
                if (!t.ValidatedForApply && MessageBox.Show(dialog,
                    "只有已測過本遊戲的文字反例，且沒有刪字、裁字或遮住姓名／數字的模板，才可標示通過。\r\n\r\n已完成驗證並允許此模板用於 Apply？",
                    "Apply 驗證資格", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                store.SetValidatedForApply(profile.Id, t.Id, !t.ValidatedForApply); Remember(t); RefreshItems();
            });
            dialog.Controls.AddRange(new Control[] { list, preview, detail, toggle, validate, compare, undo, close }); dialog.CancelButton = close;
            try { RefreshItems(); dialog.ShowDialog(this); } finally { preview.Image?.Dispose(); }
        }
    }

    internal sealed class LocalTemplateSetupForm : Form
    {
        private readonly TextBox name = new TextBox { MaxLength = 80, Text = "非文字圖元" };
        private readonly ComboBox metric = Choice<GraphicTemplateMetric>();
        private readonly ComboBox binary = Choice<GraphicBinaryMode>();
        private readonly ComboBox polarity = Choice<GraphicForegroundPolarity>();
        private readonly NumericUpDown threshold = new NumericUpDown { Minimum = 1, Maximum = 254, Value = 128 };
        private readonly NumericUpDown matchThreshold = new NumericUpDown { Minimum = -1, Maximum = 1, DecimalPlaces = 2, Increment = .01m };
        private readonly CheckBox noText = new CheckBox { Text = "已確認完整圖元，不含姓名、數字或要翻譯的文字" };
        private readonly CheckBox ambiguous = new CheckBox { Text = "形狀可能是文字符號，例如 >、▶、一、負號", Checked = true };
        private readonly CheckBox explicitGraphic = new CheckBox { Text = "明確指定此形狀在本遊戲是圖元（仍需 Apply 驗證）" };
        private readonly CheckBox limit = new CheckBox { Text = "只在目前框選位置比對（以遊戲畫面相對座標保存）" };
        internal string TemplateName => name.Text;
        internal GraphicTemplateMetric Metric => (GraphicTemplateMetric)metric.SelectedItem;
        internal GraphicBinaryMode BinaryMode => (GraphicBinaryMode)binary.SelectedItem;
        internal GraphicForegroundPolarity Polarity => (GraphicForegroundPolarity)polarity.SelectedItem;
        internal int GrayThreshold => (int)threshold.Value;
        internal double MetricThreshold => (double)matchThreshold.Value;
        internal bool Ambiguous => ambiguous.Checked;
        internal bool ExplicitGraphic => explicitGraphic.Checked;
        internal bool LimitToSelection => limit.Checked;
        internal LocalTemplateSetupForm(Bitmap image, string game, GraphicPipelineOptions options = null, GraphicTemplateStore templateStore = null)
        {
            Text = "儲存為非文字模板：" + game; ClientSize = new Size(590, 490);
            FormBorderStyle = FormBorderStyle.FixedDialog; StartPosition = FormStartPosition.CenterParent; MaximizeBox = MinimizeBox = false;
            Controls.Add(new PictureBox { Bounds = new Rectangle(12, 12, 160, 170), Image = image, SizeMode = PictureBoxSizeMode.Zoom });
            var labels = new[] { "名稱", "匹配方式", "二值策略", "前景極性", "固定灰階門檻" };
            var editors = new Control[] { name, metric, binary, polarity, threshold };
            for (int i = 0; i < editors.Length; i++) { Controls.Add(new Label { Text = labels[i], Bounds = new Rectangle(184, 12 + i * 34, 110, 26) }); editors[i].SetBounds(304, 12 + i * 34, 270, 26); Controls.Add(editors[i]); }
            binary.Items.Clear(); binary.Items.AddRange(new object[] { GraphicBinaryMode.Fixed, GraphicBinaryMode.Otsu });
            metric.SelectedIndexChanged += (_, __) =>
            {
                bool shape = Metric == GraphicTemplateMetric.BinaryForegroundIoU;
                matchThreshold.Minimum = shape ? .01m : -1;
                matchThreshold.Value = (decimal)(shape ? options?.BinaryForegroundIoUThreshold ?? .85 :
                    Metric == GraphicTemplateMetric.GrayAppearanceNcc ? GraphicTemplateStore.InitialGrayAppearanceNccThreshold : options?.GrayCorrelationThreshold ?? .93);
            };
            metric.SelectedItem = GraphicTemplateMetric.BinaryForegroundIoU; binary.SelectedItem = GraphicBinaryMode.Otsu; polarity.SelectedItem = GraphicForegroundPolarity.Dark;
            matchThreshold.Minimum = .01m; matchThreshold.Value = (decimal)(options?.BinaryForegroundIoUThreshold ?? .85);
            var checks = new[] { noText, ambiguous, explicitGraphic, limit };
            for (int i = 0; i < checks.Length; i++) { checks[i].SetBounds(12, 200 + i * 36, 565, 30); Controls.Add(checks[i]); }
            Controls.Add(new Label { Text = "固定箭頭可用 BinaryForegroundIoU；頭像可試 GrayAppearanceNcc。\r\nGrayCorrelation 保留舊 CCORR；NCC 0.90 僅試驗起點，不能沿用舊門檻。\r\n新模板先 Observe；原圖不變，預覽白色代表比較／前景／避讓像素。", Bounds = new Rectangle(12, 352, 565, 60) });
            var preview = new Button { Text = "預覽本例實際範圍", Bounds = new Rectangle(12, 412, 160, 26) };
            preview.Click += (_, __) =>
            {
                try
                {
                    var draft = (templateStore ?? new GraphicTemplateStore()).Create(image, "preview", "preview", image.Size, metric: Metric,
                        binaryMode: BinaryMode, grayThreshold: GrayThreshold, confirmedNoText: true);
                    draft.ForegroundPolarity = Polarity; draft.MetricThreshold = MetricThreshold; ShowMaskPreview(this, draft);
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is System.Runtime.InteropServices.ExternalException)
                { MessageBox.Show(this, ex.Message, "模板預覽不可用", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            Controls.AddRange(new Control[] { preview, new Label { Text = "匹配門檻", Bounds = new Rectangle(184, 412, 110, 26) }, matchThreshold });
            matchThreshold.SetBounds(304, 412, 100, 26);
            var save = new Button { Text = "保存模板", Bounds = new Rectangle(372, 442, 100, 32) };
            save.Click += (_, __) => { if (!noText.Checked || string.IsNullOrWhiteSpace(name.Text)) { MessageBox.Show(this, "請填名稱，並確認不含要翻譯的文字。"); return; } DialogResult = DialogResult.OK; };
            var cancel = new Button { Text = "取消", Bounds = new Rectangle(480, 442, 94, 32), DialogResult = DialogResult.Cancel };
            Controls.AddRange(new Control[] { save, cancel }); AcceptButton = save; CancelButton = cancel;
        }
        // 功能：並排呈現原圖與目前實際使用的三種 mask；預覽只借用模板，不塗改來源或保存設定。
        // 不完整／零變異模板只能關閉；回傳 true 只代表使用者核對預覽，Apply 仍須既有文字反例確認。
        internal static bool ShowMaskPreview(IWin32Window owner, GraphicTemplateDefinition template,bool editProtection=false)
        {
            using var stream = new MemoryStream(template.ImagePng, false); using var source = new Bitmap(stream);
            using var prepared = PreparedTemplate.TryCreate(template);
            using var dialog = new Form { Text = "模板原圖與比較／避讓範圍", ClientSize = new Size(676, 304),
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MaximizeBox = false, MinimizeBox = false };
            bool complete = prepared != null && prepared.Valid.All(x => x);
            var pictures = new PictureBox[4]; var names = new[] { "原圖（保留原像素）", "可信比較像素", "形狀前景", "排除／避讓 footprint" };
            for (int i = 0; i < pictures.Length; i++)
            {
                dialog.Controls.Add(new Label { Text = names[i], Bounds = new Rectangle(12 + i * 166, 12, 154, 24) });
                pictures[i] = new PictureBox { Bounds = new Rectangle(12 + i * 166, 40, 154, 154), BorderStyle = BorderStyle.FixedSingle, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
                dialog.Controls.Add(pictures[i]);
            }
            pictures[0].Image = new Bitmap(source);
            Bitmap Mask(bool[] values)
            {
                var result = new Bitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                for (int y = 0; y < result.Height; y++) for (int x = 0; x < result.Width; x++) result.SetPixel(x, y, values[y * result.Width + x] ? Color.White : Color.Black);
                return result;
            }
            if (prepared != null) { pictures[1].Image = Mask(prepared.Valid); pictures[2].Image = Mask(prepared.Foreground); pictures[3].Image = Mask(prepared.Footprint); }
            var info = new Label { Bounds = new Rectangle(12, 202, 650, 56), Text = prepared == null ?
                "UNKNOWN：無可靠前景或比較資料；不能確認 Apply。原圖保留，可重新框選乾淨樣本。" :
                $"{template.Metric}，門檻 {template.MetricThreshold:0.00}；前景 {template.BinaryMode} 實際門檻 {prepared.ForegroundThreshold?.ToString() ?? "匯入 mask"}。\r\n" +
                (complete ? "白色為本次實際範圍；按比例顯示。請核對姓名、數字、淡字及圖元旁文字均未包含在避讓範圍。" : "UNKNOWN：比較區含透明或未納入像素；僅供定位，不能確認 Apply。") };
            var confirm = new Button { Text = editProtection?"保存保字範圍":complete?"已核對預覽":"關閉", Bounds = new Rectangle(540, 264, 122, 28), DialogResult = complete||editProtection?DialogResult.OK:DialogResult.Cancel };
            var cancel = new Button { Text = "取消", Bounds = new Rectangle(410, 264, 122, 28), DialogResult = DialogResult.Cancel, Visible = complete||editProtection };
            var box=pictures[0];RectangleF? protection=template.ProtectedTextArea;PointF? start=null;
            RectangleF ImageRect()
            {
                float scale=Math.Min(box.ClientSize.Width/(float)source.Width,box.ClientSize.Height/(float)source.Height);
                float w=source.Width*scale,h=source.Height*scale;
                return new RectangleF((box.ClientSize.Width-w)/2,(box.ClientSize.Height-h)/2,w,h);
            }
            PointF Relative(Point position)
            {
                var view=ImageRect();return new PointF(Math.Clamp((position.X-view.X)/view.Width,0,1),Math.Clamp((position.Y-view.Y)/view.Height,0,1));
            }
            bool Conflict()
            {
                if(protection is not RectangleF area||prepared==null)return false;
                var domain=new Rectangle(Point.Empty,source.Size);
                var selected=ProfileGeometry.ToScreen(area,domain);
                for(int y=selected.Top;y<selected.Bottom;y++)for(int x=selected.Left;x<selected.Right;x++)
                    if(prepared.Footprint[y*source.Width+x])return true;
                return false;
            }
            box.Paint+=(_,e)=>
            {
                if(protection is not RectangleF area)return;
                var view=ImageRect();using var pen=new Pen(Color.Red,2);
                e.Graphics.DrawRectangle(pen,view.X+area.X*view.Width,view.Y+area.Y*view.Height,area.Width*view.Width,area.Height*view.Height);
            };
            if(editProtection)
            {
                info.Text="在左圖拖框標示要保留的字。紅框若碰到白色排除範圍，該模板無法用於排除。";
                box.MouseDown+=(_,e)=>{if(e.Button==MouseButtons.Left&&ImageRect().Contains(e.Location))start=Relative(e.Location);};
                box.MouseUp+=(_,e)=>
                {
                    if(start is not PointF a)return;start=null;var b=Relative(e.Location);
                    if(Math.Abs(b.X-a.X)*source.Width<1||Math.Abs(b.Y-a.Y)*source.Height<1)return;
                    protection=RectangleF.FromLTRB(Math.Min(a.X,b.X),Math.Min(a.Y,b.Y),Math.Max(a.X,b.X),Math.Max(a.Y,b.Y));
                    box.Invalidate();
                };
                var clear=new Button {Text="清除保字範圍",Bounds=new Rectangle(12,264,126,28)};
                clear.Click+=(_,__)=>{protection=null;box.Invalidate();};dialog.Controls.Add(clear);
            }
            else if(Conflict())
            {info.Text="保字範圍與排除輪廓重疊。請回模板管理調整或重新框選乾淨圖元。";confirm.Enabled=false;}
            dialog.Controls.AddRange(new Control[] { info, confirm, cancel }); dialog.CancelButton = complete||editProtection ? cancel : confirm;
            try
            {
                if(dialog.ShowDialog(owner)!=DialogResult.OK)return false;
                if(editProtection){template.ProtectedTextArea=protection;return true;}
                return complete&&!Conflict();
            }
            finally { foreach (var picture in pictures) picture.Image?.Dispose(); }
        }
        private static ComboBox Choice<T>() where T : Enum
        {
            var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            choice.Items.AddRange(Enum.GetValues(typeof(T)).Cast<object>().ToArray()); choice.SelectedIndex = 0; return choice;
        }
    }

    internal sealed class LocalVisionOptionsForm : Form
    {
        private sealed record ModelChoice(string Label, DetectorOptions Options)
        {
            public override string ToString() => Label;
        }

        private readonly ComboBox backend = new() { DropDownStyle = ComboBoxStyle.DropDownList, Name = "detectorModel" };
        private readonly TextBox gameId = new() { Name = "detectorGameId", MaxLength = 80 };
        private readonly TextBox selectedModel = new() { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical };
        private readonly ComboBox mode = Choice<GraphicExclusionMode>();
        private readonly ComboBox scoreMode = Choice<DetectorScoreMode>();
        private readonly ComboBox regionPolicy = new ComboBox { DropDownStyle=ComboBoxStyle.DropDownList,Name="regionPolicy" };
        private readonly NumericUpDown pixels = Number(.01m, .99m, 2, .05m);
        private readonly NumericUpDown boxes = Number(.01m, 1m, 2, .05m);
        private readonly NumericUpDown unclip = Number(.1m, 10m, 2, .1m);
        private readonly NumericUpDown edge = Number(320, 2048, 0, 32);
        private readonly NumericUpDown candidates = Number(1, 10000, 0, 100);
        private readonly CheckBox dilation = new CheckBox { Text = "二值文字機率遮罩膨脹（僅 v5）", AutoSize = false, Width = 310 };
        private readonly GraphicPipelineOptions originalGraphicOptions;
        internal DetectorOptions Detector { get; private set; }
        internal string DetectorGameId => gameId.Text.Trim() is { Length: > 0 } value ? value : null;
        internal GraphicPipelineOptions GraphicOptions { get; private set; }
        internal int RegionPolicyVersion { get; private set; }

        internal LocalVisionOptionsForm(GameProfile profile, string diagnostic, string modelRoot = null)
        {
            Text = "本機偵測與圖元診斷 — " + profile.Name;
            ClientSize = new Size(590, 590); FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent; MaximizeBox = MinimizeBox = false;
            originalGraphicOptions = profile.GraphicProcessing;
            Control Row(string title, Control control, int y)
            {
                Controls.Add(new Label { Text = title, Bounds = new Rectangle(12, y, 250, 26), TextAlign = ContentAlignment.MiddleLeft });
                control.SetBounds(270, y, 304, 26); Controls.Add(control); return control;
            }
            backend.Items.Add(new ModelChoice("PP-OCRv3 OpenCV Zoo", DetectorOptions.Baseline()));
            backend.Items.Add(new ModelChoice("PP-OCRv5_mobile_det 官方（試用）", DetectorOptions.Handoff()));
            backend.Items.Add(new ModelChoice("PP-OCRv5_mobile_det 既有版本", DetectorOptions.V5()));
            gameId.Text = profile.DetectorGameId ?? "";
            string gameRoot = modelRoot == null ? null : DetectorBundleStore.RootForGame(modelRoot, profile.DetectorGameId);
            if (gameRoot != null && DetectorBundleStore.IsGameId(profile.DetectorGameId))
            {
                // 2026-11-19 Steve Peng：模型庫可保存實驗模型，選用只顯示本遊戲已驗收與上一可用模型。
                var bundles = new DetectorBundleStore(gameRoot);
                foreach (string sha in new[] { profile.ApprovedDetectorSha256, profile.PreviousGoodDetector?.ImportedModelSha256,
                             profile.ValidatedDetectorTrial }.Where(DetectorBundleStore.IsHash).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try { AddImportedChoice(bundles.InstalledOptions(sha.ToUpperInvariant(), profile.DetectorGameId)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                        Newtonsoft.Json.JsonException or ArgumentException or InvalidOperationException) { }
                }
            }
            if (profile.Detector.ImportedModelSha256 is { } selectedSha &&
                !backend.Items.Cast<ModelChoice>().Any(item => item.Options.ImportedModelSha256 == selectedSha))
                diagnostic = "已保存的匯入模型待確認或無法載入。\r\n" + diagnostic;
            backend.SelectedIndexChanged += (_, _) =>
            {
                if (backend.SelectedItem is not ModelChoice item) return;
                SetParameters(item.Options);
                string path = item.Options.ModelSource(gameRoot);
                selectedModel.Text = path + "\r\nSHA-256 " + item.Options.ModelSha256;
            };
            Row("選用偵測模型（CPU）", backend, 12);
            Row("文字像素門檻 PixelThreshold", pixels, 44);
            Row("區域平均分數 BoxThreshold", boxes, 76);
            Row("DB 外擴 UnclipRatio", unclip, 108);
            Row("輸入長邊（保留後端縮放契約）", edge, 140);
            Row("最大候選數（非排序前保證）", candidates, 172);
            Row("候選區域計分（僅 v5）", scoreMode, 204);
            Row("文字遮罩", dilation, 236);
            Row("新增圖元層 Off／Observe／Apply", mode, 268);
            regionPolicy.Items.AddRange(new object[]{"0：監看預設（完整文字側邊補全）","1：完整文字側邊補全","2：補全＋穩定分欄裁圖"});
            Row("自動文字來源策略",regionPolicy,300);
            Controls.Add(new Label { Text = "Observe 只記錄判斷。Apply 僅採用已確認、已驗證且啟用的本遊戲模板。\r\n0.85 是二值前景交集／聯集的初始門檻，與文字機率、灰階相關分數分開。",
                Bounds = new Rectangle(12, 332, 560, 44) });
            Controls.Add(new TextBox { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
                Text = "保存後按「開始翻譯」載入所選模型。匯入模型或 V5 載入失敗會回退原版 V3。\r\n" +
                    (string.IsNullOrWhiteSpace(diagnostic) ? "此遊戲尚無載入紀錄。" : diagnostic),
                Bounds = new Rectangle(12, 382, 562, 85) });
            Row("協作遊戲 ID（由作者指定）", gameId, 473);
            selectedModel.SetBounds(12, 505, 562, 32);
            Controls.Add(selectedModel);
            var baseline = new Button { Text = "原始參數＋Off", Bounds = new Rectangle(12, 544, 140, 32) };
            baseline.Click += (_, __) => { Set(DetectorOptions.Baseline()); mode.SelectedItem = GraphicExclusionMode.Off; regionPolicy.SelectedIndex=0; };
            var v5 = new Button { Text = "選用官方 V5", Bounds = new Rectangle(160, 544, 130, 32) };
            v5.Click += (_, __) => Set(DetectorOptions.Handoff());
            var save = new Button { Text = "保存", Bounds = new Rectangle(386, 544, 90, 32) };
            var cancel = new Button { Text = "取消", Bounds = new Rectangle(484, 544, 90, 32), DialogResult = DialogResult.Cancel };
            save.Click += (_, __) =>
            {
                try
                {
                    var start = ((ModelChoice)backend.SelectedItem).Options;
                    if (DetectorGameId != null && !DetectorBundleStore.IsGameId(DetectorGameId))
                        throw new InvalidDataException("協作遊戲 ID 須為作者指定的小寫識別碼。");
                    if (start.ImportedModelSha256 != null && DetectorGameId != profile.DetectorGameId)
                        throw new InvalidDataException("請先保存新的協作遊戲 ID，再重新選擇已驗收的模型。");
                    Detector = start with { PixelThreshold = (float)pixels.Value, BoxThreshold = (float)boxes.Value,
                        UnclipRatio = (float)unclip.Value, LongEdge = (int)edge.Value, MaxCandidates = (int)candidates.Value,
                        ScoreMode = (DetectorScoreMode)scoreMode.SelectedItem, UseDilation = dilation.Checked };
                    Detector.Validate();
                    GraphicOptions = Newtonsoft.Json.JsonConvert.DeserializeObject<GraphicPipelineOptions>(
                        Newtonsoft.Json.JsonConvert.SerializeObject(originalGraphicOptions));
                    GraphicOptions.Mode = (GraphicExclusionMode)mode.SelectedItem;
                    GraphicOptions.Validate();RegionPolicyVersion=regionPolicy.SelectedIndex;DialogResult = DialogResult.OK;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is InvalidDataException)
                { MessageBox.Show(this, ex.Message, "設定未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            Controls.AddRange(new Control[] { baseline, v5, save, cancel }); AcceptButton = save; CancelButton = cancel;
            Set(profile.Detector); mode.SelectedItem = profile.GraphicProcessing.Mode;
            regionPolicy.SelectedIndex=profile.AutomaticRegionPolicyVersion;
        }
        private void AddImportedChoice(DetectorOptions options) =>
            backend.Items.Add(new ModelChoice($"{options.ModelIdentity} · {options.ModelSha256[..12]}", options));

        private void Set(DetectorOptions options)
        {
            var choice = backend.Items.Cast<ModelChoice>().SingleOrDefault(item =>
                item.Options.Backend == options.Backend && item.Options.HandoffExport == options.HandoffExport &&
                item.Options.ImportedModelSha256 == options.ImportedModelSha256);
            backend.SelectedItem = choice ?? backend.Items[0];
            SetParameters(choice == null ? DetectorOptions.Baseline() : options);
        }

        private void SetParameters(DetectorOptions options)
        {
            pixels.Value = (decimal)options.PixelThreshold;
            boxes.Value = (decimal)options.BoxThreshold; unclip.Value = (decimal)options.UnclipRatio;
            edge.Value = options.LongEdge; candidates.Value = options.MaxCandidates;
            scoreMode.SelectedItem = options.ScoreMode; dilation.Checked = options.UseDilation;
        }
        private static ComboBox Choice<T>() where T : Enum
        {
            // 2026-10-27 Steve Peng：DataSource 在 native BindingContext 建立時會重選首項，曾將 Observe 變成 Off；固定 enum 清單直接使用 Items。
            var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
            choice.Items.AddRange(Enum.GetValues(typeof(T)).Cast<object>().ToArray()); choice.SelectedIndex = 0; return choice;
        }
        private static NumericUpDown Number(decimal min, decimal max, int places, decimal increment) => new NumericUpDown
            { Minimum = min, Maximum = max, DecimalPlaces = places, Increment = increment };
    }
}
