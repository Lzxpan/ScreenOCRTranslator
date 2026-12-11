using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    // 2026-10-02 Steve Peng：自動譯文使用不透明、滑鼠穿透的獨立浮窗。
    // 2026-10-03 Steve Peng：原本排除桌面擷取，錄影缺少譯文；現在允許錄影，原文由遊戲 HWND 擷取。
    internal sealed class RegionOverlayForm : Form
    {
        private const string OverflowNotice = "全文見主視窗";
        private const TextFormatFlags TextFlags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl | TextFormatFlags.PreserveGraphicsClipping;
        private const TextFormatFlags NativeLineFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;
        private static readonly Size UnboundedText = new(int.MaxValue,int.MaxValue);
        private string[] translatedLines = Array.Empty<string>();
        private Rectangle[] textBounds = Array.Empty<Rectangle>();
        private bool[] overflowingRows = Array.Empty<bool>();
        private Font translationFont;
        private Font[] rowFonts = Array.Empty<Font>();
        private int[] drawingRows = Array.Empty<int>();
        private float[] drawingLinePitches = Array.Empty<float>();
        // 2026-10-11 Steve Peng：借用原圖只在呼叫內讀取；浮窗只持有獨立完成圖，替換及 Dispose 時釋放。
        private Bitmap composedImage;
        private Point composedImageOffset;
        private RectangleF[] layoutTextAreas, layoutSafeAreas;
        private Rectangle[] layoutHoles = Array.Empty<Rectangle>();
        private Rectangle[] layoutFittedDomains = Array.Empty<Rectangle>();
        private Rectangle[][] layoutSlots = Array.Empty<Rectangle[]>();
        private bool layoutHasExpandedSlots;
        private Size layoutSize;
        private string layoutRegionId;
        private string[] layoutSourceLines = Array.Empty<string>();
        private int layoutRowCount;
        private RegionKind layoutKind;
        private bool layoutUniformMenuFont, layoutFittedPieces;
        private int layoutDpi;
        private Size layoutPadding;
        // 對話字級按區域及外框尺寸留存；內容沿用，清除或尺寸明顯改變時重新估算。
        private string dialogueFontRegionId;
        private Size dialogueFontBounds;
        private float dialogueFontSize;
        private static readonly Dictionary<(float Size,string Sample),(int Top,int Height,int LineHeight)> fontInkCache = new();
        public float RenderedVisibleGlyphHeight { get; private set; }
        private Color foreground = Color.Black;
        private readonly Timer activityTimer = new Timer { Interval = 80 };
        private bool activityVisible;
        private int activityAngle;
        public bool RecordingVisible { get; private set; }
        public bool HasOverflow { get; private set; }
        public bool PaintingDegraded { get; private set; }
        public float RenderedFontSize { get; private set; }
        public Color IdentificationColor { get; private set; } = Color.Empty;

        // 2026-10-04 Steve Peng：區域識別色以既有 ID 固定選色，清單、截圖與覆蓋邊框共用。
        // 不改動原圖、譯文字色或設定格式；顏色搭配名稱及啟用狀態顯示。
        internal static Color RegionColor(TranslationRegion region)
        {
            Color[] colors = { Color.RoyalBlue, Color.DarkOrange, Color.ForestGreen, Color.DarkViolet,
                Color.Crimson, Color.Teal, Color.SaddleBrown, Color.DeepPink, Color.SlateBlue, Color.OliveDrab,
                Color.DarkCyan, Color.IndianRed };
            uint hash = 2166136261;
            foreach (char c in region.Id) hash = unchecked((hash ^ c) * 16777619);
            return colors[hash % colors.Length];
        }

        public RegionOverlayForm(Rectangle bounds, Color background)
        {
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            Bounds = bounds;
            BackColor = background;
            activityTimer.Tick += (_, _) => { activityAngle = (activityAngle + 30) % 360; Invalidate(); };
        }

        // 2026-11-17 Steve Peng：階段較長時需用提示條實際的字型量寬，避免原因被截斷。
        private static Font CreateStatusFont() => new("Microsoft JhengHei UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);

        internal static int StatusWidth(string status)
        {
            using var font = CreateStatusFont();
            return Math.Max(24, TextRenderer.MeasureText(status, font).Width + 35);
        }

        // 2026-10-03 Steve Peng：原本等待狀態只在主視窗；在區域旁顯示不搶焦點的提示。
        // 輸入為遊戲內的提示位置與文字；只更新本浮窗，不改動原文圖片或遊戲狀態。
        public void UpdateStatus(Rectangle bounds, string status, bool busy = false)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0 || !busy && string.IsNullOrWhiteSpace(status))
                throw new ArgumentException("提示位置或文字不完整。");
            ResetDialogueFont();
            composedImage?.Dispose();composedImage=null;
            translationFont?.Dispose();
            foreach(var font in rowFonts)font.Dispose();rowFonts=Array.Empty<Font>();
            translationFont = CreateStatusFont();
            Region oldShape = Region;
            Region = null;
            oldShape?.Dispose();
            Bounds = bounds;
            BackColor = Color.FromArgb(30, 30, 30);
            foreground = Color.White;
            translatedLines = new[] { status ?? "" };
            textBounds = new[] { new Rectangle(busy ? 26 : 4, 2, Math.Max(0, bounds.Width - (busy ? 30 : 8)), bounds.Height - 4) };
            overflowingRows = new[] { false };
            HasOverflow = false;
            RenderedFontSize = translationFont.Size;
            IdentificationColor = Color.Empty;
            activityVisible = busy;
            activityTimer.Enabled = busy && Visible;
            Invalidate();
        }

        // 2026-10-15 Steve Peng：圈圈沿用滑鼠穿透浮窗；僅顯示期間轉動，隱藏／關閉立即停止 Timer。
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            activityTimer.Enabled = Visible && activityVisible;
        }

        // 只在對話清除或浮窗改作狀態提示時呼叫，讓下一段對話重新量字。
        internal void ResetDialogueFont()
        {
            dialogueFontRegionId=null;dialogueFontBounds=Size.Empty;dialogueFontSize=0;
        }

        // 2026-10-02 Steve Peng：更新同一浮窗的原位文字；輸入為已校正區域、螢幕像素與逐列譯文。
        // 游標及排除範圍挖空；可信字高按原位各格量字，超過最小字級容量時顯示全文提示。
        // uniformMenuFont 只共用已確認選單的字型，不能改動段落 ID、Kind、文字位置或原圖。
        // 2026-10-13 Steve Peng：手動框選原受來源字高及行距限制；fitManualToBox 只按授權框容量與使用者 pt 上下限擬合。
        // 手動 pt 先換為當前 DPI 的 Pixel，字形量測／繪製仍共用原 Pixel 字型；來源起點、完整擦除及圖元孔不變。
        public bool UpdateTranslation(TranslationRegion region, Rectangle bounds, IReadOnlyList<string> lines,
            IReadOnlyList<RectangleF> cursorAreas = null, IReadOnlyList<RectangleF> textAreas = null,IReadOnlyList<RectangleF> safeAreas=null,
            SourceTextMetrics sourceMetrics=null, bool preserveLayout=false, Func<bool> acceptCommit=null, Bitmap sourceImage=null,
            bool uniformMenuFont=false, bool fitManualToBox=false, int automaticRowCount=0,
            IReadOnlyList<TranslationPanel> panelParts=null)
            => BuildTranslation(this, DeviceDpi, region, bounds, lines, cursorAreas, textAreas, safeAreas, sourceMetrics,
                preserveLayout, acceptCommit, sourceImage, uniformMenuFont, fitManualToBox, automaticRowCount, panelParts);

        // 背景端擁有自己的 Bitmap、HDC、字型及區域；UI 接受前可直接釋放這份成品。
        internal sealed class PreparedTranslation(Action<RegionOverlayForm, Rectangle?> install, Action discard) : IDisposable
        {
            internal void Commit(RegionOverlayForm target, Rectangle? currentBounds = null) => install(target, currentBounds);
            public void Dispose() => discard();
        }

        internal sealed record NativeFitPlan(string[] Lines, Rectangle[] Domains, bool[] Occupied, Rectangle[] Allowed, Rectangle[] Holes,
            RegionKind Kind, bool SplitPanels, int Floor, int Dpi, Point Origin,
            (int Size, int Pitch, List<(string Text,Rectangle Bounds)> Pieces, string Limit)[] Choices);
        internal NativeFitPlan LastNativeFit { get; private set; }

        internal static PreparedTranslation PrepareMonitoredTranslation(int dpi, TranslationRegion region, Rectangle bounds,
            IReadOnlyList<string> lines, IReadOnlyList<RectangleF> cursorAreas, IReadOnlyList<RectangleF> textAreas,
            IReadOnlyList<RectangleF> safeAreas, SourceTextMetrics sourceMetrics, Bitmap sourceImage, int automaticRowCount,
            IReadOnlyList<TranslationPanel> panelParts, NativeFitPlan priorFit, System.Threading.CancellationToken cancellation,
            bool preserveLayout = false, string diagnosticOperation = null, bool perColumnMenu = false,
            (Rectangle Bounds, Point[] Ink) sourceEraseEdge = default)
        {
            PreparedTranslation result = null;
            BuildTranslation(null, dpi, region, bounds, lines, cursorAreas, textAreas, safeAreas, sourceMetrics,
                preserveLayout, null, sourceImage, false, false, automaticRowCount, panelParts, value => result = value, priorFit,
                cancellation, diagnosticOperation, perColumnMenu, sourceEraseEdge);
            return result;
        }

        // 2026-11-28 Steve Peng：同欄的原偵測框會含前置道具圖元。
        // 只在本次來源有共同文字起點、實際留白及不同色階時，保護名稱前的原像素。
        private static Rectangle[] SeparatedMenuPrefixes(TextPanelMap palette, Rectangle client,
            Rectangle[] domains, int tolerance)
        {
            var background = palette.Background(client);
            var rows = domains.Select(row =>
            {
                var ink = new bool[row.Width];
                for (int y = row.Top; y < row.Bottom; y++)
                    for (int x = row.Left; x < row.Right; x++)
                        ink[x - row.Left] |= !palette.IsBackdrop(x, y, background, null);
                return (Bounds: row, Ink: ink, Start: row.Left + Array.IndexOf(ink, true));
            }).Where(row => row.Start >= row.Bounds.Left).ToArray();
            int alignment = Math.Max(1, domains.Min(row => row.Height) / 16);
            int Support(int start) => rows.Count(row => Math.Abs(row.Start - start) <= alignment);
            if (rows.Length < 4) return Array.Empty<Rectangle>();
            var anchor = rows.MaxBy(row => Support(row.Start));
            if (Support(anchor.Start) * 2 <= rows.Length) return Array.Empty<Rectangle>();

            int Difference(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R),
                Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
            var foreground = palette.Colors(anchor.Bounds).Foreground;
            if (foreground.IsEmpty) return Array.Empty<Rectangle>();
            var holes = new List<Rectangle>();
            foreach (var row in rows)
            {
                var box = row.Bounds;
                int start = anchor.Start - alignment - box.Left;
                if (row.Start >= anchor.Start - alignment || start <= 0 || start >= box.Width) continue;
                int text = Array.FindIndex(row.Ink, start, column => column);
                if (text < 0 || Math.Abs(box.Left + text - anchor.Start) > alignment) continue;
                int gap = text;
                while (gap > 0 && !row.Ink[gap - 1]) gap--;
                if (text - gap < alignment) continue;
                var prefix = Rectangle.FromLTRB(row.Start, box.Top, box.Left + gap, box.Bottom);
                if (prefix.Width < Math.Max(1, box.Height / 4) || prefix.Width > box.Height) continue;
                var body = Rectangle.FromLTRB(box.Left + text, box.Top, box.Right, box.Bottom);
                var bodyColor = palette.Colors(body).Foreground;
                if (bodyColor.IsEmpty || Difference(bodyColor, foreground) > tolerance) continue;
                int otherInk = 0;
                for (int y = prefix.Top; y < prefix.Bottom; y++)
                    for (int x = prefix.Left; x < prefix.Right; x++)
                        if (!palette.IsBackdrop(x, y, background, null) &&
                            Difference(palette.Pixel(x, y), bodyColor) > tolerance)
                            otherInk++;
                if (otherInk >= box.Height) holes.Add(prefix);
            }
            return holes.ToArray();
        }

        private static bool BuildTranslation(RegionOverlayForm previous, int dpi, TranslationRegion region, Rectangle bounds,
            IReadOnlyList<string> lines, IReadOnlyList<RectangleF> cursorAreas, IReadOnlyList<RectangleF> textAreas,
            IReadOnlyList<RectangleF> safeAreas, SourceTextMetrics sourceMetrics, bool preserveLayout,
            Func<bool> acceptCommit, Bitmap sourceImage, bool uniformMenuFont, bool fitManualToBox, int automaticRowCount,
            IReadOnlyList<TranslationPanel> panelParts, Action<PreparedTranslation> prepare = null,
            NativeFitPlan priorFit = null,
            System.Threading.CancellationToken cancellation = default, string diagnosticOperation = null, bool perColumnMenu = false,
            (Rectangle Bounds, Point[] Ink) sourceErase = default)
        {
            cancellation.ThrowIfCancellationRequested();
            var sourceEraseEdge=sourceErase.Bounds;
            if (region == null || region.Style == null || region.RowEdges == null || region.IgnoreAreas == null || lines == null)
                throw new ArgumentException("翻譯區域或譯文不完整。");
            ProfileStore.Validate(new ProfileDocument
            {
                Profiles = { new GameProfile { Name = "Overlay", Regions = { region } } }
            }, allowManualFontRange: true);
            // 2026-10-08 Steve Peng：選單回覆對應原列槽，安全文字群數量相同不能當成選項 ID。
            bool automaticBlock=region.AutomaticallyDetected&&automaticRowCount>0;
            if (!fitManualToBox && panelParts?.Count is not > 0 && sourceImage != null &&
                region.Kind == RegionKind.Dialogue && lines.Count == 1)
                panelParts = StatusNamePanels(region, lines[0], bounds.Size);
            bool splitPanels=!fitManualToBox&&panelParts?.Count>1;
            if(splitPanels)
            {
                if(panelParts.Any(part=>part.Row<0||part.Row>=lines.Count||part.Text==null||part.Area.IsEmpty))
                    throw new ArgumentException("面板回覆與原設定不符。");
                foreach(var part in panelParts)ProfileGeometry.ValidateRelative(part.Area);
                lines=panelParts.Select(part=>part.Text).ToArray();
                textAreas=safeAreas=panelParts.Select(part=>part.Area).ToArray();
            }
            bool mappedBlocks = (region.Kind != RegionKind.Menu||automaticBlock||splitPanels) && textAreas?.Count > 0 && textAreas.Count == lines.Count;
            var cells = region.Kind == RegionKind.Menu&&!automaticBlock&&!splitPanels ? TextRegionMap.MenuCells(region) : null;
            int rows = mappedBlocks ? lines.Count : cells?.Count ?? 1;
            bool uniformFonts=region.Kind==RegionKind.Menu||uniformMenuFont||automaticBlock;
            if (lines.Count != rows || lines.Any(line => line == null) || bounds.Width <= 0 || bounds.Height <= 0)
                throw new ArgumentException("譯文列數或浮窗範圍不符。");
            float previousGlyphHeight = previous?.RenderedVisibleGlyphHeight ?? 0;
            var previousDialogueBounds = previous?.dialogueFontBounds ?? Size.Empty;
            int dialogueJitter=Math.Clamp((int)Math.Ceiling(previousGlyphHeight/8),2,8);
            // 2026-10-11 Steve Peng：手動原位多段各有可信字高，原共同最小字級會壓縮其他段落。
            // 舊對話字級只在單段保存及沿用；多段各自量字，更新後清除單段保存狀態。
            bool retainDialogueFont=previous!=null&&!fitManualToBox&&region.Kind==RegionKind.Dialogue&&rows==1&&previous.dialogueFontSize>0&&previous.dialogueFontRegionId==region.Id&&
                Math.Abs(bounds.Width-previousDialogueBounds.Width)<=dialogueJitter&&Math.Abs(bounds.Height-previousDialogueBounds.Height)<=dialogueJitter;

            var client = new Rectangle(Point.Empty, bounds.Size);
            bool composite = sourceImage != null;
            bool fillMonitoredBox = composite && !fitManualToBox;
            bool fittedPieces = fillMonitoredBox && region.Kind is RegionKind.Dialogue or RegionKind.Menu;
            int stylePadding = fittedPieces ? Math.Max(0,(int)Math.Round(region.Style.Padding*dpi/96d)) : 0;
            // 2026-11-16 Steve Peng：獨立單行原圖連兩行字高都容不下，上下固定內距會再壓小金幣等讀值。
            // 只借用已確認原文矩形的完整高度，左右內距、原圖擦除和圖元保護沿用。
            // 2026-11-19 Steve Peng：獨立名稱的裁圖可包含清字用的上緣。用實際核准的名稱畫區判斷單行內距。
            // 2026-11-30 Steve Peng：安全留白不是原文字帶。以留白高度當字高會把17px文字放大至25px並越出既有排版槽。
            // 僅在同一原圖的核准區內確有前景時使用字帶高度；此檢查只選內距，不新增任何畫權。
            float PaintOrSourceHeight()
            {
                // 2026-11-30 Steve Peng：來源框高度曾使16px文字帶仍扣上下各6px。
                // 寬NN框亦可能包含人物；僅以當幀文字帶與既有核准區交集量字，不新增畫權。
                if(region.AssociatedNameOnly && region.ConfirmedPaintAreas is [var name] && !name.IsEmpty)
                    return ProfileGeometry.ToScreen(name,client).Height;
                if(sourceImage!=null && sourceImage.Size==client.Size && textAreas is [var text] && !text.IsEmpty &&
                    region.ConfirmedPaintAreas is [var paint] && !paint.IsEmpty)
                {
                    var box=Rectangle.Intersect(client,Rectangle.Intersect(
                        ProfileGeometry.ToScreen(text,client),ProfileGeometry.ToScreen(paint,client)));
                    var ink=new TextPanelMap(sourceImage,region.BackgroundTolerance).InkBounds(box,(_,_)=>true);
                    if(!ink.IsEmpty)return ink.Height;
                }
                return sourceMetrics.SourceHeight;
            }
            bool fullLineHeight = fittedPieces && region.AutomaticallyDetected && region.Kind == RegionKind.Dialogue &&
                rows == 1 && lines[0].AsSpan().IndexOfAny('\r', '\n') < 0 &&
                sourceMetrics is { Confidence: >= .6f, SourceHeight: > 0, VisibleGlyphHeights: [var sourceGlyphHeight] } &&
                float.IsFinite(sourceGlyphHeight) && sourceGlyphHeight * 2 >
                    PaintOrSourceHeight();
            // 2026-11-22 Steve Peng：已確認短標題及水平選項的畫區本身就是原字高。保留左右內距，
            // 不再從當幀安全文字區的上下各扣內距；原生量字、同行基線和圖元孔照舊。
            // 2026-11-28 Steve Peng：多列垂直選單的已確認原字帶也提供完整行高。
            // 左右內距、每列繪製上限及當幀圖元保護照舊。
            bool verifiedShortField = fittedPieces && region.AutomaticallyDetected &&
                (region.VerifiedPanelRole is PanelFieldRole.Heading or PanelFieldRole.HorizontalOptions ||
                 (region.VerifiedPanelRole == PanelFieldRole.StatusColumn && mappedBlocks ||
                  region.VerifiedPanelRole == PanelFieldRole.VerticalOptions && rows >= 3 &&
                      region.ConfirmedPaintAreas?.Count == rows) &&
                    lines.All(line => line.AsSpan().IndexOfAny('\r', '\n') < 0));
            // 2026-11-29 Steve Peng：狀態標籤有各自的原字帶，不使用互動選單的等高列。
            // 已同幀核准的矩形為上限，原數字、未核准字帶與手動回貼仍使用原有保護。
            bool verifiedStatusLabels = fittedPieces && region.AutomaticallyDetected &&
                region.VerifiedPanelRole == PanelFieldRole.StatusLabels &&
                region.ConfirmedPaintAreas is { Count: > 0 } && textAreas?.Count == rows;
            var nativePadding = new Size(stylePadding, fullLineHeight || verifiedShortField || verifiedStatusLabels ? 0 : stylePadding);
            var suppliedLines=lines;
            // 2026-10-30 Steve Peng：登錄對話原以回覆硬換行限制字級上限及繪製，仍不能自由排滿原文字框。
            // 只在監看對話將段內換行視為空白，保留詞界；沿既有全文容量搜尋換行，原始回覆／裁圖／孔及快捷不變。
            if(fittedPieces&&region.Kind==RegionKind.Dialogue)
                lines=lines.Select(SoftenDialogueBreaks).ToArray();
            if(fillMonitoredBox)retainDialogueFont=false;
            bool registeredDialogue=!fitManualToBox&&!region.AutomaticallyDetected&&region.Kind==RegionKind.Dialogue&&rows==1&&region.BorderTemplate.Length>0;
            var dialogueTimer=fittedPieces||registeredDialogue?System.Diagnostics.Stopwatch.StartNew():null;
            safeAreas??=region.DetectorSafeAreas;
            var visibleAreas=safeAreas??textAreas;
            var holes = region.IgnoreAreas.Select(hole => ProfileGeometry.ToScreen(hole, client)).ToList();
            // 2026-10-13 Steve Peng：一般 MatchedGraphics 原本也被當成已定位游標；只計入當次非圖元游標孔。
            // 前導箭頭每輪另外從原圖定位；同一孔傳入來源、擦除、畫字及保留排版，設定與已學特徵不變。
            bool cursorKnown=cursorAreas?.Any(area=>region.MatchedGraphics?.Contains(area)!=true)==true ||
                (cursorAreas==null&&region.CursorFeatures.Count>0);
            // 2026-10-24 Steve Peng：未確認的前導形狀可為正文編號，監看不能因此挖洞保留未翻譯文字。
            // 當前已匹配圖元仍由 cursorAreas／MatchedGraphics 保護；單次手動保持原行為。
            var leading = composite && cells!=null && !fillMonitoredBox ?
                TextRegionMap.LeadingGraphics(sourceImage,cells,region.ColumnEdges.Count-1,
                    Color.FromArgb(region.PanelColorArgb),region.BackgroundTolerance,includeClipped:true,
                    allowCrossRow:!fitManualToBox&&!region.AutomaticallyDetected) : Array.Empty<RectangleF>();
            // 邊角孔仍保留原像素，只有完整留在來源內的箭頭孔才能取代未知游標帶。
            bool locatedCursor=cursorKnown||leading.Any(area=>area.Left>0&&area.Top>0&&area.Right<1&&area.Bottom<1);
            // 2026-10-24 Steve Peng：監看已有當次來源與圖元孔，無證據的 20% 保留帶會露出原字。
            // 只保留明確設定或已定位游標；一次性手動 fitManualToBox 沿用原預留方式。
            int cursorWidth = cells!=null ? (int)Math.Round((region.CursorWidth > 0 ? region.CursorWidth :
                locatedCursor || fillMonitoredBox ? 0 : .2f * cells.Min(cell=>cell.Width)) * client.Width) : 0;
            if (cursorWidth > 0) holes.Add(new Rectangle(0, 0, cursorWidth, client.Height));
            if (cells!=null && !locatedCursor && region.CursorWidth==0)
                foreach(float edge in region.ColumnEdges.Skip(1).SkipLast(1))
                    holes.Add(new Rectangle((int)Math.Round(edge*client.Width),0,cursorWidth,client.Height));
            // 2026-10-04 Steve Peng：實際監看只挖空當前匹配的游標矩形，避免整欄露出原文。
            if (cursorAreas != null)
                holes.AddRange(cursorAreas.Select(hole => ProfileGeometry.ToScreen(hole, client)));
            else foreach (var cursor in region.CursorFeatures)
            {
                int left = Math.Max(0, (int)Math.Floor(cursor.X * client.Width) - 2);
                int right = Math.Min(client.Width, (int)Math.Ceiling((cursor.X + cursor.Width) * client.Width) + 2);
                int top = region.Kind == RegionKind.Menu ? 0 : Math.Max(0, (int)Math.Floor(cursor.Y * client.Height) - 2);
                int bottom = region.Kind == RegionKind.Menu ? client.Height : Math.Min(client.Height, (int)Math.Ceiling((cursor.Y + cursor.Height) * client.Height) + 2);
                holes.Add(Rectangle.FromLTRB(left, top, right, bottom));
            }
            // 2026-10-11 Steve Peng：初次游標未學到時，模型安全框仍可能包含完整箭頭。
            // 共用原圖前導圖元只從排字槽扣除，完成圖在該處保留原像素；不擴大設定游標帶或寫入游標特徵。
            var expansionHoles = composite ? holes
                .Concat(region.MatchedGraphics?.Select(area=>ProfileGeometry.ToScreen(area,client))??Enumerable.Empty<Rectangle>())
                .Concat(leading.Select(area=>ProfileGeometry.ToScreen(area,client))).ToArray() : holes.ToArray();
            // 2026-10-13 Steve Peng：來源完整筆畫決定起點及擦除；LLM bbox／中文長度不得縮掉來源文字尾。
            // 每輪只借用原圖計算矩形；已接受排版另外保存自己的槽，refresh 只更新原文擦除及當次孔。
            bool capturedBlock=fillMonitoredBox&&textAreas?.Count==rows;
            bool capturedMenu=capturedBlock&&cells!=null;
            // 2026-10-26 Steve Peng：自動多欄曾重掃原圖並擴成全高，貼回越過實際送圖範圍。
            // 沿用控制器當次完整來源欄位，與單欄共用截圖契約；一次性手動分支不變。
            var sourceAreas=capturedBlock?textAreas:composite?TextRegionMap.SourceTextAreas(sourceImage,region,safeAreas,
                mappedBlocks?textAreas:null,expansionHoles.Select(hole=>Rectangle.Intersect(hole,client))
                    .Where(hole=>hole.Width>0&&hole.Height>0).Select(hole=>ProfileGeometry.ToRelative(hole,client)).ToArray()):null;
            // 2026-10-29 Steve Peng：來源包絡曾自授刷背景與排字權；監看只消費controller的當幀原子許可。
            // 此處只撤銷未完整受支持的前景，不從投影或未知部件新增畫權；快捷及獨立renderer舊契約不變。
            IReadOnlyList<RectangleF> paintLimits=fillMonitoredBox?region.ConfirmedPaintAreas:null;
            int menuColumns=capturedMenu?region.ColumnEdges.Count-1:0;
            // 2026-11-08 Steve Peng：等高列槽原只套多欄；單欄也以實際整欄裁圖除以列數，不用逐列緊框排字。
            bool sparseMenu=capturedMenu&&perColumnMenu&&menuColumns==2&&
                TextRegionMap.HasSparseMenuColumns(rows,i=>sourceAreas[i].IsEmpty);
            // 2026-11-16 Steve Peng：單欄監看用實際裁圖的 H/N 矩形行槽量字，避免逐字框壓小共同字級。
            // 購物欄、待確認來源及 Atlas 維持原排版契約；雙欄與單次快捷沿既有分支。
            bool rectangularSingleColumn=capturedMenu&&perColumnMenu&&menuColumns==1&&fittedPieces&&
                !region.ShopItemNames&&!verifiedStatusLabels&&region.UnconfirmedSourceAreas?.Count is not >0;
            // 2026-11-17 Steve Peng：實體九格以每欄完整的已確認列槽排字；個別緊框會壓小共同字級或露出濁點。
            var verifiedGrid = capturedMenu && perColumnMenu && region.RegisteredGridRows is RectangleF rowSpan
                ? ProfileGeometry.ToScreen(rowSpan, client) : Rectangle.Empty;
            bool equalMenuRows=!verifiedStatusLabels&&(rectangularSingleColumn||sparseMenu||!verifiedGrid.IsEmpty||
                capturedMenu&&region.AutomaticallyDetected&&menuColumns>0&&paintLimits!=null);
            // 2026-11-12 Steve Peng：雙欄等高槽包含游標通道；浮窗只保留實際擦字與繪字的範圍。
            // 等高槽繼續供字級搜尋，左欄／右欄各自送圖、原快捷與單欄排版不受影響。
            bool textOnlyColumns=equalMenuRows&&menuColumns>1;
            bool rectangularColumns=rectangularSingleColumn||textOnlyColumns&&perColumnMenu&&fittedPieces;
            var menuColumnBounds=equalMenuRows?Enumerable.Range(0,menuColumns).Select(column=>
                Enumerable.Range(0,rows).Where(i=>i%menuColumns==column&&!sourceAreas[i].IsEmpty)
                    .Select(i=>ProfileGeometry.ToScreen(sourceAreas[i],client)).DefaultIfEmpty().Aggregate(Rectangle.Union))
                .ToArray():Array.Empty<Rectangle>();
            if(sparseMenu)TextRegionMap.AlignMenuColumnHeights(menuColumnBounds);
            if (!verifiedGrid.IsEmpty)
                for (int i = 0; i < menuColumnBounds.Length; i++)
                {
                    var column = menuColumnBounds[i];
                    if (!column.IsEmpty)
                        menuColumnBounds[i] = Rectangle.FromLTRB(column.Left, verifiedGrid.Top, column.Right, verifiedGrid.Bottom);
                }
            bool paintingDegraded=false;
            if(fillMonitoredBox&&region.UnconfirmedSourceAreas?.Count>0)
            {
                // 繪製證據由controller取得；結構待確認不能撤掉同幀獨立NN已確認的字，也不能直接授權來源包絡。
                paintLimits??=safeAreas??Array.Empty<RectangleF>();
            }
            if(paintLimits!=null)
            {
                var permitted=paintLimits.Where(a=>!a.IsEmpty).Select(a=>ProfileGeometry.ToScreen(a,client)).ToArray();
                var locatedAtoms=permitted;
                var observedDomains=(sourceAreas??Array.Empty<RectangleF>()).Where(a=>!a.IsEmpty)
                    .Select(a=>ProfileGeometry.ToScreen(a,client)).ToArray();
                var protectionDomains=equalMenuRows?menuColumnBounds:observedDomains;
                TextPanelMap palette=null;
                if (region.AutomaticallyDetected && region.TextOnlyDetection && menuColumns == 1 &&
                    observedDomains.Length >= 4 && observedDomains.All(client.Contains) && sourceImage.Size == client.Size)
                {
                    palette = new TextPanelMap(sourceImage, region.BackgroundTolerance);
                    var prefixes = SeparatedMenuPrefixes(palette, client, observedDomains, region.BackgroundTolerance);
                    if (prefixes.Length > 0)
                    {
                        expansionHoles = expansionHoles.Concat(prefixes).ToArray();
                        paintingDegraded = true;
                        DiagnosticLog.Write("overlay.menu_prefix_preserved", new { region_id = region.Id, prefixes });
                    }
                }
                // 2026-10-31 Steve Peng：整內框曾把送圖外框線當成巨大未知孔，並授予裁圖外的排字權。
                // 來源快照只供同幀取色及保護；未知檢查、排版與覆蓋共同限於實際送出的來源域。
                // 撤權必須看完整當前原圖；使用DetectorSafeAreas剪過的mask會把框外圖元誤當空白。
                var observationRegion=new TranslationRegion {Kind=region.Kind,PanelColorArgb=region.PanelColorArgb,
                    BackgroundTolerance=region.BackgroundTolerance,MinimumBackgroundFraction=region.MinimumBackgroundFraction,
                    MatchedGraphics=expansionHoles.Select(h=>Rectangle.Intersect(h,client)).Where(h=>h.Width>0&&h.Height>0)
                        .Select(h=>ProfileGeometry.ToRelative(h,client)).ToArray()};
                var observed=RegionChangeDetector.Analyze(sourceImage,observationRegion,monitored:true,preserveResolution:true);
                var completedPixels=new HashSet<Point>();
                Color[] backgroundPattern=null;int backgroundComponents=0;bool backgroundPatternChecked=false;
                if(registeredDialogue&&observed.Width==client.Width&&observed.Height==client.Height)
                {
                    palette=new TextPanelMap(sourceImage,region.BackgroundTolerance);
                    var foreground=palette.Colors(client,observed).Foreground;
                    bool Ink(int x,int y)=>x>=0&&y>=0&&x<observed.Width&&y<observed.Height&&observed.Pixels[y*observed.Width+x]!=0;
                    bool Core(Point p)
                    {
                        var color=palette.Pixel(p.X,p.Y);
                        return !foreground.IsEmpty&&Math.Max(Math.Abs(color.R-foreground.R),Math.Max(Math.Abs(color.G-foreground.G),Math.Abs(color.B-foreground.B)))<=region.BackgroundTolerance&&
                            (Ink(p.X-1,p.Y)?1:0)+(Ink(p.X+1,p.Y)?1:0)+(Ink(p.X,p.Y-1)?1:0)+(Ink(p.X,p.Y+1)?1:0)>=3;
                    }
                    foreach(var component in SceneRegionDetector.CompleteTextComponents(observed,permitted,permitted,Core))
                        completedPixels.UnionWith(component);
                }
                var corroborated=(region.CorroboratedPaintBounds??Array.Empty<RectangleF>())
                    .Select(a=>ProfileGeometry.ToScreen(a,client)).ToArray();
                // 2026-11-14 Steve Peng：較寬的對話送圖可含外框。只在實際能回貼的範圍保護元件，
                // 以免外框元件的外接矩形挖掉框內正文。保留元件原始連通性供文字、底色及圖元核對。
                bool limitDialogueProtection=region.Kind==RegionKind.Dialogue&&!registeredDialogue;
                var dialogueProtection=limitDialogueProtection?observedDomains.Select(domain=>permitted.Concat(corroborated)
                    .Select(area=>Rectangle.Intersect(area,domain)).Where(area=>area.Width>0&&area.Height>0)
                    .DefaultIfEmpty().Aggregate(Rectangle.Union)).Where(area=>!area.IsEmpty).ToArray():null;
                bool InDialoguePaint(Point point)=>dialogueProtection.Any(area=>area.Contains(point));
                // 2026-11-16 Steve Peng：整欄中的濁點與字緣可超出原偵測框。沿原選單字帶比例及當前字色
                // 核對鄰接筆畫，只影響擦除／排字。原遮罩內的游標、圖元仍保留，不從這裡補偵測框。
                Dictionary<Rectangle, HashSet<byte>> rowInkColors=null;
                bool SingleColumnTextEdge(Rectangle mark, Point point)
                {
                    if(!rectangularSingleColumn||observed.Colors==null||!menuColumnBounds[0].Contains(mark))
                        return false;
                    byte color=observed.Colors[point.Y*observed.Width+point.X];
                    foreach(var body in observedDomains)
                    {
                        int gapX=Math.Max(body.Left-mark.Right,mark.Left-body.Right);
                        int gapY=Math.Max(body.Top-mark.Bottom,mark.Top-body.Bottom);
                        int gap=Math.Max(1,body.Height/4);
                        if(mark.Height*2>body.Height||mark.Width>body.Height||
                            !(gapX<0&&gapY<=gap||gapY<0&&gapX<=gap))continue;
                        // CRT 彩邊在同列的其他筆畫才可能取到同一色階；只消費已確認正文原子內的墨色。
                        rowInkColors??=new();
                        if(!rowInkColors.TryGetValue(body,out var colors))
                        {
                            colors=new HashSet<byte>();
                            foreach(var atom in locatedAtoms)
                            {
                                var support=Rectangle.Intersect(body,atom);
                                for(int y=support.Top;y<support.Bottom;y++)
                                    for(int x=support.Left;x<support.Right;x++)
                                    {
                                        int index=y*observed.Width+x;
                                        if(observed.Pixels[index]!=0)colors.Add(observed.Colors[index]);
                                    }
                            }
                            rowInkColors.Add(body,colors);
                        }
                        if(colors.Contains(color))return true;
                    }
                    return false;
                }
                int protectionClipped=0, clippedAccents=0, clippedEdges=0;
                if(observed.Width==client.Width&&observed.Height==client.Height)
                {
                    var components=RegionChangeDetector.Components(observed,separateColors:true);
                    bool automaticParagraph=limitDialogueProtection&&capturedBlock&&region.AutomaticallyDetected;
                     // 2026-11-28 Steve Peng：短字框裁到上緣時，整個已確認字形曾被保留為圖元。
                     // 僅同一原子支持的單側字緣可復原，字形須留在當幀偵測安全框內。
                     bool ConfirmedVerticalFringe(Rectangle atom, Rectangle part, List<Point> ink)
                     {
                         if (!region.TextOnlyDetection || region.UnconfirmedSourceAreas?.Count > 0 ||
                             part.Left < atom.Left || part.Right > atom.Right ||
                             (part.Top < atom.Top && part.Bottom > atom.Bottom) ||
                             part.Height - Rectangle.Intersect(atom, part).Height > Math.Max(1, atom.Height / 6) ||
                             expansionHoles.Any(part.IntersectsWith))
                             return false;
                         return region.DetectorSafeAreas?.Any(area =>
                         {
                             var owner = ProfileGeometry.ToScreen(area, client);
                             return owner.Contains(atom) && owner.Contains(part);
                         }) == true && ink.Count(atom.Contains) * 10 >= ink.Count * 9;
                     }
                    // 2026-11-23 Steve Peng：對話 NN 字框切到濁點的上半部時，兩筆被留在翻譯窗上。
                    // 只復原跨同一確認字帶上緣、同色、等高的雙筆；來源域及既有圖元孔仍限制清除。
                    (Rectangle Box, byte Color)[] accents=Array.Empty<(Rectangle,byte)>();
                    if (automaticParagraph && locatedAtoms.Length>1 && observed.Colors!=null)
                    {
                        var current=components.ToArray();
                        components=current;
                        accents=current.Select(points=>(Box:RegionCursorAnalysis.ComponentBounds(points),
                                Color:observed.Colors[points[0].Y*observed.Width+points[0].X]))
                            .Where(mark=>mark.Box.Height>mark.Box.Width && mark.Box.Width>=2 &&
                                dialogueProtection.Any(area=>area.Contains(mark.Box)) &&
                                locatedAtoms.Any(atom=>CutsAccent(atom,mark.Box))).ToArray();
                    }
                    bool CutsAccent(Rectangle atom,Rectangle mark) =>
                        atom.Left<=mark.Left && atom.Right>=mark.Right && mark.Top<atom.Top && mark.Bottom>atom.Top &&
                        mark.Height*4<=atom.Height;
                    bool InkBelow(Rectangle mark,byte color,Rectangle atom)
                    {
                        var band=Rectangle.Intersect(atom,Rectangle.FromLTRB(mark.Left-1,mark.Bottom,
                            mark.Right+1,mark.Bottom+mark.Height+2));
                        int count=0;
                        for(int y=band.Top;y<band.Bottom;y++)
                            for(int x=band.Left;x<band.Right;x++)
                            {
                                int i=y*observed.Width+x;
                                if(observed.Pixels[i]!=0&&observed.Colors[i]==color&&++count>=mark.Width) return true;
                            }
                        return false;
                    }
                    foreach(var component in components)
                    {
                        if(!(limitDialogueProtection?component.Any(InDialoguePaint):
                            component.Any(p=>protectionDomains.Any(a=>a.Contains(p)))))continue;
                        if(component.All(p=>permitted.Any(a=>a.Contains(p))||completedPixels.Contains(p)))continue;
                        // 2026-10-31 Steve Peng：CRT底色曾形成假孔；只在首次未知元件才查既有相位，避免無未知內容仍重掃全圖。
                        // 取樣固定排除來源域及原圖元孔；整個元件須符合原RGB容差，其他文字／圖元保護不變。
                        if(!backgroundPatternChecked && (palette!=null || equalMenuRows && menuColumns==1))
                        {
                            palette??=new TextPanelMap(sourceImage,region.BackgroundTolerance);
                            backgroundPattern=palette.BackgroundPattern(client,observedDomains.Concat(expansionHoles).ToArray());
                            backgroundPatternChecked=true;
                        }
                        if(backgroundPattern!=null&&component.All(p=>palette.NativeBackground(backgroundPattern,p.X,p.Y)))
                        {backgroundComponents++;continue;}
                        var unknown=Rectangle.FromLTRB(component.Min(p=>p.X),component.Min(p=>p.Y),component.Max(p=>p.X)+1,component.Max(p=>p.Y)+1);
                        // 2026-10-29 Steve Peng：字緣完成與撤權共用同一原圖／底色分析，避免小ROI與完整來源產生不同輪廓。
                        // 須整個元件落在controller提供的原NN上限，且碰到另一次當幀定位；不能由來源Keep包絡自行擴張。
                        if(corroborated.Any(a=>component.All(p=>a.Contains(p)))&&component.Any(p=>locatedAtoms.Any(a=>a.Contains(p))))
                        {permitted=permitted.Append(unknown).ToArray();continue;}
                        // 2026-11-23 Steve Peng：正文原框差一像素時，只完成中心仍在框內的同色連通字緣。
                        // 原送圖域、已追蹤圖元孔及獨立欄位是上限，不能補成框外新來源。
                        // 2026-11-29 Steve Peng：同一原子的短字緣可能在清底矩形之外，但仍完整落在已送裁圖與當幀偵測框。
                        // 在已核對來源上使用原有比例及圖元排除。其餘跨界前景繼續保留。
                        if(automaticParagraph && locatedAtoms.Any(atom=>
                            atom.Contains(unknown.Left+unknown.Width/2,unknown.Top+unknown.Height/2) &&
                            (dialogueProtection.Any(area=>area.Contains(unknown)) && Rectangle.Inflate(atom,1,1).Contains(unknown) ||
                             observedDomains.Any(domain=>domain.Contains(unknown)) && ConfirmedVerticalFringe(atom,unknown,component))))
                        {permitted=permitted.Append(unknown).ToArray();clippedEdges++;continue;}
                        if(accents.Length>1 && accents.Any(mark=>mark.Box==unknown &&
                            locatedAtoms.Any(atom=>CutsAccent(atom,unknown) && InkBelow(unknown,mark.Color,atom) &&
                                accents.Any(other=>other.Box!=unknown && other.Color==mark.Color &&
                                    other.Box.Top==unknown.Top && other.Box.Height==unknown.Height &&
                                    Math.Abs(other.Box.Width-unknown.Width)<=1 &&
                                    Math.Max(other.Box.Left-unknown.Right,unknown.Left-other.Box.Right) is >0 and var gap &&
                                    gap<=unknown.Width+1 && CutsAccent(atom,other.Box) && InkBelow(other.Box,mark.Color,atom)))))
                        {permitted=permitted.Append(unknown).ToArray();clippedAccents++;continue;}
                        if ((!sourceEraseEdge.IsEmpty && sourceEraseEdge.Contains(unknown)) ||
                            SingleColumnTextEdge(unknown,component[0])) continue;
                        if(limitDialogueProtection)
                        {
                            var inside=component.Where(InDialoguePaint).ToList();
                            if(inside.Count<component.Count)protectionClipped++;
                            unknown=RegionCursorAnalysis.ComponentBounds(inside);
                        }
                        expansionHoles=expansionHoles.Append(unknown).ToArray();paintingDegraded=true;
                    }
                }
                else {paintLimits=Array.Empty<RectangleF>();paintingDegraded=true;}
                // 原子證據限制未知前景；同一已送段落內的空白可作排版容量，不把每個單字框拆成另一欄。
                if(observed.Width==client.Width&&observed.Height==client.Height)
                paintLimits=registeredDialogue?observedDomains.Select(a=>ProfileGeometry.ToRelative(a,client)).ToArray():observedDomains.Select(domain=>permitted.Select(a=>Rectangle.Intersect(a,domain))
                    .Where(a=>a.Width>0&&a.Height>0).DefaultIfEmpty().Aggregate(Rectangle.Union))
                    .Where(a=>a.Width>0&&a.Height>0).Select(a=>ProfileGeometry.ToRelative(a,client)).ToArray();
                DiagnosticLog.Write("overlay.paint_safety",new {region_id=region.Id,source_areas=sourceAreas,
                    paint_areas=paintLimits,degraded=paintingDegraded,confirmed_areas=region.ConfirmedPaintAreas,
                    background_pattern_checked=backgroundPatternChecked,background_pattern=backgroundPattern?.Select(c=>c.ToArgb()).ToArray(),background_components=backgroundComponents,
                    corroborated_areas=region.CorroboratedPaintBounds,completed_pixels=completedPixels.Count,protected_bounds=expansionHoles,
                    dialogue_protection=dialogueProtection,clipped_components=protectionClipped,
                    clipped_accents=clippedAccents,clipped_edges=clippedEdges,
                    reason=registeredDialogue?"submitted_source_with_current_foreground_protection":"current_text_evidence_only"});
            }
            double safetyMs=dialogueTimer?.Elapsed.TotalMilliseconds??0;
            var sourceBounds=sourceAreas?.Select(area=>area.IsEmpty?Rectangle.Empty:ProfileGeometry.ToScreen(area,client)).ToArray();
            if(paintLimits!=null&&sourceBounds!=null)for(int i=0;i<sourceBounds.Length;i++)
                sourceBounds[i]=SafeSlots(sourceBounds[i],paintLimits,client,expansionHoles).DefaultIfEmpty().Aggregate(Rectangle.Union);
            if(rectangularColumns)
                expansionHoles=expansionHoles.Concat(Enumerable.Range(0,rows)
                    .Where(i=>!sourceAreas[i].IsEmpty&&(sourceBounds[i].IsEmpty||string.IsNullOrWhiteSpace(lines[i])))
                    .Select(i=>ProfileGeometry.ToScreen(sourceAreas[i],client))).ToArray();
            var capturedBounds=sourceBounds?.Where(area=>!area.IsEmpty).DefaultIfEmpty(client).Aggregate(Rectangle.Union)??client;
            // 2026-10-16 Steve Peng：游標換列或換欄前，已貼上的圖仍遮住新位置。
            // 有游標證據時，各欄只挖空列槽左緣到實際文字左界的通道，不蓋游標也不露出原文字形。
            if(fillMonitoredBox&&cells!=null&&locatedCursor)
                for(int column=0;column<region.ColumnEdges.Count-1;column++)
                {
                    var columnCell=ProfileGeometry.ToScreen(cells[column],client);int start=columnCell.Left;
                    int end=sourceBounds.Where((area,index)=>index%(region.ColumnEdges.Count-1)==column&&!area.IsEmpty).Select(area=>area.Left).DefaultIfEmpty(start).Min();
                    end=Math.Max(end,leading.Select(area=>ProfileGeometry.ToScreen(area,client)).Where(area=>area.Left>=start&&area.Right<=columnCell.Right)
                        .Select(area=>area.Right).DefaultIfEmpty(start).Max());
                    if(end<=start)continue;
                    var lane=new Rectangle(start,0,end-start,client.Height);holes.Add(lane);expansionHoles=expansionHoles.Append(lane).ToArray();
                }
            var eraseBounds = sourceBounds;
            var eraseSafety = safeAreas ?? region.DetectorSafeAreas;
            if(composite&&region.AutomaticallyDetected&&region.Kind==RegionKind.Menu)eraseSafety=sourceAreas;
            // 2026-10-16 Steve Peng：對話原本另掃整行擦除，會跨出送圖文字範圍而擦到頭像。
            // 監看對話共用完整來源文字框進行截圖、排字及擦除；不擴張到文字框外，單次手動翻譯不變。
            if(fillMonitoredBox&&region.Kind==RegionKind.Dialogue)eraseSafety=sourceAreas;
            var sourceSlots=new Rectangle[rows][];
            for(int i=0;i<rows;i++)
                sourceSlots[i]=automaticBlock?SafeSlots(composite?eraseBounds[i]:client,null,client,expansionHoles):!composite||eraseBounds[i].IsEmpty?Array.Empty<Rectangle>():
                    // 2026-10-14 Steve Peng：來源字形可能跨過分隔線，擦除不可再次裁成半字。
                    // 完整來源仍受原圖、安全文字框及圖元孔限制；固定 row_ID 不變。
                    capturedBlock&&cells!=null?SafeSlots(eraseBounds[i],null,client,expansionHoles):
                    SafeSlots(Rectangle.Intersect(Rectangle.Inflate(eraseBounds[i],2,2),client),eraseSafety,client,expansionHoles);
            if(paintLimits!=null)for(int i=0;i<rows;i++)
                sourceSlots[i]=DisjointSlots(sourceSlots[i].SelectMany(slot=>SafeSlots(slot,paintLimits,client,expansionHoles)));
            // 2026-10-05 Steve Peng：只覆蓋本次實際文字群，頭像與穿插圖示保持原畫面。
            // row_ID 對應的多群回覆各自排在原座標；舊呼叫未提供文字群時沿用既有列槽。
            var nextShape = new Region(client);
            // 2026-10-17 Steve Peng：逐像素挖洞會透出原字；自動各欄文字範圍完整不透明，欄間空白不覆蓋。
            if(automaticBlock&&!composite)
            {
                nextShape.MakeEmpty();
                foreach(var area in (sourceAreas??textAreas).Where(area=>!area.IsEmpty))
                    nextShape.Union(Rectangle.Intersect(ProfileGeometry.ToScreen(area,client),client));
            }
            // 已送出的整段截圖直接限制浮窗，選單與對話均不再另猜覆蓋範圍。
            // 2026-10-19 Steve Peng：單欄自動原本擦除並凍住整張區域，改與實際文字擷取範圍相同；多欄仍沿用原逐格遮罩。
            if(splitPanels)
            {
                // 2026-10-24 Steve Peng：多張分面板裁圖原以外接矩形顯示，未繪字的間隙仍會凍住外部游標／頭像。
                // 可見範圍只取各實際來源 part 的聯集，再套當前孔；不擴張跨圖空隙，不改排字或保存範圍。
                nextShape.MakeEmpty();
                foreach(var part in sourceBounds.Where(part=>!part.IsEmpty))nextShape.Union(part);
            }
            else if(capturedBlock)nextShape.Intersect(capturedBounds);
            if (visibleAreas != null && !composite)
            {
                nextShape.MakeEmpty();
                foreach (var area in visibleAreas.Where(a=>!a.IsEmpty)) nextShape.Union(Rectangle.Intersect(ProfileGeometry.ToScreen(area, client),client));
            }
            // 2026-10-11 Steve Peng：選單空白譯文原本仍覆蓋來源列，造成未翻譯選項變成空白；空白列不建立浮窗區域。
            // 2026-10-24 Steve Peng：已接受的完整來源可能跨過相鄰空格；扣等分空格會再次截斷原字。
            // 監看選單只顯示有來源且有譯文的實際範圍，固定 ID、當前孔及單次翻譯維持原契約。
            if(capturedMenu)
            {
                nextShape.MakeEmpty();
                for(int i=0;i<rows;i++)
                    if(!sourceBounds[i].IsEmpty&&!string.IsNullOrWhiteSpace(lines[i]))
                        nextShape.Union(Rectangle.Intersect(sourceBounds[i],client));
            }
            else if (cells!=null)
                for (int i = 0; i < rows; i++)
                    if (string.IsNullOrWhiteSpace(lines[i]))
                        nextShape.Exclude(ProfileGeometry.ToScreen(cells[i], client));
            foreach (Rectangle hole in holes) nextShape.Exclude(hole);
            if(paintLimits!=null)
            {
                using var permitted=new Region();permitted.MakeEmpty();
                foreach(var area in paintLimits.Where(a=>!a.IsEmpty))permitted.Union(ProfileGeometry.ToScreen(area,client));
                nextShape.Intersect(permitted);
                foreach(var hole in expansionHoles)nextShape.Exclude(hole);
            }
            var equalSlots=new Rectangle[rows];
            if(equalMenuRows)
            {
                // 原字擦除維持既有安全範圍，譯文按各欄實際高度平均分配。每欄各自扣除當幀游標與圖元。
                int rowCount=rows/menuColumns;
                // 整欄的最左點可能來自縮排不同的金額。各列正文起點的中位數留出固定游標通道，
                // 使上一張浮窗仍讓剛移到的游標露出；跨入通道的原字由 sourceSlots 擦除。
                var textStarts=rectangularColumns&&textOnlyColumns?Enumerable.Range(0,menuColumns).Select(column=>
                {
                    var starts=Enumerable.Range(0,rows).Where(i=>i%menuColumns==column&&!sourceBounds[i].IsEmpty)
                        .Select(i=>ProfileGeometry.ToScreen(sourceAreas[i],client).Left).Order().ToArray();
                    return starts.Length==0?menuColumnBounds[column].Left:starts[starts.Length/2];
                }).ToArray():Array.Empty<int>();
                for(int i=0;i<rows;i++)
                {
                    int columnIndex=i%menuColumns;
                    var column=menuColumnBounds[columnIndex];
                    if(column.IsEmpty||sourceBounds[i].IsEmpty||string.IsNullOrWhiteSpace(lines[i]))continue;
                    int index=i/menuColumns;
                    int top=column.Top+(int)Math.Round((double)index*column.Height/rowCount);
                    int bottom=column.Top+(int)Math.Round((double)(index+1)*column.Height/rowCount);
                    int left=rectangularColumns&&textOnlyColumns?textStarts[columnIndex]:column.Left;
                    var itemSlot=Rectangle.FromLTRB(left,top,column.Right,bottom);
                    equalSlots[i]=fittedPieces?itemSlot:WithoutHoles(itemSlot,expansionHoles);
                    if(!equalSlots[i].IsEmpty)nextShape.Union(equalSlots[i]);
                }
            }
            Rectangle MonitoredDomain(int i)=>equalMenuRows?equalSlots[i]:registeredDialogue?
                ProfileGeometry.ToScreen(sourceAreas[i],client):cells!=null&&!capturedBlock?
                ProfileGeometry.ToScreen(cells[i],client):sourceBounds[i];
            var fittedDomains=fittedPieces?Enumerable.Range(0,rows).Select(MonitoredDomain).ToArray():Array.Empty<Rectangle>();
            // 只對完整且有當幀畫權的單欄使用整欄底；未翻／空白列及不明內容保留原本保護。
            var columnBackgroundRows = rectangularColumns || (equalMenuRows && menuColumns==1 && !paintingDegraded &&
                equalSlots.All(slot=>slot.Width>0&&slot.Height>0)) ? equalSlots : null;
            if(fittedPieces)foreach(var protectedArea in expansionHoles)nextShape.Exclude(protectedArea);
            // 2026-10-11 Steve Peng：完成圖原本因安全框、圖示或空白擴充資料變動而重新量字及切段。
            // preserveLayout 由監看端判定同內容；保留已接受字型、片段、行距與相對座標，只更新原圖及繪製遮罩。
            // 尺寸容差沿用既有值並比較最後完整排版的尺寸，不逐輪累積；真正縮放仍重新排版。
            int jitter = Math.Clamp((int)Math.Ceiling(previousGlyphHeight / 8), 2, 8);
            var previousSize=previous?.layoutSize??Size.Empty;
            // 2026-10-16 Steve Peng：同格同譯文的監看選單曾因游標換列而重排；沿用既有已接受排版，只重畫本輪原圖及游標孔。
            // 仍由下方既有條件核對區域、格數、譯文與尺寸；單次手動不啟用此固定排版。
            if (previous != null && (preserveLayout || composite && !fitManualToBox && region.Kind == RegionKind.Menu) && previous.rowFonts.Length > 0 && previous.layoutRegionId == region.Id && previous.layoutKind == region.Kind &&
                previous.layoutUniformMenuFont==uniformMenuFont && previous.layoutFittedPieces==fittedPieces &&
                (!fittedPieces||previous.layoutDpi==dpi&&previous.layoutPadding==nativePadding&&bounds.Size==previous.layoutSize&&
                    previous.layoutFittedDomains.SequenceEqual(fittedDomains)&&
                    (paintLimits==null?previous.layoutSafeAreas==null||visibleAreas?.SequenceEqual(previous.layoutSafeAreas)==true:
                        previous.layoutSafeAreas?.SequenceEqual(paintLimits)==true)) &&
                (fittedPieces||paintLimits==null||TextRegionMap.SameAreas(previous.layoutSafeAreas,paintLimits)&&(capturedMenu||previous.layoutHoles.SequenceEqual(expansionHoles))) &&
                previous.layoutSourceLines.SequenceEqual(suppliedLines) && previous.layoutRowCount == rows &&
                composite == (previous.composedImage != null) &&
                (!capturedMenu||previous.layoutTextAreas?.Length==rows&&previous.layoutTextAreas.Select(area=>area.IsEmpty?Rectangle.Empty:
                    ProfileGeometry.ToScreen(area,new Rectangle(Point.Empty,previous.layoutSize))).SequenceEqual(sourceBounds)) &&
                Math.Abs(bounds.Width-previousSize.Width)<=jitter && Math.Abs(bounds.Height-previousSize.Height)<=jitter &&
                (!fittedPieces||!previous.textBounds.Any(slot=>expansionHoles.Any(slot.IntersectsWith))) &&
                (fittedPieces||!(automaticBlock||capturedMenu)||previous.layoutHoles.SequenceEqual(expansionHoles)||TranslationOverlapsExclusions(client.Size,expansionHoles,
                    previous.translatedLines,previous.textBounds,previous.rowFonts,previous.drawingRows,previous.drawingLinePitches,previous.overflowingRows).Count==0))
            {
                // 完成圖包含原圖像素，必須貼回本次擷取的位置；文字排版仍可沿用。
                var retained = composite ? bounds : new Rectangle(Math.Abs(bounds.X-previous.Bounds.X)<=jitter?previous.Bounds.X:bounds.X,
                    Math.Abs(bounds.Y-previous.Bounds.Y)<=jitter?previous.Bounds.Y:bounds.Y,previous.Bounds.Width,previous.Bounds.Height);
                using var transform=new System.Drawing.Drawing2D.Matrix();
                transform.Translate(bounds.X-retained.X,bounds.Y-retained.Y);
                nextShape.Transform(transform);
                nextShape.Intersect(new Rectangle(Point.Empty,retained.Size));
                Bitmap refreshed = null;
                try
                {
                    if(composite)
                    {
                        var paintSlots=equalMenuRows?equalSlots.Select(slot=>new[]{slot}).ToArray():paintLimits==null?previous.layoutSlots:previous.layoutSlots.Select(row=>DisjointSlots(row.SelectMany(slot=>
                            SafeSlots(slot,paintLimits,client,expansionHoles)))).ToArray();
                        if(previous.layoutHasExpandedSlots)
                        {
                            // 只重查原先借用的空白，結果是本輪繪製遮罩；不改動已接受槽、字型或片段，也不持有原圖。
                            var acceptedClient=new Rectangle(Point.Empty,previous.layoutSize);
                            paintSlots=previous.layoutSlots.Select(row=>DisjointSlots(row.SelectMany(slot=>ExpandMenuSlots(sourceImage,slot,client,
                                SafeSlots(slot,previous.layoutSafeAreas,acceptedClient,expansionHoles),expansionHoles,
                                Color.FromArgb(region.PanelColorArgb),region.BackgroundTolerance)))).ToArray();
                        }
                        refreshed=Compose(sourceImage,retained.Size,paintSlots,sourceAreas,expansionHoles,
                            previous.translatedLines,previous.textBounds,previous.rowFonts,previous.drawingRows,previous.drawingLinePitches,previous.overflowingRows,region.Style,sourceSlots,
                            capturedColors:fillMonitoredBox,backgroundTolerance:region.BackgroundTolerance,
                            colorRowCount:fillMonitoredBox&&automaticBlock?automaticRowCount:0, fittedPieces:previous.layoutFittedPieces,
                            columnBackgroundRows:columnBackgroundRows,textShape:textOnlyColumns||rectangularSingleColumn?nextShape:null);
                        if(automaticBlock&&rows>1)KeepAutomaticText(nextShape,sourceImage,refreshed,region,
                            sourceAreas.Select((area,index)=>previous.textBounds.Where((_,piece)=>previous.drawingRows[piece]==index)
                                .Aggregate(area,(covered,rect)=>RectangleF.Union(covered,
                                    ProfileGeometry.ToRelative(Rectangle.Intersect(rect,client),client)))).ToArray(),
                            safeAreas,automaticRowCount,expansionHoles);
                    }
                    if (acceptCommit?.Invoke()==false) return false;
                    Region oldShape=previous.Region;previous.Region=nextShape;nextShape=null;oldShape?.Dispose();
                    if(composite){var oldImage=previous.composedImage;previous.composedImage=refreshed;previous.composedImageOffset=Point.Empty;refreshed=null;oldImage?.Dispose();}
                    previous.foreground=Color.FromArgb(region.Style.ForegroundArgb);previous.BackColor=Color.FromArgb(region.Style.BackgroundArgb);
                    previous.Bounds=retained;
                    previous.PaintingDegraded=paintingDegraded;
                    previous.Invalidate();
                    return true;
                }
                finally {refreshed?.Dispose();nextShape?.Dispose();}
            }
            var nextTextBounds = new Rectangle[rows];
            var slots = new Rectangle[rows][];
            bool expandedSlots=false;
            for (int i = 0; i < rows; i++)
            {
                Rectangle row;
                if (mappedBlocks)
                    row = composite ? ProfileGeometry.ToScreen(textAreas[i], client) :
                        Rectangle.Inflate(ProfileGeometry.ToScreen(textAreas[i], client), -2, -2);
                else
                {
                    row = cells == null ? client : ProfileGeometry.ToScreen(cells[i], client);
                    row = Rectangle.Intersect(row, Rectangle.FromLTRB(cursorWidth, 0, client.Width, client.Height));
                    if (textAreas?.Count > 0)
                    {
                        var candidates = (cells != null && textAreas.Count == rows ? new[] { textAreas[i] } : textAreas)
                            .Where(area=>!area.IsEmpty).Select(area => Rectangle.Intersect(row, ProfileGeometry.ToScreen(area, client)))
                            .Where(area => area.Width > 0 && area.Height > 0).ToArray();
                        if (candidates.Length > 0) row = candidates.Aggregate(Rectangle.Union);
                    }
                    if(!composite)row = Rectangle.Inflate(row, -region.Style.Padding, -region.Style.Padding);
                }
                if(composite)
                {
                    // 2026-10-16 Steve Peng：原排版跟隨每列筆畫與 LLM 小框，字級過小、起點和列距也不一致。
                    // 監看譯文改用完整段落或固定列槽，扣除圖元孔後統一由框高及回傳換行決定容量；單次手動沿用原流程。
                    if(fillMonitoredBox)
                    {
                        row=MonitoredDomain(i);
                        // 2026-10-19 Steve Peng：MenuCells 已使用保存的 RowEdges，不再以等高列覆寫自訂列界。
                        // 2026-10-17 Steve Peng：監看對話原被箭頭孔切成通高左右槽，導致同段譯文分欄。
                        // 沿用既有扣孔單框容納全文逐行排字；原截圖範圍、擦除及箭頭孔不變，單次手動不經此分支。
                        slots[i]=registeredDialogue?new[]{row}:paintLimits!=null?new[]{WithoutHoles(row,expansionHoles)}:
                            automaticBlock?new[]{row}:cells==null?new[]{WithoutHoles(row,expansionHoles)}:SafeSlots(row,null,client,expansionHoles);
                        nextTextBounds[i]=row;continue;
                    }
                    // 2026-10-13 Steve Peng：格子及小回覆框不能取代原文錨點，來源不明時不建立白板。
                    row=sourceBounds[i];
                    // 手動容量種子保留來源右／下方 2px 筆畫邊緣，避免來源容差外的反鋸齒阻斷空白；Left／Top 不移動。
                    var seed=(fitManualToBox||registeredDialogue)&&!row.IsEmpty?Rectangle.FromLTRB(row.Left,row.Top,
                        Math.Min(client.Right,row.Right+2),Math.Min(client.Bottom,row.Bottom+2)):row;
                    // 2026-10-14 Steve Peng：對話的 NN 小框按單字／原行分開，不能裁成各自獨立的中文容量。
                    // 排字沿用完整原文段落外接框與同一錨點；原文擦除仍限於安全框，圖元孔照常保留。
                    slots[i]=row.IsEmpty?Array.Empty<Rectangle>():SafeSlots(seed,
                        registeredDialogue?null:region.Kind==RegionKind.Dialogue||region.AutomaticallyDetected?sourceAreas:safeAreas??region.DetectorSafeAreas,client,expansionHoles);
                    nextTextBounds[i]=row;
                    continue;
                }
                // 2026-10-11 Steve Peng：原本整段框的起點可能在 SafeAreas 外，可信字高仍被裁成零像素。
                // 每段／每格只在自己的原範圍找可見起點；保留完整字串與原下界，不拆前綴或交給下一格。
                row = WithoutHoles(row, holes);
                if (visibleAreas != null && !row.IsEmpty)
                {
                    var supports = visibleAreas.Where(area => !area.IsEmpty)
                        .Select(area => Rectangle.Intersect(row, ProfileGeometry.ToScreen(area, client)))
                        .Where(area => area.Width > 0 && area.Height > 0).OrderBy(area => area.Top).ThenBy(area => area.Left).ToArray();
                    var origin = supports.FirstOrDefault(area => area.Contains(row.Location));
                    if (origin.IsEmpty) origin = supports.FirstOrDefault();
                    row = origin.IsEmpty ? Rectangle.Empty : Rectangle.FromLTRB(origin.Left, origin.Top, origin.Right, row.Bottom);
                }
                nextTextBounds[i] = row;
                slots[i] = new[] { nextTextBounds[i] };
            }

            var nextFonts=new List<Font>();
            float fontScale=fitManualToBox?Math.Max(1,dpi)/72f:1f;
            var nextPitches=new float[rows];
            var drawTexts=new List<string>();var drawBounds=new List<Rectangle>();var drawRows=new List<int>();var overflow=new List<bool>();
            Bitmap nextImage=null;
            NativeFitPlan nativeFit=null;
            bool retainedMenuLayout=false;
            double geometryMs=dialogueTimer?.Elapsed.TotalMilliseconds??0;
            try
            {
                if(fittedPieces)
                {
                    using var bitmap=new Bitmap(1,1);
                    using var graphics=Graphics.FromImage(bitmap);
                    // The same real GDI device context is borrowed once for all measurements in this fit.
                    using var device=new NativeMeasureDevice(graphics);
                    // 2026-11-13 Steve Peng：選單整欄圖內的等高槽就是排字容量。原文字緊框只提供
                    // 擦除及取色證據，不能把「金錢」限在「金」的寬度。當幀游標與不明前景仍扣除。
                    var allowed=rectangularColumns?equalSlots:paintLimits?.Where(box=>!box.IsEmpty)
                        .Select(box=>ProfileGeometry.ToScreen(box,client)).ToArray()??new[]{client};
                    var domains=nextTextBounds.Select(box=>Rectangle.Intersect(
                        Rectangle.Inflate(box,-nativePadding.Width,-nativePadding.Height),client)).ToArray();
                    var occupied=nextTextBounds.Select(box=>!box.IsEmpty).ToArray();
                    var blocking=expansionHoles.Where(box=>box.Width>0&&box.Height>0&&domains.Any(box.IntersectsWith))
                        .OrderBy(box=>box.Left).ThenBy(box=>box.Top).ToArray();
                    int floor=registeredDialogue?Math.Max(1,(int)Math.Ceiling(region.Style.MinimumFontSize)):1;
                    var groups=region.Kind==RegionKind.Menu&&!splitPanels&&!verifiedStatusLabels
                        ? Enumerable.Range(0,rows).GroupBy(_=>0)
                        : Enumerable.Range(0,rows).GroupBy(i=>i);
                    // 2026-11-09 Steve Peng：同頁內框抖動時，將已提交的行槽換算到當幀裁圖座標。
                    // 只有當前文字範圍和保護孔允許原位繪製才保留字級與換行，否則重新擬合。
                    bool keepDialogueLayout=preserveLayout&&region.AutomaticallyDetected&&region.Kind==RegionKind.Dialogue&&rows==1&&!splitPanels;
                    bool sameTextAndFont=priorFit!=null&&priorFit.Kind==region.Kind&&priorFit.SplitPanels==splitPanels&&priorFit.Floor==floor&&priorFit.Dpi==dpi&&
                        priorFit.Lines.SequenceEqual(lines);
                    bool reused=sameTextAndFont&&
                        priorFit.Domains.SequenceEqual(domains)&&priorFit.Occupied.SequenceEqual(occupied)&&
                        priorFit.Allowed.SequenceEqual(allowed)&&priorFit.Holes.SequenceEqual(blocking);
                    bool retainedDialogueLayout=false;
                    var choices=reused?priorFit.Choices:new (int Size, int Pitch, List<(string Text,Rectangle Bounds)> Pieces, string Limit)[rows];
                    // 2026-11-16 Steve Peng：切到第四列時擷取框曾縮去左側留白，但各列仍落在原螢幕座標。
                    // 對齊前後已確認的整欄／列槽。當幀游標孔碰不到原譯文字槽時，沿用字級及位置。
                    if (preserveLayout && rectangularSingleColumn && region.AutomaticallyDetected && sameTextAndFont)
                    {
                        int dx=priorFit.Origin.X-bounds.X, dy=priorFit.Origin.Y-bounds.Y;
                        Rectangle InCurrentCrop(Rectangle slot)
                        {
                            if (!slot.IsEmpty) slot.Offset(dx,dy);
                            return slot;
                        }
                        if (priorFit.Occupied.SequenceEqual(occupied) &&
                            priorFit.Allowed.Select(InCurrentCrop).SequenceEqual(allowed) &&
                            priorFit.Domains.Select(InCurrentCrop).SequenceEqual(domains) &&
                            !priorFit.Choices.Where((choice,i)=>occupied[i]&&!string.IsNullOrWhiteSpace(lines[i]))
                                .Any(choice=>choice.Pieces is not { Count: >0 } ||
                                    choice.Pieces.Any(piece=>blocking.Any(InCurrentCrop(piece.Bounds).IntersectsWith))))
                        {
                            choices=dx==0&&dy==0?priorFit.Choices:priorFit.Choices.Select(choice=>
                                (choice.Size,choice.Pitch,choice.Pieces?.Select(piece=>
                                    (piece.Text,InCurrentCrop(piece.Bounds))).ToList(),choice.Limit)).ToArray();
                            reused=retainedMenuLayout=true;
                        }
                    }
                    if (keepDialogueLayout && sameTextAndFont && (!reused || priorFit.Origin != bounds.Location) &&
                        priorFit.Choices[0].Pieces is { Count: > 0 } previousPieces)
                    {
                        var retained = priorFit.Choices[0];
                        var mappedPieces = new List<(string Text, Rectangle Bounds)>(previousPieces.Count);
                        using var retainedFont = new Font("Microsoft JhengHei UI", retained.Size, GraphicsUnit.Pixel);
                        bool CanPaintSlot(Rectangle slot) => domains[0].Contains(slot) &&
                            allowed.Any(area => area.Contains(slot)) && !blocking.Any(slot.IntersectsWith);
                        foreach (var piece in previousPieces)
                        {
                            var slot = piece.Bounds;
                            slot.Offset(priorFit.Origin.X - bounds.X, priorFit.Origin.Y - bounds.Y);
                            if (!CanPaintSlot(slot))
                            {
                                // 孔只碰到行尾空位時，縮掉空位即可；字型、行首和換行都保留。
                                slot.Width = TextRenderer.MeasureText(device, piece.Text, retainedFont, UnboundedText, NativeLineFlags).Width;
                                if (!CanPaintSlot(slot)) break;
                            }
                            mappedPieces.Add((piece.Text, slot));
                        }
                        if (mappedPieces.Count == previousPieces.Count)
                        {
                            retained.Pieces = mappedPieces;
                            choices = new[] { retained };
                            reused = retainedDialogueLayout = true;
                        }
                    }
                    int probes=0;
                    // 2026-11-29 Steve Peng：對話有保護孔時，逐級從整段高度量原生字型會阻塞首次回貼。
                    // 只以當幀已確認的實體文字列限定自動正文的初始字級。原安全範圍與最後排版檢查均不變。
                    int reviewedLineHeight=0;
                    if (region.AutomaticallyDetected && region.Kind==RegionKind.Dialogue &&
                        capturedBlock && !registeredDialogue && region.ConfirmedPaintAreas?.Count>=2)
                    {
                        var physicalRows=region.ConfirmedPaintAreas.Select(area=>ProfileGeometry.ToScreen(area,client))
                            .Where(area=>area.Height>0 && area.Width>=2*area.Height).OrderBy(area=>area.Top).ToArray();
                        if (physicalRows.Length>=2 && physicalRows.Any(row=>row.Top>=physicalRows[0].Bottom))
                            reviewedLineHeight=physicalRows.Max(row=>row.Height);
                    }
                    bool fittedRectangles=rectangularColumns&&!reused&&TryFitMenuRectangles(device,lines,domains,
                        blocking,menuColumns,cancellation,choices,out probes);
                    if (!reused && !fittedRectangles) foreach(var group in groups)
                    {
                        var members=group.Where(i=>!string.IsNullOrWhiteSpace(lines[i])&&!nextTextBounds[i].IsEmpty).ToArray();
                        if(members.Length==0)continue;
                        var available=members.Select(i=>domains[i]).ToArray();
                        int upper=available.Min(box=>box.Height);
                        if (reviewedLineHeight>0)
                            upper=Math.Min(upper,reviewedLineHeight+nativePadding.Height);
                        bool bottomAnchored=available.All(domain=>allowed.Any(box=>box.Contains(domain))&&
                            blocking.Where(domain.IntersectsWith).All(hole=>hole.Bottom>=domain.Bottom ||
                                blocking.Any(anchor=>anchor.Bottom>=domain.Bottom && anchor.Top<=hole.Bottom &&
                                    anchor.Left<=Math.Max(hole.Left,domain.Left) && anchor.Right>=Math.Min(hole.Right,domain.Right))));
                        bool Fit(int px,out int pitch,out List<(string Text,Rectangle Bounds)>[] accepted,out string reason)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            probes++;
                            using var trial=new Font("Microsoft JhengHei UI",px,GraphicsUnit.Pixel);
                            pitch=TextRenderer.MeasureText(device,"國Ag",trial,UnboundedText,NativeLineFlags).Height;
                            accepted=new List<(string Text,Rectangle Bounds)>[members.Length];
                            reason="fits";
                            for(int i=0;i<members.Length;i++)
                                if(!TryNativeParagraph(device,lines[members[i]],trial,pitch,available[i],allowed,
                                    blocking,region.Kind==RegionKind.Dialogue,out accepted[i],out reason))return false;
                            return true;
                        }
                        // 矩形或只有靠底保護區：字級減少時，每條行帶移向上方，不能進入新的孔。
                        // 不規則中段孔沒有此性質，逐級檢查；規則域仍查較大相鄰像素以涵蓋 GDI 捨入。
                        int start=upper;
                        if(bottomAnchored)
                        {
                            int low=0,high=upper;
                            while(low<high)
                            {
                                int middle=(low+high+1)/2;
                                if(Fit(middle,out _,out _,out _))low=middle;else high=middle-1;
                            }
                            start=Math.Min(upper,low+3);
                        }
                        string largerFailure="physical_height";
                        for(int px=start;px>=floor;px--)
                        {
                            if(!Fit(px,out int pitch,out var accepted,out string why))
                            { largerFailure=why;continue; }
                            for(int i=0;i<members.Length;i++)choices[members[i]]=(px,pitch,accepted[i],largerFailure);
                            break;
                        }
                    }
                    nativeFit=reused&&!retainedDialogueLayout&&!retainedMenuLayout&&(!region.AutomaticallyDetected||region.Kind!=RegionKind.Dialogue||priorFit.Origin==bounds.Location)
                        ? priorFit : new NativeFitPlan(lines.ToArray(),domains,occupied,allowed,blocking,region.Kind,splitPanels,floor,dpi,bounds.Location,choices);
                    DiagnosticLog.Write("overlay.fit_search",new {region_id=region.Id,probes,reused,dpi,
                        rows,physical_holes=blocking.Length,reviewed_line_height=reviewedLineHeight,rectangular_columns=rectangularColumns,
                        rectangular_fit=fittedRectangles,background_prepared=prepare!=null});
                    bool metricsValid=sourceMetrics?.Confidence>=.6f && sourceMetrics.SourceHeight>0 &&
                        sourceMetrics.VisibleGlyphHeights?.Any(h=>float.IsFinite(h)&&h>0)==true &&
                        sourceMetrics.LinePitches?.Any(h=>float.IsFinite(h)&&h>0)==true;
                    for(int i=0;i<rows;i++)
                    {
                        var choice=choices[i];
                        nextFonts.Add(new Font("Microsoft JhengHei UI",Math.Max(1,choice.Size),GraphicsUnit.Pixel));
                        nextPitches[i]=choice.Pitch;
                        bool failed=choice.Pieces==null&&!string.IsNullOrWhiteSpace(lines[i]);
                        if(failed)
                        { drawTexts.Add(lines[i]);drawBounds.Add(Rectangle.Empty);drawRows.Add(i);overflow.Add(true); }
                        else if(choice.Pieces!=null)
                        {
                            foreach(var piece in choice.Pieces)
                            { drawTexts.Add(piece.Text);drawBounds.Add(piece.Bounds);drawRows.Add(i);overflow.Add(false); }
                            slots[i]=choice.Pieces.Select(x=>x.Bounds).ToArray();
                        }
                        else slots[i]=Array.Empty<Rectangle>();
                        DiagnosticLog.Write("overlay.layout",new {region_id=region.Id,row=i,font_pixels=choice.Size,line_pitch=choice.Pitch,
                            source_metrics=metricsValid,metrics_valid=metricsValid,
                            fallback_reason=metricsValid?null:"local_glyph_metrics_unavailable_use_verified_roi",
                            available_bounds=nextTextBounds[i],safe_layout_bounds=domains[i],
                            padding_pixels=nativePadding.Width,padding_vertical_pixels=nativePadding.Height,dpi=dpi,
                            line_count=choice.Pieces?.Count??0,limiting_constraint=retainedDialogueLayout?"retained_safe_dialogue_layout":choice.Limit??"no_safe_capacity",
                            larger_font_pixels=choice.Size+1,larger_failure=retainedDialogueLayout?null:choice.Limit,overflow=failed,actual_slots=slots[i]},
                            diagnosticOperation);
                    }
                }
                else
                {
                // 2026-10-11 Steve Peng：可信 metadata 曾讓選單各項目字級不同；現在非空項目以代表字高共用字型。
                // 代表字高取有效非空項目的中位數，段落 Dialogue 仍各自量字；全部格子的容量決定共同上限。
                var menuHeights=!fillMonitoredBox&&!fitManualToBox&&uniformFonts&&sourceMetrics?.Confidence>=.6f&&sourceMetrics.SourceHeight>0&&
                    sourceMetrics.VisibleGlyphHeights?.Count==rows ? Enumerable.Range(0,rows)
                    .Where(index=>!string.IsNullOrWhiteSpace(lines[index])&&float.IsFinite(sourceMetrics.VisibleGlyphHeights[index])&&sourceMetrics.VisibleGlyphHeights[index]>0)
                    .Select(index=>sourceMetrics.VisibleGlyphHeights[index]*bounds.Height/sourceMetrics.SourceHeight).Order().ToArray():Array.Empty<float>();
                float menuGlyph=menuHeights.Length==0?0:menuHeights[menuHeights.Length/2];
                float menuInitial=menuGlyph>0?FontForGlyph(menuGlyph,string.Concat(lines)):region.Style.FontSize*fontScale;
                for(int layoutPass=0;layoutPass<2;layoutPass++)
                {
                using (var bitmap = new Bitmap(1, 1))
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    float FillPitch(Font font,int row)
                    {
                        float height=FontInk(font,lines[row]).Height;
                        if(slots[row].Length!=1)return height;
                        var slot=slots[row][0];int count=WrapLines(graphics,lines[row],font,slot.Width).Length;
                        return count>1?Math.Max(height,(slot.Height-height)/(count-1)):height;
                    }
                    for(int i=0;i<rows;i++)
                    {
                        bool measured=!fillMonitoredBox&&!fitManualToBox&&(uniformFonts?menuGlyph>0:
                            sourceMetrics?.Confidence>=.6f&&sourceMetrics.SourceHeight>0&&sourceMetrics.VisibleGlyphHeights?.Count==rows&&sourceMetrics.VisibleGlyphHeights[i]>0);
                        float targetGlyph=uniformFonts?menuGlyph:measured?sourceMetrics.VisibleGlyphHeights[i]*bounds.Height/sourceMetrics.SourceHeight:0;
                        float targetPitch=measured&&sourceMetrics.LinePitches?.Count==rows&&float.IsFinite(sourceMetrics.LinePitches[i])&&sourceMetrics.LinePitches[i]>0?
                            Math.Max(targetGlyph,sourceMetrics.LinePitches[i]*bounds.Height/sourceMetrics.SourceHeight):0;
                        nextPitches[i]=targetPitch;
                        bool FitsRow(Font font) => composite ? FlowAtPitch(graphics,lines[i],font,slots[i],fillMonitoredBox?FontInk(font,lines[i]).Height:targetPitch,out _) :
                            ParagraphFits(graphics,lines[i],font,nextTextBounds[i],targetPitch);
                        float measuredInitial=uniformFonts?menuInitial:measured?FontForGlyph(targetGlyph,lines[i]):region.Style.FontSize*fontScale;
                        // 2026-10-11 Steve Peng：原先同尺寸對話保留舊字級，可信的新字高變大仍被壓回舊字級。
                        // 本次可信字高超過原可見字高 25% 時重新量字；未提供字高的同尺寸對話仍沿用原字級。
                        // 2026-10-31 Steve Peng：登錄對話後續已用原生行高限制字級，不需先逐字試畫遠大於可用行高的字型。
                        float initial=registeredDialogue?Math.Max(1,nextTextBounds[i].Height):fillMonitoredBox?FontForGlyph(Math.Max(1,automaticBlock?(float)client.Height/automaticRowCount:nextTextBounds[i].Height/Math.Max(1,lines[i].Count(c=>c=='\n')+1)),lines[i]):retainDialogueFont?(measured&&targetGlyph>previousGlyphHeight*1.25f?measuredInitial:
                            measured&&targetGlyph<previousGlyphHeight*.8f?Math.Min(previous.dialogueFontSize,measuredInitial):previous.dialogueFontSize):measuredInitial;
                        // 2026-10-28 Steve Peng：手動登錄對話原縮至 1px；保留其最低字級與溢位保護。
                        // 自動多行／選單仍沿既有 H/N 與完整換行回退，單次快捷框選的容量規則不變。
                        float floor=fillMonitoredBox&&(automaticBlock||cells!=null)?1:Math.Min(initial,region.Style.MinimumFontSize*fontScale);float size=initial;
                        if(!fillMonitoredBox&&composite&&!sourceBounds[i].IsEmpty&&!string.IsNullOrWhiteSpace(lines[i]))
                        {
                            using var originalTrial=new Font("Microsoft JhengHei UI",initial,GraphicsUnit.Pixel);
                            if(!FitsRow(originalTrial))
                            {
                                // 2026-10-14 Steve Peng：登錄對話原只借用 NN 小框空白，完整譯文被壓成 13px 或溢位。
                                // 已校準的單段監控可借用同一內框中可證的連續空白；錨點、來源擦除及圖元孔不變。
                                var block=(fitManualToBox||registeredDialogue)&&cells==null?client:cells!=null?ProfileGeometry.ToScreen(cells[i],client):
                                    (safeAreas??region.DetectorSafeAreas)?.Where(area=>!area.IsEmpty)
                                        .Select(area=>ProfileGeometry.ToScreen(area,client)).Where(area=>area.IntersectsWith(sourceBounds[i]))
                                        .DefaultIfEmpty(sourceBounds[i]).Aggregate(Rectangle.Union)??sourceBounds[i];
                                if(cells==null&&rows>1)
                                    foreach(var other in sourceBounds.Where(box=>!box.IsEmpty&&box!=sourceBounds[i]))
                                    {
                                        if(other.Top>=sourceBounds[i].Bottom)block=Rectangle.FromLTRB(block.Left,block.Top,block.Right,Math.Min(block.Bottom,other.Top));
                                        if(other.Left>=sourceBounds[i].Right&&other.Top<sourceBounds[i].Bottom&&other.Bottom>sourceBounds[i].Top)
                                            block=Rectangle.FromLTRB(block.Left,block.Top,Math.Min(block.Right,other.Left),block.Bottom);
                                    }
                                var expanded=ExpandMenuSlots(sourceImage,block,client,slots[i],
                                    expansionHoles,Color.FromArgb(region.PanelColorArgb),region.BackgroundTolerance,
                                    expandBelowDenseText:registeredDialogue);
                                expandedSlots|=!slots[i].SequenceEqual(expanded);slots[i]=expanded;
                            }
                        }
                        if(registeredDialogue)
                        {
                            // 行數隨字級跳動時，容量不是單調函數；一次二分會把可放大的三行誤判成只能兩行。
                            // 各候選行數分別量完整譯文，再取可安全容納的最大字級；原文／回覆行數不參與限制。
                            using var unit=new Font("Microsoft JhengHei UI",1,GraphicsUnit.Pixel);
                            using var minimum=new Font("Microsoft JhengHei UI",floor,GraphicsUnit.Pixel);
                            float nativeScale=unit.GetHeight(graphics);size=floor;slots[i]=Array.Empty<Rectangle>();
                            var dialogueBounds=nextTextBounds[i];
                            int maximumRows=dialogueBounds.Height/Math.Max(1,(int)Math.Ceiling(minimum.GetHeight(graphics)));
                            // 槽位置只由同一原框、保護洞、原生整數行高與列數決定；字串可容納性仍逐字級檢查。
                            var geometrySlots = new Dictionary<(int Count, int Height), Rectangle[]>();
                            int fitChecks = 0;
                            Rectangle[] SlotsAt(Font font, int count)
                            {
                                var key = (Count: count, Height: Math.Max(1, (int)Math.Ceiling(font.GetHeight(graphics))));
                                if (!geometrySlots.TryGetValue(key, out var candidate))
                                    geometrySlots[key] = candidate = DialogueSlots(dialogueBounds, expansionHoles, key.Height, count);
                                return candidate;
                            }
                            for(int count=1;count<=maximumRows;count++)
                            {
                                float high=Math.Min(initial,(float)(dialogueBounds.Height/count)/nativeScale);
                                if(high<floor||slots[i].Length>0&&high<=size)break;
                                bool FitsCount(Font font)
                                {
                                    fitChecks++;
                                    var candidate = SlotsAt(font, count);
                                    bool fits=FlowAtPitch(graphics,lines[i],font,candidate,(float)Math.Ceiling(font.GetHeight(graphics)),out var pieces,false,nativeRows:true);
                                    if(ImageTranslationService.EncodedImageDirectory!=null)
                                        DiagnosticLog.Write("dialogue.fit_candidate",new{font_pixels=font.Size,requested_rows=count,
                                            actual_slots=candidate,complete=fits,used_rows=pieces.Count});
                                    return fits;
                                }
                                if(!FitsCount(minimum))continue;
                                float low=floor;
                                using(var top=new Font("Microsoft JhengHei UI",high,GraphicsUnit.Pixel))if(FitsCount(top))low=high;
                                for(int step=0;step<9&&high-low>.5f;step++)
                                {
                                    float middle=(low+high)/2;using var test=new Font("Microsoft JhengHei UI",middle,GraphicsUnit.Pixel);
                                    if(FitsCount(test))low=middle;else high=middle;
                                }
                                if(slots[i].Length==0||low>size)
                                {size=low;using var chosen=new Font("Microsoft JhengHei UI",size,GraphicsUnit.Pixel);
                                    slots[i] = SlotsAt(chosen, count);}
                            }
                            if (DiagnosticLog.Current?.Enabled == true)
                                DiagnosticLog.Write("dialogue.fit_work", new { region_id = region.Id, fit_checks = fitChecks,
                                    geometries = geometrySlots.Count, maximum_rows = maximumRows, input_length = lines[i].Length });
                        }
                        else using(var trial=new Font("Microsoft JhengHei UI",initial,GraphicsUnit.Pixel))
                            if(!(composite&&sourceBounds[i].IsEmpty)&&!FitsRow(trial))
                            {
                                float low=floor,high=initial;
                                for(int step=0;step<9&&high-low>.5f;step++)
                                {
                                    float middle=(low+high)/2;
                                    using var test=new Font("Microsoft JhengHei UI",middle,GraphicsUnit.Pixel);
                                    if(FitsRow(test))low=middle;else high=middle;
                                }
                                size=low;
                            }
                        // 2026-10-25 Steve Peng：原容量擬合可能把硬列切出孤字；已完整保留硬列的結果不變。
                        // 只在監看單槽多折行時，以同一原生量字及設定最低字級補驗全文寬高；放不下仍沿原換行。
                        // 僅持有本次呼叫的字串與暫用 Font，不改來源、槽、孔、共同字級或單次快速框選。
                        // 2026-10-30 Steve Peng：登錄對話原為保留模型硬換行而再縮小字型，留下小字與過大行距。
                        // 對話沿上方完整容量擬合自然換行；選單及無種類的自動回覆保留既有列欄，快捷分支不變。
                        if(fillMonitoredBox&&(region.AutomaticallyDetected||region.Kind!=RegionKind.Dialogue)&&slots[i].Length==1&&!string.IsNullOrWhiteSpace(lines[i])&&size>=region.Style.MinimumFontSize*fontScale)
                        {
                            var hardLines=lines[i].Replace("\r\n","\n").Replace('\r','\n').Split('\n');
                            var slot=slots[i][0];
                            using var current=new Font("Microsoft JhengHei UI",size,GraphicsUnit.Pixel);
                            using var minimum=new Font("Microsoft JhengHei UI",region.Style.MinimumFontSize*fontScale,GraphicsUnit.Pixel);
                            bool FitsHardRows(Font font) => FontInk(font,lines[i]).Height*hardLines.Length<=slot.Height&&
                                hardLines.All(line=>LineWidth(graphics,line,font)<=slot.Width);
                            if(WrapLines(graphics,lines[i],current,slot.Width).Length>hardLines.Length&&FitsHardRows(minimum))
                            {
                                float low=minimum.Size,high=size;
                                for(int step=0;step<9&&high-low>.5f;step++)
                                {
                                    float middle=(low+high)/2;using var trial=new Font("Microsoft JhengHei UI",middle,GraphicsUnit.Pixel);
                                    if(FitsHardRows(trial))low=middle;else high=middle;
                                }
                                size=low;
                            }
                        }
                        var next=new Font("Microsoft JhengHei UI",size,GraphicsUnit.Pixel);nextFonts.Add(next);
                        // 監看按實際字形高度排滿截圖，不另扣留白或套用字型預設行距。
                        if(fillMonitoredBox)nextPitches[i]=registeredDialogue?(float)Math.Ceiling(next.GetHeight(graphics)):FillPitch(next,i);
                        AddDrawing(i,next,nextPitches[i]);
                    }
                    // 2026-10-11 Steve Peng：非空選單項目必須同字級；先確認各格容量，再共用可同時容納的最大字級。
                    // 原圖可證的空白已納入容量，圖示、游標和排除孔仍阻止擴充；Dialogue 多段維持獨立字高。
                    if((uniformFonts||region.Kind==RegionKind.Dialogue&&rows==1||!fitManualToBox&&sourceMetrics?.Confidence>=.6f!=true)&&nextFonts.Select(f=>f.Size).Distinct().Count()>1)
                    {
                        // 2026-10-24 Steve Peng：監看空格的零高度種子曾把其他有效格共同壓到 1px。
                        // 只由有來源且有譯文的格子決定共用字級；空格保留 ID，全空時沿用原字級。
                        // 2026-11-03 Steve Peng：欄位保留各自的行槽，同一監看選單由所有有效項目共同限制字級。
                        float commonSize=nextFonts.Where((font,index)=>!capturedMenu||
                            !sourceBounds[index].IsEmpty&&!string.IsNullOrWhiteSpace(lines[index]))
                            .Select(font=>font.Size).DefaultIfEmpty(nextFonts[0].Size).Min();
                        foreach(var font in nextFonts)font.Dispose();nextFonts.Clear();
                        drawTexts.Clear();drawBounds.Clear();drawRows.Clear();overflow.Clear();
                        for(int i=0;i<rows;i++)
                        {
                            var font=new Font("Microsoft JhengHei UI",commonSize,GraphicsUnit.Pixel);nextFonts.Add(font);
                            if(fillMonitoredBox)nextPitches[i]=FillPitch(font,i);
                            AddDrawing(i,font,nextPitches[i]);
                        }
                    }
                    // 2026-10-19 Steve Peng：自動改回依固定原文字區貼回；取消原整塊重排後仍須保留已核准的頭像／游標遮字避讓。
                    // 只在正式字形碰到既有排除孔時重用單框避讓；沒有碰到時沿用原文字區與排版。
                    if(region.AutomaticallyDetected&&layoutPass==0)
                    {
                        var covered=TranslationOverlapsExclusions(client.Size,expansionHoles,drawTexts,drawBounds,nextFonts,drawRows,nextPitches,overflow);
                        if(covered.Count>0)
                        {
                            foreach(int row in covered)slots[row]=paintLimits!=null?new[]{WithoutHoles(sourceBounds[row],expansionHoles)}:
                                new[]{WithoutHoles(sourceBounds[row],expansionHoles)};
                            foreach(var font in nextFonts)font.Dispose();nextFonts.Clear();
                            drawTexts.Clear();drawBounds.Clear();drawRows.Clear();overflow.Clear();
                            continue;
                        }
                    }
                    for(int i=0;i<rows;i++)
                        DiagnosticLog.Write("overlay.layout",new {row=i,font_pixels=nextFonts[i].Size,
                            rendered_visible_height=FontInk(nextFonts[i],lines[i]).Height,shared_menu_font=uniformFonts&&nextFonts.All(f=>f.Size==nextFonts[0].Size),
                            line_pitch=nextPitches[i],
                            source_metrics=sourceMetrics?.Confidence>=.6f,overflow=Enumerable.Range(0,overflow.Count).Any(p=>drawRows[p]==i&&overflow[p]),
                            slots=slots[i].Length,layout_bounds=nextTextBounds[i],actual_slots=slots[i],
                            draw_bounds=drawBounds.Where((b,index)=>drawRows[index]==i).ToArray()});

                    void AddDrawing(int rowIndex,Font font,float pitch)
                    {
                        if(!composite)
                        {
                            bool fits=ParagraphFits(graphics,lines[rowIndex],font,nextTextBounds[rowIndex],pitch);
                            drawTexts.Add(lines[rowIndex]);drawBounds.Add(nextTextBounds[rowIndex]);drawRows.Add(rowIndex);overflow.Add(!fits);
                            return;
                        }
                        bool complete=FlowAtPitch(graphics,lines[rowIndex],font,slots[rowIndex],pitch,out var pieces,distribute:!registeredDialogue,nativeRows:registeredDialogue);
                        // 2026-10-13 Steve Peng：caret 將原框剖成直柱後，容量比例拆字會打亂同段的物理讀序。
                        // 只在繪製時以已選字型及原行距確認完整段落；槽、來源錨點、擦除與字級選擇保持原結果。
                        if(region.Kind==RegionKind.Dialogue&&!string.IsNullOrEmpty(lines[rowIndex]))
                        {
                            var candidates=slots[rowIndex].Where(slot=>slot.Width>0&&slot.Height>0&&
                                slot.Left>=nextTextBounds[rowIndex].Left&&slot.Top>=nextTextBounds[rowIndex].Top)
                                .OrderBy(slot=>slot.Top).ThenBy(slot=>slot.Left).ToArray();
                            var whole=candidates.FirstOrDefault(slot=>ParagraphFits(graphics,lines[rowIndex],font,slot,pitch));
                            if(whole.IsEmpty&&candidates.Length>0)
                            {
                                var topSlots=candidates.Where(slot=>slot.Top==candidates[0].Top).ToArray();
                                int right=topSlots[0].Right;bool contiguous=true;
                                foreach(var slot in topSlots.Skip(1))
                                {if(slot.Left>right){contiguous=false;break;}right=Math.Max(right,slot.Right);}
                                var band=Rectangle.FromLTRB(topSlots[0].Left,topSlots[0].Top,right,topSlots.Min(slot=>slot.Bottom));
                                if(contiguous&&ParagraphFits(graphics,lines[rowIndex],font,band,pitch))whole=band;
                            }
                            if(!whole.IsEmpty){pieces.Clear();pieces.Add((lines[rowIndex],whole));complete=true;}
                        }
                        if(pieces.Count==0&&!string.IsNullOrEmpty(lines[rowIndex]))
                            pieces.Add((lines[rowIndex],Rectangle.Empty));
                        for(int piece=0;piece<pieces.Count;piece++)
                        {
                            drawTexts.Add(pieces[piece].Text);drawBounds.Add(pieces[piece].Bounds);drawRows.Add(rowIndex);
                            overflow.Add(!complete&&piece==pieces.Count-1);
                        }
                    }
                }
                break;
                }
                }
                double layoutMs=dialogueTimer?.Elapsed.TotalMilliseconds??0;
                cancellation.ThrowIfCancellationRequested();
                if(composite)nextImage=Compose(sourceImage,bounds.Size,slots,sourceAreas,expansionHoles,
                    drawTexts,drawBounds,nextFonts,drawRows,nextPitches,overflow,region.Style,sourceSlots,
                    capturedColors:fillMonitoredBox,backgroundTolerance:region.BackgroundTolerance,
                    colorRowCount:fillMonitoredBox&&automaticBlock?automaticRowCount:0, fittedPieces:fittedPieces,
                    columnBackgroundRows:columnBackgroundRows,textShape:textOnlyColumns||rectangularSingleColumn?nextShape:null);
                if(automaticBlock&&rows>1&&nextImage!=null)KeepAutomaticText(nextShape,sourceImage,nextImage,region,sourceAreas,safeAreas,automaticRowCount,expansionHoles);
                // 2026-11-18 Steve Peng：同幀已確認的原字字緣可超出原排版裁圖。
                // 只擴充清除及浮窗有效區，不把新增像素當作譯文容量，也不刷兩欄之間的圖元。
                var imageExtent=client;
                if (nextImage!=null && !sourceEraseEdge.IsEmpty && sourceBounds is { Length: >0 } &&
                    sourceSlots[0].Length>0 && drawRows.Contains(0) &&
                    !overflow.Where((_,index)=>drawRows[index]==0).Any(failed=>failed) &&
                    sourceBounds[0].Left<=sourceEraseEdge.Left && sourceBounds[0].Right>=sourceEraseEdge.Right &&
                    !drawBounds.Any(sourceEraseEdge.IntersectsWith) && !expansionHoles.Any(sourceEraseEdge.IntersectsWith))
                {
                    imageExtent = Rectangle.Union(client,sourceEraseEdge);
                    if (imageExtent!=client)
                    {
                        using var original = nextImage;
                        nextImage=new Bitmap(imageExtent.Width,imageExtent.Height,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        using (var graphics=Graphics.FromImage(nextImage))
                            graphics.DrawImageUnscaled(original,-imageExtent.X,-imageExtent.Y);
                        nextShape.Translate(-imageExtent.X,-imageExtent.Y);
                    }
                    using var stroke=new System.Drawing.Drawing2D.GraphicsPath();
                    stroke.AddRectangles(sourceErase.Ink.Select(point=>
                        new Rectangle(point.X-imageExtent.X,point.Y-imageExtent.Y,1,1)).ToArray());
                    using var erase=new Region(stroke);
                    var colors=new TextPanelMap(sourceImage,region.BackgroundTolerance);
                    var sampling=sourceSlots[0].Aggregate(Rectangle.Union);
                    using var brush=new SolidBrush(colors.Background(sampling));
                    using (var graphics=Graphics.FromImage(nextImage)) graphics.FillRegion(brush,erase);
                    nextShape.Union(erase);
                    if (DiagnosticLog.Current?.Enabled == true)
                        DiagnosticLog.Write("overlay.source_erase_edge",new {region_id=region.Id,source_erase_edge=sourceEraseEdge,
                            image_extent=imageExtent,layout=nextTextBounds[0],source_slots=sourceSlots[0]},diagnosticOperation);
                }
                Rectangle paintExtent=Rectangle.Empty;
                if (retainedMenuLayout)
                {
                    using var graphics=Graphics.FromImage(nextImage);
                    paintExtent=Rectangle.Ceiling(nextShape.GetBounds(graphics));
                }
                if(dialogueTimer!=null)DiagnosticLog.Write("dialogue.render_timing",new {region_id=region.Id,
                    safety_ms=safetyMs,geometry_ms=geometryMs-safetyMs,layout_ms=layoutMs-geometryMs,
                    compose_ms=dialogueTimer.Elapsed.TotalMilliseconds-layoutMs,total_ms=dialogueTimer.Elapsed.TotalMilliseconds});
                double paintDone=dialogueTimer?.Elapsed.TotalMilliseconds??0;
                // 排版可能耗時；監看背景執行緒此時已換頁，不能把先前通過的結果提交到現在的畫面。
                cancellation.ThrowIfCancellationRequested();
                if (acceptCommit?.Invoke()==false) return false;
                var readyRows=drawRows.ToArray();
                var readyText=drawTexts.ToArray();
                var readyBounds=drawBounds.ToArray();
                var readyOverflow=overflow.ToArray();
                int glyphHeight=Enumerable.Range(0,nextFonts.Count).Max(i=>FontInk(nextFonts[i],lines[i]).Height);
                double glyphMetricsMs=(dialogueTimer?.Elapsed.TotalMilliseconds??0)-paintDone;
                var readyShape=nextShape;nextShape=null;
                var readyImage=nextImage;nextImage=null;
                var readyFonts=nextFonts.ToArray();nextFonts.Clear();
                var prepared=new PreparedTranslation((target, currentBounds) =>
                {
                    long commitStart=System.Diagnostics.Stopwatch.GetTimestamp();
                    var sourceBoundsOnScreen=currentBounds??bounds;
                    var paintOnScreen=paintExtent;
                    paintOnScreen.Offset(sourceBoundsOnScreen.Location);
                    // 2026-11-16 Steve Peng：搬動 HWND 會讓舊成品跟著跳一幀。新畫權仍在原窗內時，
                    // 保留同一原生視窗，將當幀圖及剪裁一起換算進原窗。真位移仍走現行定位。
                    bool keepWindow=retainedMenuLayout&&!paintExtent.IsEmpty&&sourceBoundsOnScreen==bounds&&target.Visible&&
                        ReferenceEquals(target.LastNativeFit,priorFit)&&target.Bounds.Contains(paintOnScreen);
                    var imageOffset=keepWindow?new Point(sourceBoundsOnScreen.X-target.Left,sourceBoundsOnScreen.Y-target.Top):Point.Empty;
                    if (!imageOffset.IsEmpty) readyShape.Translate(imageOffset.X,imageOffset.Y);
                    target.composedImageOffset=imageOffset;
                    target.translationFont?.Dispose();target.translationFont=null;
                    foreach(var font in target.rowFonts)font.Dispose();
                    var previousImage=target.composedImage;target.composedImage=readyImage;readyImage=null;previousImage?.Dispose();
                    target.rowFonts=readyFonts;readyFonts=Array.Empty<Font>();target.drawingRows=readyRows;target.drawingLinePitches=nextPitches;
                    if(region.Kind==RegionKind.Dialogue&&rows==1&&target.rowFonts.Length>0)
                    {target.dialogueFontRegionId=region.Id;target.dialogueFontBounds=bounds.Size;target.dialogueFontSize=target.rowFonts.Min(f=>f.Size);}
                    else target.ResetDialogueFont();
                    Region oldShape = target.Region;
                    target.Region = readyShape;
                    readyShape = null;
                    oldShape?.Dispose();
                    target.translatedLines = readyText;
                    target.textBounds = readyBounds;
                    target.overflowingRows = readyOverflow;
                    target.foreground = Color.FromArgb(region.Style.ForegroundArgb);
                    target.HasOverflow = target.overflowingRows.Any(value => value);
                    target.RenderedFontSize = target.rowFonts.Max(f=>f.Size);
                    target.RenderedVisibleGlyphHeight = glyphHeight;
                    if (!keepWindow) target.Bounds=new Rectangle(sourceBoundsOnScreen.X+imageExtent.X,
                        sourceBoundsOnScreen.Y+imageExtent.Y,imageExtent.Width,imageExtent.Height);
                    target.BackColor = Color.FromArgb(region.Style.BackgroundArgb);
                    // 2026-10-08 Steve Peng：原本譯文浮窗畫識別色框；遊戲只顯示譯文，識別色仍留在設定清單。
                    target.IdentificationColor = Color.Empty;
                    target.layoutRegionId=region.Id;target.layoutKind=region.Kind;target.layoutUniformMenuFont=uniformMenuFont;
                    target.layoutFittedPieces=fittedPieces;target.layoutDpi=dpi;target.layoutPadding=nativePadding;
                    target.layoutFittedDomains=fittedDomains;
                    target.layoutSourceLines=suppliedLines.ToArray();target.layoutRowCount=rows;target.layoutSize=bounds.Size;
                    // 2026-10-13 Steve Peng：原文擦除框曾截短已接受字形；刷新排字遮罩沿用已接受安全域，原文框另由 sourceSlots 更新。
                    // 監看選單用相同的有效來源範圍比對重用資格，排版與現有孔仍獨立核對。
                    target.layoutTextAreas=capturedMenu?sourceBounds.Select(area=>area.IsEmpty?RectangleF.Empty:
                        ProfileGeometry.ToRelative(area,client)).ToArray():textAreas?.ToArray();
                    target.layoutSafeAreas=(paintLimits??visibleAreas)?.ToArray();target.layoutHoles=expansionHoles;
                    target.layoutSlots=slots.Select(row=>row.ToArray()).ToArray();
                    // 空白擴充依本次 RGB 證據；下張圖片只重查繪製遮罩，避免覆蓋新圖示並保留文字排版。
                    target.layoutHasExpandedSlots=expandedSlots;
                    target.LastNativeFit = nativeFit == null || currentBounds == null ? nativeFit :
                        nativeFit with { Origin = currentBounds.Value.Location };
                    target.PaintingDegraded=paintingDegraded;
                    target.Invalidate();
                    if(fittedPieces)
                        DiagnosticLog.Write("overlay.render_phases",new { region_id=region.Id,safety_ms=safetyMs,
                            slot_geometry_ms=geometryMs-safetyMs,search_ms=layoutMs-geometryMs,
                            paint_ms=paintDone-layoutMs,font_metrics_ms=glyphMetricsMs,
                            commit_ms=System.Diagnostics.Stopwatch.GetElapsedTime(commitStart).TotalMilliseconds,
                            total_ms=dialogueTimer.Elapsed.TotalMilliseconds,background_prepared=prepare!=null,
                            retained_menu_layout=retainedMenuLayout,retained_window=keepWindow }, diagnosticOperation);
                }, () =>
                {
                    readyShape?.Dispose();readyImage?.Dispose();
                    foreach(var font in readyFonts)font.Dispose();
                });
                if (prepare != null) prepare(prepared);
                else using (prepared) prepared.Commit(previous);
                return true;
            }
            finally
            {
                foreach(var font in nextFonts)font.Dispose();
                nextImage?.Dispose();
                nextShape?.Dispose();
            }
        }

        // 2026-11-17 Steve Peng：數值表的整段回覆原被自然換行，數字會被推到另一個人物前。
        // 本機有實體欄位且回覆每行以全形空白隔開數值時，只畫各行名稱，數值區保留當前原畫面的像素。
        private static IReadOnlyList<TranslationPanel> StatusNamePanels(TranslationRegion region, string reply, Size size)
        {
            if (region.ConfirmedPaintAreas is not { Count: > 2 } areas || string.IsNullOrWhiteSpace(reply)) return null;
            var fields = reply.Replace("\r\n", "\n").Split('\n', StringSplitOptions.TrimEntries)
                .Select(row => row.Split('　', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToArray();
            bool ValueField(string field) => field.Any(char.IsAsciiDigit) &&
                field.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '/' or '%' or '.' or '-' or '+');
            if (fields.Length < 2 || fields.Any(row => row.Length != fields[0].Length || row.Length < 2 ||
                !row[0].Any(c => c is >= '\u3400' and <= '\u9fff') || !row.Skip(1).All(ValueField))) return null;

            var client = new Rectangle(Point.Empty, size);
            var atoms = areas.Where(a => !a.IsEmpty).Select(a => ProfileGeometry.ToScreen(a, client)).ToArray();
            if (atoms.Length == 0) return null;
            var left = atoms.OrderBy(a => a.Left).First();
            var names = atoms.Where(a => a.Left < left.Right && a.Right > left.Left).OrderBy(a => a.Top).ToArray();
            int Center(Rectangle area) => area.Top + area.Height / 2;
            if (names.Length != fields.Length || names.Zip(names.Skip(1),
                (a, b) => Center(a) >= b.Top || Center(b) < a.Bottom).Any(overlap => overlap)) return null;
            var values = atoms.Except(names).ToArray();
            if (values.Any(a => a.Left < names.Max(n => n.Right)) ||
                names.Any(name => values.Count(value => value.Top + value.Height / 2 >= name.Top &&
                    value.Top + value.Height / 2 < name.Bottom) < fields[0].Length - 1)) return null;

            return names.Select((name, index) => new TranslationPanel { Row = 0,
                Text = fields[index][0], Area = ProfileGeometry.ToRelative(name, client) }).ToArray();
        }

        private static string SoftenDialogueBreaks(string value)
        {
            // 單一換行只表示來源的軟折行；空行分隔的段落仍保留。
            var paragraphs=value.Replace("\r\n","\n").Replace('\r','\n').Split("\n\n",StringSplitOptions.None);
            return string.Join("\n\n",paragraphs.Select(paragraph=>paragraph.Replace('\n',' ')));
        }

        private sealed class NativeMeasureDevice : IDeviceContext
        {
            private readonly Graphics owner;
            private readonly IntPtr hdc;
            internal NativeMeasureDevice(Graphics owner) { this.owner=owner;hdc=owner.GetHdc(); }
            public IntPtr GetHdc()=>hdc;
            public void ReleaseHdc() { } // Each MeasureText borrows the same device; Dispose returns it once.
            public void Dispose()=>owner.ReleaseHdc(hdc);
        }

        private static Rectangle NativeBand(Rectangle available,int y,int height,Rectangle[] allowed,Rectangle[] holes)
        {
            Rectangle widest=Rectangle.Empty;
            int bottom=y+height;
            foreach(var item in allowed)
            {
                if(item.Top>y||item.Bottom<bottom)continue;
                int start=Math.Max(item.Left,available.Left), end=Math.Min(item.Right,available.Right);
                foreach(var hole in holes)
                {
                    if(hole.Top>=bottom||hole.Bottom<=y||hole.Right<=start)continue;
                    if(hole.Left>=end)break;
                    if(hole.Left-start>widest.Width)widest=new Rectangle(start,y,hole.Left-start,height);
                    start=Math.Max(start,hole.Right);
                }
                if(end-start>widest.Width)widest=new Rectangle(start,y,end-start,height);
            }
            return widest;
        }

        // 以每欄原裁圖的等高行槽量單行。配對左右列共用垂直中心，選單共用最大可用字級。
        // 不能用完整矩形容納時，由原路徑處理換行及避孔。
        private static bool TryFitMenuRectangles(IDeviceContext device,IReadOnlyList<string> lines,Rectangle[] domains,
            Rectangle[] holes,int columns,System.Threading.CancellationToken cancellation,
            (int Size,int Pitch,List<(string Text,Rectangle Bounds)> Pieces,string Limit)[] choices,out int probes)
        {
            probes=0;
            var members=Enumerable.Range(0,lines.Count).Where(i=>!string.IsNullOrWhiteSpace(lines[i])&&
                domains[i].Width>0&&domains[i].Height>0).ToArray();
            if(members.Length==0||members.Any(i=>lines[i].Contains('\n')||lines[i].Contains('\r')))return false;
            var safe=new Rectangle[lines.Count];
            foreach(int i in members)
            {
                var row=domains[i];
                // 相鄰空槽的原字可能跨過等高列邊界；保留它的畫權保護，再用剩餘矩形量字。
                safe[i]=WithoutHoles(row,holes.Where(row.IntersectsWith).ToArray());
                if(safe[i].IsEmpty)return false;
            }
            var columnStarts=members.GroupBy(i=>i%columns).ToDictionary(group=>group.Key,group=>group.Max(i=>safe[i].Left));
            var rowBounds=new Rectangle[lines.Count];
            foreach(var group in members.GroupBy(i=>i/columns))
            {
                int top=group.Max(i=>safe[i].Top),bottom=group.Min(i=>safe[i].Bottom);
                foreach(int i in group)
                {
                    int left=columnStarts[i%columns];
                    if(left>=safe[i].Right||bottom<=top)return false;
                    rowBounds[i]=Rectangle.FromLTRB(left,top,safe[i].Right,bottom);
                }
            }
            int upper=members.Min(i=>rowBounds[i].Height);
            var measured=new Size[lines.Count];
            bool Fits(int size,out int pitch)
            {
                cancellation.ThrowIfCancellationRequested();
                using var font=new Font("Microsoft JhengHei UI",size,GraphicsUnit.Pixel);
                pitch=TextRenderer.MeasureText(device,"國Ag",font,UnboundedText,NativeLineFlags).Height;
                foreach(int i in members)
                {
                    if(pitch>rowBounds[i].Height)return false;
                    measured[i]=TextRenderer.MeasureText(device,lines[i],font,UnboundedText,NativeLineFlags);
                    if(measured[i].Width>rowBounds[i].Width||measured[i].Height>pitch)return false;
                }
                return true;
            }
            int low=0,high=upper;
            while(low<high)
            {
                int middle=(low+high+1)/2;
                probes++;
                if(Fits(middle,out _))low=middle;else high=middle-1;
            }
            if(low==0)return false;
            for(int size=Math.Min(upper,low+2);size>=low;size--)
            {
                probes++;
                if(!Fits(size,out int pitch))continue;
                foreach(int i in members)
                {
                    var row=rowBounds[i];
                    var slot=new Rectangle(row.Left,row.Top+(row.Height-pitch)/2,measured[i].Width,pitch);
                    choices[i]=(size,pitch,new(){(lines[i],slot)},size==upper?"physical_height":"column_rectangle");
                }
                return true;
            }
            return false;
        }

        // 2026-11-08 Steve Peng：固定列數的舊擬合使正文縮字，並拉大行距。以同一 GDI 像素字型、自然行高
        // 及實際安全行帶排完全文。整數級由大到小搜尋，遇局部孔洞也不以單調假設跳過可能的尺寸。
        // ponytail: 每條行帶取一個連續寬度，不把一行拆成兩欄；空間不足保留原文並明示。
        private static bool TryNativeParagraph(IDeviceContext device,string text,Font font,int pitch,Rectangle available,
            Rectangle[] allowed,Rectangle[] holes,bool keepNumbers,
            out List<(string Text,Rectangle Bounds)> pieces,out string reason)
        {
            pieces=new();
            if(available.Width<=0||pitch<=0||pitch>available.Height){reason="physical_height";return false;}
            int y=available.Top;
            int NextBand(int top)
            {
                int next=available.Bottom;
                foreach(var area in allowed)if(area.Top>top)next=Math.Min(next,area.Top);
                foreach(var hole in holes)if(hole.Bottom>top)next=Math.Min(next,hole.Bottom);
                return next;
            }
            var paragraphs=text.Split("\n\n",StringSplitOptions.None);
            for(int paragraphIndex=0;paragraphIndex<paragraphs.Length;paragraphIndex++)
            {
                if(paragraphIndex>0)y+=pitch;
                string remaining=paragraphs[paragraphIndex].Trim();
                while(remaining.Length>0)
                {
                    Rectangle slot=Rectangle.Empty;
                    while(y+pitch<=available.Bottom&&slot.IsEmpty)
                    {
                        slot=NativeBand(available,y,pitch,allowed,holes);
                        if(slot.IsEmpty)
                        {
                            // With no safe width, only a later authorized top or the end of a blocker can open a band.
                            y=NextBand(y);
                        }
                    }
                    if(slot.IsEmpty){reason="paragraph_height_or_protected_hole";return false;}
                    bool Fits(string value)
                    {
                        Size needed=TextRenderer.MeasureText(device,value,font,UnboundedText,NativeLineFlags);
                        return needed.Width<=slot.Width&&needed.Height<=slot.Height;
                    }
                    if(Fits(remaining))
                    {
                        pieces.Add((remaining,slot));y+=pitch;break;
                    }
                    var starts=StringInfo.ParseCombiningCharacters(remaining);
                    int lo=0,hi=starts.Length-1;
                    while(lo<hi)
                    {
                        int mid=(lo+hi+1)/2;
                        if(Fits(remaining[..starts[mid]]))lo=mid;else hi=mid-1;
                    }
                    if(lo==0)
                    {
                        int next=NextBand(y);
                        if(next+pitch>available.Bottom){reason="width_or_protected_hole";return false;}
                        y=next;continue;
                    }
                    int length=starts[lo];
                    // 2026-11-10 Steve Peng：監看對話原以字元分行，會把連續數字拆成兩個數值。
                    // 從數字開頭換行；整個數字比當前安全行帶還寬時，交回既有字級搜尋。
                    if(keepNumbers&&char.IsDigit(remaining[length-1])&&char.IsDigit(remaining[length]))
                    {
                        while(length>0&&char.IsDigit(remaining[length-1]))length--;
                        if(length==0)
                        {
                            int next=NextBand(y);
                            if(next+pitch>available.Bottom){reason="numeric_token_width_or_protected_hole";return false;}
                            y=next;continue;
                        }
                    }
                    int space=remaining.LastIndexOf(' ',length-1,length);
                    // 2026-11-08 Steve Peng：段內換行轉成空白後，不再迫使 CJK 在該點提前另起一行。
                    // 只有斷點落在英數詞內，才優先用前方的詞界。
                    if(space>0&&char.IsAsciiLetterOrDigit(remaining[length-1])&&char.IsAsciiLetterOrDigit(remaining[length]))length=space+1;
                    pieces.Add((remaining[..length].TrimEnd(),slot));
                    remaining=remaining[length..].TrimStart();
                    y+=pitch;
                }
            }
            reason="fits";
            return pieces.Count>0;
        }

        // 2026-10-07 Steve Peng：逐框扣掉已使用部分，保留來源行高；GDI 細掃描 band 不能當作文字排版槽。
        private static Rectangle[] DisjointSlots(IEnumerable<Rectangle> rectangles)
        {
            var result=new List<Rectangle>();
            foreach(var rectangle in rectangles.Distinct().OrderBy(r=>r.Top).ThenBy(r=>r.Left))
            {
                var pieces=new List<Rectangle>{rectangle};
                foreach(var used in result)
                {
                    var next=new List<Rectangle>();
                    foreach(var part in pieces)
                    {
                        var overlap=Rectangle.Intersect(part,used);
                        if(overlap.Width<=0||overlap.Height<=0){next.Add(part);continue;}
                        // 左右保留完整行高，上下僅取重疊寬度，四塊互不重疊且不增加原安全聯集。
                        next.AddRange(new[]{Rectangle.FromLTRB(part.Left,part.Top,overlap.Left,part.Bottom),
                            Rectangle.FromLTRB(overlap.Right,part.Top,part.Right,part.Bottom),
                            Rectangle.FromLTRB(overlap.Left,part.Top,overlap.Right,overlap.Top),
                            Rectangle.FromLTRB(overlap.Left,overlap.Bottom,overlap.Right,part.Bottom)}.Where(r=>r.Width>0&&r.Height>0));
                    }
                    pieces=next;
                }
                result.AddRange(pieces);
            }
            return result.OrderBy(r=>r.Top).ThenBy(r=>r.Left).ToArray();
        }

        // 2026-10-30 Steve Peng：整段避讓一個小孔曾把所有行一起縮窄，無法使用原內框容量。
        // 功能：以實際字高在原框逐行取安全寬度；量字與繪製共用同一槽，不改來源或原快捷。
        // ponytail: 每行只用一段連續空間，避免把同一行拆成兩欄；不做不規則字形環繞。
        private static Rectangle[] DialogueSlots(Rectangle block, IReadOnlyList<Rectangle> holes, int height, int count)
        {
            if(count<1||height>block.Height/count||block.Width<=0)return Array.Empty<Rectangle>();
            double pitch=count>1?(double)(block.Height-height)/(count-1):0;
            return Enumerable.Range(0,count).Select(row=>
            {
                var band=new Rectangle(block.Left,block.Top+(int)Math.Round(row*pitch),block.Width,height);
                return SafeSlots(band,null,block,holes).Where(slot=>slot.Height==height)
                    .OrderByDescending(slot=>slot.Width).ThenBy(slot=>slot.Left).FirstOrDefault();
            }).Where(slot=>slot.Width>0&&slot.Height>0).ToArray();
        }

        // 2026-10-11 Steve Peng：原先只保留扣孔後最大的矩形，圖示另一側沒有排字位置。
        // 輸入為單一段落／格的原框；輸出僅含該原框內安全遮罩扣孔後的互斥矩形，不跨 row_ID。
        private static Rectangle[] SafeSlots(Rectangle row,IReadOnlyList<RectangleF> visibleAreas,Rectangle client,IReadOnlyList<Rectangle> holes)
        {
            row=Rectangle.Intersect(row,client);
            if(row.Width<=0||row.Height<=0)return Array.Empty<Rectangle>();
            var pieces=visibleAreas==null ? new List<Rectangle>{row} : visibleAreas.Where(area=>!area.IsEmpty)
                .Select(area=>Rectangle.Intersect(row,ProfileGeometry.ToScreen(area,client)))
                .Where(area=>area.Width>0&&area.Height>0).ToList();
            foreach(var hole in holes)
            {
                var remaining=new List<Rectangle>();
                foreach(var part in pieces)
                {
                    var overlap=Rectangle.Intersect(part,hole);
                    if(overlap.Width<=0||overlap.Height<=0){remaining.Add(part);continue;}
                    remaining.AddRange(new[]{Rectangle.FromLTRB(part.Left,part.Top,overlap.Left,part.Bottom),
                        Rectangle.FromLTRB(overlap.Right,part.Top,part.Right,part.Bottom),
                        Rectangle.FromLTRB(overlap.Left,part.Top,overlap.Right,overlap.Top),
                        Rectangle.FromLTRB(overlap.Left,overlap.Bottom,overlap.Right,part.Bottom)}.Where(area=>area.Width>0&&area.Height>0));
                }
                pieces=remaining;
            }
            return DisjointSlots(pieces);
        }

        // 2026-10-13 Steve Peng：原空白擴充同時往左搬起點；只在原錨點右／下借用原圖可證的連續空白。
        // 輸入為目前原圖、同一文字 block／cell 與既有槽；輸出保留 Left／Top，不跨圖示／排除孔。
        // 每列必須有過半且符合面板底色的精確 RGB 眾數；擴充每個像素須與該列 RGB 完全相同，不保存原圖。
        private static Rectangle[] ExpandMenuSlots(Bitmap source,Rectangle cell,Rectangle client,IReadOnlyList<Rectangle> slots,
            IReadOnlyList<Rectangle> blockers,Color panel,int tolerance,bool expandBelowDenseText=false)
        {
            cell=Rectangle.Intersect(cell,client);var expanded=new List<Rectangle>();
            int Pixel(int x,int y)=>source.GetPixel(Math.Min(source.Width-1,(int)((x+.5)*source.Width/client.Width)),
                Math.Min(source.Height-1,(int)((y+.5)*source.Height/client.Height))).ToArgb();
            foreach(var original in slots)
                foreach(var slot in SafeSlots(Rectangle.Intersect(original,cell),null,client,blockers))
                {
                    bool RowColor(int y,out int mode)
                    {
                        var counts=new Dictionary<int,int>();mode=0;int maximum=0;
                        for(int x=cell.Left;x<cell.Right;x++)
                        {
                            if(blockers.Any(hole=>hole.Contains(x,y)))continue;
                            int color=Pixel(x,y);int count=counts.TryGetValue(color,out int found)?found+1:1;counts[color]=count;
                            if(count>maximum){maximum=count;mode=color;}
                        }
                        var background=Color.FromArgb(mode);
                        if(maximum<=cell.Width/2||Math.Max(Math.Abs(background.R-panel.R),Math.Max(Math.Abs(background.G-panel.G),
                            Math.Abs(background.B-panel.B)))>tolerance)return false;
                        return true;
                    }
                    var colors=new int[slot.Height];bool known=true;
                    for(int y=slot.Top;y<slot.Bottom;y++)
                        if(!RowColor(y,out colors[y-slot.Top])){known=false;break;}
                    // 2026-10-14 Steve Peng：密集原文可占列寬過半，原判斷連下方已確認空白也拒絕。
                    // 登錄對話只停止橫向借空白；下方仍逐列確認底色過半、每個像素相同及沒有圖元孔。
                    if(!known&&!expandBelowDenseText){expanded.Add(slot);continue;}
                    bool BlankColumn(int x)
                    {
                        for(int y=slot.Top;y<slot.Bottom;y++)
                            if(blockers.Any(hole=>hole.Contains(x,y))||Pixel(x,y)!=colors[y-slot.Top])return false;
                        return true;
                    }
                    int left=slot.Left,right=slot.Right;
                    while(known&&right<cell.Right&&BlankColumn(right))right++;
                    int bottom=slot.Bottom;
                    while(bottom<cell.Bottom&&RowColor(bottom,out int color)&&Enumerable.Range(left,right-left)
                        .All(x=>!blockers.Any(hole=>hole.Contains(x,bottom))&&Pixel(x,bottom)==color))bottom++;
                    expanded.Add(Rectangle.FromLTRB(left,slot.Top,right,bottom));
                }
            return DisjointSlots(expanded);
        }

        private static bool Fits(Graphics graphics, string text, Font font, Rectangle bounds)
        {
            if (string.IsNullOrEmpty(text)) return true;
            if (bounds.Width <= 0 || bounds.Height <= 0) return false;
            Size required = TextRenderer.MeasureText(graphics, text, font, new Size(bounds.Width, int.MaxValue), TextFlags);
            var ink=FontInk(font,text);
            return required.Width <= bounds.Width && required.Height-(ink.LineHeight-ink.Height) <= bounds.Height;
        }

        private static bool ParagraphFits(Graphics graphics, string text, Font font, Rectangle bounds, float pitch)
        {
            if (pitch <= 0) return Fits(graphics, text, font, bounds);
            if (string.IsNullOrEmpty(text)) return true;
            if (bounds.Width <= 0 || bounds.Height <= 0) return false;
            var lines = WrapLines(graphics, text, font, bounds.Width);
            var ink = FontInk(font, text);
            return (lines.Length - 1) * Math.Max(pitch, ink.Height) + ink.Height <= bounds.Height &&
                lines.All(line => LineWidth(graphics, line, font) <= bounds.Width);
        }

        private static int LineWidth(Graphics graphics, string text, Font font)
            => TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;

        // 同一段落只在自己的框內換行。保留原換行，行距與字形可見高度分開，不按安全小框搬移文字。
        private static string[] WrapLines(Graphics graphics, string text, Font font, int width)
        {
            var lines = new List<string>();
            foreach (var paragraph in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string remaining = paragraph;
                if (remaining.Length == 0) { lines.Add(string.Empty); continue; }
                while (remaining.Length > 0)
                {
                    if (LineWidth(graphics, remaining, font) <= width) { lines.Add(remaining); break; }
                    var starts = StringInfo.ParseCombiningCharacters(remaining); int low = 0, high = starts.Length;
                    while (low < high)
                    {
                        int middle = (low + high + 1) / 2;
                        int end = middle == starts.Length ? remaining.Length : starts[middle];
                        if (LineWidth(graphics, remaining.Substring(0, end), font) <= width) low = middle; else high = middle - 1;
                    }
                    if (low == 0) { lines.Add(remaining); break; }
                    int length = low == starts.Length ? remaining.Length : starts[low];
                    int space = remaining.LastIndexOf(' ', length - 1, length);
                    if (space > 0) length = space + 1;
                    lines.Add(remaining.Substring(0, length)); remaining = remaining.Substring(length);
                }
            }
            return lines.ToArray();
        }

        // 每段譯文按原子安全槽依讀序流排，不重複全文、不把段落拆成新 row_ID。
        private static bool Flow(Graphics graphics,string text,Font font,IReadOnlyList<Rectangle> slots,out List<(string Text,Rectangle Bounds)> pieces)
            => FlowAtPitch(graphics,text,font,slots,0,out pieces,false);

        // 2026-10-11 Steve Peng：原先短句全部停在圖示左側；完成圖依自身安全槽容量分配繪製片段。
        // 完整字串仍保留在同一 row_ID；切點使用字元群界線，可信字高和行距分別保留。
        private static bool FlowAtPitch(Graphics graphics,string text,Font font,IReadOnlyList<Rectangle> slots,float pitch,
            out List<(string Text,Rectangle Bounds)> pieces,bool distribute=true,bool nativeRows=false)
        {
            pieces=new();int offset=0;
            var available=slots.Where(slot=>slot.Width>0&&slot.Height>0).ToArray();
            // 2026-10-31 Steve Peng：原生等行高對話槽每槽只能容納一行；原先每個字串前綴重畫字形，冷回貼耗時數秒。
            // 僅此已建立原生行高的分支直接量單行寬度；正式繪字仍量實際字形，其他入口保持原全文量字。
            int nativeHeight=nativeRows?(int)Math.Ceiling(font.GetHeight(graphics)):0;
            var ink=nativeRows?(Top:0,Height:nativeHeight,LineHeight:nativeHeight):FontInk(font,text);
            bool Fits(string value,Rectangle slot)=>nativeRows?slot.Height>=nativeHeight&&LineWidth(graphics,value,font)<=slot.Width:
                ParagraphFits(graphics,value,font,slot,pitch);
            float step=Math.Max(pitch>0?pitch:ink.LineHeight,ink.Height);
            var weights=available.Select(slot=>slot.Height<ink.Height?0d:
                (double)slot.Width*(1+Math.Floor((slot.Height-ink.Height)/step))).ToArray();
            for(int index=0;index<available.Length;index++)
            {
                var slot=available[index];
                string remaining=text.Substring(offset);if(remaining.Length==0)break;
                // 2026-10-14 Steve Peng：原容量分配會把可放全文的選單／對話拆成左右字塊。
                // 先保留當前槽可容納的完整字串；確實放不下時才沿用跨槽，字型與圖元孔不變。
                if(Fits(remaining,slot))
                {pieces.Add((remaining,slot));offset=text.Length;break;}
                var starts=StringInfo.ParseCombiningCharacters(remaining);int low=0,high=starts.Length;
                while(low<high)
                {
                    int mid=(low+high+1)/2,end=mid==starts.Length?remaining.Length:starts[mid];
                    if(Fits(remaining.Substring(0,end),slot))low=mid;else high=mid-1;
                }
                double later=weights.Skip(index+1).Sum();
                if(distribute&&low>0&&starts.Length>1&&later>0)
                {
                    int desired=Math.Max(1,(int)Math.Ceiling(starts.Length*weights[index]/(weights[index]+later)));
                    low=Math.Min(low,Math.Min(desired,starts.Length-1));
                }
                int length=low==starts.Length?remaining.Length:starts[low];
                if(length>0){pieces.Add((remaining.Substring(0,length),slot));offset+=length;}
            }
            // 分配容量不夠時再以讀序容納全文；不因片段分配而降低原本可容納的字級。
            if(offset!=text.Length&&distribute)return FlowAtPitch(graphics,text,font,slots,pitch,out pieces,false,nativeRows);
            return offset==text.Length;
        }

        private static float FontForGlyph(float height,string text)
        {
            float low=1,high=Math.Min(512,Math.Max(96,height*1.8f+8));
            for(int i=0;i<10&&high-low>.5f;i++)
            {
                float mid=(low+high)/2;using var font=new Font("Microsoft JhengHei UI",mid,GraphicsUnit.Pixel);
                if(FontInk(font,text).Height<=height)low=mid;else high=mid;
            }
            return low;
        }

        private static (int Top,int Height,int LineHeight) FontInk(Font font,string text)
        {
            string sample=(text??"").Replace("\r","").Replace("\n","").Trim();
            if(sample.Length==0)sample="國譯";
            var elements=new HashSet<string>();var enumerator=StringInfo.GetTextElementEnumerator(sample);
            while(enumerator.MoveNext())elements.Add(enumerator.GetTextElement());
            sample=string.Concat(elements.Order(StringComparer.Ordinal));
            // 2026-10-11 Steve Peng：原先量測字級捨入到 0.5px，實際繪字仍用原值，首列上緣可能被錯誤校正後裁掉。
            // 快取及量測均使用實際 Font.Size，256 筆上限及本機 Bitmap／Font 的呼叫內釋放不變。
            float size=font.Size;
            var key=(size,sample);
            lock(fontInkCache)
                if(fontInkCache.TryGetValue(key,out var cached))return cached;
            using var probeFont=new Font(font.FontFamily,size,GraphicsUnit.Pixel);
            int edge=Math.Max(128,(int)Math.Ceiling(size*3));using var image=new Bitmap(edge,Math.Max(128,(int)Math.Ceiling(size*2)),System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            int lineHeight;
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.White);lineHeight=0;
                // 全文各不同字形畫在同一原點取得可見上下界；不以開頭英文字或標點代表後面的中日文字。
                foreach(var element in elements)
                {
                    TextRenderer.DrawText(g,element,probeFont,new Rectangle(0,0,image.Width,image.Height),Color.Black,TextFlags);
                    lineHeight=Math.Max(lineHeight,TextRenderer.MeasureText(g,element,probeFont,new Size(edge,int.MaxValue),TextFlags).Height);
                }
            }
            int top=image.Height,bottom=0;
            var bits=image.LockBits(new Rectangle(Point.Empty,image.Size),System.Drawing.Imaging.ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var scan=new byte[image.Width*3];
            try {for(int y=0;y<image.Height;y++)
            {
                Marshal.Copy(bits.Scan0+y*bits.Stride,scan,0,scan.Length);
                for(int x=0;x<image.Width;x++)if(scan[x*3+2]<128){top=Math.Min(top,y);bottom=Math.Max(bottom,y+1);break;}
            }}finally{image.UnlockBits(bits);}
            var result=(top==image.Height?0:top,Math.Max(1,bottom-top),lineHeight);
            // 只在讀寫量測快取時加鎖；監看工作者畫字不能阻塞快捷浮窗。
            lock(fontInkCache)
            {
                if(fontInkCache.Count>=256)fontInkCache.Clear();
                fontInkCache[key]=result;
            }
            return result;
        }

        // 2026-10-18 Steve Peng：確認正式排版的字形是否碰到既有排除孔，回傳受影響的欄索引；不分類頭像或游標。
        // 輸入共用正式繪字資料；暫存透明 Bitmap 只活在本次呼叫，沒有交集時不配置影像，不保存跨畫面像素。
        private static HashSet<int> TranslationOverlapsExclusions(Size size,IReadOnlyList<Rectangle> holes,
            IReadOnlyList<string> texts,IReadOnlyList<Rectangle> bounds,IReadOnlyList<Font> fonts,
            IReadOnlyList<int> rows,IReadOnlyList<float> pitches,IReadOnlyList<bool> overflow)
        {
            var covered=new HashSet<int>();var client=new Rectangle(Point.Empty,size);
            var candidates=holes.Select(hole=>Rectangle.Intersect(hole,client))
                .Where(hole=>hole.Width>0&&hole.Height>0&&bounds.Any(bound=>bound.IntersectsWith(hole))).ToArray();
            if(candidates.Length==0)return covered;
            using var ink=new Bitmap(size.Width,size.Height,System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var graphics=Graphics.FromImage(ink);
            for(int row=0;row<fonts.Count;row++)
            {
                var parts=Enumerable.Range(0,texts.Count).Where(index=>rows[index]==row).ToArray();
                graphics.Clear(Color.Transparent);
                PaintTranslation(graphics,parts.Select(index=>texts[index]).ToArray(),parts.Select(index=>bounds[index]).ToArray(),
                    fonts,parts.Select(index=>rows[index]).ToArray(),pitches,parts.Select(index=>overflow[index]).ToArray(),Color.White);
                foreach(var hole in candidates)
                {
                    for(int y=hole.Top;y<hole.Bottom&&!covered.Contains(row);y++)
                        for(int x=hole.Left;x<hole.Right;x++)if(ink.GetPixel(x,y).A>0){covered.Add(row);break;}
                    if(covered.Contains(row))break;
                }
            }
            return covered;
        }

        private static Rectangle WithoutHoles(Rectangle bounds, IReadOnlyList<Rectangle> holes)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return Rectangle.Empty;
            foreach (Rectangle hole in holes)
            {
                Rectangle overlap = Rectangle.Intersect(bounds, hole);
                if (overlap.IsEmpty) continue;
                // ponytail: 逐洞保留面積最大的單一矩形；需要不規則排字時再改成分段排版。
                bounds = new[]
                {
                    Rectangle.FromLTRB(bounds.Left, bounds.Top, overlap.Left, bounds.Bottom),
                    Rectangle.FromLTRB(overlap.Right, bounds.Top, bounds.Right, bounds.Bottom),
                    Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, overlap.Top),
                    Rectangle.FromLTRB(bounds.Left, overlap.Bottom, bounds.Right, bounds.Bottom)
                }.OrderByDescending(candidate => (long)candidate.Width * candidate.Height).First();
            }
            return bounds.Width > 0 && bounds.Height > 0 ? bounds : Rectangle.Empty;
        }

        // 2026-10-11 Steve Peng：原先浮窗分開填背景及畫字，無法在同一次顯示保留穿插圖示。
        // 輸入原圖在此呼叫內借用；先填文字背景、畫譯文，再還原安全文字槽外的原圖，輸出獨立完成圖。
        // 完成圖由浮窗接手並在替換／Dispose 時釋放；呼叫端仍負責原圖的生命週期。
        private static Bitmap Compose(Bitmap source,Size size,IReadOnlyList<Rectangle[]> slots,
            IReadOnlyList<RectangleF> visibleAreas,IReadOnlyList<Rectangle> holes,IReadOnlyList<string> texts,
            IReadOnlyList<Rectangle> bounds,IReadOnlyList<Font> fonts,IReadOnlyList<int> rows,
            IReadOnlyList<float> pitches,IReadOnlyList<bool> overflow,OverlayStyle style,IReadOnlyList<Rectangle[]> sourceSlots=null,
            bool capturedColors=false,int backgroundTolerance=36,int colorRowCount=0,bool fittedPieces=false,
            IReadOnlyList<Rectangle> columnBackgroundRows=null,Region textShape=null)
        {
            var image=new Bitmap(size.Width,size.Height,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                using var graphics=Graphics.FromImage(image);
                var client=new Rectangle(Point.Empty,size);
                DrawSource(graphics,source,client);
                using var mask=new Region();mask.MakeEmpty();
                var usedRows=rows.Where((row,index)=>!overflow[index]&&
                    (sourceSlots==null||row<sourceSlots.Count&&sourceSlots[row].Length>0))
                    .Where(row=>!Enumerable.Range(0,rows.Count).Any(index=>rows[index]==row&&overflow[index])).ToHashSet();
                // 2026-10-23 Steve Peng：同一登錄區含不同面板時，共用樣式仍會把另一底色貼上來。
                // 只在監看合成採各原文槽的當次 RGB；快捷翻譯 fitManualToBox 不啟用此分支。
                var colors = capturedColors ? new TextPanelMap(source,backgroundTolerance) : null;
                var rowColors = new Dictionary<int,(Color Background,Color Foreground)>();
                var colorClient=new Rectangle(Point.Empty,source.Size);
                var colorHoles=colors==null?Array.Empty<Rectangle>():holes.Select(hole=>Rectangle.Intersect(hole,client))
                    .Where(hole=>hole.Width>0&&hole.Height>0).Select(hole=>
                        ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(hole,client),colorClient)).ToArray();
                foreach(int row in usedRows)
                {
                    var parts=(sourceSlots?.ElementAtOrDefault(row)??slots?.ElementAtOrDefault(row)??
                        bounds.Where((bound,index)=>rows[index]==row).ToArray()).Where(box=>box.Width>0&&box.Height>0).ToArray();
                    var scope=parts.DefaultIfEmpty(client).Aggregate(Rectangle.Union);
                    var colorParts=colors==null?Array.Empty<Rectangle>():parts.Select(part=>
                        ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(part,client),colorClient)).ToArray();
                    // 2026-10-29 Steve Peng：原取色外接框會包含圖元及槽間空白，使譯文字色隨圖元變動。
                    // 監看只從當次來源槽且不在已確認孔的像素取前景色；無可信前景時沿用樣式色，快捷不啟用。
                    var palette=colors?.Colors(ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(scope,client),colorClient),
                        includeInk:(x,y)=>colorParts.Any(part=>part.Contains(x,y))&&!colorHoles.Any(hole=>hole.Contains(x,y)));
                    rowColors[row]=(palette?.Background??Color.FromArgb(style.BackgroundArgb),
                        palette?.Foreground.IsEmpty==false?palette.Value.Foreground:Color.FromArgb(style.ForegroundArgb));
                }
                // 2026-10-26 Steve Peng：原row為整欄／整段，一組色會把金錢列綠字改成白字。
                // 只在監看已知N列、原圖每槽有對應文字且譯文未多折行時逐列取當次RGB；不改槽、字級或排版。
                // 同列仍只取一種色；無對應及快捷沿原群組顏色。原圖／Feature僅在此呼叫借用，不保存新狀態。
                var physicalColors=new Dictionary<int,(Color Background,Color Foreground)[]>();
                if(colors!=null&&colorRowCount>1)foreach(int row in usedRows)
                {
                    var pieces=Enumerable.Range(0,texts.Count).Where(i=>rows[i]==row).ToArray();
                    if(pieces.Length!=1||pitches[row]<=0||visibleAreas==null||row>=visibleAreas.Count)continue;
                    int index=pieces[0];var hard=texts[index].Replace("\r\n","\n").Replace('\r','\n').Split('\n');
                    if(hard.Length!=colorRowCount||!WrapLines(graphics,texts[index],fonts[row],bounds[index].Width).SequenceEqual(hard))continue;
                    var scope=ProfileGeometry.ToScreen(visibleAreas[row],new Rectangle(Point.Empty,source.Size));
                    if(scope.IsEmpty||!new Rectangle(Point.Empty,source.Size).Contains(scope))continue;
                    using var sample=source.Clone(scope,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    var sampleRegion=new TranslationRegion{PanelColorArgb=colors.Background(scope).ToArgb(),BackgroundTolerance=backgroundTolerance,
                        MatchedGraphics=holes.Select(h=>ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(h,client),new Rectangle(Point.Empty,source.Size)))
                            // 2026-10-26 Steve Peng：孔恰貼文字邊界時交集可為零寬但IsEmpty=false；只有正面積才需映回取色裁圖。
                            .Select(h=>Rectangle.Intersect(h,scope)).Where(h=>h.Width>0&&h.Height>0).Select(h=>ProfileGeometry.ToRelative(h,scope)).ToArray()};
                    var feature=RegionChangeDetector.Analyze(sample,sampleRegion,monitored:true);
                    if(feature.Width!=sample.Width||feature.Height!=sample.Height)continue;
                    var sourceRows=SceneRegionDetector.TextRows(feature);
                    Rectangle Band(int line)=>Rectangle.FromLTRB(0,(int)Math.Round((double)line*sample.Height/colorRowCount),sample.Width,
                        (int)Math.Round((double)(line+1)*sample.Height/colorRowCount));
                    if(!Enumerable.Range(0,colorRowCount).All(line=>sourceRows.Count(b=>Band(line).Contains(b.Left+b.Width/2,b.Top+b.Height/2))==
                        (string.IsNullOrWhiteSpace(hard[line])?0:1)))continue;
                    var palette=new TextPanelMap(sample,backgroundTolerance);
                    var values=Enumerable.Range(0,colorRowCount).Select(line=>palette.Colors(Band(line),feature)).ToArray();
                    if(values.Where((value,line)=>!string.IsNullOrWhiteSpace(hard[line])).Any(value=>value.Foreground.IsEmpty))continue;
                    physicalColors[row]=values;
                }
                if(slots!=null)
                {
                    for(int row=0;row<slots.Count;row++)
                        if(usedRows.Contains(row))foreach(var slot in slots[row])mask.Union(Rectangle.Intersect(slot,client));
                }
                else if(visibleAreas!=null)
                    foreach(var area in visibleAreas.Where(area=>!area.IsEmpty))mask.Union(Rectangle.Intersect(ProfileGeometry.ToScreen(area,client),client));
                else foreach(var bound in bounds)mask.Union(Rectangle.Intersect(bound,client));
                foreach(var hole in holes)mask.Exclude(hole);
                // 原文完整範圍獨立擦除；不足容量的整個 row 保留原圖，全文仍留在主視窗資料。
                using var erase=new Region();erase.MakeEmpty();
                bool fillColumn = columnBackgroundRows!=null && (textShape!=null || usedRows.Count==columnBackgroundRows.Count);
                if(fillColumn)
                    foreach(int row in usedRows)
                    {
                        erase.Union(columnBackgroundRows[row]);
                        if(textShape!=null && sourceSlots!=null)
                            foreach(var slot in sourceSlots[row])erase.Union(slot);
                    }
                else if(sourceSlots==null)erase.Union(mask);
                else for(int row=0;row<sourceSlots.Count;row++)if(usedRows.Contains(row))
                    foreach(var slot in sourceSlots[row])erase.Union(Rectangle.Intersect(slot,client));
                foreach(var hole in holes)erase.Exclude(hole);
                var state=graphics.Save();
                try
                {
                    graphics.SetClip(erase,System.Drawing.Drawing2D.CombineMode.Intersect);
                    if(colors==null)
                    {
                        using var background=new SolidBrush(Color.FromArgb(style.BackgroundArgb));
                        graphics.FillRectangle(background,client);
                    }
                    else foreach(int row in usedRows)
                    {
                        if(fillColumn)
                        {
                            using var brush=new SolidBrush(rowColors[row].Background);
                            graphics.FillRectangle(brush,columnBackgroundRows[row]);
                            if(textShape!=null&&sourceSlots!=null)
                                foreach(var slot in sourceSlots[row])graphics.FillRectangle(brush,slot);
                            continue;
                        }
                        var rowSlots=sourceSlots?.ElementAtOrDefault(row)??slots?.ElementAtOrDefault(row)??
                            bounds.Where((bound,index)=>rows[index]==row).ToArray();
                        if(physicalColors.TryGetValue(row,out var palette))
                            for(int line=0;line<palette.Length;line++)
                            {
                                using var background=new SolidBrush(palette[line].Background);
                                var area=visibleAreas[row];
                                var band=ProfileGeometry.ToScreen(new RectangleF(area.Left,area.Top+area.Height*line/palette.Length,area.Width,area.Height/palette.Length),client);
                                foreach(var slot in rowSlots)graphics.FillRectangle(background,Rectangle.Intersect(slot,band));
                            }
                        else
                        {
                            using var background=new SolidBrush(rowColors[row].Background);
                            foreach(var slot in rowSlots)graphics.FillRectangle(background,slot);
                        }
                    }
                }
                finally{graphics.Restore(state);}
                state=graphics.Save();
                try
                {
                    graphics.SetClip(mask,System.Drawing.Drawing2D.CombineMode.Intersect);
                    var accepted=Enumerable.Range(0,texts.Count).Where(index=>usedRows.Contains(rows[index])).ToArray();
                    foreach(var group in accepted.GroupBy(index=>colors==null?-1:rows[index]))
                    {
                        if(fittedPieces)
                        {
                            var color=group.Key<0?Color.FromArgb(style.ForegroundArgb):rowColors[group.Key].Foreground;
                            foreach(int index in group)
                                TextRenderer.DrawText(graphics,texts[index],fonts[rows[index]],bounds[index],color,NativeLineFlags);
                            continue;
                        }
                        if(physicalColors.TryGetValue(group.Key,out var palette))
                        {
                            int index=group.Single();PaintParagraph(graphics,texts[index],fonts[group.Key],bounds[index],pitches[group.Key],
                                rowColors[group.Key].Foreground,palette.Select(value=>value.Foreground).ToArray());
                            continue;
                        }
                        PaintTranslation(graphics,group.Select(index=>texts[index]).ToArray(),group.Select(index=>bounds[index]).ToArray(),
                            fonts,group.Select(index=>rows[index]).ToArray(),pitches,group.Select(index=>overflow[index]).ToArray(),
                            group.Key<0?Color.FromArgb(style.ForegroundArgb):rowColors[group.Key].Foreground);
                    }
                }
                finally{graphics.Restore(state);}
                using var original=new Region(client);original.Exclude(mask);original.Exclude(erase);
                state=graphics.Save();
                try
                {
                    graphics.SetClip(original,System.Drawing.Drawing2D.CombineMode.Intersect);
                    DrawSource(graphics,source,client);
                }
                finally{graphics.Restore(state);}
                if(textShape!=null)
                {
                    erase.Union(mask);
                    textShape.Intersect(erase);
                }
                return image;
            }
            catch{image.Dispose();throw;}
        }

        // 2026-10-17 Steve Peng：整欄套用第五列的左界會碰到上方游標；只按已回傳的列／欄取完整文字矩形。
        // 重用既有原字定位，原字與譯字的矩形聯集完整覆蓋；不逐像素挖洞，不猜選單種類或游標。
        private static void KeepAutomaticText(Region shape,Bitmap source,Bitmap rendered,TranslationRegion region,
            IReadOnlyList<RectangleF> columns,IReadOnlyList<RectangleF> safeAreas,int rowCount,IReadOnlyList<Rectangle> holes)
        {
            var client=new Rectangle(Point.Empty,source.Size);
            var cells=Enumerable.Range(0,rowCount).SelectMany(row=>columns.Select(column=>
                new RectangleF(column.Left,(float)row/rowCount,column.Width,1f/rowCount))).ToArray();
            var excluded=holes.Select(hole=>Rectangle.Intersect(hole,client)).Where(hole=>hole.Width>0&&hole.Height>0)
                .Select(hole=>ProfileGeometry.ToRelative(hole,client)).ToArray();
            var original=TextRegionMap.SourceTextAreas(source,region,safeAreas,cells,excluded);
            var translated=TextRegionMap.SourceTextAreas(rendered,region,cells,cells,excluded);
            using var coverage=new Region();coverage.MakeEmpty();
            for(int i=0;i<cells.Length;i++)
            {
                var box=original[i].IsEmpty?translated[i]:translated[i].IsEmpty?original[i]:RectangleF.Union(original[i],translated[i]);
                if(!box.IsEmpty)coverage.Union(Rectangle.Intersect(Rectangle.Inflate(ProfileGeometry.ToScreen(
                    new RectangleF(box.Left,cells[i].Top,box.Width,cells[i].Height),client),2,0),client));
            }
            shape.Intersect(coverage);
        }

        private static void DrawSource(Graphics graphics,Bitmap source,Rectangle bounds)
        {
            if(source.Size==bounds.Size){graphics.DrawImageUnscaled(source,bounds.Location);return;}
            var state=graphics.Save();
            try
            {
                graphics.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode=System.Drawing.Drawing2D.PixelOffsetMode.Half;
                graphics.DrawImage(source,bounds,new Rectangle(Point.Empty,source.Size),GraphicsUnit.Pixel);
            }
            finally{graphics.Restore(state);}
        }

        private static void PaintTranslation(Graphics graphics,IReadOnlyList<string> texts,IReadOnlyList<Rectangle> bounds,
            IReadOnlyList<Font> fonts,IReadOnlyList<int> rows,IReadOnlyList<float> pitches,
            IReadOnlyList<bool> overflow,Color color)
        {
            for(int i=0;i<texts.Count;i++)
            {
                var bound=bounds[i];var font=fonts[rows[i]];float pitch=pitches[rows[i]];
                if(bound.Width<=0||bound.Height<=0)continue;
                if(!overflow[i]){PaintParagraph(graphics,texts[i],font,bound,pitch,color);continue;}
                Size notice=TextRenderer.MeasureText(graphics,OverflowNotice,font,new Size(bound.Width,int.MaxValue),TextFlags);
                int noticeHeight=Math.Min(bound.Height,notice.Height);
                var body=new Rectangle(bound.X,bound.Y,bound.Width,Math.Max(0,bound.Height-noticeHeight));
                if(body.Height>0)PaintParagraph(graphics,texts[i],font,body,pitch,color);
                PaintSlot(graphics,OverflowNotice,font,new Rectangle(bound.X,bound.Bottom-noticeHeight,bound.Width,noticeHeight),color);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var paintState=e.Graphics.Save();
            try
            {
            if(Region!=null)e.Graphics.SetClip(Region,System.Drawing.Drawing2D.CombineMode.Intersect);
            base.OnPaint(e);
            if (activityVisible)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var ring = new Pen(Color.FromArgb(85, 255, 255, 255), 2);
                using var arc = new Pen(Color.White, 2);
                e.Graphics.DrawEllipse(ring, 4, 4, 16, 16);
                e.Graphics.DrawArc(arc, 4, 4, 16, 16, activityAngle, 100);
            }
            if(composedImage!=null)e.Graphics.DrawImageUnscaled(composedImage,composedImageOffset);
            else
            {
            if (translationFont == null && rowFonts.Length == 0) return;
            for (int i = 0; i < translatedLines.Length; i++)
            {
                Rectangle bounds = textBounds[i];
                Font font=rowFonts.Length==0?translationFont:rowFonts[drawingRows[i]];
                float pitch=rowFonts.Length==0?0:drawingLinePitches[drawingRows[i]];
                if (bounds.Width <= 0 || bounds.Height <= 0) continue;
                if (!overflowingRows[i])
                {
                    DrawParagraph(e.Graphics,translatedLines[i],font,bounds,pitch);
                    continue;
                }
                Size notice = TextRenderer.MeasureText(e.Graphics, OverflowNotice, font,
                    new Size(bounds.Width, int.MaxValue), TextFlags);
                int noticeHeight = Math.Min(bounds.Height, notice.Height);
                var body = new Rectangle(bounds.X, bounds.Y, bounds.Width, Math.Max(0, bounds.Height - noticeHeight));
                if (body.Height > 0)
                    DrawParagraph(e.Graphics,translatedLines[i],font,body,pitch);
                var footer = new Rectangle(bounds.X, bounds.Bottom - noticeHeight, bounds.Width, noticeHeight);
                DrawSlotText(e.Graphics,OverflowNotice,font,footer);
            }
            }
            if (!IdentificationColor.IsEmpty)
            {
                using var pen = new Pen(IdentificationColor, 2);
                e.Graphics.DrawRectangle(pen, 1, 1, Math.Max(0, ClientSize.Width - 3), Math.Max(0, ClientSize.Height - 3));
            }
            }
            finally{e.Graphics.Restore(paintState);}
        }

        private void DrawSlotText(Graphics graphics,string text,Font font,Rectangle bounds)
            => PaintSlot(graphics,text,font,bounds,foreground);

        private static void PaintSlot(Graphics graphics,string text,Font font,Rectangle bounds,Color color)
        {
            var state=graphics.Save();
            try
            {
                graphics.SetClip(bounds,System.Drawing.Drawing2D.CombineMode.Intersect);
                var ink=FontInk(font,text);
                var draw=new Rectangle(bounds.X,bounds.Y-ink.Top,bounds.Width,bounds.Height+ink.Top+Math.Max(0,ink.LineHeight-ink.Height));
                TextRenderer.DrawText(graphics,text,font,draw,color,TextFlags);
            }
            finally{graphics.Restore(state);}
        }

        private void DrawParagraph(Graphics graphics, string text, Font font, Rectangle bounds, float pitch)
            => PaintParagraph(graphics,text,font,bounds,pitch,foreground);

        private static void PaintParagraph(Graphics graphics,string text,Font font,Rectangle bounds,float pitch,Color color,IReadOnlyList<Color> lineColors=null)
        {
            if (pitch <= 0) { PaintSlot(graphics, text, font, bounds,color); return; }
            float step = Math.Max(pitch, FontInk(font, text).Height);
            var lines = WrapLines(graphics, text, font, bounds.Width);
            var state = graphics.Save();
            try
            {
                graphics.SetClip(bounds, System.Drawing.Drawing2D.CombineMode.Intersect);
                for (int i = 0; i < lines.Length; i++)
                {
                    int top = bounds.Top + (int)Math.Round(i * step);
                    if (top >= bounds.Bottom) break;
                    PaintSlot(graphics, lines[i], font, new Rectangle(bounds.Left, top, bounds.Width, bounds.Bottom - top),lineColors?[i]??color);
                }
            }
            finally { graphics.Restore(state); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                activityTimer.Dispose();
                composedImage?.Dispose();composedImage=null;
                translationFont?.Dispose();
                translationFont = null;
                foreach(var font in rowFonts)font.Dispose();rowFonts=Array.Empty<Font>();
                Region shape = Region;
                Region = null;
                shape?.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // 2026-10-03 Steve Peng：Form.TopMost 在建立 Handle 時會主動啟用窗口。
                // 直接使用 WS_EX_TOPMOST；後續排序只用帶 SWP_NOACTIVATE 的 SetWindowPos。
                cp.ExStyle |= 0x8 | 0x20 | 0x80000 | 0x08000000 | 0x80;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                throw new PlatformNotSupportedException("自動覆蓋需要 Windows 10 2004 或更新版本");
            if (!WindowCaptureSource.SetLayeredWindowAttributes(Handle, 0, 255, 2) ||
                !WindowCaptureSource.SetWindowDisplayAffinity(Handle, 0) ||
                !WindowCaptureSource.GetWindowDisplayAffinity(Handle, out uint value) || value != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "無法設定可錄影的譯文浮窗");
            RecordingVisible = true;
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            RecordingVisible = false;
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84) { m.Result = new IntPtr(-1); return; }
            if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; }
            base.WndProc(ref m);
        }
    }
}
