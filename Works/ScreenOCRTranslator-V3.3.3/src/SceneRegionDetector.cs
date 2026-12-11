using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace ScreenOCRTranslator
{
    // 2026-10-04 Steve Peng：原本只監看手動登錄區；從整個遊戲畫面找出有四邊的面板及文字列。
    // 輸入為遊戲 HWND 的乾淨原圖；輸出相對外框、文字內緣與列槽，不修改輸入、不送 API。
    // ponytail: 使用不透明矩形面板及筆畫排列；透明背景、旋轉文字仍可改用既有手動區域。
    internal static class SceneRegionDetector
    {
        // 2026-10-08 Steve Peng：原本單次偵測最多 16 區；提高到 32，單次 API 的 ID 上限仍由排程分批。
        internal const int MaximumDetectedRegions = 32;
        internal static List<TranslationRegion> Detect(Bitmap frame, Action<Rectangle, string> probe = null, bool geometryOnly = false)
        {
            using var sample = RegionChangeDetector.CreatePanelSample(frame, smooth: true, maxWidth: 640, maxHeight: 480);
            int width = sample.Width, height = sample.Height;
            var bits = sample.LockBits(new Rectangle(Point.Empty, sample.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            var raw = new byte[bits.Stride * height];
            try { Marshal.Copy(bits.Scan0, raw, 0, raw.Length); }
            finally { sample.UnlockBits(bits); }
            var histogram = new Dictionary<int, (int count, long red, long green, long blue)>();
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                int at = y * bits.Stride + x * 3;
                int key = (raw[at + 2] / 48) * 36 + (raw[at + 1] / 48) * 6 + raw[at] / 48;
                histogram.TryGetValue(key, out var bin);
                histogram[key] = (bin.count + 1, bin.red + raw[at + 2], bin.green + raw[at + 1], bin.blue + raw[at]);
            }
            var palette = histogram.Values.OrderByDescending(b => b.count).Take(12)
                .Select(b => Color.FromArgb((int)(b.red / b.count), (int)(b.green / b.count), (int)(b.blue / b.count))).ToArray();
            var found = new List<TranslationRegion>();
            // 2026-11-29 Steve Peng：每個掃描位置曾建立捕捉外框的物件。
            // 依原順序以相同幾何分數核對重複候選，只省略逐像素物件配置。
            var canvas = new Rectangle(Point.Empty,frame.Size);
            bool HasSimilarRegion(Rectangle bounds)
            {
                foreach(var region in found)
                    if(SimilarBounds(ProfileGeometry.ToScreen(region.Bounds,canvas),bounds)) return true;
                return false;
            }
            var seen = new bool[width * height];
            var pending = new int[seen.Length];
            foreach (var color in palette)
            {
                // 2026-11-28 Steve Peng：先逐列標記不符色盤的像素，避免每次擴展都將索引轉回座標查色。
                // 保留原色差範圍、走訪順序及同幀四邊檢查。
                int redMin = color.R - 32, greenMin = color.G - 32, blueMin = color.B - 32;
                for (int y = 0, pixel = 0; y < height; y++)
                    for (int x = 0, at = y * bits.Stride; x < width; x++, at += 3)
                        seen[pixel++] = (uint)(raw[at + 2] - redMin) > 64 ||
                            (uint)(raw[at + 1] - greenMin) > 64 || (uint)(raw[at] - blueMin) > 64;
                bool Background(int x, int y)
                {
                    int at = y * bits.Stride + x * 3;
                    return Math.Max(Math.Abs(raw[at + 2] - color.R), Math.Max(Math.Abs(raw[at + 1] - color.G), Math.Abs(raw[at] - color.B))) <= 32;
                }
                for (int first = 0; first < seen.Length; first++)
                {
                    if (seen[first]) continue;
                    seen[first] = true;
                    int head = 0, tail = 1, left = width, top = height, right = 0, bottom = 0;
                    pending[0] = first;
                    while (head < tail)
                    {
                        int at = pending[head++], x = at % width, y = at / width;
                        left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y);
                        void Visit(int n)
                        {
                            if (seen[n]) return;
                            seen[n] = true;
                            pending[tail++] = n;
                        }
                        if (x > 0) Visit(at - 1); if (x + 1 < width) Visit(at + 1);
                        if (y > 0) Visit(at - width); if (y + 1 < height) Visit(at + width);
                    }
                    var inner = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
                    if (inner.Width < 28 || inner.Height < 14 ||
                        inner.Width >= width * .98 && inner.Height >= height * .8) continue;
                    // 2026-10-05 Steve Peng：原本小卡片圖示及細長條紋也會自動登錄。
                    // 以遊戲畫面比例限制自動候選，不使用桌面座標；640x480 參考約為 64x29、2458 平方像素。
                    // 這是錄影與既有選單的初始篩選值，小提示仍可手動新增，不影響手動區域及已存紀錄。
                    if (inner.Width < width * .10 || inner.Height < height * .06 ||
                        (double)inner.Width * inner.Height < (double)width * height * .008)
                    { probe?.Invoke(inner, "too_small"); continue; }
                    if (tail < inner.Width * inner.Height * .55)
                    {
                        // 2026-10-24 Steve Peng：標題打斷上框時，底色會接到框外，原面積比例會漏掉面板。
                        // 手動外框定位另以稀疏框線的四個 L 角提出候選；仍由已存樣本驗證四角，連線不能補缺角。
                        if (geometryOnly && found.Count < MaximumDetectedRegions)
                        {
                            var bounds = Rectangle.FromLTRB((int)Math.Floor((double)left * frame.Width / width),
                                (int)Math.Floor((double)top * frame.Height / height),
                                (int)Math.Ceiling((double)(right + 1) * frame.Width / width),
                                (int)Math.Ceiling((double)(bottom + 1) * frame.Height / height));
                            // RGB 子像素與掃描線會把同一白框拆成數種色帶；四角改看合併方向邊緣，不要求四角同一 palette 色。
                            using var cornerCrop = frame.Clone(bounds, PixelFormat.Format24bppRgb);
                            if (RegionBorderDetector.TryGetCornerBounds(cornerCrop,
                                new TranslationRegion { TextBounds = new RectangleF(0, 0, 1, 1) }, out _) &&
                                !HasSimilarRegion(bounds))
                                found.Add(new TranslationRegion { AutomaticallyDetected = true, Name = "外框四角 " + (found.Count + 1),
                                    Bounds = ProfileGeometry.ToRelative(bounds, new Rectangle(Point.Empty, frame.Size)),
                                    PanelColorArgb = color.ToArgb(), BackgroundTolerance = 48 });
                        }
                        continue;
                    }
                    // 確認四邊而不是把接觸的頭像、雲層或整片地形當成面板。
                    double SideScore(bool vertical, int coordinate, int start, int end)
                    {
                        int hit = 0;
                        for (int p = start; p < end; p++) if (Background(vertical ? coordinate : p, vertical ? p : coordinate)) hit++;
                        return end > start ? (double)hit / (end - start) : 0;
                    }
                    int SidePosition(bool vertical,int at,int direction,int start,int end)
                    {
                        for(int n=0;n<=Math.Min(8,(vertical?inner.Width:inner.Height)/5);n++)
                            if(SideScore(vertical,at+direction*n,start,end)>=.7)return at+direction*n;
                        return -1;
                    }
                    int l=SidePosition(true,left+1,1,top+2,bottom-1),r=SidePosition(true,right-1,-1,top+2,bottom-1);
                    int t=SidePosition(false,top+1,1,left+2,right-1),b=SidePosition(false,bottom-1,-1,left+2,right-1);
                    if(l<0||r<0||t<0||b<0){probe?.Invoke(inner,"four sides");continue;}
                    left=l-1;right=r+1;top=t-1;bottom=b+1;
                    inner=Rectangle.FromLTRB(left,top,right+1,bottom+1);
                    // 外側需有不同顏色形成四條框線；只有內部平坦且沒有完整外框的背景不登錄。
                    bool Border(bool vertical, int coordinate, int start, int end, int direction)
                    {
                        int hit = 0;
                        for (int p = start; p < end; p++)
                        {
                            bool edge = false;
                            for (int n = 1; n <= 5; n++)
                            {
                                int x = vertical ? coordinate + direction * n : p, y = vertical ? p : coordinate + direction * n;
                                if (x >= 0 && y >= 0 && x < width && y < height && !Background(x, y)) edge = true;
                            }
                            if (edge) hit++;
                        }
                        return hit >= (end - start) * .75;
                    }
                    if (!Border(true, left, top + 2, bottom - 1, -1) || !Border(true, right, top + 2, bottom - 1, 1) ||
                        !Border(false, top, left + 2, right - 1, -1) || !Border(false, bottom, left + 2, right - 1, 1))
                    { probe?.Invoke(inner,"border"); continue; }
                    double sx = (double)frame.Width / width, sy = (double)frame.Height / height;
                    var text = Rectangle.FromLTRB((int)Math.Ceiling((left + 2) * sx), (int)Math.Ceiling((top + 2) * sy),
                        (int)Math.Floor((right - 1) * sx), (int)Math.Floor((bottom - 1) * sy));
                    var outer = Rectangle.FromLTRB(Math.Max(0, (int)Math.Floor((left - 7) * sx)), Math.Max(0, (int)Math.Floor((top - 7) * sy)),
                        Math.Min(frame.Width, (int)Math.Ceiling((right + 8) * sx)), Math.Min(frame.Height, (int)Math.Ceiling((bottom + 8) * sy)));
                    if (found.Count>=MaximumDetectedRegions || text.Width < 12 || text.Height < 8 || HasSimilarRegion(outer)) continue;
                    var region = new TranslationRegion { AutomaticallyDetected = true, Name = "自動文字 " + (found.Count + 1),
                        Bounds = ProfileGeometry.ToRelative(outer, new Rectangle(Point.Empty, frame.Size)),
                        TextBounds = ProfileGeometry.ToRelative(text, outer), PanelColorArgb = color.ToArgb(), BackgroundTolerance = 48,
                        Style = new OverlayStyle { BackgroundArgb = color.ToArgb(), ForegroundArgb = color.GetBrightness() > .5 ? Color.Black.ToArgb() : Color.White.ToArgb() } };
                    using var frameCrop = frame.Clone(outer, PixelFormat.Format24bppRgb);
                    region.BorderTemplate = RegionBorderDetector.Sample(frameCrop);
                    if(geometryOnly){found.Add(region);continue;}
                    using var crop = frame.Clone(text, PixelFormat.Format24bppRgb);
                    // 2026-10-05 Steve Peng：自動候選共用文字群的少字檢查；單字及特殊排列留給手動框選。
                    var feature = TextRegionMap.Analyze(crop, region);
                    var rows = TextRows(feature);
                    if (!geometryOnly && (!feature.HasText || rows.Count == 0)) { probe?.Invoke(inner, "insufficient_text_structure"); continue; }
                    if (!geometryOnly && !HasTextStructure(feature)) { probe?.Invoke(inner, "insufficient_text_structure"); continue; }
                    // 2026-10-17 Steve Peng：自動外框不再依寬高比或箭頭猜種類及切列；整塊交由 LLM 回傳排列。
                    found.Add(region);
                }
            }
            if (geometryOnly) AddCornerCandidates(raw, bits.Stride, width, height, frame.Size, found);
            // 完整小框覆在大框內時，大框文字裁切已含另一個面板，不能送成同一段對話。
            // 僅採用目前可獨立擷取的框；不推測被遮住的文字內容。
            // 2026-10-24 Steve Peng：幾何候選可能是同一框線的內外色帶；保留各層給手動樣本比對，避免細色帶刪掉實框。
            return (geometryOnly ? found : found.Where(r=>!found.Any(other=>other!=r && r.Bounds.Width*r.Bounds.Height>other.Bounds.Width*other.Bounds.Height &&
                RectangleF.Intersect(r.Bounds,other.Bounds).Width>other.Bounds.Width*.5f &&
                RectangleF.Intersect(r.Bounds,other.Bounds).Height>other.Bounds.Height*.5f)))
                .OrderBy(r => r.Bounds.Y).ThenBy(r => r.Bounds.X).ToList();
        }

        // 2026-10-24 Steve Peng：原候選需同色框線連通，四個角各自完整但中間斷線時仍會漏框。
        // 輸入沿用640x480取樣；由四個方向 L 角組矩形候選，不要求邊線連接，最後仍由手動樣本精驗。
        private static void AddCornerCandidates(byte[] rgb, int stride, int width, int height, Size sourceSize,
            List<TranslationRegion> found)
        {
            if (found.Count >= MaximumDetectedRegions) return;
            var edges = new byte[width * height];
            int Difference(int a, int b) => Math.Max(Math.Abs(rgb[a] - rgb[b]),
                Math.Max(Math.Abs(rgb[a + 1] - rgb[b + 1]), Math.Abs(rgb[a + 2] - rgb[b + 2])));
            for (int y = 1; y < height; y++) for (int x = 1; x < width; x++)
            {
                int at = y * stride + x * 3, index = y * width + x;
                if (Difference(at, at - 3) >= 32) edges[index] |= 1;
                if (Difference(at, at - stride) >= 32) edges[index] |= 2;
            }
            bool Corner(int x, int y, int dx, int dy)
            {
                int missingHorizontal = 0, missingVertical = 0;
                for (int n = 0; n < 8; n++)
                {
                    int px = x + dx * n, py = y + dy * n;
                    if (px < 1 || py < 1 || px >= width || py >= height) return false;
                    bool h = false, v = false;
                    for (int d = -1; d <= 1; d++)
                    {
                        if (y + d >= 1 && y + d < height) h |= (edges[(y + d) * width + px] & 2) != 0;
                        if (x + d >= 1 && x + d < width) v |= (edges[py * width + x + d] & 1) != 0;
                    }
                    // 八個取樣至少需要六個支持。第三個缺點成立後即可否決。
                    if (!h && ++missingHorizontal > 2) return false;
                    if (!v && ++missingVertical > 2) return false;
                }
                return true;
            }
            var maps = Enumerable.Range(0, 4).Select(_ => new bool[width * height]).ToArray();
            var topLeft = new List<Point>();
            var topRight = Enumerable.Range(0, height).Select(_ => new List<Point>()).ToArray();
            var bottomLeft = Enumerable.Range(0, width).Select(_ => new List<Point>()).ToArray();
            for (int y = 1; y < height; y++) for (int x = 1; x < width; x++)
                for (int orientation = 0; orientation < 4; orientation++)
                {
                    if (!Corner(x, y, orientation % 2 == 0 ? 1 : -1, orientation < 2 ? 1 : -1)) continue;
                    var map = maps[orientation];
                    bool nearby = false;
                    for (int yy = Math.Max(1, y - 2); yy <= y && !nearby; yy++)
                        for (int xx = Math.Max(1, x - 2); xx <= Math.Min(width - 1, x + 2); xx++)
                            nearby |= map[yy * width + xx];
                    if (nearby) continue;
                    map[y * width + x] = true;
                    var point = new Point(x, y);
                    if (orientation == 0) topLeft.Add(point);
                    else if (orientation == 1) topRight[y].Add(point);
                    else if (orientation == 2) bottomLeft[x].Add(point);
                }
            int minWidth = Math.Max(28, width / 10), minHeight = Math.Max(14, (int)Math.Ceiling(height * .06));
            var viewport = new Rectangle(Point.Empty, sourceSize);
            foreach (var tl in topLeft)
                for (int yy = Math.Max(1, tl.Y - 3); yy <= Math.Min(height - 1, tl.Y + 3); yy++)
                    foreach (var tr in topRight[yy])
                    {
                        if (tr.X - tl.X < minWidth) continue;
                        for (int xx = Math.Max(1, tl.X - 3); xx <= Math.Min(width - 1, tl.X + 3); xx++)
                            foreach (var bl in bottomLeft[xx])
                            {
                                if (bl.Y - tl.Y < minHeight || (double)(tr.X - tl.X) * (bl.Y - tl.Y) < width * height * .008) continue;
                                bool br = false;
                                for (int by = Math.Max(1, bl.Y - 3); by <= Math.Min(height - 1, bl.Y + 3) && !br; by++)
                                    for (int bx = Math.Max(1, tr.X - 3); bx <= Math.Min(width - 1, tr.X + 3); bx++)
                                        br |= maps[3][by * width + bx];
                                if (!br) continue;
                                var bounds = Rectangle.FromLTRB((int)Math.Floor((double)tl.X * sourceSize.Width / width),
                                    (int)Math.Floor((double)Math.Min(tl.Y, tr.Y) * sourceSize.Height / height),
                                    (int)Math.Ceiling((double)(tr.X + 1) * sourceSize.Width / width),
                                    (int)Math.Ceiling((double)(bl.Y + 1) * sourceSize.Height / height));
                                if (found.Any(region => SimilarBounds(ProfileGeometry.ToScreen(region.Bounds, viewport), bounds))) continue;
                                found.Add(new TranslationRegion { AutomaticallyDetected = true, Name = "外框四角 " + (found.Count + 1),
                                    Bounds = ProfileGeometry.ToRelative(bounds, viewport) });
                                if (found.Count >= MaximumDetectedRegions) return;
                            }
                    }
        }

        // 2026-10-06 Steve Peng：模型只提供文字位置；外框仍從原圖取得。
        // 沒有模型文字時直接返回空，不以舊 contour 補回假陽性；短字及直排不套用少字規則。
        internal static List<TranslationRegion> FromDetections(Bitmap frame, IReadOnlyList<DetectedText> detections,double mergeDistanceCharacters=2)
            => BuildDetectedRegions(frame, detections, null,mergeDistanceCharacters:mergeDistanceCharacters);

        internal static List<TranslationRegion> FromTrackedDetections(Bitmap frame, IReadOnlyList<DetectedText> detections,
            IReadOnlyList<TranslationRegion> tracked, Action<Rectangle, string> probe = null, IReadOnlyList<Rectangle> excluded = null,
            double mergeDistanceCharacters=2,int regionPolicyVersion=0,double? automaticExcludeScore=null)
            => BuildDetectedRegions(frame, detections, tracked, probe, excluded,mergeDistanceCharacters,regionPolicyVersion,automaticExcludeScore);

        private static List<TranslationRegion> BuildDetectedRegions(Bitmap frame, IReadOnlyList<DetectedText> detections,
            IReadOnlyList<TranslationRegion> tracked, Action<Rectangle, string> probe = null, IReadOnlyList<Rectangle> excluded = null,
            double mergeDistanceCharacters=2,int regionPolicyVersion=0,double? automaticExcludeScore=null)
        {
            if(!double.IsFinite(mergeDistanceCharacters)||mergeDistanceCharacters<0||mergeDistanceCharacters>20)throw new ArgumentOutOfRangeException(nameof(mergeDistanceCharacters));
            // 2026-12-01 Steve Peng：只在既有診斷啟用時細分慢速分組；不改輸入、門檻或分群。
            var stageCosts=DiagnosticLog.Current?.Enabled==true?new Dictionary<string,double>():null;
            long groupStarted=stageCosts==null?0:Stopwatch.GetTimestamp(),phaseStarted=groupStarted;
            void Phase(string name)
            { if(stageCosts==null)return;stageCosts[name]=Stopwatch.GetElapsedTime(phaseStarted).TotalMilliseconds;phaseStarted=Stopwatch.GetTimestamp(); }
            Action<string,double> measurePanel=stageCosts==null?null:(name,ms)=>
            {string key="panel."+name;stageCosts[key]=stageCosts.GetValueOrDefault(key)+ms;};
            int panelQueries=0,panelCacheHits=0;
            void Profile(string outcome)
            {if(stageCosts!=null)DiagnosticLog.Write("analysis.group_profile",new{
                frame_size=frame.Size,detections=detections.Count,outcome,panelQueries,panelCacheHits,
                elapsed_ms=Stopwatch.GetElapsedTime(groupStarted).TotalMilliseconds,costs=stageCosts,
                timing_note="panel.excluded_rule includes its scan substeps; panel times overlap the outer phases"});}
            var client = new Rectangle(Point.Empty, frame.Size);
            foreach (var rejected in detections.Where(d => !float.IsFinite(d.Score) || d.Score < d.MinimumScore))
                probe?.Invoke(rejected.Bounds, "detector_score");
            // 2026-10-13 Steve Peng：原本只留下擴張框，逐框面積無法回到 NN 原尺度。
            // 本輪保留 Raw 與原有分組 Geometry 的對應；只持有矩形，不新增影像副本或跨畫面狀態。
            var sources = detections.Where(d => float.IsFinite(d.Score) && d.Score >= d.MinimumScore)
                .Select(d => (Raw: d.Bounds, Geometry: Rectangle.Intersect(Rectangle.Inflate(d.Bounds, 3, 3), client)))
                .Where(source => source.Raw.Width > 0 && source.Raw.Height > 0 && source.Geometry.Width > 0 && source.Geometry.Height > 0).ToList();
            var boxes = sources.Select(source => source.Geometry).ToList();
            // 2026-10-21 Steve Peng：原自動群組會另掃純色面板並辨識外框；現在候選只來自當前文字模型框。
            // 手動設定的外框樣本由 RegionBorderDetector 定位，不參與自動文字候選或分群。
            // 2026-10-09 Steve Peng：先合併同列再驗證，尾字／標點的短框不能單獨被否決。
            // 大型地形框不能借另一列的小零件通過；原子安全框仍保留，不增加字數或面積門檻。
            var panels = new TextPanelMap(frame);
            // 2026-11-29 Steve Peng：分組與相鄰檢查會重查同幀的面板。僅重用相同取樣範圍及相同原字範圍的結果。
            var inspectedPanels = new Dictionary<(Rectangle First, Rectangle Second, Rectangle Source), bool>();
            var dialogueBottomClips = new Dictionary<Rectangle, (Rectangle Lead, Rectangle Panel)>();
            // 2026-10-26 Steve Peng：距離可調仍須先尊重原圖實體框帶；補證不套用手動內域或快捷。
            bool SamePanel(Rectangle a,Rectangle b)
            {
                if(stageCosts!=null)panelQueries++;
                var bodies=sources.Where(s=>a.Contains(s.Geometry)||b.Contains(s.Geometry)).Select(s=>s.Raw).ToArray();
                var body=bodies.Length==0?Rectangle.Union(a,b):bodies.Aggregate(Rectangle.Union);
                // 2026-12-01 Steve Peng：同幀反向查詢的底色／框線條件相同，原快取仍重掃相同面板。
                // 只正規化既有快取鍵；不改呼叫參數、正文域、像素容差或失敗後補驗。
                var panelKey = (a.Left,a.Top,a.Width,a.Height).CompareTo((b.Left,b.Top,b.Width,b.Height)) <= 0
                    ? (a,b,body) : (b,a,body);
                if (!inspectedPanels.TryGetValue(panelKey,out bool samePanel))
                    inspectedPanels[panelKey] = samePanel = panels.SamePanel(a,b,body,measured:measurePanel) && !panels.HasExtendedRuleBetween(a,b);
                else if(stageCosts!=null)panelCacheHits++;
                if (samePanel) return true;

                // 2026-11-23 Steve Peng：短末行的原框跨過同面板底緣時，外框會被當成列間分隔。
                // 按當幀面板內側與原筆畫重新核對。只有證實相鄰列共用面板後才合併並縮限畫權。
                var upper = a.Top <= b.Top ? a : b;
                var lower = a.Top <= b.Top ? b : a;
                if (Math.Abs(upper.Left - lower.Left) > upper.Height / 2 ||
                    Math.Min(upper.Height, lower.Height) < Math.Max(upper.Height, lower.Height) * .75)
                    return false;
                var upperRaw = sources.FirstOrDefault(row => row.Geometry == upper).Raw;
                var lowerRaw = sources.FirstOrDefault(row => row.Geometry == lower).Raw;
                if (upperRaw.IsEmpty || lowerRaw.IsEmpty || !detections.Any(d => d.Bounds == lowerRaw && d.Score >= .97f)) return false;

                bool ordinaryTail = lower.Top >= upper.Bottom - 2 && lower.Top - upper.Bottom <= upper.Height / 2 &&
                    upper.Width >= upper.Height * 6 && lower.Width <= upper.Width * .6;
                // 2026-11-25 Steve Peng：偵測框留邊重疊時，框外取色可能讀到面板下方。
                // 只用當幀內框證明原末行仍在同一面板，保留分隔線檢查及原畫權裁切。
                bool overlappingTail = lower.Top < upper.Bottom - 2 && lowerRaw.Top > upperRaw.Top &&
                    lowerRaw.Top + lowerRaw.Height / 2 >= upperRaw.Bottom &&
                    upperRaw.Width >= upperRaw.Height * 6 && lowerRaw.Width <= upperRaw.Width - upperRaw.Height &&
                    detections.Any(d => d.Bounds == upperRaw && d.Score >= .97f);
                if (!ordinaryTail && !overlappingTail) return false;

                var panel = FlatFieldPanel(panels, upper, client);
                var contained = Rectangle.Intersect(lower, panel);
                if (!panel.Contains(upper) || lower.Bottom <= panel.Bottom ||
                    (overlappingTail ? !panel.Contains(lowerRaw) : lowerRaw.Bottom <= panel.Bottom) ||
                    contained.Left != lower.Left || contained.Width != lower.Width || contained.Top != lower.Top ||
                    contained.Height < lower.Height * .8)
                    return false;

                Rectangle? sampleBounds = overlappingTail ? panel : null;
                if (!panels.SamePanel(upper, contained, body, sampleBounds: sampleBounds) ||
                    panels.HasExtendedRuleBetween(upper, contained))
                    return false;

                int lowerTop = overlappingTail ? Math.Max(lower.Top, upperRaw.Bottom) : lower.Top;
                var lowerInterior = Rectangle.FromLTRB(panel.Left, lowerTop, panel.Right, panel.Bottom);
                var ink = ReadPanelInk(frame, panels, lowerInterior, contained, excluded, sampleBounds: sampleBounds);
                if (!ink.HasLetters || ink.Pointer || ink.LeadingGraphic ||
                    ink.Body.Width < ink.GlyphHeight * 2 || excluded?.Any(ink.Body.IntersectsWith) == true)
                    return false;
                dialogueBottomClips[lowerRaw] = (upperRaw, panel);
                return true;
            }
            var rowsBeforeFilter=MergeTextLines(boxes, canMerge: SamePanel);
            Phase("prepare_and_row_merge");
            bool Neighbours(Rectangle a,Rectangle b)=>Math.Min(a.Height,b.Height)>=Math.Max(a.Height,b.Height)*.67 &&
                (Math.Abs(a.Left-b.Left)<Math.Max(a.Height,b.Height)*1.5 ||
                    Math.Min(a.Right,b.Right)-Math.Max(a.Left,b.Left)>=Math.Min(a.Width,b.Width)*.6) &&
                Math.Max(a.Top,b.Top)-Math.Min(a.Bottom,b.Bottom)<Math.Max(a.Height,b.Height)*1.5 && SamePanel(a,b);
            // 2026-10-09 Steve Peng：同句小寫短詞可比主行矮；沿用字形配對的 .6 高度比例與既有行距。
            // 只借同列或同欄相鄰的實際文字支持，不以模型分數替代原圖筆畫證據。
            bool SameLine(Rectangle a,Rectangle b)=>Math.Min(a.Height,b.Height)>=Math.Max(a.Height,b.Height)*.6 &&
                Math.Min(a.Bottom,b.Bottom)-Math.Max(a.Top,b.Top)>=Math.Min(a.Height,b.Height)*.6 &&
                Math.Max(a.Left,b.Left)-Math.Min(a.Right,b.Right)>=0 &&
                Math.Max(a.Left,b.Left)-Math.Min(a.Right,b.Right)<=Math.Max(a.Height,b.Height)*1.5 && SamePanel(a,b);
            bool TextNeighbours(Rectangle a,Rectangle b)=>Neighbours(a,b)||SameLine(a,b);
            var positiveRows=new List<Rectangle>();
            var diagonalRows = new HashSet<Rectangle>();
            var recovered = new Dictionary<Rectangle, (Rectangle Original, Rectangle Geometry, Rectangle Text)>();
            bool recoverGraphicEdges = tracked != null && regionPolicyVersion >= 1;
            var supportedRows=rowsBeforeFilter.Distinct().Where(box =>
            {
                using var crop=frame.Clone(box,PixelFormat.Format24bppRgb);
                // 2026-10-09 Steve Peng：單一角點可能是字形或 CRT 色點，造成同一文字忽有忽無。
                // 使用既有底色取樣及平滑判斷；圖元洞來自本遊戲當次命中，不使用通用箭頭。
                var evidence=RegionChangeDetector.Analyze(crop,new TranslationRegion {
                    PanelColorArgb=Form1.SampleProfilePanelColor(crop).ToArgb(),
                    MatchedGraphics=excluded?.Select(b=>Rectangle.Intersect(b,box)).Where(b=>b.Width>0&&b.Height>0)
                        .Select(b=>ProfileGeometry.ToRelative(b,box)).ToArray() });
                var support=new RegionChangeDetector.Feature {Width=evidence.Width,Height=evidence.Height,
                    Pixels=evidence.Pixels,HasText=evidence.HasText,TextAreas=new[]{new RectangleF(0,0,1,1)}};
                bool reject=evidence.HasText && !TextRegionMap.SelectAutomatic(support, requireRowSupport: true).HasText;
                if (reject && recoverGraphicEdges && sources.Count(source => box.Contains(source.Geometry)) == 1 &&
                    sources.Any(source => source.Geometry == box))
                {
                    var original = sources.First(source => source.Geometry == box).Raw;
                    if (detections.Any(d => d.Bounds == original && d.Score >= .97f) &&
                        RecoverTextBesideEdgeGraphic(evidence) is int trim)
                    {
                        // 2026-11-18 Steve Peng：圖元與像素字同框，原行整條丟失。只取圖元外獨立驗過的正文。
                        var clean = Rectangle.FromLTRB(box.Left + trim, box.Top, box.Right, box.Bottom);
                        var cut = Rectangle.Intersect(original, clean);
                        recovered.Add(box, (original, clean, cut));
                        positiveRows.Add(clean);
                        probe?.Invoke(cut, "detector_row_text_recovered_beside_graphic");
                        return true;
                    }
                }
                if (reject && recoverGraphicEdges &&
                    sources.Any(source => source.Geometry == box &&
                        detections.Any(d => d.Bounds == source.Raw && d.Score >= .97f)) &&
                    TextRegionMap.SelectAutomatic(support, requireRowSupport: true, diagonal: true).HasText)
                    diagonalRows.Add(box);
                if(evidence.HasText&&!reject)positiveRows.Add(box);
                return !reject;
            }).ToArray();
            // 2026-11-23 Steve Peng：斜接筆畫被四向連通拆散。只有同面板兩列都通過原對角筆畫檢查才保留候選，
            // 一個圖元或孤立短框不能借分數取得回貼權，後續仍要驗證當幀游標及列槽。
            bool HasDiagonalNeighbour(Rectangle row)
            {
                if (!diagonalRows.Contains(row)) return false;
                var peer = diagonalRows.FirstOrDefault(other => other != row &&
                    Math.Min(row.Bottom, other.Bottom) - Math.Max(row.Top, other.Top) <= Math.Min(row.Height, other.Height) / 5 &&
                    Neighbours(row, other));
                if (!peer.IsEmpty)
                {
                    var panel = FlatFieldPanel(panels, row, client);
                    if (panel.Contains(row) && panel.Contains(peer))
                    {
                        probe?.Invoke(row, "detector_row_paired_diagonal_text");
                        return true;
                    }
                }

                // 2026-11-29 Steve Peng：原來用偵測框的外擴留邊判定列帶相交，小字會一起被排除。
                // 只有兩個原框未重疊、當幀同一實體面板與完整留白行都成立，才保留候選。
                var raw = sources.FirstOrDefault(source => source.Geometry == row).Raw;
                if (raw.IsEmpty) return false;
                foreach (var neighbour in diagonalRows)
                {
                    if (neighbour == row) continue;
                    var peerRaw = sources.FirstOrDefault(source => source.Geometry == neighbour).Raw;
                    if (peerRaw.IsEmpty) continue;
                    var first = raw.Top < peerRaw.Top ? raw : peerRaw;
                    var second = raw.Top < peerRaw.Top ? peerRaw : raw;
                    if (first.Bottom > second.Top || !Neighbours(row, neighbour)) continue;
                    int y = (first.Bottom + second.Top) / 2;
                    var physicalPanel = FlatFieldPanel(panels, first, client, y);
                    var body = Rectangle.Union(first, second);
                    // 2026-11-29 Steve Peng：模糊留邊補證只適用於當前實體面板內的兩個原框。
                    // 其他來源框仍由原分組處理，避免把密集商店或數值面板重新組成兩列。
                    if (!physicalPanel.Contains(body) ||
                        sources.Any(source => source.Raw != first && source.Raw != second &&
                            physicalPanel.Contains(source.Raw))) continue;
                    var color = panels.Background(second, physicalPanel);
                    if (color.IsEmpty || !Enumerable.Range(body.Left, body.Width).All(x => panels.Pixel(x, y) == color))
                        continue;
                    probe?.Invoke(row, "detector_row_paired_diagonal_with_original_gap");
                    return true;
                }
                return false;
            }
            // 連筆字與短詞可借相鄰已驗證行；未知底色不能作支持來源。
            var contextRows=rowsBeforeFilter.Where(row=>!supportedRows.Contains(row)&&
                (positiveRows.Any(support=>TextNeighbours(row,support)) || HasDiagonalNeighbour(row))).ToArray();
            // 完整行旁較短的同段尾行可借用段落支持；大型地形不能借短文字通過。
            var keptRows=rowsBeforeFilter.Where(row=>supportedRows.Contains(row)||contextRows.Contains(row)||
                supportedRows.Any(support=>row.Width<support.Width&&Neighbours(row,support))).ToArray();
            var rejectedRows = rowsBeforeFilter.Except(keptRows).ToArray();
            var associatedRows = new HashSet<Rectangle>();
            boxes.RemoveAll(box=>!keptRows.Any(row=>row.Contains(box)));
            var rejectedSources=sources.Where(source=>!boxes.Contains(source.Geometry)).ToArray();
            sources.RemoveAll(source => !boxes.Contains(source.Geometry));
            Phase("row_support");
            if (boxes.Count == 0)
            {
                foreach (var row in rejectedRows) probe?.Invoke(row, "detector_row_without_text_structure");
                Profile("no_supported_rows");
                return new List<TranslationRegion>();
            }
            for (int i = 0; i < sources.Count; i++)
                if (recovered.TryGetValue(sources[i].Geometry, out var proof)) sources[i] = (proof.Text, proof.Geometry);
            var recoveries = recovered.Values.ToDictionary(value => value.Text);
            Rectangle ModelBounds(Rectangle raw) => recoveries.TryGetValue(raw, out var proof) ? proof.Original : raw;
            if(regionPolicyVersion>=1)RestoreSupportedFragments(frame,sources,rejectedSources,panels,excluded);
            // 2026-10-15 Steve Peng：自動選單原被分類後排除，且面板／對齊規則會拆開相鄰文字。
            // 從原始 NN 框內量測原文字高；兩軸邊緣距離各在兩字元內即連接，橋接框合併所有相鄰群。
            // 每群只建立一個截圖／回覆區域，原子框仍限制擦除；手動區域的種類及分列不在此修改。
            var characterSizes = sources.Select(source => source.Raw).Distinct().ToDictionary(box => box, box => MeasureCharacterSize(frame, box));
            Phase("fragments_and_character_size");
            bool Nearby(Rectangle a, Rectangle b)
            {
                int character = Math.Min(characterSizes[a], characterSizes[b]);
                int horizontal = Math.Max(0, Math.Max(a.Left, b.Left) - Math.Min(a.Right, b.Right));
                int vertical = Math.Max(0, Math.Max(a.Top, b.Top) - Math.Min(a.Bottom, b.Bottom));
                // 2026-10-26 Steve Peng：面板檢查曾退回Raw框，將其外緣字筆當分隔線；沿前段同一3px幾何域驗歸屬。
                return horizontal <= character * mergeDistanceCharacters && vertical <= character * mergeDistanceCharacters &&
                    SamePanel(Rectangle.Intersect(Rectangle.Inflate(a,3,3),client),Rectangle.Intersect(Rectangle.Inflate(b,3,3),client));
            }
            var groups = new List<List<(Rectangle Raw, Rectangle Geometry)>>();
            foreach (var source in sources.OrderBy(item => item.Raw.Top).ThenBy(item => item.Raw.Left))
            {
                var touching = groups.Where(group => group.Any(item => Nearby(item.Raw, source.Raw))).ToArray();
                if (touching.Length == 0) groups.Add(new List<(Rectangle Raw, Rectangle Geometry)> { source });
                else
                {
                    var group = touching[0]; group.Add(source);
                    foreach (var joined in touching.Skip(1)) { group.AddRange(joined); groups.Remove(joined); }
                }
            }
            var statusColumns = new HashSet<List<(Rectangle Raw,Rectangle Geometry)>>();
            if (recoverGraphicEdges)
            {
                for (int i = groups.Count - 1; i >= 0; i--)
                {
                    var originalGroup = groups[i];
                    var separated = SplitStatusColumns(frame, panels, originalGroup, detections, excluded);
                    if (separated == null) continue;
                    groups.RemoveAt(i);
                    groups.InsertRange(i, separated);
                    foreach (var lane in separated)
                    {
                        foreach (var item in lane)
                            if (!characterSizes.ContainsKey(item.Raw)) characterSizes.Add(item.Raw, MeasureCharacterSize(frame, item.Raw));
                        statusColumns.Add(lane);
                        probe?.Invoke(lane.Select(item => item.Raw).Aggregate(Rectangle.Union), "status_column_current_ratio_pair");
                    }
                }
            }
            var emitted = new Dictionary<List<(Rectangle Raw, Rectangle Geometry)>, TranslationRegion>();
            // 窄碎框可能已被近距離分組帶進短欄。保留原群，整群歸屬確認後才移轉成員。
            var shortCandidates = recoverGraphicEdges ? rejectedSources
                .Concat(groups.Where(group => group.Count > 1 || !positiveRows.Contains(group[0].Geometry)).SelectMany(group => group))
                .Where(source => detections.Any(d => d.Bounds == source.Raw && d.Score >= .90f)).ToArray()
                : Array.Empty<(Rectangle Raw, Rectangle Geometry)>();
            var result = new List<TranslationRegion>();
            foreach (var group in groups)
            {
                if (result.Count >= MaximumDetectedRegions) break;
                if (associatedRows.Contains(group[0].Geometry) && group.All(item => associatedRows.Contains(item.Geometry))) continue;
                // 沿用原來的模型與原圖證據；每群仍須有高分文字框，不以面積替代辨識可信度。
                if (!detections.Any(d => d.Score >= .97f && group.Any(item => ModelBounds(item.Raw) == d.Bounds)))
                { foreach (var item in group) probe?.Invoke(item.Geometry, "unframed_group_score"); continue; }
                var raw = group.Select(item => item.Raw).ToArray();
                var complete = statusColumns.Contains(group) ? group.Select(item => item.Geometry).ToArray() :
                    CompleteTextAtoms(frame,group.Select(item=>item.Geometry).ToArray(),raw,
                        group.Max(item=>characterSizes[item.Raw])/2,excluded);
                // 2026-10-29 Steve Peng：高密度行投影不能完整包含字形時，原流程直接丟掉來源，末列無法再裁回。
                // 只保留原面板／鄰接規則下唯一歸屬此群的待確認候選；不提升分數、不加入確認文字或繪製安全框。
                for (int i = 0; i < raw.Length; i++)
                {
                    if (recoveries.TryGetValue(raw[i], out var proof))
                        complete[i] = Rectangle.Intersect(complete[i], proof.Geometry);
                    if (dialogueBottomClips.TryGetValue(raw[i], out var tail) && raw.Contains(tail.Lead))
                    {
                        complete[i] = Rectangle.Intersect(complete[i], tail.Panel);
                        probe?.Invoke(complete[i], "dialogue_row_verified_above_outer_bottom_border");
                    }
                }
                var pending = rejectedSources.Where(item => groups.Count(owner => owner.Any(kept =>
                    Neighbours(item.Geometry,kept.Geometry))) == 1 && group.Any(kept => Neighbours(item.Geometry,kept.Geometry)))
                    .Select(item => item.Geometry).Distinct().ToArray();
                foreach(var box in pending)probe?.Invoke(box,"row_structure_unconfirmed_source_retained");
                if (statusColumns.Contains(group)) pending = Array.Empty<Rectangle>();
                if (recoverGraphicEdges && pending.Length == 0 && !statusColumns.Contains(group))
                    CompleteParagraphEnding(panels, client, raw, complete, excluded, probe);
                var outer = complete.Concat(pending).Aggregate(Rectangle.Union);
                using var crop = frame.Clone(outer, PixelFormat.Format24bppRgb);
                var color = Form1.SampleProfilePanelColor(crop);
                // 2026-11-08 Steve Peng：大型側邊圖元的 NN 碎框原被算入正文行列；只在原圖確認該側是圖元時縮回完整正文。
                // 監看之外及已確認的選單維持原分組；不改分數門檻，保留原正文框與補回的字緣。
                if (!statusColumns.Contains(group) && tracked != null && !tracked.Any(r => r.Kind == RegionKind.Menu &&
                    SimilarBounds(outer, ProfileGeometry.ToScreen(r.Bounds, client))))
                {
                    var body = FindDialogueBody(crop, outer, color, raw, complete, pending, excluded);
                    if (!body.IsEmpty)
                    {
                        var indices = Enumerable.Range(0, raw.Length).Where(i => body.Contains(raw[i])).ToArray();
                        if (!detections.Any(d => d.Score >= .97f &&
                            indices.Any(i => ModelBounds(raw[i]) == d.Bounds && body.Contains(raw[i]))))
                        { probe?.Invoke(body, "unframed_group_score"); continue; }
                        foreach (var item in raw.Where(r => !body.Contains(r)))
                            probe?.Invoke(item, "confirmed_dialogue_side_graphic");
                        raw = indices.Select(i => raw[i]).ToArray();
                        complete = indices.Select(i => complete[i]).ToArray();
                        pending = pending.Where(body.Contains).ToArray();
                        outer = complete.Concat(pending).Aggregate(Rectangle.Union);
                        using var textCrop = frame.Clone(outer, PixelFormat.Format24bppRgb);
                        color = Form1.SampleProfilePanelColor(textCrop);
                    }
                }
                // 2026-11-03 Steve Peng：舊設定的聯集送圖會把欄間已確認游標包回裁圖。
                // 只在同幀文字有可靠雙欄且每個待確認來源仍落在其中一欄時，沿用既有分欄送圖。
                var columns = new List<RectangleF> { new(0, 0, 1, 1) };
                if (regionPolicyVersion >= 2 || excluded?.Any(outer.IntersectsWith) == true)
                {
                    var separated = StableColumnAreas(complete, outer, group.Max(item => characterSizes[item.Raw]));
                    var columnBounds = separated.Select(area => ProfileGeometry.ToScreen(area, outer)).ToArray();
                    if (regionPolicyVersion >= 2 || pending.All(box => columnBounds.Any(column => column.Contains(box))))
                        columns = separated;
                }
                // 2026-11-18 Steve Peng：獨立短字原須單獨通過多字列檢查。僅讓同面板的可信正文列帶入
                // 一個原圖有同色筆畫的尾側短框。沿用同一送出群，逐塊保留來源與畫權，不建立跨欄畫權。
                bool associatedShortText = false;
                if (shortCandidates.Length > 0 && group.Count == 1 && pending.Length == 0 &&
                    positiveRows.Contains(group[0].Geometry))
                {
                    var owner = raw[0];
                    int glyphHeight = characterSizes[owner];
                    bool Aligned(Rectangle box) => Math.Min(owner.Bottom, box.Bottom) - Math.Max(owner.Top, box.Top) >=
                        Math.Min(owner.Height, box.Height) * .6;
                    // 2026-11-19 Steve Peng：欄間點狀分隔記號可能與短欄合成未通過筆畫檢查的列。
                    // 僅複核當幀能證實的分隔記號，原記號不加入正文範圍或回貼框。
                    bool HasIndependentShortBox(Rectangle box)
                    {
                        var row = rejectedRows.FirstOrDefault(rejected => rejected.Contains(box));
                        if (row.IsEmpty || row == box) return true;
                        var companions = rejectedSources.Where(other => other.Geometry != box && row.Contains(other.Geometry))
                            .Select(other => other.Geometry).ToArray();
                        return companions.Length == 1 && companions[0].Left >= outer.Right && companions[0].Right <= box.Left &&
                            HasColumnSeparatorInk(frame, panels, owner, companions[0], glyphHeight);
                    }

                    var possible = shortCandidates.Where(item =>
                    {
                        if (associatedRows.Contains(item.Geometry) || item.Geometry.Left < outer.Right ||
                            item.Raw.Width >= owner.Width / 2 ||
                            item.Raw.Left - owner.Right > ModelBounds(owner).Width + glyphHeight * 1.5 || !Aligned(item.Raw))
                            return false;
                        string failure = excluded?.Any(Rectangle.Union(outer, item.Geometry).IntersectsWith) == true
                            ? "row_short_graphic_boundary"
                            : !HasShortTextInk(frame, panels, owner, item.Geometry, glyphHeight) ? "row_short_no_ink"
                            : !HasIndependentShortBox(item.Geometry) ? "row_short_not_independent"
                            : !SamePanel(outer, item.Geometry) ? "row_short_other_panel" : null;
                        probe?.Invoke(item.Raw, failure ?? "row_short_has_independent_ink");
                        return failure == null;
                    }).Distinct().OrderBy(item => item.Geometry.Left).ToArray();

                    // 2026-11-20 Steve Peng：同列的點狀分隔可兼有短字筆畫，空白誤框亦可能位於欄間。
                    // 僅以當幀面板、字高與筆畫確認欄間角色。原始候選仍可追查，只有各自的正文字框進分數與畫權。
                    var separators = sources.Concat(rejectedSources).Where(mark =>
                        mark.Geometry.Left >= outer.Right + glyphHeight &&
                        Aligned(mark.Raw) &&
                        !possible.Any(field => field.Raw != mark.Raw &&
                            Rectangle.Inflate(mark.Geometry, glyphHeight / 2, 0).IntersectsWith(field.Geometry)) &&
                        HasColumnSeparatorInk(frame, panels, owner, mark.Geometry, glyphHeight) &&
                        SamePanel(outer, mark.Geometry)).Select(mark => mark.Geometry).ToHashSet();

                    bool IsBlankGap(Rectangle box, Rectangle mark, Rectangle next)
                    {
                        if (box.Left < mark.Right || box.Right > next.Left ||
                            box.Height > glyphHeight || box.Width > glyphHeight * 2 ||
                            excluded?.Any(box.IntersectsWith) == true) return false;
                        var background = panels.Background(outer);
                        if (background.IsEmpty) return false;
                        for (int y = box.Top; y < box.Bottom; y++)
                            for (int x = box.Left; x < box.Right; x++)
                                if (!panels.IsBackdrop(x, y, background, null)) return false;
                        return true;
                    }

                    var attached = new List<(Rectangle Raw, Rectangle Geometry)>();
                    var verifiedBackground = new HashSet<Rectangle>();
                    foreach (var item in possible)
                    {
                        if (separators.Contains(item.Geometry))
                        {
                            probe?.Invoke(item.Raw, "row_gap_structural_separator");
                            continue;
                        }
                        if (possible.Any(other => other != item && !separators.Contains(other.Geometry) &&
                            other.Geometry.IntersectsWith(item.Geometry)))
                        {
                            probe?.Invoke(item.Raw, "row_short_overlapping_alternatives");
                            continue;
                        }
                        var prior = attached.Count == 0 ? (Raw: owner, Geometry: outer) : attached[^1];
                        int gap = item.Geometry.Left - prior.Geometry.Right;
                        if (gap < 0 || attached.Count > 0 &&
                            (gap < glyphHeight / 2 || gap > glyphHeight * 2 || !SamePanel(prior.Geometry, item.Geometry)))
                        {
                            probe?.Invoke(item.Raw, "row_short_column_spacing_unconfirmed");
                            continue;
                        }
                        var between = sources.Where(other => other.Raw != prior.Raw && other.Raw != item.Raw &&
                            other.Raw.Right > prior.Raw.Right && other.Raw.Left < item.Raw.Right && Aligned(other.Raw)).ToArray();
                        var marks = between.Where(other => other.Geometry.Left >= prior.Geometry.Right &&
                            other.Geometry.Right <= item.Geometry.Left && separators.Contains(other.Geometry)).ToArray();
                        // 舊單分隔分支照原筆畫及欄距規則。多一個障礙時，須有確定分隔和吻合的原始面板空白才放行。
                        bool clear = between.Length == 0 || between.Length == 1 &&
                            between[0].Geometry.Left >= prior.Geometry.Right && between[0].Geometry.Right <= item.Geometry.Left &&
                            (marks.Length == 1 || HasColumnSeparatorInk(frame, panels, owner, between[0].Geometry, glyphHeight));
                        if (!clear && marks.Length == 1)
                        {
                            var blank = between.Where(other => other != marks[0]).ToArray();
                            clear = blank.All(other => !shortCandidates.Any(candidate => candidate.Raw == other.Raw) &&
                                IsBlankGap(other.Raw, marks[0].Geometry, item.Raw));
                            if (clear)
                                foreach (var fragment in blank)
                                {
                                    verifiedBackground.Add(fragment.Geometry);
                                    probe?.Invoke(fragment.Raw, "row_gap_verified_panel_background");
                                }
                        }
                        if (!clear)
                        {
                            probe?.Invoke(item.Raw, "row_short_gap_unresolved");
                            continue;
                        }
                        attached.Add(item);
                    }
                    var movedGroups = attached.Count == 0 ? Array.Empty<List<(Rectangle Raw, Rectangle Geometry)>>() :
                        groups.Where(original => original.Any(attached.Contains)).ToArray();
                    bool canMove = movedGroups.All(original => original.All(member => attached.Contains(member) ||
                        separators.Contains(member.Geometry) || verifiedBackground.Contains(member.Geometry)));
                    if (attached.Count > 0 && canMove)
                    {
                        foreach (var original in movedGroups)
                        {
                            foreach (var member in original) associatedRows.Add(member.Geometry);
                            if (emitted.Remove(original, out var previousShort)) result.Remove(previousShort);
                        }
                        complete = complete.Concat(attached.Select(item => item.Geometry)).ToArray();
                        outer = complete.Aggregate(Rectangle.Union);
                        columns = complete.Select(box => ProfileGeometry.ToRelative(box, outer)).ToList();
                        raw = raw.Concat(attached.Select(item => item.Raw)).ToArray();
                        foreach (var item in attached)
                        {
                            associatedRows.Add(item.Geometry);
                            probe?.Invoke(item.Geometry, "row_structure_short_text_associated");
                        }
                        associatedShortText = true;
                    }
                    else if (!canMove)
                        foreach (var item in attached) probe?.Invoke(item.Raw, "row_short_group_has_other_source");
                }
                var recoveredText = raw.FirstOrDefault(recoveries.ContainsKey);
                int clippedRowIndex = Array.FindIndex(raw, box =>
                    dialogueBottomClips.TryGetValue(box, out var tail) && raw.Contains(tail.Lead));
                var clippedRow = clippedRowIndex < 0 ? Rectangle.Empty :
                    Rectangle.Intersect(raw[clippedRowIndex], complete[clippedRowIndex]);
                var region = new TranslationRegion { AutomaticallyDetected = true, TextOnlyDetection = true,
                    Kind = RegionKind.Dialogue, Name = "自動文字 " + (result.Count + 1),
                    Bounds = ProfileGeometry.ToRelative(outer, client),
                    AutomaticTextScore = CalculateTextGroupScore(raw.Aggregate(Rectangle.Union),
                        statusColumns.Contains(group) ? raw.Distinct().ToArray() : raw, frame.Size).Total,
                    PanelColorArgb = color.ToArgb(), DetectorTextAreas = columns,
                    VerifiedPanelRole = statusColumns.Contains(group) ? PanelFieldRole.StatusColumn : PanelFieldRole.None,
                    HasAssociatedShortText = associatedShortText,
                    RecoveredDetectorText = recoveredText.IsEmpty ? null : (ModelBounds(recoveredText), recoveredText),
                    ClippedDialogueRow = clippedRow.Width > 0 && clippedRow.Height > 0 ?
                        (ModelBounds(raw[clippedRowIndex]), clippedRow) : null,
                    DetectorSafeAreas = complete.Select(atom => ProfileGeometry.ToRelative(atom, outer)).ToList(),
                    UnconfirmedSourceAreas = pending.Select(atom => ProfileGeometry.ToRelative(atom, outer)).ToArray(),
                    Style = new OverlayStyle { BackgroundArgb = color.ToArgb(), ForegroundArgb = color.GetBrightness() > .5 ? Color.Black.ToArgb() : Color.White.ToArgb() } };
                // 2026-11-19 Steve Peng：已證明的同列短欄，名稱上沿漏框會讓面積低於門檻。
                // 只補入同幀已確認的筆畫高度，讓面積評分、名稱證據和後續裁圖採同一個可見上沿。
                // 2026-11-20 Steve Peng：已過分數的同列名稱也可能缺上沿。沿用同幀原筆畫確認，
                // 使名稱的來源比較與回貼取同一上沿。既有分數夠用時只更新原子位置。
                if (associatedShortText && complete.Length == 2 && automaticExcludeScore is double cutoff &&
                    AutoTranslationController.FindAssociatedPaintEdge(frame,outer,complete[0],complete[1],region,
                        box=>excluded?.Any(box.IntersectsWith)==true) is { } edge &&
                    edge.Bounds.Left>=raw[0].Left && edge.Bounds.Right<=raw[0].Right && edge.Bounds.Top<raw[0].Top)
                {
                    if (region.AutomaticTextScore <= cutoff)
                    {
                        var scored = new[] { Rectangle.Union(raw[0],edge.Bounds), raw[1] };
                        region.AutomaticTextScore = CalculateTextGroupScore(Rectangle.Union(scored[0],scored[1]),scored,frame.Size).Total;
                    }
                    if (region.AutomaticTextScore > cutoff)
                    {
                        region.AssociatedScoreEdge = edge;
                        complete[0] = Rectangle.Union(complete[0],edge.Bounds);
                        outer = Rectangle.Union(complete[0],complete[1]);
                        region.Bounds = ProfileGeometry.ToRelative(outer,client);
                        region.DetectorSafeAreas = complete.Select(atom=>ProfileGeometry.ToRelative(atom,outer)).ToList();
                        region.DetectorTextAreas = region.DetectorSafeAreas.ToList();
                    }
                    probe?.Invoke(edge.Bounds,"associated_row_score_supported_edge");
                }
                // 2026-10-17 Steve Peng：合併群不再猜選單／對話或本機列欄；Dialogue 僅沿用既有單塊容器值。
                // 原合併距離、文字分數與排除維持，實際列數及左右排列由同次 LLM 回覆提供。
                // 2026-10-17 Steve Peng：合併後再依外框拆段，曾讓兩列文字使用不同字級。
                // 同一連接群保留單一完整文字範圍；選單的列／欄只供框內對應，不重新切割對話。
                result.Add(region);
                if (!associatedShortText && recoverGraphicEdges)
                    emitted[group] = region;
            }
            Phase("group_build");
            if (recoverGraphicEdges)
            {
                AddVerifiedPanelFields(frame,panels,detections,excluded,result,probe,automaticExcludeScore);
                Phase("verified_panel_fields");
                RecoverSparseDialogueTails(frame, panels, detections, rejectedSources, excluded, result, probe);
                Phase("sparse_tails");
            }
            foreach (var row in rejectedRows)
                if (!associatedRows.Contains(row)) probe?.Invoke(row, "detector_row_without_text_structure");
            Profile("completed");
            return result.OrderBy(r => r.Bounds.Y).ThenBy(r => r.Bounds.X).Take(MaximumDetectedRegions).ToList();
        }

        // 2026-11-22 Steve Peng：段首偵測成立但下方短行被逐列檢查拒絕時，只在封閉同底面板
        // 內核對完整可見尾段。每個筆畫帶維持自己的清除範圍，面板邊線及外部圖元不進送圖。
        private static void RecoverSparseDialogueTails(Bitmap frame, TextPanelMap pixels,
            IReadOnlyList<DetectedText> detections, IReadOnlyList<(Rectangle Raw, Rectangle Geometry)> rejected,
            IReadOnlyList<Rectangle> excluded, List<TranslationRegion> regions, Action<Rectangle, string> probe)
        {
            if (rejected.Count == 0) return;
            var canvas = new Rectangle(Point.Empty, frame.Size);
            foreach (var region in regions)
            {
                if (region.VerifiedPanelRole != PanelFieldRole.None || region.UnconfirmedSourceAreas?.Count > 0) continue;
                var lead = ProfileGeometry.ToScreen(region.Bounds, canvas);
                if (lead.Width < frame.Width * .42 || lead.Width < lead.Height * 7) continue;
                var possible = rejected.Where(s => s.Geometry.Top >= lead.Bottom &&
                    s.Geometry.Top - lead.Bottom <= lead.Height &&
                    Math.Abs(s.Geometry.Left - lead.Left) <= lead.Height / 2 &&
                    s.Geometry.Width <= lead.Height * 3 && s.Geometry.Height >= lead.Height * .42 &&
                    detections.Any(d => d.Bounds == s.Raw && d.Score >= .94f)).Select(s => s.Geometry).Take(2).ToArray();
                if (possible.Length > 1) continue;
                var hasShortSeed = possible.Length == 1;
                // 真正監看裁切可能只留下段首框；這時需要至少三個可靠同行框，再由面板內
                // 至少兩個實際尾列佐證。低分的背景候選本身不參與尾列文字確認。
                if (!hasShortSeed && region.DetectorSafeAreas is not { Count: >= 3 }) continue;
                var seed = hasShortSeed ? possible[0] : lead;
                var panel = FlatFieldPanel(pixels, seed, canvas);
                if (panel.IsEmpty || !panel.Contains(lead) || !panel.Contains(seed) ||
                    panel.Width < panel.Height * 2.65 || lead.Width < panel.Width * .7 ||
                    lead.Left - panel.Left > lead.Height || lead.Top - panel.Top > lead.Height) continue;
                if (regions.Any(other => other != region && panel.IntersectsWith(ProfileGeometry.ToScreen(other.Bounds, canvas)))) continue;
                var bg = pixels.Background(lead);
                if (bg.IsEmpty) continue;
                var domain = Rectangle.FromLTRB(panel.Left + 2, lead.Bottom, panel.Right - 2, panel.Bottom - 2);
                if ((hasShortSeed && !domain.Contains(seed)) || domain.Height > lead.Height * 5 ||
                    excluded?.Any(domain.IntersectsWith) == true)
                    continue;
                var bands = new List<Rectangle>();
                for (int y = domain.Top; y < domain.Bottom; ++y)
                {
                    int first = domain.Right, last = domain.Left;
                    for (int x = domain.Left; x < domain.Right; ++x)
                    {
                        if (pixels.IsBackdrop(x, y, bg, null)) continue;
                        first = Math.Min(first, x);
                        last = x;
                    }
                    if (first == domain.Right) continue;
                    var band = Rectangle.FromLTRB(first, y, last + 1, y + 1);
                    if (bands.Count > 0 && y - bands[^1].Bottom <= Math.Max(2, lead.Height / 8))
                        bands[^1] = Rectangle.Union(bands[^1], band);
                    else
                        bands.Add(band);
                }
                if (bands.Count is < 1 or > 4 ||
                    (hasShortSeed ? !Rectangle.Inflate(seed, lead.Height / 4, 2).Contains(bands[0]) :
                        bands.Count < 2 || bands[0].Height < lead.Height * .42 ||
                        bands[0].Top - lead.Bottom > lead.Height ||
                        Math.Abs(bands[0].Left - lead.Left) > lead.Height / 2) ||
                    bands.Any(b => Math.Abs(b.Left - bands[0].Left) > lead.Height / 3 ||
                        b.Width > lead.Height * 3 || b.Height > lead.Height * .9 ||
                        b.Width < 3 || b.Height < 3) ||
                    bands.Zip(bands.Skip(1), (a,b) => b.Top - a.Top).Any(gap => gap < lead.Height * .5 || gap > lead.Height * 1.5))
                    continue;
                // 未有 NN 框的尾行須呈相同高度的分離小筆畫，完整列仍保留供上下文辨讀。
                if (bands.Skip(1).Any(b => b.Height > lead.Height / 4 ||
                    Enumerable.Range(b.Left, b.Width).Count(x => Enumerable.Range(b.Top, b.Height)
                        .All(y => pixels.IsBackdrop(x, y, bg, null))) < b.Height)) continue;
                var previous = region.DetectorSafeAreas.Select(a => ProfileGeometry.ToScreen(a, lead));
                var atoms = previous.Concat(bands).ToArray();
                var bounds = atoms.Aggregate(Rectangle.Union);
                region.Bounds = ProfileGeometry.ToRelative(bounds, canvas);
                region.DetectorTextAreas = new List<RectangleF> { new(0, 0, 1, 1) };
                region.DetectorSafeAreas = atoms.Select(a => ProfileGeometry.ToRelative(a, bounds)).ToList();
                region.VerifiedPanelRole = PanelFieldRole.DialogueBody;
                probe?.Invoke(bounds, "verified_same_panel_sparse_dialogue_tail");
            }
        }

        // 2026-11-21 Steve Peng：水平選項與短名稱曾因一般段落的列形及面積規則漏翻。
        // 僅用當幀本機候選與封閉平底面板核對實際筆畫。輸出各自的原圖、送圖和畫權上限。
        // 分隔、圖元及未確認短欄只作結構佐證。沒有足夠證據時仍由原判斷處理。
        private static void AddVerifiedPanelFields(Bitmap frame, TextPanelMap pixels,
            IReadOnlyList<DetectedText> detections, IReadOnlyList<Rectangle> excluded, List<TranslationRegion> regions,
            Action<Rectangle, string> probe, double? excludeScore)
        {
            var canvas = new Rectangle(Point.Empty, frame.Size);
            var candidates = detections.Where(d => d.Score >= Math.Max(.94f, d.MinimumScore) &&
                d.Bounds.Height >= 12 && d.Bounds.Height <= frame.Height / 6 &&
                d.Bounds.Width >= d.Bounds.Height * .45 &&
                canvas.Contains(d.Bounds)).Select(d => d.Bounds).Distinct().ToArray();
            var seeds = candidates.Where(b=>b.Width<=b.Height*5.5).ToArray();
            if (seeds.Length < 2) return;
            static double CenterY(Rectangle r) => r.Top + r.Height * .5;
            static bool Row(Rectangle a, Rectangle b) =>
                Math.Min(a.Height, b.Height) >= Math.Max(a.Height, b.Height) * .53 &&
                Math.Abs(CenterY(a) - CenterY(b)) <= Math.Max(a.Height, b.Height) * .36;

            var statusSeeds=detections.Where(d=>d.Score>=Math.Max(.97f,d.MinimumScore))
                .Select(d=>d.Bounds).Distinct().ToArray();
            foreach (var (members,labels) in FindStatusLabels(pixels, canvas, statusSeeds, excluded))
                Add(PanelFieldRole.StatusLabels,labels,members);

            // 2026-11-22 Steve Peng：兩列短選項可能先被面積分數排除。沿用同面板及
            // 當幀分離指標證據，讓已確認的兩列各自送出並保留原畫權。
            foreach (var region in regions.Where(r => r.VerifiedPanelRole==PanelFieldRole.None &&
                r.DetectorSafeAreas?.Count==2 && r.AutomaticTextScore<=excludeScore &&
                r.UnconfirmedSourceAreas?.Count is not > 0).ToArray())
            {
                var outer = ProfileGeometry.ToScreen(region.Bounds, canvas);
                var pair = seeds.Where(b => outer.Contains(b.Left+b.Width/2,b.Top+b.Height/2))
                    .OrderBy(b => b.Top).ToArray();
                if (pair.Length!=2 || Row(pair[0],pair[1]) || pair[0].Bottom-pair[1].Top>pair[0].Height*.2) continue;
                var panel = FlatFieldPanel(pixels,pair[0],canvas);
                if (panel.IsEmpty)
                {
                    // 2026-11-23 Steve Peng：大尺寸的含指標候選可能太寬，讓小面板的底色探測無法定位。
                    // 僅縮窄探測框，原候選仍須落在同面板。文字／指標證據及繪製範圍仍以原候選覆核。
                    int inset = Math.Min(pair[0].Width / 8, pair[0].Height / 10);
                    panel = FlatFieldPanel(pixels, Rectangle.Inflate(pair[0], -inset, 0), canvas);
                    if (!panel.Contains(pair[0])) continue;
                }
                if (panel.IsEmpty || !panel.Contains(pair[1].Left+pair[1].Width/2,pair[1].Top+pair[1].Height/2) ||
                    candidates.Count(b => panel.Contains(b.Left+b.Width/2,b.Top+b.Height/2))!=2) continue;
                int split=(pair[0].Bottom+pair[1].Top)/2;
                if (split<=panel.Top || split>=panel.Bottom) continue;
                var upper=Rectangle.FromLTRB(panel.Left,panel.Top,panel.Right,split);
                var lower=Rectangle.FromLTRB(panel.Left,split,panel.Right,panel.Bottom);
                var options=new[]{ReadPanelInk(frame,pixels,upper,pair[0],excluded),
                    ReadPanelInk(frame,pixels,lower,pair[1],excluded)};
                int unit = options.Min(item=>item.GlyphHeight);
                if (unit==0 || options.Any(item => item.Body.Width<unit*1.45 ||
                    item.Body.Width>unit*4 || item.Body.Height>unit*1.4)) continue;
                var first=options[0].Body;
                var second=options[1].Body;
                if (first.Bottom>=split || second.Top<=split || Math.Abs(first.Left-second.Left)>unit*.3 ||
                    second.Top-first.Bottom>unit || panel.Height>unit*4.5 ||
                    options.Count(item=>item.Pointer && item.LeadingGraphic && !item.GraphicBounds.IsEmpty)!=1 ||
                    options.Count(item=>!item.GraphicBounds.IsEmpty)!=1) continue;
                if (options.Any(item=>!item.HasLetters && !HasShortTextInk(frame,pixels,item.Body,item.Body,unit))) continue;
                Add(PanelFieldRole.VerticalOptions,options,pair);
            }
            // 2026-11-28 Steve Peng：小選單有三列以上，或每列被偵測成數個碎框時，先對齊同幀實際字帶。
            // 選項須完整落在獨立面板內，每列要有模型支持及可核對的原字。游標與外部數值維持原畫。
            foreach (var region in regions.Where(r => r.VerifiedPanelRole == PanelFieldRole.None &&
                r.DetectorSafeAreas?.Count is >= 3 and <= 18).ToArray())
            {
                var outer = ProfileGeometry.ToScreen(region.Bounds, canvas);
                if (outer.Width > canvas.Width / 2 || outer.Height > canvas.Height / 2) continue;
                bool CenterIn(Rectangle domain, Rectangle item) =>
                    domain.Contains(item.Left + item.Width / 2, item.Top + item.Height / 2);
                var members = candidates.Where(item => CenterIn(outer, item)).OrderByDescending(item => item.Width).ToArray();
                if (members.Length < 3 || outer.Height < members.Max(item => item.Height) * 2) continue;

                var panel = FlatFieldPanel(pixels, members[0], canvas);
                // 游標剛好橫過最寬文字框的取樣列時，用同欄次寬的確認框另查一次。
                if (panel.IsEmpty && members.Length <= 6) panel = FlatFieldPanel(pixels,members[1],canvas);
                // 2026-11-28 Steve Peng：標準取樣列可能切到移動中的手形或白字。
                // 由當幀相鄰文字框的空隙補驗同一面板，後續的行身與圖元核對照舊。
                if (panel.IsEmpty && members.Length <= 6)
                {
                    var ordered = members.OrderBy(item => item.Top).ToArray();
                    panel = ordered.Zip(ordered.Skip(1),(upper,lower) => (upper.Bottom,lower.Top))
                        .Where(gap => gap.Bottom < gap.Top)
                        .Select(gap => FlatFieldPanel(pixels,members[0],canvas,(gap.Bottom+gap.Top)/2))
                        .FirstOrDefault(found => !found.IsEmpty);
                }
                if (panel.IsEmpty || panel.Width > canvas.Width / 2 || panel.Height > canvas.Height / 2)
                {
                    var names = ReadSeparatedOptionColumn(region, outer, members);
                    if (names != null) Add(PanelFieldRole.VerticalOptions, names, members);
                    continue;
                }
                var background = pixels.Background(members[0]);
                // 2026-11-28 Steve Peng：偵測框的底部留白可能越過實際文字面板。
                // 用當幀同色底與整行框線確認這段只含外框留白，送圖及繪製仍限於原筆畫。
                bool checkedMargin = !panel.Contains(outer);
                if (checkedMargin)
                {
                    var alternate = FlatFieldPanel(pixels, members[^1], canvas);
                    if (alternate.Contains(panel) && alternate.Bottom==panel.Bottom) panel = alternate;
                    else if (members.Length <= 6)
                    {
                        // 一般探測列可能切過手形，把同一面板的左緣縮成手形右側。
                        // 只在同欄相鄰文字的最大空隙試探一次，右緣及已確認的上下範圍須一致。
                        var ordered = members.OrderBy(item => item.Top).ToArray();
                        int gap = 0, sampleY = -1;
                        for (int i=1; i<ordered.Length; i++)
                        {
                            int distance = ordered[i].Top-ordered[i-1].Bottom;
                            if (distance <= gap) continue;
                            gap = distance;
                            sampleY = ordered[i-1].Bottom+distance/2;
                        }
                        if (sampleY >= 0)
                        {
                            var wider = FlatFieldPanel(pixels, members[^1], canvas, sampleY);
                            if (wider.Right == panel.Right && wider.Contains(panel))
                                panel = Rectangle.FromLTRB(wider.Left,panel.Top,panel.Right,panel.Bottom);
                        }
                    }
                    int overhang = outer.Bottom-panel.Bottom;
                    if (overhang <= 0 || overhang > members.Min(item => item.Height)/4 ||
                        outer.Left < panel.Left || outer.Right > panel.Right || outer.Top < panel.Top ||
                        !members.All(item => CenterIn(panel,item))) continue;
                    bool border = false, hasBackdrop = false, mixed = false;
                    for (int y=panel.Bottom; y<outer.Bottom && !mixed; y++)
                    {
                        var color = pixels.Pixel(outer.Left,y);
                        bool backdrop = pixels.IsBackdrop(outer.Left,y,background,null);
                        mixed = backdrop && border;
                        for(int x=outer.Left+1; x<outer.Right && !mixed; x++)
                            mixed = !pixels.IsBackdrop(x,y,color,null);
                        border |= !backdrop;
                        hasBackdrop |= backdrop;
                    }
                    if (mixed || !hasBackdrop) continue;
                }
                if (panel.Width > canvas.Width / 2 || panel.Height > canvas.Height / 2) continue;
                var mask = new byte[panel.Width * panel.Height];
                for(int y=0;y<panel.Height;y++)for(int x=0;x<panel.Width;x++)
                    if (!pixels.IsBackdrop(panel.X+x,panel.Y+y,background,null)) mask[y*panel.Width+x]=1;
                var ink = new RegionChangeDetector.Feature { Width=panel.Width, Height=panel.Height, Pixels=mask, HasText=true };
                var connected = TextComponents(ink, diagonal: true);
                var bands = ReadBands();
                // 2026-11-28 Steve Peng：小字選單可只隔兩行空白，原投影會將多列窄間距視為同一列。
                // 僅此獨立面板補驗窄行距，後續仍核對完整元件、模型文字列及單一前置指標。
                List<Rectangle> ReadBands()
                {
                    var answer = TextRows(ink, connected, narrowLineGap: false);
                    return answer.Count is 1 or 2 ? TextRows(ink, connected, narrowLineGap: true) : answer;
                }
                if (bands.Count is < 3 or > 6) continue;
                Rectangle separatedPointer = Rectangle.Empty;
                // 2026-11-28 Steve Peng：跨在面板左框的手形會把兩個選項投影成一列。
                // 只有從同幀原圖確認單一獨立前置圖元時，才排除它的連通筆畫重做分行。
                if (checkedMargin && bands.Count < members.Length && members.Length <= 6)
                {
                    var edge = connected.Where(part => part.Bounds.Left==0 &&
                        part.Bounds.Height >= members[^1].Height/2).Take(2).ToArray();
                    if (edge.Length==1)
                    {
                        var marker = edge[0];
                        var band = bands.FirstOrDefault(b => CenterIn(b,marker.Bounds));
                        var area = connected.Where(part => CenterIn(band,part.Bounds)).Select(part => part.Bounds)
                            .DefaultIfEmpty().Aggregate(Rectangle.Union);
                        if (!area.IsEmpty)
                        {
                            area.Offset(panel.Location);
                            var review = ReadPanelInk(frame,pixels,area,area,excluded,allowShaftedPointer:true);
                            var original = marker.Bounds;
                            original.Offset(panel.Location);
                            if (review.HasLetters && review.Pointer && review.LeadingGraphic &&
                                Rectangle.Inflate(original,1,0)==review.GraphicBounds)
                            {
                                separatedPointer = review.GraphicBounds;
                                foreach (var point in marker.Points) mask[point.Y*panel.Width+point.X]=0;
                                connected = connected.Where(part => part.Bounds!=marker.Bounds).ToArray();
                                bands = ReadBands();
                            }
                        }
                    }
                }
                if (bands.Count is < 3 or > 6) continue;
                var components = connected.Select(part => part.Bounds).ToArray();
                // 碎框中的箭頭尾可能跨投影空白，不把一個完整圖元切成兩列。
                var rows = bands.Select(band => components.Where(c => CenterIn(band,c))
                    .DefaultIfEmpty().Aggregate(Rectangle.Union)).ToArray();
                // 2026-11-28 Steve Peng：換游標時，候選探測位置可讓圓角短邊落入內框。
                // 只有貼著兩條相鄰面板邊、與各列分離的小塊保留作框線，不納入送圖及畫權。
                int cornerLimit = Math.Max(1,bands.Min(band => band.Height) / 4);
                bool IsCorner(Rectangle part) =>
                    part.Width <= cornerLimit && part.Height <= cornerLimit &&
                    (part.Left == 0 || part.Right == panel.Width) && (part.Top == 0 || part.Bottom == panel.Height) &&
                    bands.All(band => part.Bottom <= band.Top || part.Top >= band.Bottom);
                if (rows.Any(row => row.IsEmpty) || rows.Zip(rows.Skip(1),(a,b) => a.Bottom > b.Top).Any(overlap => overlap) ||
                    components.Any(c => !rows.Any(row => row.Contains(c)) && !IsCorner(c))) continue;
                for (int i=0;i<rows.Length;i++) rows[i].Offset(panel.Location);
                if (rows.Any(row => !members.Any(item => item.IntersectsWith(row) && item.Top + item.Height / 2 >= row.Top &&
                    item.Top + item.Height / 2 < row.Bottom))) continue;
                var options = rows.Select(row => ReadPanelInk(frame,pixels,
                    Rectangle.FromLTRB(Math.Max(panel.Left,separatedPointer.Right),row.Top,panel.Right,row.Bottom),
                    row,excluded,allowShaftedPointer:true)).ToArray();
                if (!separatedPointer.IsEmpty)
                {
                    int index = Enumerable.Range(0,options.Length).MinBy(n => Math.Abs(CenterY(options[n].Body)-CenterY(separatedPointer)));
                    if (options[index].Body.IsEmpty || Math.Abs(CenterY(options[index].Body)-CenterY(separatedPointer)) >
                        options[index].GlyphHeight) continue;
                    options[index] = options[index] with { Pointer=true, LeadingGraphic=true, GraphicBounds=separatedPointer };
                }
                int unit = options.Min(option => option.GlyphHeight);
                // 補驗過邊界的短選項依同欄代表字高確認行身，最低的一列不應掩掉相鄰濁點。
                int heightUnit = checkedMargin ? options.Select(option => option.GlyphHeight).Order().ElementAt(options.Length/2) : unit;
                if (unit == 0 || options.Any(option => !option.HasLetters || option.Body.Width < unit * 1.45 ||
                    option.Body.Width > unit * 8 || option.Body.Height > heightUnit * 1.4 ||
                    Math.Abs(option.Body.Left - options[0].Body.Left) > unit * .3) ||
                    options.Count(option => option.Pointer && option.LeadingGraphic && !option.GraphicBounds.IsEmpty) != 1 ||
                    options.Count(option => !option.GraphicBounds.IsEmpty) != 1) continue;
                // 2026-11-28 Steve Peng：游標旁跨列的偵測框可由當幀筆畫重新歸屬。
                // 未確認範圍須位於同一面板。其前景只能是已核對的選項或單一游標。
                if (region.UnconfirmedSourceAreas?.Count > 0)
                {
                    var cursor = options.First(option => option.Pointer).GraphicBounds;
                    var pending = region.UnconfirmedSourceAreas.Select(area => ProfileGeometry.ToScreen(area,outer)).ToArray();
                    if (!pending.Any(cursor.IntersectsWith) || pending.Any(HasUnassignedInk)) continue;

                    bool HasUnassignedInk(Rectangle part)
                    {
                        if (!panel.Contains(part)) return true;
                        for (int y = part.Top; y < part.Bottom; y++)
                            for (int x = part.Left; x < part.Right; x++)
                                if (mask[(y-panel.Top)*panel.Width+x-panel.Left] != 0 && !cursor.Contains(x,y) &&
                                    options.All(option => !option.Body.Contains(x,y))) return true;
                        return false;
                    }
                }
                Add(PanelFieldRole.VerticalOptions,options,members);
            }
            // 2026-11-28 Steve Peng：名稱與數量同在一個大面板時，小選單沒有自己的外框。
            // 用多列當幀同欄分隔符及已確認字身取名稱。回傳原筆畫範圍，圖示和分隔符右側繼續保留原畫。
            PanelInk[] ReadSeparatedOptionColumn(TranslationRegion region, Rectangle outer, Rectangle[] members)
            {
                if (members.Length is < 3 or > 6) return null;
                var byLeft = members.OrderBy(box => box.Left).ToArray();
                var right = byLeft[^1];
                var labels = byLeft[..^1].OrderBy(box => box.Top).ToArray();
                int minHeight = labels.Min(box => box.Height);
                var nameBounds = labels.Aggregate(Rectangle.Union);
                int limit = right.Left;
                if (labels.Length < 3 || right.Width > minHeight || right.Left - nameBounds.Right < minHeight * 2 ||
                    right.Top <= labels[^1].Top)
                {
                    // 2026-11-28 Steve Peng：較大倍率時，右欄短值未必與名稱分進同一組。
                    // 只用當幀逐列對齊、同底色且短欄原始筆畫吻合的框作佐證。
                    // 短欄可低於名稱高分門檻。冒號、名稱完整字身及畫權仍須逐列核准。
                    if (members.Length > 5) return null;
                    labels = members.OrderBy(box => box.Top).ToArray();
                    minHeight = labels.Min(box => box.Height);
                    nameBounds = labels.Aggregate(Rectangle.Union);
                    var adjacent = detections.Where(d => d.Score >= d.MinimumScore && canvas.Contains(d.Bounds))
                        .Select(d => d.Bounds).Where(box => box.Width <= minHeight &&
                            box.Left - nameBounds.Right >= minHeight * 2 &&
                            box.Left - nameBounds.Right <= minHeight * 6).Distinct().ToArray();
                    // 2026-11-29 Steve Peng：短框可能切到數量字的最下緣，也常不含需核對的底色。
                    // 以同列原筆畫字高和有背景的當幀短裁區核對欄位。數量裁區只作分欄證據，不併入名稱。
                    var bodies=labels.Select(label=>ReadPanelInk(frame,pixels,canvas,label,excluded)).ToArray();
                    if (bodies.Any(body=>!body.HasLetters || body.GlyphHeight<=0)) return null;
                    int margin=Math.Max(1,minHeight/10);
                    bool SupportsValueLane(Rectangle label,Rectangle box,int height)
                    {
                        var evidence=Rectangle.Inflate(box,margin,margin);
                        return canvas.Contains(evidence) && !excluded.Any(evidence.IntersectsWith) &&
                            Row(label,box) && SharesRowBackground(label,box) &&
                            HasShortTextInk(frame,pixels,label,evidence,height);
                    }
                    var peers = labels.Select((label,i) =>
                        adjacent.Where(box=>SupportsValueLane(label,box,bodies[i].GlyphHeight)).Take(2).ToArray()).ToArray();
                    if (peers.Any(row => row.Length != 1)) return null;
                    var aligned = peers.Select(row => row[0]).ToArray();
                    limit = aligned.Min(box => box.Left);
                    if (aligned.Distinct().Count() != labels.Length ||
                        aligned.Max(box => box.Left) - limit > Math.Max(1,minHeight/8)) return null;
                }
                if (labels.Zip(labels.Skip(1), (a,b) => b.Top - a.Bottom).Any(gap => gap < 0 || gap > minHeight))
                    return null;

                var marks = labels.Select(box => FindFieldSeparator(frame,pixels,canvas,box,limit,box.Height)).ToArray();
                if (marks.Any(mark => mark.IsEmpty) ||
                    marks.Max(mark => mark.Left) - marks.Min(mark => mark.Left) > Math.Max(1,minHeight/8))
                    return null;
                int split = marks.Min(mark => mark.Left);
                var column = Rectangle.FromLTRB(canvas.Left,canvas.Top,split,canvas.Bottom);
                var names = labels.Select(box => ReadPanelInk(frame,pixels,column,box,excluded)).ToArray();
                int unit = names.Min(name => name.GlyphHeight);
                if (unit == 0 || names.Any(name => !name.HasLetters || name.Body.Width < unit * 1.45 ||
                    name.Body.Width > unit * 8 || Math.Abs(name.Body.Left - names[0].Body.Left) > unit * .3) ||
                    names.Zip(names.Skip(1),(a,b) => a.Body.Bottom > b.Body.Top).Any(overlap => overlap))
                    return null;
                if (region.UnconfirmedSourceAreas?.Any(area =>
                    names.Any(name => name.Body.IntersectsWith(ProfileGeometry.ToScreen(area,outer)))) == true)
                    return null;
                return names;

                bool SharesRowBackground(Rectangle label, Rectangle peer)
                {
                    var color = pixels.Background(label);
                    if (color.IsEmpty || color.ToArgb() != pixels.Background(peer).ToArgb()) return false;
                    int top = Math.Max(label.Top,peer.Top), bottom = Math.Min(label.Bottom,peer.Bottom);
                    for (int y = top; y < bottom; y++)
                    {
                        int x = label.Right;
                        while (x < peer.Left && pixels.IsBackdrop(x,y,color,null)) x++;
                        if (x == peer.Left) return true;
                    }
                    return false;
                }
            }

            var seen = new HashSet<Rectangle>();
            foreach (var anchor in seeds.OrderBy(b => b.Left))
            {
                if (seen.Any(panel => panel.Contains(anchor))) continue;
                // 2026-11-22 Steve Peng：獨立小標題會因面積小被拒。只補前置的單框面板，
                // 後方同列需有另一個獨立長文字面板。標題仍以自己的當幀筆畫範圍送出。
                bool IsHeadingPeer(Rectangle other) => other.Left >= anchor.Right &&
                    other.Left - anchor.Right <= anchor.Height * 2.5 && Row(anchor, other) &&
                    other.Width >= Math.Max(anchor.Width * 1.4, anchor.Height * 4.4);
                var headingPeer = candidates.FirstOrDefault(IsHeadingPeer);
                Rectangle peerParagraph = Rectangle.Empty;
                // 2026-11-22 Steve Peng：同列問候與問句各自成框時，沿用共同畫區佐證鄰面板。
                // 用段落內的單框探面板邊界，避免整段框太接近側邊而無法確認底色。
                if (headingPeer.IsEmpty)
                {
                    peerParagraph = regions.Where(r => r.Kind == RegionKind.Dialogue &&
                        r.VerifiedPanelRole == PanelFieldRole.None && r.DetectorSafeAreas?.Count > 1 &&
                        r.UnconfirmedSourceAreas?.Count is not > 0)
                        .Select(r => ProfileGeometry.ToScreen(r.Bounds, canvas)).FirstOrDefault(IsHeadingPeer);
                    headingPeer = candidates.FirstOrDefault(other => peerParagraph.Contains(other) && Row(anchor, other) &&
                        other.Left - anchor.Right <= anchor.Height * 2.5);
                }
                if (headingPeer.IsEmpty &&
                    !seeds.Any(other => other != anchor && Row(anchor, other) && !anchor.IntersectsWith(other))) continue;
                var panel = FlatFieldPanel(pixels, anchor, canvas);
                if (panel.IsEmpty || !seen.Add(panel)) continue;
                var inside = seeds.Where(b => panel.Contains(b.Left+b.Width/2,b.Top+b.Height/2)).ToArray();
                if (!headingPeer.IsEmpty && inside.Length == 1 && inside[0] == anchor &&
                    panel.Height <= anchor.Height * 3.4 &&
                    candidates.Count(b => panel.Contains(b.Left + b.Width / 2, b.Top + b.Height / 2)) == 1)
                {
                    var adjacent = FlatFieldPanel(pixels, headingPeer, canvas);
                    if (!adjacent.IsEmpty && (peerParagraph.IsEmpty || adjacent.Contains(peerParagraph)) &&
                        adjacent.Left >= panel.Right &&
                        adjacent.Left - panel.Right <= anchor.Height &&
                        Math.Abs(adjacent.Top - panel.Top) <= anchor.Height * .5 &&
                        Math.Abs(adjacent.Bottom - panel.Bottom) <= anchor.Height * .5)
                    {
                        var heading = ReadPanelInk(frame, pixels, panel, anchor, excluded);
                        if (heading.HasLetters && heading.GraphicBounds.IsEmpty &&
                            heading.Body.Width >= heading.GlyphHeight * 2.2)
                            Add(PanelFieldRole.Heading, new[] { heading }, inside, panel);
                    }
                }
                foreach (var line in inside.OrderBy(b => b.Top).GroupByRow(Row))
                {
                    if (line.Count < 2) continue;
                    var glyphs = line.Select(b => ReadPanelInk(frame, pixels, panel, b, excluded)).OrderBy(b => b.Body.Left).ToArray();
                    var labels = glyphs.Where(g => !g.Body.IsEmpty && g.HasLetters).ToArray();
                    if (labels.Length == 0) continue;
                    int unit = labels.Select(g => g.GlyphHeight).Order().ElementAt(labels.Length / 2);
                    var rowBounds = labels.Select(g => g.Body).Aggregate(Rectangle.Union);
                    bool distinct = !labels.Where((g,i) => labels.Skip(i+1).Any(a => a.Body.IntersectsWith(g.Body))).Any();
                    if (!distinct || rowBounds.IsEmpty || !panel.Contains(rowBounds)) continue;
                    if (panel.Height <= unit * 4.4)
                    {
                        var options = glyphs;
                        if (line.Count is 2 or 3 && line.Any(box => box.Width > unit * 3.4))
                        {
                            var separated = new List<PanelInk>(3);
                            foreach (var seed in line)
                            {
                                var peers = glyphs.Where(g => g.HasLetters &&
                                    line.Any(other => other != seed && other.Contains(g.Body))).Select(g => g.Body).ToArray();
                                int count = separated.Count;
                                var item = ReadPanelInk(frame, pixels, panel, seed, excluded,
                                    splitOptions: seed.Width > unit * 3.4 ? separated : null, horizontalPeers: peers);
                                if (separated.Count == count) separated.Add(item);
                            }
                            options = separated.OrderBy(g => g.Body.Left).ToArray();
                        }
                        var option = options.Length == 3 &&
                            options.All(g => g.HasLetters && !g.Body.IsEmpty &&
                                g.Body.Width <= unit * 3.4 && Row(options[0].Body, g.Body)) &&
                            options.Zip(options.Skip(1), (a,b) => b.Body.Left-a.Body.Right)
                                .All(gap => gap >= unit * .55 && gap <= unit * 3.8) &&
                            options.Any(g => g.Pointer);
                        if (option)
                        {
                            CompleteHorizontalPointer(panel, options, unit);
                            if (DiagnosticLog.Current?.Enabled == true)
                                DiagnosticLog.Write("region.horizontal_fields", new { panel, line, options });
                            Add(PanelFieldRole.HorizontalOptions, options, line);
                        }
                        else if (glyphs.Length >= 3 && glyphs[0].HasLetters && glyphs[1].Pointer &&
                            !glyphs[1].GraphicBounds.IsEmpty && glyphs[0].Body.Left < glyphs[1].GraphicBounds.Left)
                        {
                            var lead=Rectangle.Intersect(glyphs[0].Body,
                                Rectangle.FromLTRB(panel.Left,panel.Top,glyphs[1].GraphicBounds.Left,panel.Bottom));
                            var prompt=ReadPanelInk(frame,pixels,panel,lead,excluded);
                            if(prompt.HasLetters && !prompt.Body.IntersectsWith(glyphs[1].GraphicBounds))
                                Add(PanelFieldRole.Prompt,new[]{prompt},line);
                        }
                        continue;
                    }
                    if (labels.Length != 2 || !Row(labels[0].Body,labels[1].Body) ||
                        labels[1].Body.Left-labels[0].Body.Right < unit * 2.4 ||
                        labels.Any(g => g.Body.Width < unit * 2.4 || g.Body.Width > unit * 8)) continue;
                    // 兩個名稱欄依各自可見的直排分隔點確認；右邊數量失框或暫時被指標蓋住不影響名稱。
                    if (HasFieldSeparator(frame,pixels,panel,labels[0].Body,labels[1].Body.Left,unit) &&
                        HasFieldSeparator(frame,pixels,panel,labels[1].Body,panel.Right,unit))
                    {
                        foreach (var label in labels) Add(PanelFieldRole.Name,new[]{label},line);
                    }
                    // 商店單列的名稱圖示在左、遠端另一欄在右。只從真文字和左側分離圖示確認名稱，
                    // 右欄保留未分類原畫面，幾何規則不辨識數字。
                    else if (labels[0].LeadingGraphic && labels[1].Body.Left > panel.Left + panel.Width * .68 &&
                        labels[0].Body.Left < panel.Left + panel.Width * .36 &&
                        labels[0].Body.Width > labels[1].Body.Width * 1.2)
                        Add(PanelFieldRole.Name, new[]{labels[0]},line);
                }
            }

            // 2026-11-21 Steve Peng：偵測框可能含提示、游標及同列數值。只核對窄面板中的
            // 游標前文字，後面的獨立槽保留原圖，避免把整列當作對話送出。
            foreach(var merged in candidates.Where(b=>b.Width>b.Height*5.5&&b.Width<=b.Height*9))
            {
                var panel=FlatFieldPanel(pixels,merged,canvas);
                if(panel.IsEmpty||panel.Height>merged.Height*2.6)continue;
                var prompt=ReadPanelInk(frame,pixels,panel,merged,excluded,leadingPrompt:true);
                if(prompt.HasLetters) Add(PanelFieldRole.Prompt,new[]{prompt},new[]{merged});
            }

            // 兩列同高、各有當幀分隔記號的名稱，可由同面板及來源原子核對。指標蓋住側邊時
            // 不把找不到完整平底側邊當成名稱不存在。只有兩個分隔點都成立才取各自名稱。
            foreach(var row in seeds.OrderBy(b=>b.Top).GroupByRow(Row))
            {
                var nameSeeds=row.Where(b=>b.Width>=b.Height*2.7).OrderBy(b=>b.Left).ToArray();
                if(nameSeeds.Length!=2 || nameSeeds[1].Left-nameSeeds[0].Right<nameSeeds[0].Height*2.4 ||
                    !SharedFieldBackdrop(pixels,canvas,nameSeeds[0],nameSeeds[1]) ||
                    pixels.HasExtendedRuleBetween(nameSeeds[0],nameSeeds[1])) continue;
                var left=ReadPanelInk(frame,pixels,canvas,nameSeeds[0],excluded);
                var right=ReadPanelInk(frame,pixels,canvas,nameSeeds[1],excluded);
                if(!left.HasLetters||!right.HasLetters||!left.LeadingGraphic)continue;
                int glyph=Math.Min(left.GlyphHeight,right.GlyphHeight);
                if(!HasFieldSeparator(frame,pixels,canvas,left.Body,right.Body.Left,glyph)||
                    !HasFieldSeparator(frame,pixels,canvas,right.Body,canvas.Right,glyph))continue;
                foreach(var field in new[]{left,right})
                    if(!regions.Any(r=>r.VerifiedPanelRole==PanelFieldRole.Name&&
                        ProfileGeometry.ToScreen(r.Bounds,canvas).IntersectsWith(field.Body)))
                        Add(PanelFieldRole.Name,new[]{field},row);
            }

            void Add(PanelFieldRole role, IReadOnlyList<PanelInk> fields, IReadOnlyList<Rectangle> row,
                Rectangle headingPanel = default)
            {
                var bodies = fields.Select(f => f.Body).ToArray();
                var bounds = bodies.Aggregate(Rectangle.Union);
                if (role==PanelFieldRole.StatusLabels)
                {
                    // 2026-11-29 Steve Peng：緊裁的欄位少了 OCR 分離原字所需的留白。
                    // 只把當幀確定同底的兩像素留邊加入來源，畫權仍以各列原字帶為限。
                    var margin=Rectangle.Inflate(bounds,2,2);
                    if (canvas.Contains(margin) && !excluded.Any(margin.IntersectsWith))
                    {
                        var color=pixels.Background(bodies[0]);
                        bool blank=true;
                        for(int y=margin.Top;y<margin.Bottom && blank;y++)
                            for(int x=margin.Left;x<margin.Right;x++)
                                if (!bounds.Contains(x,y) && pixels.Pixel(x,y)!=color) { blank=false; break; }
                        if (blank) bounds=margin;
                    }
                }
                var areas = bodies.Select(b => ProfileGeometry.ToRelative(b,bounds)).ToList();
                // 只攜帶該標題面板自身的留白尺寸。座標與畫權仍使用原筆畫範圍。
                var headingMargin = headingPanel.Contains(bounds) ?
                    (bounds.Left - headingPanel.Left, bounds.Top - headingPanel.Top,
                     headingPanel.Right - bounds.Right, headingPanel.Bottom - bounds.Bottom) : default;
                var bg = pixels.Background(bodies[0]);
                var memberBounds = row.Aggregate(Rectangle.Union);
                // 只取代由同一列原候選造成的舊群，避免把相鄰面板或同一畫面的另段對話拿掉。
                regions.RemoveAll(r =>
                {
                    var outer=ProfileGeometry.ToScreen(r.Bounds,canvas);
                    return Rectangle.Inflate(memberBounds,5,5).Contains(outer) &&
                           bodies.Any(outer.IntersectsWith) && (role!=PanelFieldRole.Name ||
                               outer.Left >= bounds.Left - bounds.Height * 1.5 && outer.Left <= bounds.Right);
                });
                bool menu = role is PanelFieldRole.HorizontalOptions or PanelFieldRole.VerticalOptions or PanelFieldRole.StatusLabels;
                regions.Add(new TranslationRegion {
                    AutomaticallyDetected=true,TextOnlyDetection=true,Bounds=ProfileGeometry.ToRelative(bounds,canvas),
                    Name=role==PanelFieldRole.StatusLabels?"狀態文字":role==PanelFieldRole.HorizontalOptions?"水平選項":menu?"垂直選項":"獨立文字欄",
                    Kind=menu?RegionKind.Menu:RegionKind.Dialogue,
                    VerifiedPanelRole=role,HeadingMargin=headingMargin,DetectorTextAreas=areas,DetectorSafeAreas=areas.ToList(),
                    PanelOptionCursor=menu && fields.Count(f=>f.Pointer)==1
                        ? fields.First(f=>f.Pointer).GraphicBounds : Rectangle.Empty,
                    AutomaticTextScore=CalculateTextGroupScore(bounds,bodies,frame.Size).Total,
                    PanelColorArgb=bg.ToArgb(),Style=new OverlayStyle {BackgroundArgb=bg.ToArgb(),
                        ForegroundArgb=bg.GetBrightness()>.5?Color.Black.ToArgb():Color.White.ToArgb()}
                });
                probe?.Invoke(bounds, "verified_panel_" + role);
            }

            // 2026-11-22 Steve Peng：小裁圖可能截斷同面板的手形，讓相鄰選項誤收一部分手形。
            // 只在當幀獨立連通圖元補全且兩側文字仍可確認時，重讀受影響選項。
            void CompleteHorizontalPointer(Rectangle panel, PanelInk[] options, int unit)
            {
                int at = Array.FindIndex(options, item => item.Pointer && !item.GraphicBounds.IsEmpty);
                if (at < 0 || options.Count(item => item.Pointer) != 1) return;
                var known = options[at].GraphicBounds;
                var area = Rectangle.Intersect(panel, Rectangle.Inflate(known, unit, 0));
                if (area.Width <= known.Width || area.Height < 3) return;
                var bg = pixels.Background(options[at].Body);
                var mask = new byte[area.Width * area.Height];
                for (int y = 0; y < area.Height; y++)
                    for (int x = 0; x < area.Width; x++)
                        if (!pixels.IsBackdrop(area.X + x, area.Y + y, bg, null)) mask[y * area.Width + x] = 1;
                var feature = new RegionChangeDetector.Feature { Width = area.Width, Height = area.Height, Pixels = mask };
                var localKnown = known;
                localKnown.Offset(-area.X, -area.Y);
                var markers = RegionChangeDetector.Components(feature, diagonal: true)
                    .Select(points => (Points: points, Bounds: RegionCursorAnalysis.ComponentBounds(points)))
                    .Where(part => part.Bounds.Width > known.Width && part.Bounds.Width <= part.Bounds.Height * 2.3 &&
                        part.Bounds.Height >= known.Height * .85 &&
                        Rectangle.Intersect(part.Bounds, localKnown).Width >= known.Width * .85 &&
                        part.Points.Count >= part.Bounds.Width * part.Bounds.Height * .42 &&
                        part.Points.GroupBy(point => pixels.Pixel(area.X + point.X, area.Y + point.Y).ToArgb())
                            .Count(color => color.Count() >= part.Points.Count * .10) >= 3).ToArray();
                if (markers.Length != 1) return;
                var marker = markers[0].Bounds;
                marker.Offset(area.Location);
                if (options[at].Body.IntersectsWith(marker)) return;
                var revised = (PanelInk[])options.Clone();
                for (int i = 0; i < options.Length; i++)
                {
                    if (!options[i].Body.IntersectsWith(marker)) continue;
                    var field = options[i].Body;
                    var left = field.Left + field.Width / 2 < marker.Left;
                    var right = field.Left + field.Width / 2 >= marker.Right;
                    if (!left && !right) return;
                    var separate = left ? Rectangle.FromLTRB(panel.Left, panel.Top, marker.Left, panel.Bottom) :
                        Rectangle.FromLTRB(marker.Right, panel.Top, panel.Right, panel.Bottom);
                    var item = ReadPanelInk(frame, pixels, separate, Rectangle.Intersect(field, separate), excluded);
                    if (!item.HasLetters || !Row(options[at].Body, item.Body) || item.Body.IntersectsWith(marker)) return;
                    revised[i] = item;
                }
                revised[at] = revised[at] with { GraphicBounds = marker };
                revised.CopyTo(options, 0);
            }
        }

        private static IEnumerable<List<Rectangle>> GroupByRow(this IEnumerable<Rectangle> boxes,Func<Rectangle,Rectangle,bool> sameRow)
        {
            var rows=new List<List<Rectangle>>();
            foreach(var box in boxes)
            {
                var row=rows.FirstOrDefault(r=>r.All(p=>sameRow(p,box)));
                if(row==null)rows.Add(new List<Rectangle>{box});
                else row.Add(box);
            }
            return rows;
        }

        private static bool SharedFieldBackdrop(TextPanelMap pixels,Rectangle canvas,Rectangle left,Rectangle right)
        {
            var bg=pixels.Background(left);
            if(bg.IsEmpty || !pixels.IsBackdrop(right.Left+right.Width/2,
                Math.Max(0,right.Top-right.Height/4),bg,null) &&
                !pixels.IsBackdrop(right.Left+right.Width/2,Math.Min(canvas.Bottom-1,right.Bottom+right.Height/4),bg,null))
                return false;
            int h=Math.Max(left.Height,right.Height), gap=Math.Max(4,h/4);
            int from=left.Left+left.Width/3,to=right.Left+right.Width/2;
            foreach(int y in new[]{Math.Min(left.Top,right.Top)-gap,Math.Max(left.Bottom,right.Bottom)+gap})
            {
                if(y<1||y>=canvas.Bottom-1)continue;
                bool all=true;
                for(int x=from;x<=to&&all;x++)
                    all=pixels.IsBackdrop(x,y-1,bg,null)&&pixels.IsBackdrop(x,y,bg,null)&&pixels.IsBackdrop(x,y+1,bg,null);
                if(all)return true;
            }
            return false;
        }

        internal static Rectangle FlatFieldPanel(TextPanelMap pixels,Rectangle anchor,Rectangle canvas, int paragraphGapY = -1)
        {
            var bg=pixels.Background(anchor);
            if(bg.IsEmpty) return Rectangle.Empty;
            bool Back(int x,int y)=>pixels.IsBackdrop(x,y,bg,null);
            int x=anchor.Left+anchor.Width/2, offset=Math.Max(3,anchor.Height/4);
            Rectangle best=Rectangle.Empty;
            // 2026-11-28 Steve Peng：實際相鄰正文列有間隙時，追加當幀探測列。
            // 仍用原底色容差與兩側框線證據；裝飾圓角不能縮掉正文。
            var probes = paragraphGapY < 0
                ? new[]{anchor.Top-offset,anchor.Bottom+offset,anchor.Top-offset*2,anchor.Bottom+offset*2}
                : new[]{paragraphGapY,anchor.Top-offset,anchor.Bottom+offset,anchor.Top-offset*2,anchor.Bottom+offset*2};
            foreach(int y in probes)
            {
                if(y<1||y>=canvas.Height-1||!Back(x,y))continue;
                int l=x,r=x+1;
                while(l>0&&Back(l-1,y))l--;
                while(r<canvas.Width&&Back(r,y))r++;
                if(l==0||r==canvas.Width||l>anchor.Left||r<anchor.Right||r-l<anchor.Width+offset*3)continue;
                var left=Edge(l,1);
                var right=Edge(r-1,-1);
                if(left.IsEmpty||right.IsEmpty||Math.Abs(left.Top-right.Top)>offset||Math.Abs(left.Bottom-right.Bottom)>offset)
                    continue;
                int top=Math.Max(left.Top,right.Top),bottom=Math.Min(left.Bottom,right.Bottom);
                if(top>anchor.Top+offset||bottom<anchor.Bottom-offset||bottom-top<anchor.Height||
                    bottom-top>canvas.Height*.83)continue;
                var found=Rectangle.FromLTRB(l+1,top+1,r-1,bottom-1);
                if((long)found.Width*found.Height>(long)best.Width*best.Height) best=found;

                Rectangle Edge(int side,int direction)
                {
                    Rectangle result=Rectangle.Empty;
                    for(int d=2;d<=Math.Min((r-l)/4,offset*7);d+=Math.Max(3,offset/2))
                    {
                        int probe=side+direction*d,a=y,b=y+1;
                        while(a>0&&Back(probe,a-1))a--;
                        while(b<canvas.Height&&Back(probe,b))b++;
                        if(a>0 && b<canvas.Height && a<=anchor.Top+offset && b>=anchor.Bottom-offset && b-a>result.Height)
                            result=new Rectangle(probe,a,1,b-a);
                        // A full vertical background span near the edge is enough for this flank.
                        if(y != paragraphGapY && result.Height>=offset*14)break;
                    }
                    return result;
                }
            }
            return best;
        }

        private sealed record PanelInk(Rectangle Body,bool HasLetters,bool LeadingGraphic,bool Pointer,int GlyphHeight=0,Rectangle GraphicBounds=default);

        private static PanelInk ReadPanelInk(Bitmap frame,TextPanelMap panelMap,Rectangle panel,Rectangle seed,
            IReadOnlyList<Rectangle> excluded,bool leadingPrompt=false,List<PanelInk> splitOptions=null,
            IReadOnlyList<Rectangle> horizontalPeers=null,Rectangle? sampleBounds=null,bool allowShaftedPointer=false)
        {
            // 濁點和半濁點會超出主筆畫上緣。先取同面板字高比例的上下文，最後仍只輸出實際筆畫。
            var domain=Rectangle.Intersect(Rectangle.FromLTRB(seed.Left-2,seed.Top-Math.Max(2,seed.Height/4),
                seed.Right+2,seed.Bottom+Math.Max(2,seed.Height/12)),panel);
            if(domain.Width<3||domain.Height<3)return new(Rectangle.Empty,false,false,false);
            Color bg=panelMap.Background(seed,sampleBounds);
            if (sampleBounds.HasValue && bg.IsEmpty) return new(Rectangle.Empty,false,false,false);
            var mask=new byte[domain.Width*domain.Height];
            for(int y=0;y<domain.Height;y++)for(int x=0;x<domain.Width;x++)
                if(!panelMap.IsBackdrop(domain.Left+x,domain.Top+y,bg,null))mask[y*domain.Width+x]=1;
            var feature=new RegionChangeDetector.Feature {Width=domain.Width,Height=domain.Height,Pixels=mask,HasText=true};
            var connected=RegionChangeDetector.Components(feature,diagonal:true).Where(p=>p.Count>=5)
                .Select(p=>(Points:p,Bounds:RegionCursorAnalysis.ComponentBounds(p))).ToArray();
            bool MarkerShape(List<Point> points, Rectangle shape) =>
                RegionCursorAnalysis.IsPointer(points,shape) || RegionCursorAnalysis.PointerWithAlignedSpine(points,shape) ||
                allowShaftedPointer && connected.All(part => part.Bounds.Left >= shape.Left) &&
                    IsShaftedRightPointer(points,shape);
            var graphics=connected.Where(g=>g.Bounds.Height>=seed.Height*.44 &&
                (MarkerShape(g.Points,g.Bounds)||
                 g.Points.GroupBy(p=>
                 {
                     var c=panelMap.Pixel(domain.Left+p.X,domain.Top+p.Y);
                     int r=c.R/32,g=c.G/32,b=c.B/32;
                     // 同一灰階字的明暗邊緣不可當成多色圖元；仍檢查指標外形及排除範圍。
                     return sampleBounds.HasValue && r==g && g==b ? -1 : r*64+g*8+b;
                  }).Count(t=>t.Count()>=g.Points.Count*.10)>=(g.Bounds.Width<=g.Bounds.Height*1.3 &&
                     g.Bounds.Width>=g.Bounds.Height*.55 &&
                     g.Points.Count>=g.Bounds.Width*g.Bounds.Height*.68?2:3))).ToArray();
            bool PointerShape(List<Point> points, Rectangle bounds) =>
                MarkerShape(points, bounds) ||
                bounds.Width > bounds.Height * .9 && bounds.Width < bounds.Height * 2.3 &&
                    points.Count >= bounds.Width * bounds.Height * .42;
            bool pointer = graphics.Any(g => PointerShape(g.Points, g.Bounds));
            foreach(var g in graphics)foreach(var p in g.Points)mask[p.Y*domain.Width+p.X]=0;
            var text=connected.Except(graphics).ToArray();
            // 2026-11-22 Steve Peng：指標可能令相鄰選項合成一框。只在同面板有單一已確認指標，
            // 全部正文各在指標兩側且兩側能獨立核對為真文字時，恢復原本的兩個項目。
            if (splitOptions != null && graphics.Length == 1 && text.Length > 0)
            {
                var graphic = graphics[0];
                var marker = graphic.Bounds;
                bool hasMarker = pointer;
                bool isolatedMarker = false;
                int InkColor(Point p) => panelMap.Pixel(domain.Left + p.X, domain.Top + p.Y).ToArgb();
                // 2026-11-28 Steve Peng：合併文字的手形也可能通過粗外形門檻。優先以當幀
                // 已分離文字的顏色和手形多色輪廓定位分界，再核對完整選項。
                var letterInk = text.SelectMany(t => t.Points).Select(InkColor).Distinct().Take(2).ToArray();
                if (letterInk.Length == 1)
                {
                    var outline = graphic.Points.Where(p => InkColor(p) != letterInk[0]).ToList();
                    if (outline.Select(InkColor).Distinct().Take(2).Count() == 2)
                    {
                        var isolated = RegionCursorAnalysis.ComponentBounds(outline);
                        if (isolated.Width < marker.Width &&
                            PointerShape(graphic.Points.Where(isolated.Contains).ToList(), isolated))
                        {
                            isolatedMarker = hasMarker = true;
                            marker = isolated;
                        }
                    }
                }
                if (hasMarker && text.All(t => t.Bounds.Right <= marker.Left || t.Bounds.Left >= marker.Right))
                {
                    var visible = text.SelectMany(t => t.Points).Concat(graphic.Points).ToArray();
                    var before = visible.Where(p => p.X < marker.Left).ToList();
                    var after = visible.Where(p => p.X >= marker.Right).ToList();
                    if (before.Count > 0 || after.Count > 0)
                    {
                        marker.Offset(domain.Location);
                        bool ReadSide(List<Point> points, Rectangle side, out PanelInk item)
                        {
                            item = null;
                            if (points.Count == 0) return isolatedMarker;
                            var bounds = RegionCursorAnalysis.ComponentBounds(points);
                            bounds.Offset(domain.Location);
                            // 相鄰模型框已證實這段筆畫時，勿把被截到的字尾再算成一項。
                            if (horizontalPeers?.Any(peer => peer.Contains(bounds)) == true) return true;
                            var part = ReadPanelInk(frame, panelMap, side, bounds, excluded);
                            if (!part.HasLetters || !side.Contains(part.Body)) return false;
                            item = part;
                            return true;
                        }
                        if (ReadSide(before, Rectangle.FromLTRB(panel.Left, panel.Top, marker.Left, panel.Bottom), out var left) &&
                            ReadSide(after, Rectangle.FromLTRB(marker.Right, panel.Top, panel.Right, panel.Bottom), out var right))
                        {
                            if (left != null) splitOptions.Add(right != null ? left : left with { Pointer = true, GraphicBounds = marker });
                            if (right != null) splitOptions.Add(right with { Pointer = true, GraphicBounds = marker });
                        }
                    }
                }
            }
            if(leadingPrompt)
            {
                var dividers=graphics.Where(g=>g.Bounds.Left>=seed.Height*.9&&g.Bounds.Left<domain.Width*.43&&
                    (RegionCursorAnalysis.IsPointer(g.Points,g.Bounds)||RegionCursorAnalysis.PointerWithAlignedSpine(g.Points,g.Bounds)||
                     g.Bounds.Width>=g.Bounds.Height*1.2&&g.Points.Count>=g.Bounds.Width*g.Bounds.Height*.45)).ToArray();
                if(dividers.Length!=1)return new(Rectangle.Empty,false,false,pointer);
                var divider=dividers[0].Bounds;
                var slots=text.Where(t=>t.Bounds.Left>=divider.Right&&t.Bounds.Height>=seed.Height*.3)
                    .OrderBy(t=>t.Bounds.Left).ToArray();
                if(!slots.Zip(slots.Skip(1),(a,b)=>b.Bounds.Left-a.Bounds.Right).Any(gap=>gap>=seed.Height*.22))
                    return new(Rectangle.Empty,false,false,pointer);
                foreach(var t in text.Where(t=>t.Bounds.Right>divider.Left))
                    foreach(var p in t.Points)mask[p.Y*domain.Width+p.X]=0;
                text=text.Where(t=>t.Bounds.Right<=divider.Left).ToArray();
            }
            if(text.Length==0)return new(Rectangle.Empty,false,false,pointer);
            var inner=text.Select(c=>c.Bounds).Aggregate(Rectangle.Union);
            var body=inner;body.Offset(domain.Location);
            if(excluded?.Any(body.IntersectsWith)==true||graphics.Any(g=>g.Bounds.IntersectsWith(inner))||
                body.Height>seed.Height*1.14||body.Width<Math.Max(3,body.Height*.38))
                return new(Rectangle.Empty,false,false,pointer);
            feature=new RegionChangeDetector.Feature{Width=domain.Width,Height=domain.Height,Pixels=mask,HasText=true,TextAreas=new[]{ProfileGeometry.ToRelative(inner,new Rectangle(Point.Empty,domain.Size))}};
            bool hasLetters=TextRegionMap.SelectAutomatic(feature,requireRowSupport:true,diagonal:true).HasText ||
                TextRegionMap.SelectAutomatic(feature,requireRowSupport:true).HasText;
            bool leading=graphics.Any(g=>g.Bounds.Right<=inner.Left&&inner.Left-g.Bounds.Right<=body.Height*.6);
            // 指標可被偵測框左邊截斷。只在有分離多色圖元、相鄰真文字時接受其結構證據。
            pointer|=leading&&graphics.Any(g=>g.Bounds.Left==0&&g.Bounds.Right<=inner.Left&&
                g.Bounds.Width<g.Bounds.Height*.9&&inner.Left-g.Bounds.Right<=body.Height*.6);
            int glyph= text.Where(c=>c.Bounds.Height>=inner.Height*.5).Select(c=>c.Bounds.Height).DefaultIfEmpty(inner.Height).Max();
            var graphicBounds=graphics.Select(g=>g.Bounds).DefaultIfEmpty().Aggregate(Rectangle.Union);
            if(!graphicBounds.IsEmpty){graphicBounds.Offset(domain.Location);graphicBounds.Inflate(1,0);}
            return new(body,hasLetters,leading,pointer,glyph,graphicBounds);
        }

        // 可見的左側短柄必須置中且密實。只用右側箭頭本體套既有指標外形判定。
        private static bool IsShaftedRightPointer(List<Point> points, Rectangle bounds)
        {
            if (bounds.Width < bounds.Height * .65 || bounds.Width > bounds.Height * 1.45) return false;
            int spine = points.GroupBy(p => p.X).Where(col => col.Count() >= bounds.Height * .9)
                .Select(col => col.Key).DefaultIfEmpty(bounds.Left).Min();
            if (spine <= bounds.Left || spine - bounds.Left > bounds.Width / 2) return false;
            var shaft = points.Where(p => p.X < spine).ToList();
            var stem = RegionCursorAnalysis.ComponentBounds(shaft);
            int margin = bounds.Height / 4;
            if (stem.Top < bounds.Top + margin || stem.Bottom > bounds.Bottom - margin ||
                shaft.Count < stem.Width * stem.Height * .85) return false;
            return RegionCursorAnalysis.IsPointer(points.Where(p => p.X >= spine).ToList(),
                Rectangle.FromLTRB(spine,bounds.Top,bounds.Right,bounds.Bottom));
        }

        private static bool HasFieldSeparator(Bitmap frame,TextPanelMap pixels,Rectangle panel,Rectangle label,int limit,int unit) =>
            !FindFieldSeparator(frame,pixels,panel,label,limit,unit).IsEmpty;

        private static Rectangle FindFieldSeparator(Bitmap frame,TextPanelMap pixels,Rectangle panel,Rectangle label,int limit,int unit)
        {
            int left=label.Right+unit/3,right=Math.Min(limit-unit/5,label.Right+unit*8);
            int top=Math.Max(panel.Top,label.Top),bottom=Math.Min(panel.Bottom,label.Bottom);
            if(right<=left||bottom<=top)return Rectangle.Empty;
            var bg=pixels.Background(label);
            int start=-1;
            for(int x=left;x<=right;x++)
            {
                bool ink=false;
                if(x<right)for(int y=top;y<bottom&&!ink;y++)ink=!pixels.IsBackdrop(x,y,bg,null);
                if(ink){if(start<0)start=x;continue;}
                if(start<0)continue;
                var mark=Rectangle.FromLTRB(start,top,x,bottom);
                start=-1;
                if(mark.Width<=unit*.37&&HasColumnSeparatorInk(frame,pixels,label,mark,unit))return mark;
            }
            return Rectangle.Empty;
        }


        // 已拒收的單一高分框內，左側須有獨立多色圖元，且其右側可由像素字的對角連接證明整行。
        // 回傳遮罩切線，只供原框映射。不能單用墨跡顏色、長寬或模型分數放行。
        private static int? RecoverTextBesideEdgeGraphic(RegionChangeDetector.Feature source)
        {
            var parts = RegionChangeDetector.Components(source).Where(points => points.Count >= 4)
                .Select(points => (Points: points, Left: points.Min(p => p.X), Right: points.Max(p => p.X) + 1,
                    Height: points.Max(p => p.Y) - points.Min(p => p.Y) + 1)).ToArray();
            var edge = parts.Where(part => part.Left <= source.Height / 4 && part.Right <= source.Width / 3 &&
                part.Height >= source.Height * .5 && part.Right - part.Left <= part.Height * 1.6 &&
                part.Points.GroupBy(p => source.Luminance[p.Y * source.Width + p.X] / 32)
                    .Count(tone => tone.Count() >= part.Points.Count * .08) >= 3).ToArray();
            if (edge.Length != 1) return null;
            int trim = edge[0].Right + 1;
            if (parts.Any(part => part.Points != edge[0].Points && part.Left < trim)) return null;
            int width = source.Width - trim;
            var pixels = new byte[width * source.Height];
            for (int y = 0; y < source.Height; y++)
                Array.Copy(source.Pixels, y * source.Width + trim, pixels, y * width, width);
            var body = new RegionChangeDetector.Feature { Width = width, Height = source.Height, Pixels = pixels,
                HasText = true, TextAreas = new[] { new RectangleF(0, 0, 1, 1) } };
            return TextRegionMap.SelectAutomatic(body, requireRowSupport: true, diagonal: true).HasText ? trim : null;
        }

        // 從當幀原圖檢查短框的主要筆畫與正文的字高、字色。只確認文字支持，無法辨認字元；
        // 只分析通過高分及幾何條件的短框，不取得模型機率圖，也不保留影像或遮罩。
        private static bool HasShortTextInk(Bitmap frame, TextPanelMap panels, Rectangle owner, Rectangle candidate, int glyphHeight)
        {
            var foreground = panels.Colors(owner).Foreground;
            if (foreground.IsEmpty) return false;
            using var crop = frame.Clone(candidate, PixelFormat.Format24bppRgb);
            var region = new TranslationRegion { PanelColorArgb = panels.Background(candidate).ToArgb() };
            var evidence = RegionChangeDetector.Analyze(crop, region);
            if (!evidence.HasText || evidence.Width != crop.Width || evidence.Height != crop.Height) return false;
            // 像素字的斜向轉折可能拆成數個連通部件；同一短框用有效筆畫聯集量測。
            var ink = RegionChangeDetector.Components(evidence).Where(points => points.Count >= 4)
                .SelectMany(points => points).ToArray();
            if (ink.Length == 0) return false;
            int height = ink.Max(point => point.Y) - ink.Min(point => point.Y) + 1;
            int width = ink.Max(point => point.X) - ink.Min(point => point.X) + 1;
            if (height < glyphHeight * .6 || height > glyphHeight / .6 || ink.Length >= (long)width * height * .82)
                return false;
            int matched = ink.Count(point => panels.IsBackdrop(candidate.X + point.X, candidate.Y + point.Y, foreground, null));
            return matched >= ink.Length * .75;
        }

        // 只確認由兩個上下對齊、同字色的小筆畫組成的欄間分隔。字高以同列可信正文為準。
        private static bool HasColumnSeparatorInk(Bitmap frame, TextPanelMap panels, Rectangle owner, Rectangle candidate, int glyphHeight)
        {
            var foreground = panels.Colors(owner).Foreground;
            if (foreground.IsEmpty) return false;
            using var crop = frame.Clone(candidate, PixelFormat.Format24bppRgb);
            var evidence = RegionChangeDetector.Analyze(crop,
                new TranslationRegion { PanelColorArgb = panels.Background(candidate).ToArgb() });
            if (!evidence.HasText) return false;
            var marks = RegionChangeDetector.Components(evidence, diagonal: true).Where(points => points.Count >= 4)
                .Select(points => (Points: points, Bounds: Rectangle.FromLTRB(points.Min(p => p.X), points.Min(p => p.Y),
                    points.Max(p => p.X) + 1, points.Max(p => p.Y) + 1)))
                .OrderBy(mark => mark.Bounds.Top).ToArray();
            if (marks.Length != 2) return false;
            var upper = marks[0].Bounds;
            var lower = marks[1].Bounds;
            int aligned = Math.Min(upper.Right, lower.Right) - Math.Max(upper.Left, lower.Left);
            return upper.Bottom < lower.Top && Math.Max(upper.Height, lower.Height) <= glyphHeight * .5 &&
                Rectangle.Union(upper, lower).Width <= glyphHeight * .4 &&
                aligned >= Math.Min(upper.Width, lower.Width) * .75 &&
                marks.All(mark => mark.Points.Count(point => panels.IsBackdrop(
                    candidate.X + point.X, candidate.Y + point.Y, foreground, null)) >= mark.Points.Count * .75);
        }

        // 輸入當幀原圖及對應的模型／補邊框；只有圖元與正文橫向可分開才回傳正文側。
        // 以既有原圖大型圖元檢查（含內嵌文字保護）確認整側；證據不足時保持原分組，不推測人臉或固定位置。
        private static Rectangle FindDialogueBody(Bitmap crop, Rectangle outer, Color panel,
            Rectangle[] raw, Rectangle[] complete, Rectangle[] pending, IReadOnlyList<Rectangle> excluded)
        {
            if (raw.Length < 3) return Rectangle.Empty;
            var ordered = raw.OrderBy(r => r.Left).ToArray();
            int edge = ordered[0].Right, gap = 0, divider = 0;
            foreach (var box in ordered.Skip(1))
            {
                if (box.Left - edge > gap)
                { gap = box.Left - edge; divider = edge + gap / 2; }
                edge = Math.Max(edge, box.Right);
            }
            int rowHeight = raw.Select(r => r.Height).Order().ElementAt(raw.Length / 2);
            if (gap < rowHeight * .5) return Rectangle.Empty;

            var left = Rectangle.FromLTRB(outer.Left, outer.Top, divider, outer.Bottom);
            var right = Rectangle.FromLTRB(divider, outer.Top, outer.Right, outer.Bottom);
            // 與正式對話分類同樣取長橫排作段落支持；不把短選項當成正文。
            bool Paragraph(Rectangle side) => MergeTextLines(raw.Where(side.Contains).ToList())
                .Count(row => row.Width >= row.Height * 6) >= 2;
            bool leftBody = Paragraph(left), rightBody = Paragraph(right);
            if (leftBody == rightBody) return Rectangle.Empty;

            var body = leftBody ? left : right;
            var keep = Enumerable.Range(0, raw.Length).Where(i => body.Contains(raw[i]))
                .Select(i => complete[i]).Concat(pending.Where(body.Contains)).Aggregate(Rectangle.Union);
            var sideAtoms = raw.Where(b => !body.Contains(b)).ToArray();
            var view = new TranslationRegion { PanelColorArgb = panel.ToArgb(),
                DetectorTextAreas = new() { new(0, 0, 1, 1) },
                DetectorSafeAreas = complete.Select(b => ProfileGeometry.ToRelative(b, outer)).ToList(),
                MatchedGraphics = excluded?.Where(outer.IntersectsWith)
                    .Select(b => ProfileGeometry.ToRelative(Rectangle.Intersect(b, outer), outer)).ToArray() };
            var feature = RegionChangeDetector.Analyze(crop, view, monitored: true);
            var domain = new Rectangle(0, 0, feature.Width, feature.Height);
            bool confirmed = false;
            TextRegionMap.Select(feature, view, hole =>
            {
                var graphic = ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(hole, domain), outer);
                confirmed |= !graphic.IntersectsWith(keep) &&
                    sideAtoms.All(b => graphic.Contains(b.Left + b.Width / 2, b.Top + b.Height / 2)) &&
                    pending.All(b => body.Contains(b) || graphic.Contains(b));
            }, holesOnly: true, wholeGraphicComponents: true);
            return confirmed ? body : Rectangle.Empty;
        }

        // 2026-10-28 Steve Peng：原行篩選把多列左端單字視為一個直向非文字物件，後續已無字形可補。
        // 輸入保留行、被拒原候選及當幀排除孔；僅把同面板、同字色且完整落於既有行帶的原圖元件補回。
        // 不建立新文字群、不提升模型分數、不聯集整個拒絕框。Bitmap／Feature只在本次呼叫存活。
        // ponytail: 僅補至少兩列已有正文支持的側邊堆疊候選；獨立直排來源須另行驗證，不能藉此放行圖案。
        private static void RestoreSupportedFragments(Bitmap frame,List<(Rectangle Raw,Rectangle Geometry)> kept,
            (Rectangle Raw,Rectangle Geometry)[] rejected,TextPanelMap panels,IReadOnlyList<Rectangle> excluded)
        {
            var original=kept.ToArray();
            foreach(var owner in rejected)
            {
                var supports=original.Select((source,index)=>(source,index)).Where(item=>
                    owner.Geometry.IntersectsWith(item.source.Geometry)&&owner.Raw.Height>item.source.Geometry.Height*1.5&&
                    owner.Raw.Width<=item.source.Geometry.Height*1.5&&
                    panels.SamePanel(owner.Geometry,item.source.Geometry,Rectangle.Union(owner.Raw,item.source.Raw))).ToArray();
                if(supports.Length<2)continue;
                using var crop=frame.Clone(owner.Geometry,PixelFormat.Format24bppRgb);
                var region=new TranslationRegion{PanelColorArgb=Form1.SampleProfilePanelColor(crop).ToArgb(),
                    MatchedGraphics=excluded?.Select(b=>Rectangle.Intersect(b,owner.Geometry)).Where(b=>b.Width>0&&b.Height>0)
                        .Select(b=>ProfileGeometry.ToRelative(b,owner.Geometry)).ToArray()};
                var feature=RegionChangeDetector.Analyze(crop,region,monitored:true);
                if(feature.Width!=crop.Width||feature.Height!=crop.Height)continue;
                foreach(var points in RegionChangeDetector.Components(feature).Where(p=>p.Count>=4))
                {
                    var local=Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1);
                    if(local.Left==0||local.Top==0||local.Right==crop.Width||local.Bottom==crop.Height)continue;
                    var box=new Rectangle(local.X+owner.Geometry.X,local.Y+owner.Geometry.Y,local.Width,local.Height);
                    foreach(var support in supports)
                    {
                        var row=support.source.Geometry;
                        if(box.Top<row.Top||box.Bottom>row.Bottom||box.Height<3||row.Contains(box))continue;
                        var foreground=panels.Colors(row).Foreground;
                        bool core=points.Any(p=>{
                            var color=panels.Pixel(p.X+owner.Geometry.X,p.Y+owner.Geometry.Y);
                            return Math.Max(Math.Abs(color.R-foreground.R),Math.Max(Math.Abs(color.G-foreground.G),Math.Abs(color.B-foreground.B)))<=region.BackgroundTolerance;
                        });
                        if(!core)continue;
                        var current=kept[support.index];kept[support.index]=(current.Raw,Rectangle.Union(current.Geometry,box));
                        DiagnosticLog.Write("region.support_restored",new{source=owner.Raw,target=current.Raw,component=box,policy=1});
                    }
                }
            }
        }

        // 2026-10-28 Steve Peng：原距離連接群將同面板兩欄合成單張送圖。
        // 輸入完整文字原子與同群字高；只有整段投影留白、兩側多行對齊均成立才給兩個來源域。
        // 保留同一region生命週期及上限，不猜選單類型／列數；單句空格或跨隙原子維持整段。
        // 2026-11-28 Steve Peng：兩列狀態值的相鄰隊伍曾經被同底色的群組連成一塊。
        // 中間必須有完整底色直帶，左右各須有當幀比值和文字證據。空白本身不當作語意分隔。
        // 2026-11-29 Steve Peng：在同一面板中只用當幀留白、對齊標籤及成對的右側比值辨識靜態欄位。
        // 比值不送出、不授畫權。左側仍要在回貼時獨立核對原文及實際筆畫。
        private static IEnumerable<(Rectangle[] Members,PanelInk[] Labels)> FindStatusLabels(
            TextPanelMap pixels,Rectangle canvas,Rectangle[] candidates,IReadOnlyList<Rectangle> excluded)
        {
            var seeds=candidates.Where(box=>canvas.Contains(box) && box.Height>=12 &&
                box.Height<canvas.Height/6 && box.Width>=box.Height*1.6 && box.Width<=box.Height*5).ToArray();
            if (seeds.Length<5) yield break;
            var tested=new HashSet<Rectangle>();
            foreach (var seed in seeds.OrderBy(box=>box.Left).ThenBy(box=>box.Top))
            {
                if (tested.Contains(seed)) continue;
                var members=seeds.Where(box=>Math.Abs(box.Left-seed.Left)<=seed.Height/5 &&
                    Math.Abs(box.Height-seed.Height)<=seed.Height*.29).OrderBy(box=>box.Top).ToArray();
                if (members.Length is <5 or >12) continue;
                foreach (var member in members) tested.Add(member);
                int glyph=members.Select(box=>box.Height).Order().ElementAt(members.Length/2);
                var labelArea=members.Aggregate(Rectangle.Union);
                if (labelArea.Width>4*glyph || labelArea.Height>14*glyph) continue;
                // 2026-11-29 Steve Peng：人物在同一面板右側時，舊的整塊平底範圍會在人物左邊停止。
                // 只用目前的同列空白帶與兩列獨立比值驗證欄位，畫權仍限於左側原文字。
                var background=pixels.Background(labelArea);
                var counts=new Dictionary<Color,int>();
                int inkCount=0;
                for(int y=labelArea.Top;y<labelArea.Bottom;y++)
                for(int x=labelArea.Left;x<labelArea.Right;x++)
                {
                    var color=pixels.Pixel(x,y);
                    if (color==background) continue;
                    counts[color]=counts.GetValueOrDefault(color)+1;
                    inkCount++;
                }
                if (counts.Count!=1 || inkCount*2>=labelArea.Width*labelArea.Height) continue;
                var foreground=counts.Keys.Single();
                var rows=new List<Rectangle>();
                for(int y=labelArea.Top;y<labelArea.Bottom;y++)
                {
                    int left=labelArea.Right,right=labelArea.Left;
                    for(int x=labelArea.Left;x<labelArea.Right;x++)
                        if (pixels.Pixel(x,y)==foreground) {left=Math.Min(left,x);right=x+1;}
                    if (right-left<=1) continue;
                    var inkRow=Rectangle.FromLTRB(left,y,right,y+1);
                    if (rows.Count>0 && y-rows[^1].Bottom<=Math.Max(1,glyph/8))
                        rows[^1]=Rectangle.Union(rows[^1],inkRow);
                    else rows.Add(inkRow);
                }
                var labels=rows.Where(row=>row.Height>=glyph*.39 && row.Height<=glyph*1.25 &&
                    row.Width>=row.Height*1.5 && members.Any(box=>
                        Rectangle.Intersect(box,row).Height>=row.Height*.7) &&
                    !(excluded?.Any(row.IntersectsWith)==true)).ToArray();
                if (labels.Length<5 || labels.Max(row=>row.Left)-labels.Min(row=>row.Left)>glyph/3) continue;
                var ratioWitness=new List<Rectangle>();
                foreach (var label in labels)
                {
                    int margin=Math.Max(2,label.Height/5);
                    var band=Rectangle.Intersect(canvas,Rectangle.FromLTRB(labelArea.Right,label.Top-margin,
                        labelArea.Right+glyph*8,label.Bottom+margin));
                    if (band.Width<label.Height*4) continue;
                    var signal=new byte[band.Width*band.Height];
                    int gap=Math.Max(2,label.Height/3);
                    bool separate=true;
                    for(int y=0;y<band.Height;y++)
                    for(int x=0;x<band.Width;x++)
                    {
                        if (pixels.Pixel(band.Left+x,band.Top+y)!=foreground) continue;
                        if (x<gap) separate=false;
                        signal[y*band.Width+x]=1;
                    }
                    if (!separate) continue;
                    var currentInk=new RegionChangeDetector.Feature { Width=band.Width,Height=band.Height,Pixels=signal };
                    (Rectangle Bounds, int Count) BoundsOf(List<Point> points) =>
                        (RegionCursorAnalysis.ComponentBounds(points),points.Count);
                    Rectangle[] Ratios((Rectangle Bounds, int Count)[] operands) =>
                        AutoTranslationController.ReadRatioInkRows(operands,band.Width,band.Height,label.Height)
                            .Distinct().Take(2).ToArray();
                    var pieces=RegionChangeDetector.Components(currentInk).Select(BoundsOf).ToArray();
                    var ratios=Ratios(pieces);
                    // 2026-11-29 Steve Peng：保留分離格點作為斜線證據。斜接筆畫只補查實體欄位的
                    // 兩側字形，既不提供數值辨識結果，也不擴大原字的回貼範圍。
                    if (ratios.Length==0)
                    {
                        var diagonal=RegionChangeDetector.Components(currentInk,diagonal:true).Select(BoundsOf)
                            .Where(piece=>piece.Bounds.Height>=label.Height*.45 &&
                                piece.Bounds.Width<=piece.Bounds.Height*1.25 && !pieces.Contains(piece)).ToArray();
                        if (diagonal.Length>0) ratios=Ratios(pieces.Concat(diagonal).ToArray());
                    }
                    if (ratios.Length!=1) continue;
                    var ratio=ratios[0];
                    ratio.Offset(band.Location);
                    if (Rectangle.Intersect(ratio,label).Height>0 ||
                        Math.Abs((ratio.Top+ratio.Bottom)-(label.Top+label.Bottom))>label.Height ||
                        !SharedFieldBackdrop(pixels,canvas,label,ratio)) continue;
                    if (ratioWitness.Any(prior=>Math.Abs(prior.Right-ratio.Right)<=glyph/4 &&
                        ratio.Top-prior.Top>0 && ratio.Top-prior.Top<=glyph*2.5))
                    {
                        yield return (members,labels.Select(row=>new PanelInk(row,true,false,false,row.Height)).ToArray());
                        break;
                    }
                    ratioWitness.Add(ratio);
                }
            }
        }

        private static List<(Rectangle Raw,Rectangle Geometry)>[] SplitStatusColumns(Bitmap frame, TextPanelMap pixels,
            List<(Rectangle Raw,Rectangle Geometry)> group, IReadOnlyList<DetectedText> detections,
            IReadOnlyList<Rectangle> excluded)
        {
            if (group.Count < 7) return null;
            var canvas = new Rectangle(Point.Empty, frame.Size);
            var outer = group.Select(item => item.Raw).Aggregate(Rectangle.Union);
            int glyph = group.Select(item => item.Raw.Height).Order().ElementAt(group.Count / 2);
            if (outer.Width < glyph * 9 || outer.Height < glyph * 3 || outer.Height > glyph * 7) return null;
            var bg = pixels.Background(outer);
            int minBlank = Math.Max(2, glyph / 2);
            int blank = -1;
            var gutters = new List<Rectangle>();
            int edge = outer.Right - outer.Width / 4;
            for (int x = outer.Left + outer.Width / 4; x <= edge; x++)
            {
                bool empty = x != edge;
                for (int y = outer.Top; empty && y < outer.Bottom; y++)
                    empty = pixels.IsBackdrop(x, y, bg, null);
                if (empty) { if (blank < 0) blank = x; }
                else if (blank >= 0)
                {
                    if (x - blank >= minBlank)
                        gutters.Add(Rectangle.FromLTRB(blank, outer.Top, x, outer.Bottom));
                    blank = -1;
                }
            }
            foreach (var gutter in gutters.OrderByDescending(gap => gap.Width))
            {
                int divider = gutter.Left + gutter.Width / 2;
                var domains = new[] { Rectangle.FromLTRB(outer.Left, outer.Top, gutter.Left, outer.Bottom),
                    Rectangle.FromLTRB(gutter.Right, outer.Top, outer.Right, outer.Bottom) };
                var columns = new[] { new List<(Rectangle Raw,Rectangle Geometry)>(),
                    new List<(Rectangle Raw,Rectangle Geometry)>() };
                bool crossing = false;
                foreach (var member in group.Where(item => detections.Any(d => d.Bounds == item.Raw && d.Score >= .97f) &&
                    item.Raw.Width > item.Raw.Height * 1.6))
                {
                    if (member.Raw.Left < divider && member.Raw.Right > divider) { crossing = true; break; }
                    int column = member.Raw.Left < divider ? 0 : 1;
                    columns[column].Add((member.Raw, Rectangle.Intersect(member.Geometry,
                        Rectangle.FromLTRB(domains[column].Left, canvas.Top, domains[column].Right, canvas.Bottom))));
                }
                if (crossing || columns.Any(column => column.Count < 2)) continue;
                bool RatioColumn(List<(Rectangle Raw,Rectangle Geometry)> column)
                {
                    var body = column.Select(item => item.Raw).Aggregate(Rectangle.Union);
                    var domain = Rectangle.Intersect(Rectangle.Inflate(body,0,Math.Max(2,glyph / 4)),canvas);
                    var source = MonitoredRowEvidence.Read(frame, domain, domain.Location, null, null, 36);
                    var areas = column.Select(item => ProfileGeometry.ToRelative(item.Raw, domain)).ToArray();
                    var ratios = AutoTranslationController.FindStandaloneRatioBands(source, areas);
                    return ratios.Length == 2 && ratios[0].Top >= glyph / 2 &&
                        ratios[1].Top - ratios[0].Bottom >= glyph / 2;
                }
                bool separateFields = columns.All(RatioColumn);
                bool safe = true;
                for (int i = 0; i < columns.Length; i++)
                {
                    var lane = columns[i];
                    // 原框有時因黏列或隔欄橋接而沒進主分組。只借本側、同高範圍的可追溯候選，
                    // 兩個高分種子維持原門檻，重建後每個元件仍須對上至少一個實際 NN 框。
                    var witnesses = separateFields ? lane.Select(item => item.Raw).ToArray() : detections
                        .Where(d => float.IsFinite(d.Score) && d.Score >= Math.Max(.90f, d.MinimumScore) &&
                            d.Bounds.Top >= outer.Top && d.Bounds.Bottom <= outer.Bottom &&
                            (i == 0 ? d.Bounds.Right <= divider && d.Bounds.Right > outer.Left :
                                d.Bounds.Left >= divider && d.Bounds.Right <= outer.Right))
                        .Select(d => d.Bounds).Distinct().ToArray();
                    var body = witnesses.Aggregate(Rectangle.Union);
                    if (!separateFields) body = Rectangle.Intersect(body, domains[i]);
                    int start = StatusGraphicRight(pixels, canvas, body, bg, glyph, i == 0 ? canvas.Left : gutter.Right,
                        separateFields ? canvas.Top : outer.Top);
                    if (start < 0) { safe = false; break; }
                    if (!separateFields)
                    {
                        var domain = Rectangle.FromLTRB(start, outer.Top, domains[i].Right, outer.Bottom);
                        columns[i] = ReadJoinedStatusLane(pixels, domain, bg, witnesses);
                        if (columns[i] == null || excluded?.Any(hole => columns[i].Any(row => row.Geometry.IntersectsWith(hole))) == true)
                        { safe = false; break; }
                        continue;
                    }
                    // 狀態欄筆畫已用原圖證明。使用未外擴模型框，避免三像素留邊吞入角色。
                    var permit = Rectangle.FromLTRB(start, canvas.Top, domains[i].Right, canvas.Bottom);
                    for (int n = 0; n < lane.Count; n++)
                        lane[n] = (lane[n].Raw, Rectangle.Intersect(lane[n].Raw, permit));
                    if (lane.Any(item => item.Geometry.Width <= 0 || item.Geometry.Height <= 0)) { safe = false; break; }
                }
                if (safe) return columns;
            }
            return null;
        }

        // 2026-11-28 Steve Peng：較小畫面會把文字、比值與下一列合到同一 NN 框。
        // 只在已看見留白分欄與獨立角色的當幀，以可覆核筆畫重建欄內四列，保留其他情況的原流程。
        private static List<(Rectangle Raw, Rectangle Geometry)> ReadJoinedStatusLane(
            TextPanelMap pixels, Rectangle domain, Color background, Rectangle[] modelBoxes)
        {
            var mask = new byte[domain.Width * domain.Height];
            Color foreground = Color.Empty;
            for (int y = 0; y < domain.Height; y++)
            {
                for (int x = 0; x < domain.Width; x++)
                {
                    int screenX = x + domain.X, screenY = y + domain.Y;
                    if (pixels.IsBackdrop(screenX, screenY, background, null)) continue;
                    if (foreground.IsEmpty) foreground = pixels.Pixel(screenX, screenY);
                    if (!pixels.IsBackdrop(screenX, screenY, foreground, null)) return null;
                    mask[y * domain.Width + x] = 1;
                }
            }
            int reference = Math.Max(7, domain.Height / 5);
            var parts = RegionChangeDetector.Components(new RegionChangeDetector.Feature {
                Width = domain.Width, Height = domain.Height, Pixels = mask
            }).Select(points => (Bounds: RegionCursorAnalysis.ComponentBounds(points), Count: points.Count)).ToArray();
            var values = AutoTranslationController.ReadRatioInkRows(parts, domain.Width, domain.Height, reference)
                .Distinct().OrderBy(row => row.Top).ToArray();
            if (values.Length != 2 || Math.Abs(values[0].Right - values[1].Right) > reference / 2 ||
                values[1].Top - values[0].Bottom < reference / 2 ||
                values.Any(row => row.Height > reference * 1.3)) return null;

            var components = parts.Select(part => part.Bounds).ToArray();
            var bands = new List<(Rectangle Raw, Rectangle Geometry)>(4);
            int top = 0;
            foreach (var value in values)
            {
                var letters = components.Where(box => box.Top >= top && box.Bottom <= value.Top).ToArray();
                if (letters.Length < 3 || components.Any(box => box.Top < value.Top && box.Bottom > value.Top ||
                    box.Top < value.Bottom && box.Bottom > value.Bottom)) return null;
                var caption = letters.Aggregate(Rectangle.Union);
                if (caption.Height < reference * .55 || caption.Height > reference * 1.4 ||
                    caption.Width < reference * 3) return null;
                foreach (var row in new[] { caption, value })
                {
                    var screen = row;
                    screen.Offset(domain.Location);
                    var witnesses = modelBoxes.Where(screen.IntersectsWith).ToArray();
                    if (witnesses.Length == 0) return null;
                    var occupied = components.Where(row.Contains).ToArray();
                    if (occupied.Length == 0 || occupied.Any(part =>
                    {
                        part.Offset(domain.Location);
                        return !witnesses.Any(part.IntersectsWith);
                    })) return null;
                    var raw = witnesses.OrderByDescending(box =>
                    {
                        var overlap = Rectangle.Intersect(box, screen);
                        return overlap.Width * overlap.Height;
                    }).First();
                    bands.Add((raw, screen));
                }
                top = value.Bottom;
            }
            if (components.Any(box => box.Top >= top) || top >= domain.Height) return null;
            // 保留數值下方一列已核對底色，讓回貼可在裁圖內再次取得完整數值列證據。
            var tail = bands[^1];
            tail.Geometry.Height++;
            bands[^1] = tail;
            return bands;
        }

        private static int StatusGraphicRight(TextPanelMap pixels, Rectangle canvas, Rectangle body, Color bg,
            int glyph, int columnLeft, int panelTop)
        {
            var sample = Rectangle.Intersect(Rectangle.FromLTRB(Math.Max(columnLeft, body.Left - glyph * 2),
                Math.Max(panelTop, body.Top - glyph / 2), Math.Min(body.Right, body.Left + glyph * 2), body.Bottom), canvas);
            var mask = new byte[sample.Width * sample.Height];
            for (int y = 0; y < sample.Height; y++)
                for (int x = 0; x < sample.Width; x++)
                    if (!pixels.IsBackdrop(sample.X + x, sample.Y + y, bg, null))
                        mask[y * sample.Width + x] = 1;
            var parts = RegionChangeDetector.Components(new RegionChangeDetector.Feature {
                Width = sample.Width, Height = sample.Height, Pixels = mask
            }, diagonal: true);
            int left = body.Left;
            foreach (var points in parts)
            {
                var box = RegionCursorAnalysis.ComponentBounds(points);
                int right = sample.X + box.Right;
                if (box.Height < glyph * 1.45 || box.Width < glyph * .55 || right <= body.Left) continue;
                int tones = points.GroupBy(point =>
                {
                    var color = pixels.Pixel(sample.X + point.X, sample.Y + point.Y);
                    return (color.R >> 5) << 6 | (color.G >> 5) << 3 | color.B >> 5;
                }).Count(tone => tone.Count() >= points.Count * .10);
                if (tones < 2) continue;
                if (box.Right >= sample.Width || sample.X + box.Left > body.Left) return -1;
                bool blank = true;
                for (int y = body.Top; blank && y < body.Bottom; y++)
                    blank = pixels.IsBackdrop(right, y, bg, null);
                // 無法分開的連通彩色前景保留整欄原畫。不能把跨入文字的形體歸給正文。
                if (!blank) return -1;
                left = Math.Max(left, right);
            }
            return left;
        }

        private static List<RectangleF> StableColumnAreas(Rectangle[] atoms,Rectangle outer,int character)
        {
            var fallback=new List<RectangleF>{new(0,0,1,1)};
            var columns=new List<List<Rectangle>>();
            foreach(var atom in atoms.OrderBy(a=>a.Left)){
                if(columns.Count==0||atom.Left>columns[^1].Max(a=>a.Right))columns.Add(new(){atom});
                else columns[^1].Add(atom);
            }
            if(columns.Count!=2)return fallback;
            var left=columns[0].Aggregate(Rectangle.Union);var right=columns[1].Aggregate(Rectangle.Union);
            if(right.Left-left.Right<Math.Max(2,character/2))return fallback;
            var firstRows=MergeTextLines(columns[0]);var secondRows=MergeTextLines(columns[1]);
            int aligned=firstRows.Count(a=>secondRows.Any(b=>Math.Min(a.Bottom,b.Bottom)-Math.Max(a.Top,b.Top)>=Math.Min(a.Height,b.Height)*.5));
            if(firstRows.Count<2||secondRows.Count<2||aligned<2)return fallback;
            return new(){ProfileGeometry.ToRelative(left,outer),ProfileGeometry.ToRelative(right,outer)};
        }

        // 2026-10-26 Steve Peng：NN固定3px幾何域曾先截掉0007濁點與0009字尾，後段緊裁已無原字可補。
        // 原分群／分數完成後，只以原字高半高觀察邊界；部件中心屬原安全域、另一軸完整落在NN框才補同色核心筆畫。
        // 搜尋留白不直接成為來源；圖元孔先排除，接觸觀察外緣的未完整部件保守跳過，不遞迴擴張。
        // Bitmap及遮罩僅存活於本次呼叫；縮放Feature維持舊幾何，既有來源／圖形／框線guard仍在後段驗證。
        // 2026-11-28 Steve Peng：同面板已成段文字的最寬首列，標點右緣可能跨過原 3px 留邊。
        // 只補跨過邊界的同色小元件。只看當幀對齊、留白與原筆畫，模型分數與回覆權限維持原檢查。
        private static void CompleteParagraphEnding(TextPanelMap pixels, Rectangle client, Rectangle[] raw,
            Rectangle[] complete, IReadOnlyList<Rectangle> excluded, Action<Rectangle,string> probe)
        {
            if (raw.Length != 3) return;
            var lead = raw[0];
            int height = lead.Height, span = Math.Max(2,height/5);
            if (lead.Width < height*8 || lead.Width < raw[1].Width || lead.Width < raw[2].Width ||
                raw.Skip(1).Any(row => Math.Abs(lead.Left-row.Left)>height/3 ||
                    Math.Abs(lead.Height-row.Height)>height/4 || row.Width < height*5) ||
                raw.Zip(raw.Skip(1),(a,b)=>b.Top-a.Bottom).Any(gap=>gap<=0 || gap>height/3))
                return;
            var old = complete[0];
            var band = Rectangle.FromLTRB(old.Right-span, lead.Top+height*2/3, old.Right+span, lead.Bottom);
            if (!client.Contains(band) || excluded?.Any(band.IntersectsWith)==true) return;
            var background = pixels.Background(lead);
            if (background.IsEmpty) return;
            bool Back(int x,int y) => pixels.IsBackdrop(x,y,background,null);
            var mask = new byte[band.Width*band.Height];
            bool hasOuter = false;
            for (int y=0;y<band.Height;y++)
                for (int x=0;x<band.Width;x++)
                    if (!Back(band.X+x,band.Y+y))
                    {
                        mask[y*band.Width+x]=1;
                        hasOuter |= band.X+x>=old.Right;
                    }
            if (!hasOuter) return;
            var feature = new RegionChangeDetector.Feature { Width=band.Width,Height=band.Height,Pixels=mask };
            var components = RegionChangeDetector.Components(feature, diagonal: true)
                .Select(part => (Pixels:part, Bounds:RegionCursorAnalysis.ComponentBounds(part))).ToArray();
            var cross = components.Where(part => part.Bounds.Left<span && part.Bounds.Right>span).Take(2).ToArray();
            if (cross.Length!=1) return;
            var (points, within)=cross[0];
            if (within.Left<=0 || within.Top<=0 || within.Right>=band.Width || within.Bottom>=band.Height ||
                within.Width>span || within.Height>height/5 || points.Count<5 ||
                points.Count(p=>p.X<span)<3) return;
            var edge = within;
            edge.Offset(band.Location);
            var foreground = pixels.Colors(lead).Foreground;
            if (foreground.IsEmpty || points.Any(p =>
            {
                var value = pixels.Pixel(band.X+p.X,band.Y+p.Y);
                return Math.Max(Math.Abs(value.R-foreground.R),
                    Math.Max(Math.Abs(value.G-foreground.G),Math.Abs(value.B-foreground.B)))>12;
            })) return;
            var around = Rectangle.Inflate(edge,1,1);
            var localGap = Rectangle.Inflate(within,1,1);
            if (components.Any(part => part.Bounds!=within && part.Bounds.IntersectsWith(localGap))) return;
            int gapY = (lead.Bottom+raw[1].Top)/2;
            var panel = FlatFieldPanel(pixels,lead,client,gapY);
            if (panel.IsEmpty || !panel.Contains(around) || !raw.All(panel.Contains) ||
                !pixels.SamePanel(lead, edge) || pixels.HasExtendedRuleBetween(lead,edge)) return;
            complete[0] = Rectangle.Union(old,edge);
            probe?.Invoke(edge,"paragraph_confirmed_source_ending");
        }

        private static Rectangle[] CompleteTextAtoms(Bitmap frame,Rectangle[] atoms,Rectangle[] owners,int padding,IReadOnlyList<Rectangle> excluded)
        {
            var result=atoms.ToArray();if(padding<=0)return result;
            var context=Rectangle.Intersect(Rectangle.Inflate(atoms.Aggregate(Rectangle.Union),padding,padding),new Rectangle(Point.Empty,frame.Size));
            using var crop=frame.Clone(context,PixelFormat.Format24bppRgb);
            var region=new TranslationRegion{PanelColorArgb=Form1.SampleProfilePanelColor(crop).ToArgb(),
                DetectorTextAreas=new(){new(0,0,1,1)},MatchedGraphics=excluded?.Select(h=>Rectangle.Intersect(h,context))
                    .Where(h=>h.Width>0&&h.Height>0).Select(h=>ProfileGeometry.ToRelative(h,context)).ToArray()};
            var feature=RegionChangeDetector.Analyze(crop,region,monitored:true);
            if(feature.Width!=crop.Width||feature.Height!=crop.Height)return result;
            var local=atoms.Select(a=>new Rectangle(a.X-context.X,a.Y-context.Y,a.Width,a.Height)).ToArray();
            var ownerLocal=owners.Select(a=>new Rectangle(a.X-context.X,a.Y-context.Y,a.Width,a.Height)).ToArray();
            var palette=new TextPanelMap(crop,region.BackgroundTolerance);
            Color foreground=Color.Empty;bool colorMeasured=false;
            bool Ink(int x,int y)=>x>=0&&y>=0&&x<feature.Width&&y<feature.Height&&feature.Pixels[y*feature.Width+x]!=0;
            bool Core(Point p)
            {
                if(!colorMeasured){foreground=palette.Colors(local.Aggregate(Rectangle.Union),feature).Foreground;colorMeasured=true;}
                var color=palette.Pixel(p.X,p.Y);
                return !foreground.IsEmpty&&Math.Max(Math.Abs(color.R-foreground.R),Math.Max(Math.Abs(color.G-foreground.G),Math.Abs(color.B-foreground.B)))<=region.BackgroundTolerance&&
                    (Ink(p.X-1,p.Y)?1:0)+(Ink(p.X+1,p.Y)?1:0)+(Ink(p.X,p.Y-1)?1:0)+(Ink(p.X,p.Y+1)?1:0)>=3;
            }
            foreach(var points in CompleteTextComponents(feature,local,ownerLocal,Core))
            {
                var box=Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1);
                var center=new Point(box.Left+box.Width/2,box.Top+box.Height/2);
                for(int i=0;i<atoms.Length;i++)if(local[i].Contains(center)&&
                    (box.Left>=ownerLocal[i].Left&&box.Right<=ownerLocal[i].Right||
                     ownerLocal[i].Contains(center)&&box.Top>=ownerLocal[i].Top&&box.Bottom<=ownerLocal[i].Bottom)&&
                    points.Any(p=>local[i].Contains(p)&&Core(p)))
                    result[i]=Rectangle.Union(result[i],new Rectangle(box.X+context.X,box.Y+context.Y,box.Width,box.Height));
            }
            return result;
        }

        // 2026-10-30 Steve Peng：來源補字緣與回貼撤權原用不同ROI／分色元件，真筆畫被當未知孔。
        // 共用既有中心歸屬、單軸NN支持及同色核心條件；回傳實際元件像素，不授權其外接矩形中的其他內容。
        internal static IEnumerable<IReadOnlyList<Point>> CompleteTextComponents(RegionChangeDetector.Feature feature,
            IReadOnlyList<Rectangle> atoms,IReadOnlyList<Rectangle> owners,Func<Point,bool> core)
        {
            foreach(var points in RegionChangeDetector.Components(feature))
            {
                var box=Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1);
                if(box.Left==0||box.Top==0||box.Right==feature.Width||box.Bottom==feature.Height||atoms.Any(a=>a.Contains(box)))continue;
                var center=new Point(box.Left+box.Width/2,box.Top+box.Height/2);
                if(Enumerable.Range(0,atoms.Count).Any(i=>atoms[i].Contains(center)&&
                    (box.Left>=owners[i].Left&&box.Right<=owners[i].Right||
                     owners[i].Contains(center)&&box.Top>=owners[i].Top&&box.Bottom<=owners[i].Bottom)&&
                    points.Any(p=>atoms[i].Contains(p)&&core(p))))yield return points;
            }
        }

        // 2026-10-18 Steve Peng：原本字高量測寫在合併流程內；原式移至此處，供自動變動範圍共用，不改合併判斷。
        // 輸入為完整原圖及有效文字原子框；輸出原圖像素字高，無有效字高時沿用原有短邊 fallback。
        internal static int MeasureCharacterSize(Bitmap frame, Rectangle box)
        {
            using var text = frame.Clone(box, PixelFormat.Format24bppRgb);
            var region = new TranslationRegion { PanelColorArgb = Form1.SampleProfilePanelColor(text).ToArgb(),
                DetectorTextAreas = new List<RectangleF> { new(0, 0, 1, 1) } };
            var feature = RegionChangeDetector.Analyze(text, region);
            var heights = TextRegionMap.MeasureSourceText(text, region, feature, 0).VisibleGlyphHeights.Where(h => h > 0).Order().ToArray();
            // ponytail: 無可量測字形時沿用 NN 框短邊，不猜固定像素；逐字辨識不在此流程內。
            return heights.Length == 0 ? Math.Min(box.Width, box.Height) : Math.Max(1, (int)Math.Ceiling(heights[heights.Length / 2]));
        }

        // 2026-10-10 Steve Peng：自動翻譯只保留一個主要文字區塊，避免選單與零碎 HUD 文字堆滿畫面。
        // 範圍採遊戲畫面的相對面積；短對話不以字數排除，仍可由手動區域處理小字。
        internal static TranslationRegion SelectPrimaryDialogue(IReadOnlyList<TranslationRegion> regions)
        {
            if (regions == null || regions.Count == 0) return null;
            var menus = regions.Where(r => r != null && r.AutomaticallyDetected && r.Kind == RegionKind.Menu &&
                float.IsFinite(r.Bounds.X) && float.IsFinite(r.Bounds.Y) && float.IsFinite(r.Bounds.Width) &&
                float.IsFinite(r.Bounds.Height) && r.Bounds.Width > 0 && r.Bounds.Height > 0).ToArray();
            // ponytail: 最多 32 個候選逐一比對選單；若擴大上限再改用空間索引。
            return regions.Where(r => r != null && r.AutomaticallyDetected && r.Kind == RegionKind.Dialogue &&
                    float.IsFinite(r.Bounds.X) && float.IsFinite(r.Bounds.Y) && float.IsFinite(r.Bounds.Width) &&
                    float.IsFinite(r.Bounds.Height) && r.Bounds.Width > 0 && r.Bounds.Height > 0 &&
                    float.IsFinite(r.TextBounds.X) && float.IsFinite(r.TextBounds.Y) &&
                    float.IsFinite(r.TextBounds.Width) && float.IsFinite(r.TextBounds.Height) &&
                    r.TextBounds.Width > 0 && r.TextBounds.Height > 0)
                .Select(r => new
                {
                    Region = r,
                    Text = new RectangleF(r.Bounds.X + r.Bounds.Width * r.TextBounds.X,
                        r.Bounds.Y + r.Bounds.Height * r.TextBounds.Y,
                        r.Bounds.Width * r.TextBounds.Width, r.Bounds.Height * r.TextBounds.Height),
                    Area = (double)r.Bounds.Width * r.Bounds.Height * r.TextBounds.Width * r.TextBounds.Height
                })
                .Where(candidate => candidate.Area >= .02 &&
                    !(candidate.Text.Top + candidate.Text.Height / 2 < .10 && candidate.Area < .03) &&
                    !menus.Any(menu => (double)menu.Bounds.Width * menu.Bounds.Height > candidate.Area &&
                        new RectangleF(menu.Bounds.X - .025f, menu.Bounds.Y - .05f,
                            menu.Bounds.Width + .05f, menu.Bounds.Height + .10f).IntersectsWith(candidate.Text)))
                .OrderByDescending(candidate => candidate.Area)
                .ThenBy(candidate => candidate.Text.Y)
                .ThenBy(candidate => candidate.Text.X)
                .Select(candidate => candidate.Region)
                .FirstOrDefault();
        }

        // 2026-10-13 Steve Peng：輸入完整 frame 尺寸、群內原始 NN 小框及其外接範圍，輸出 G、I、S。
        // 原本擴張及合併行會改掉個別面積；逐框採 R=min(1,w/(4*h))，不辨識字串、不修改輸入。
        // 各寬高須為正；F 以 double 相乘，避免大尺寸 frame 的 int 面積溢位。
        internal static (double Group, double Individual, double Total) CalculateTextGroupScore(Rectangle bounds,
            IReadOnlyList<Rectangle> boxes, Size frameSize)
        {
            if (frameSize.Width <= 0 || frameSize.Height <= 0) throw new ArgumentOutOfRangeException(nameof(frameSize));
            if (bounds.Width <= 0 || bounds.Height <= 0) throw new ArgumentOutOfRangeException(nameof(bounds));
            if (boxes == null) throw new ArgumentNullException(nameof(boxes));
            if (boxes.Any(box => box.Width <= 0 || box.Height <= 0)) throw new ArgumentException("原始 NN 文字框寬高必須為正。", nameof(boxes));
            double weightedArea(Rectangle box) => (double)box.Width * box.Height * Math.Min(1, box.Width / (4d * box.Height));
            double factor = 1000d / ((double)frameSize.Width * frameSize.Height);
            double group = factor * weightedArea(bounds), individual = factor * boxes.Sum(weightedArea), total = group + individual;
            if (!double.IsFinite(group) || !double.IsFinite(individual) || !double.IsFinite(total))
                throw new ArgumentException("文字面積分數必須是有限值。");
            return (group, individual, total);
        }

        // 2026-10-13 Steve Peng：原本保留所有有證據的候選；改以當輪面積分數選取有限數量文章。
        // 分數等於門檻仍排除，依分數、上方、左方及原順序排序；手動區域不進入自動選取。
        internal static IReadOnlyList<TranslationRegion> SelectTranslationRegions(IReadOnlyList<TranslationRegion> regions,
            double excludeScore = 45, int maxRegions = 2, Func<TranslationRegion, bool> independentlyQualified = null)
        {
            if (!double.IsFinite(excludeScore) || excludeScore < 0) throw new ArgumentOutOfRangeException(nameof(excludeScore));
            if (maxRegions < 1 || maxRegions > MaximumDetectedRegions) throw new ArgumentOutOfRangeException(nameof(maxRegions));
            return (regions ?? Array.Empty<TranslationRegion>()).Where(region => region != null && region.Enabled && region.AutomaticallyDetected &&
                    region.AutomaticTextScore.HasValue && double.IsFinite(region.AutomaticTextScore.Value) &&
                    (region.AutomaticTextScore.Value > excludeScore || region.VerifiedPanelRole!=PanelFieldRole.None) && ValidRelative(region.Bounds) && ValidRelative(region.TextBounds) &&
                    region.TextOnlyDetection && region.DetectorTextAreas?.Count > 0)
                .OrderBy(region => region.VerifiedPanelRole == PanelFieldRole.Heading && region.AutomaticTextScore.Value <= excludeScore)
                .ThenByDescending(region => independentlyQualified?.Invoke(region) == true)
                .ThenByDescending(region => region.AutomaticTextScore.Value).ThenBy(region => region.Bounds.Y).ThenBy(region => region.Bounds.X)
                .GroupBy(region => (region.Bounds, region.Kind)).Select(group => group.First()).Take(maxRegions).ToArray();
        }

        private static bool ValidRelative(RectangleF bounds) => float.IsFinite(bounds.X) && float.IsFinite(bounds.Y) &&
            float.IsFinite(bounds.Width) && float.IsFinite(bounds.Height) && bounds.X>=0 && bounds.Y>=0 &&
            bounds.Width>0 && bounds.Height>0 && bounds.Right<=1 && bounds.Bottom<=1;

        private static List<Rectangle> GroupDialogueRows(List<Rectangle> rows)
        {
            // 2026-10-08 Steve Peng：原本段落再次按行距拆成多個翻譯 ID，句子失去上下文。
            // 呼叫端已確認同一面板或文字分組；只建立一個送圖／回覆段落，安全原子框另外保留。
            return rows.Count == 0 ? new List<Rectangle>() : new List<Rectangle> { rows.Aggregate(Rectangle.Union) };
        }

        // 2026-10-06 Steve Peng：先合併同列相鄰詞，再合併段落；遠處欄位保持分開。
        // 2026-10-13 Steve Peng：原本只回傳合併行；可選 members 依同行索引保存原子框，供當輪來源對應使用。
        private static List<Rectangle> MergeTextLines(List<Rectangle> boxes, List<List<Rectangle>> members = null,
            Func<Rectangle, Rectangle, bool> canMerge = null)
        {
            var rows=new List<Rectangle>();
            foreach(var box in boxes.OrderBy(b=>b.Left).ThenBy(b=>b.Top))
            {
                int at=rows.FindIndex(r=>Math.Min(r.Bottom,box.Bottom)-Math.Max(r.Top,box.Top)>=Math.Min(r.Height,box.Height)*.6 &&
                    Math.Min(r.Height,box.Height)>=Math.Max(r.Height,box.Height)*.67 &&
                    box.Left-r.Right<=Math.Max(r.Height,box.Height)*1.5 && box.Left>=r.Left && (canMerge == null || canMerge(r,box)));
                if(at<0) { rows.Add(box); members?.Add(new List<Rectangle> { box }); }
                else { rows[at]=Rectangle.Union(rows[at],box); members?[at].Add(box); }
            }
            return rows;
        }

        internal static bool SimilarBounds(Rectangle left, Rectangle right)
        {
            int dx = Math.Max(4, Math.Min(left.Width, right.Width) / 20), dy = Math.Max(4, Math.Min(left.Height, right.Height) / 20);
            return Math.Abs(left.Left - right.Left) <= dx && Math.Abs(left.Right - right.Right) <= dx &&
                Math.Abs(left.Top - right.Top) <= dy && Math.Abs(left.Bottom - right.Bottom) <= dy;
        }

        // 2026-10-04 Steve Peng：舊清單以內容列槽區分相同外框，產生重複項目。
        // 只比對相對位置、大小與雙向外框輪廓；文字及列數不決定外框身份，不刪除原紀錄。
        internal static bool SameSavedFrame(TranslationRegion left, TranslationRegion right)
        {
            var viewport = new Rectangle(0, 0, 10000, 10000);
            if (!left.AutomaticallyDetected || !right.AutomaticallyDetected ||
                left.BorderTemplate.Length != RegionBorderDetector.TemplateLength || right.BorderTemplate.Length != RegionBorderDetector.TemplateLength ||
                !SimilarBounds(ProfileGeometry.ToScreen(left.Bounds, viewport), ProfileGeometry.ToScreen(right.Bounds, viewport))) return false;
            bool Matches(TranslationRegion sample, TranslationRegion expected)
            {
                using var image = new Bitmap(RegionBorderDetector.SampleWidth, RegionBorderDetector.SampleHeight, PixelFormat.Format24bppRgb);
                for (int y = 0; y < image.Height; y++) for (int x = 0; x < image.Width; x++)
                {
                    int at = (y * image.Width + x) * 3;
                    image.SetPixel(x, y, Color.FromArgb(sample.BorderTemplate[at], sample.BorderTemplate[at + 1], sample.BorderTemplate[at + 2]));
                }
                return RegionBorderDetector.Matches(image, expected);
            }
            return Matches(left, right) && Matches(right, left);
        }

        internal static List<Rectangle> TextRows(RegionChangeDetector.Feature feature, bool diagonal = false, bool narrowLineGap = false)
            => feature?.HasText == true ? TextRows(feature, TextComponents(feature, diagonal), narrowLineGap) : new();

        // 2026-11-28 Steve Peng：分行及字形相鄰檢查原本重掃相同前景。
        // 共用同一份當幀、同範圍與同連通規則的元件與外框。各判定原有篩選及門檻保持一致。
        private static (List<Point> Points, Rectangle Bounds)[] TextComponents(RegionChangeDetector.Feature feature, bool diagonal)
            => RegionChangeDetector.Components(feature, diagonal: diagonal).Where(points => points.Count >= 4)
                .Select(points => (points, RegionCursorAnalysis.ComponentBounds(points))).ToArray();

        private static List<Rectangle> TextRows(RegionChangeDetector.Feature feature,
            (List<Point> Points, Rectangle Bounds)[] components, bool narrowLineGap)
        {
            var rows = new List<Rectangle>();
            double maxWidth = Math.Max(feature.Height * 2, feature.Width * .7);
            var parts = components.Where(part => part.Bounds.Height >= 3 && part.Bounds.Height <= feature.Height * .8 &&
                part.Bounds.Width <= maxWidth).ToArray();
            if (parts.Length < 2) return rows;
            // 濁點、句點等小筆畫仍保留在送圖中，但不單獨建立一列選單。
            var heights=parts.Select(part=>part.Bounds.Height).OrderBy(h=>h).ToArray();
            int glyphHeight=heights[Math.Min(heights.Length-1,heights.Length*3/4)];
            int gap=narrowLineGap ? 1 : Math.Max(2,glyphHeight/8);
            var counts = new int[feature.Height];
            foreach (var part in parts.Where(part=>part.Bounds.Height>=Math.Max(3,glyphHeight*.35)))
                foreach (var p in part.Points) counts[p.Y]++;
            // 2026-10-11 Steve Peng：少量 CRT 雜點會把相鄰兩列黏成一列；行投影須有足夠横向筆畫。
            int threshold=Math.Max(2,(int)Math.Ceiling(counts.DefaultIfEmpty().Max()*.1));
            var ink=counts.Select(count=>count>=threshold).ToArray();
            int start = -1, last = -1;
            for (int y = 0; y <= ink.Length; y++)
            {
                if (y < ink.Length && ink[y]) { if (start < 0) start = y; last = y; }
                else if (start >= 0 && (y == ink.Length || y - last > gap))
                { if (last - start >= 2) rows.Add(new Rectangle(0, start, feature.Width, last - start + 1)); start = -1; }
            }
            return rows;
        }

        // 2026-10-05 Steve Peng：原本只要兩個連通圖形便視為文字，速度線及窗戶也會通過。
        // 輸入為既有筆畫特徵；至少一對相近字高、同列且距離合理的圖形才自動建立區域。
        // 不辨識文字內容；單字圖示無法可靠區分時保留手動框選，不套用整張圖片變動比例。
        internal static bool HasTextStructure(RegionChangeDetector.Feature feature, bool requireRowSupport = false, bool diagonal = false)
        {
            if (feature == null || !feature.HasText) return false;
            int minimumHeight = Math.Max(4, feature.Width / 120);
            // 2026-10-09 Steve Peng：列支持只用於模型提出的行候選，完整文字群可含外框及其他圖形。
            var components = TextComponents(feature, diagonal);
            var textRows = requireRowSupport ? TextRows(feature, components, narrowLineGap: false) : null;
            var glyphs = components
                // 2026-10-05 Steve Peng：房屋窗格、實心裝飾與文字高度相近，仍須檢查內部留白筆畫。
                // 細直標點保留；大片實心矩形不作自動登錄依據，手動區域不受此限制。
                .Where(p => p.Bounds.Width <= p.Bounds.Height * .4 || p.Points.Count < (long)p.Bounds.Width * p.Bounds.Height * .82)
                .Select(p => p.Bounds)
                .Where(b => b.Height >= minimumHeight && b.Height <= feature.Height * .65 && b.Width >= Math.Max(1, b.Height / 8) && b.Width <= b.Height * 2.5)
                .OrderBy(b => b.Left).ToArray();
            for (int i = 0; i < glyphs.Length; i++)
                for (int j = i + 1; j < glyphs.Length; j++)
                {
                    var left = glyphs[i]; var right = glyphs[j];
                    int tallest = Math.Max(left.Height, right.Height), shortest = Math.Min(left.Height, right.Height);
                    int gap = right.Left - left.Right;
                    if (gap > left.Height * 4) break;
                    if (gap > tallest * 2) continue;
                    // 人體零件的外接矩形會交疊，連續文字的獨立主字形則依序排列。
                    // 濁點及小標點不作主字形依據，仍留在文字遮罩及送圖中。
                    if (gap < 0 || shortest < tallest * .6 ||
                        Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top) < shortest * .5) continue;
                    // 2026-10-09 Steve Peng：交錯地形中的兩個小元件不能代表整條較高的連續圖形帶。
                    // 字形對須同屬一列並符合既有 .6 字高一致比例；分離的多行各自取得支持。
                    // 較高主字形代表整列；小寫沿用字形對比例，避免 descender 增加列高後誤拒大小寫混排。
                    if (requireRowSupport && !textRows.Any(row => row.Top <= Math.Min(left.Top, right.Top) &&
                        row.Bottom >= Math.Max(left.Bottom, right.Bottom) && tallest >= row.Height * .6)) continue;
                    // 2026-10-05 Steve Peng：門拱中的角色手腳也可能構成兩個相鄰小圖形。
                    // 兩圖形同時被遠大於字高的圖像外形包圍時，不以其局部零件作文字依據。
                    // 一般正文、短句及卡片大字不在此條件；只約束自動新區域，不裁掉手動送圖文字。
                    if (components.Any(p => p.Bounds.Height > tallest * 4 && p.Bounds.Width > tallest * 4 &&
                        Rectangle.Inflate(p.Bounds, Math.Max(2, tallest / 2), Math.Max(2, tallest / 2)).Contains(left) &&
                        Rectangle.Inflate(p.Bounds, Math.Max(2, tallest / 2), Math.Max(2, tallest / 2)).Contains(right))) continue;
                    if (right.Right - left.Left >= tallest * 1.4) return true;
                }
            return false;
        }
    }
}
