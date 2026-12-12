using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace ScreenOCRTranslator
{
    internal static class RegionBorderDetector
    {
        internal const int SampleWidth = 96, SampleHeight = 64, TemplateLength = SampleWidth * SampleHeight * 3;

        // 2026-10-03 Steve Peng：首次選取完整外框，從已取樣的面板底色找出內部矩形，保存外框樣本。
        // 輸入是使用者框選的原圖與區域；輸出寫入 TextBounds/BorderTemplate。純色矩形面板才適用。
        // ponytail: 比對已登錄的位置和尺寸，不搜尋任意移動的框；另一種框需另外新增區域。
        internal static void Calibrate(Bitmap image, TranslationRegion region)
        {
            using var sample = RegionChangeDetector.CreatePanelSample(image, smooth: true);
            Color panel = Color.FromArgb(region.PanelColorArgb);
            bool Background(int x, int y)
            {
                if (Distance(sample.GetPixel(x, y), panel) <= region.BackgroundTolerance) return true;
                // 小選單保留原圖寬度時仍有 RGB 子像素條紋；取相鄰三點平均再判斷底色。
                int r = 0, g = 0, b = 0, count = 0;
                for (int dx = -1; dx <= 1; dx++)
                    if (x + dx >= 0 && x + dx < sample.Width)
                    { Color c = sample.GetPixel(x + dx, y); r += c.R; g += c.G; b += c.B; count++; }
                return Distance(Color.FromArgb(r / count, g / count, b / count), panel) <= region.BackgroundTolerance;
            }
            bool Row(int y) { int count = 0; for (int x = 0; x < sample.Width; x++) if (Background(x, y)) count++; return count >= sample.Width * .65; }
            bool Column(int x) { int count = 0; for (int y = 0; y < sample.Height; y++) if (Background(x, y)) count++; return count >= sample.Height * .65; }
            int run = Math.Max(3, (int)Math.Ceiling(Math.Min(sample.Width, sample.Height) * .05));
            bool Columns(int x, int direction)
            { for (int i = 0; i < run; i++) if (x + i * direction < 0 || x + i * direction >= sample.Width || !Column(x + i * direction)) return false; return true; }
            bool Rows(int y, int direction)
            { for (int i = 0; i < 3; i++) if (y + i * direction < 0 || y + i * direction >= sample.Height || !Row(y + i * direction)) return false; return true; }
            int left = 0, top = 0, right = sample.Width - 1, bottom = sample.Height - 1;
            while (left < sample.Width / 4 && !Columns(left, 1)) left++;
            while (right > sample.Width * 3 / 4 && !Columns(right, -1)) right--;
            while (top < sample.Height / 4 && !Rows(top, 1)) top++;
            while (bottom > sample.Height * 3 / 4 && !Rows(bottom, -1)) bottom--;
            // 3x3 平均會將純色內緣向內推一個樣本；補回內緣，避免文字裁切隨濾波縮小。
            left = Math.Max(1, left - 1); top = Math.Max(1, top - 1);
            right = Math.Min(sample.Width - 2, right + 1); bottom = Math.Min(sample.Height - 2, bottom + 1);
            // 2026-10-24 Steve Peng：原本要求四條完整底色列，標題跨過上框時會裁掉標題。
            // 改以四角的兩支短邊定位；底色只提供搜尋起點，連線完整度只用於同分候選排序。
            var template = Sample(image);
            var edges = Edges(template);
            var hint = Rectangle.FromLTRB(left * SampleWidth / sample.Width, top * SampleHeight / sample.Height,
                (right + 1) * SampleWidth / sample.Width, (bottom + 1) * SampleHeight / sample.Height);
            var corners = InnerLines(edges, hint, entireMargin: true);
            if (corners.IsEmpty)
                throw new ArgumentException("未找到完整外框。請沿對話框或選單的四邊重新框選，包含外框並排除外面的遊戲背景。");
            int textTop = corners.Top;
            if (!Line(edges, corners.Top, corners.Left + 3, corners.Right - 3, false, solid: true))
            {
                Color outside = image.GetPixel(0, 0);
                int yEnd = Math.Min(sample.Height, (int)Math.Ceiling((double)corners.Top * sample.Height / SampleHeight));
                int xStart = Math.Max(0, (corners.Left + 3) * sample.Width / SampleWidth);
                int xEnd = Math.Min(sample.Width, (corners.Right - 3) * sample.Width / SampleWidth);
                for (int y = 0; y < yEnd; y++)
                    if (Enumerable.Range(xStart, Math.Max(0, xEnd - xStart)).Any(x =>
                        Distance(sample.GetPixel(x, y), panel) > region.BackgroundTolerance &&
                        Distance(sample.GetPixel(x, y), outside) > region.BackgroundTolerance))
                    { textTop = Math.Max(0, y * SampleHeight / sample.Height - 1); break; }
            }
            region.TextBounds = new RectangleF((float)corners.Left / SampleWidth, (float)textTop / SampleHeight,
                (float)corners.Width / SampleWidth, (float)(corners.Bottom - textTop) / SampleHeight);
            // 2026-10-24 Steve Peng：原本以整欄底色比例選內角，密集狀態標籤會把左界推入正文。
            // 沿用同一 Background 判定，以最大連通底色範圍保守擴張文字 envelope；不縮掉原四角／標題結果，
            // 也不把雙面板只剩較大一框。最後實際文字裁圖仍由正向筆畫與圖元排除決定。
            // seen／pending 是本次同步校準專用的有界陣列，最多 320×240 個項目；不保存到 region、不跨影格共用。
            var seen = new bool[sample.Width * sample.Height];
            var pending = new int[seen.Length];
            int largest = 0;
            var backgroundBounds = Rectangle.Empty;
            for (int first = 0; first < seen.Length; first++)
            {
                if (seen[first]) continue;
                seen[first] = true;
                if (!Background(first % sample.Width, first / sample.Width)) continue;
                int head = 0, tail = 1, componentLeft = sample.Width, componentTop = sample.Height,
                    componentRight = 0, componentBottom = 0;
                pending[0] = first;
                while (head < tail)
                {
                    int at = pending[head++], x = at % sample.Width, y = at / sample.Width;
                    componentLeft = Math.Min(componentLeft, x); componentTop = Math.Min(componentTop, y);
                    componentRight = Math.Max(componentRight, x + 1); componentBottom = Math.Max(componentBottom, y + 1);
                    void Visit(int next)
                    {
                        if (seen[next]) return;
                        seen[next] = true;
                        if (Background(next % sample.Width, next / sample.Width)) pending[tail++] = next;
                    }
                    if (x > 0) Visit(at - 1); if (x + 1 < sample.Width) Visit(at + 1);
                    if (y > 0) Visit(at - sample.Width); if (y + 1 < sample.Height) Visit(at + sample.Width);
                }
                if (tail <= largest) continue;
                largest = tail;
                backgroundBounds = Rectangle.FromLTRB(componentLeft, componentTop, componentRight, componentBottom);
            }
            // 只限制新增擴張，沿用原校準的一樣本內界，避免開口框的底色連到選區邊緣後變成不可保存。
            // 原結果仍參與 Union，既有跨上框標題的 Top=0 不在本項改寫。
            backgroundBounds.Intersect(new Rectangle(1, 1, Math.Max(0, sample.Width - 2), Math.Max(0, sample.Height - 2)));
            if (!backgroundBounds.IsEmpty)
                region.TextBounds = RectangleF.Union(region.TextBounds, new RectangleF(
                    (float)backgroundBounds.Left / sample.Width, (float)backgroundBounds.Top / sample.Height,
                    (float)backgroundBounds.Width / sample.Width, (float)backgroundBounds.Height / sample.Height));
            region.BorderTemplate = template;
            region.TextOnlyDetection = false;
            // 2026-10-03 Steve Peng：重新框選後相對位置可能改變，清除原區域的游標特徵並從新截圖學習。
            region.CursorFeatures = new System.Collections.Generic.List<CursorFeature>();
            // 2026-10-24 Steve Peng：舊異色掃描把裝飾與 CRT 的 y=0 樣本當標題，留下不可保存的 Top=0。
            // 只複核該邊界結果，先在工作副本排除已知圖元，再重用 P01 同張前景／去框證據確認真標題。
            // 保留原 Left/Right/Bottom 與背景擴充；向外留一原像素，真筆畫貼頂仍為 0，不強推回角內。
            // 兩張 Bitmap 與 Feature 只在本次同步校準存活，不修改原圖或保存分析遮罩。
            if (region.TextBounds.Top == 0 && TryGetTemplateCornerBounds(region, out var confirmedCorners))
            {
                var oldBounds = region.TextBounds;
                var inner = TextRectangle(region, new Rectangle(Point.Empty, image.Size));
                using var excluded = (Bitmap)image.Clone();
                using (var graphics = Graphics.FromImage(excluded))
                using (var brush = new SolidBrush(panel))
                    foreach (var ignored in region.IgnoreAreas.Concat(region.MatchedGraphics ?? Array.Empty<RectangleF>()))
                        graphics.FillRectangle(brush, ProfileGeometry.ToScreen(ignored, inner));
                using var text = excluded.Clone(inner, PixelFormat.Format24bppRgb);
                var raw = RegionChangeDetector.Analyze(text, region, monitored: true);
                var foreground = TextRegionMap.Select(raw, region, monitoredImage: text,monitoredFrame:(excluded,inner));
                if (foreground?.HasText == true)
                {
                    int first = Array.FindIndex(foreground.Pixels, value => value != 0);
                    if (first >= 0)
                    {
                        double frameTop = confirmedCorners.Top / (double)SampleHeight;
                        double geometryTop = Math.Min(frameTop, backgroundBounds.IsEmpty ? frameTop : backgroundBounds.Top / (double)sample.Height);
                        double inkTop = (inner.Top + (double)(first / foreground.Width) * inner.Height / foreground.Height - 1) / image.Height;
                        float correctedTop = (float)Math.Max(oldBounds.Top, Math.Min(geometryTop, inkTop));
                        region.TextBounds = RectangleF.FromLTRB(oldBounds.Left, correctedTop, oldBounds.Right, oldBounds.Bottom);
                    }
                }
            }
        }

        internal static Rectangle TextRectangle(TranslationRegion region, Rectangle frame)
            => ProfileGeometry.ToScreen(region.TextBounds, frame);

        internal static Bitmap CropText(Bitmap image, TranslationRegion region)
            => image.Clone(TextRectangle(region, new Rectangle(Point.Empty, image.Size)), PixelFormat.Format24bppRgb);

        // 2026-10-04 Steve Peng：原本以框外 RGB 變動比例判斷，背景及緊貼頭像會使外框失效。
        // 改從各遊戲已存樣本取得有方向的框線、四角與內部分隔線；只在原選區附近定位。
        // 輸入為完整選區與已存區域，輸出實際框／文字矩形及失敗原因；不使用全圖變動百分比。
        // ponytail: 支援軸向矩形框與少量位移；任意旋轉、嚴重遮擋或透明動態面板須重新校準。
        internal static bool Matches(Bitmap image, TranslationRegion region)
            => TryLocate(image, region, out _, out _, out _);

        internal static bool TryLocate(Bitmap image, TranslationRegion region, out Rectangle frame,
            out Rectangle text, out string reason, byte[] sampledEdges = null)
        {
            frame = new Rectangle(Point.Empty, image.Size);
            text = TextRectangle(region, frame);
            reason = null;
            // 2026-10-15 Steve Peng：登錄區原只按位置放行，選單消失後的背景也會送出並覆寫原圖。
            // 有外框樣本時比對四個角落；中間連線與分隔線不能取代缺少的角落。
            if (region.BorderTemplate.Length == 0) return true;
            var expected = Edges(region.BorderTemplate);
            var actual = sampledEdges ?? Edges(Sample(image));
            var inner = TextRectangle(region, new Rectangle(0, 0, SampleWidth, SampleHeight));
            var lines = InnerLines(expected, inner, entireMargin: true);
            if (lines.Width <= 0 || lines.Height <= 0) { reason = "已存外框特徵不足，請重新框選"; return false; }
            var located = InnerLines(actual, lines, nearby: true);
            if (located.Width <= 0 || located.Height <= 0 ||
                Math.Abs(located.Width - lines.Width) > 2 || Math.Abs(located.Height - lines.Height) > 2)
            { reason = "外框辨識不確定：四邊位置或大小不符"; return false; }
            foreach (var corner in new[] { new Point(lines.Left, lines.Top), new Point(lines.Right - 1, lines.Top),
                new Point(lines.Left, lines.Bottom - 1), new Point(lines.Right - 1, lines.Bottom - 1) })
                if (!ContourMatches(expected, actual, new Rectangle(corner.X - 2, corner.Y - 2, 5, 5), lines, located))
                { reason = "外框辨識不確定：角落圖樣不符或被遮住"; return false; }
            double sx = (double)image.Width / SampleWidth, sy = (double)image.Height / SampleHeight;
            text.Offset((int)Math.Round((located.Left - lines.Left) * sx),
                (int)Math.Round((located.Top - lines.Top) * sy));
            var outer = OuterLines(actual, located);
            frame = Rectangle.FromLTRB((int)Math.Floor(outer.Left * sx), (int)Math.Floor(outer.Top * sy),
                Math.Min(image.Width, (int)Math.Ceiling(outer.Right * sx)), Math.Min(image.Height, (int)Math.Ceiling(outer.Bottom * sy)));
            if (!new Rectangle(Point.Empty, image.Size).Contains(text))
            { reason = "文字區超出框選範圍，請重新框選"; return false; }
            return true;
        }

        // 2026-10-24 Steve Peng：提供目前原圖的四角框，供文字遮罩只移除實體框線；標題可跨越上框。
        // 輸出為原圖座標，96x64 特徵有取樣誤差；像素清除仍須確認原圖上的實線。
        internal static bool TryGetCornerBounds(Bitmap image, TranslationRegion region, out Rectangle corners)
        {
            var lines = InnerLines(Edges(Sample(image)), TextRectangle(region,
                new Rectangle(0, 0, SampleWidth, SampleHeight)));
            corners = lines.IsEmpty ? Rectangle.Empty : Rectangle.FromLTRB(
                (int)Math.Floor((double)lines.Left * image.Width / SampleWidth),
                (int)Math.Floor((double)lines.Top * image.Height / SampleHeight),
                (int)Math.Ceiling((double)lines.Right * image.Width / SampleWidth),
                (int)Math.Ceiling((double)lines.Bottom * image.Height / SampleHeight));
            return !corners.IsEmpty;
        }

        // 2026-10-24 Steve Peng：文字截圖已不含完整外框，改由已存樣本取得 96x64 角框供座標映射。
        internal static bool TryGetTemplateCornerBounds(TranslationRegion region, out Rectangle sampleCorners)
        {
            sampleCorners = region.BorderTemplate?.Length == TemplateLength
                ? InnerLines(Edges(region.BorderTemplate), TextRectangle(region, new Rectangle(0, 0, SampleWidth, SampleHeight)), entireMargin: true)
                : Rectangle.Empty;
            return !sampleCorners.IsEmpty;
        }

        // 2026-10-24 Steve Peng：內框只剩短框片時，重驗會遺失同張完整外框已成立的方向證據。
        // 只回傳當次左右側資格（1／2），供接到同側裁邊的原像素元件補證；不提供擦除模板。
        // 已知孔先依實際 text 映回原圖；與孔相交的側不補證。Bitmap／樣本只在此呼叫存活。
        internal static int VerifiedVerticalSides(Bitmap image, TranslationRegion region, Rectangle text,
            IReadOnlyList<RectangleF> exclusions)
        {
            if(image==null||region.Kind!=RegionKind.Menu||!TryGetTemplateCornerBounds(region,out var oldFrame)||
                !TryLocate(image,region,out _,out var locatedText,out _)||locatedText!=text)return 0;
            using var excluded=image.Clone(new Rectangle(Point.Empty,image.Size),PixelFormat.Format24bppRgb);
            var holes=(exclusions??Array.Empty<RectangleF>()).Where(area=>!area.IsEmpty)
                .Select(area=>Rectangle.Intersect(ProfileGeometry.ToScreen(area,text),new Rectangle(Point.Empty,image.Size))).ToArray();
            using(var graphics=Graphics.FromImage(excluded))using(var brush=new SolidBrush(Color.FromArgb(region.PanelColorArgb)))
                foreach(var hole in holes)graphics.FillRectangle(brush,hole);
            if(!TryLocate(excluded,region,out _,out locatedText,out _)||locatedText!=text)return 0;
            var expected=Edges(region.BorderTemplate);var actual=Edges(Sample(excluded));
            var current=InnerLines(actual,oldFrame,nearby:true);
            // 2026-11-03 Steve Peng：一列高的游標遮罩縮到角框樣本時可能不足一像素。
            // 排除遮罩採向外取整，保留被覆蓋的樣本格；正式框選仍使用嚴格的座標換算。
            var sampleHoles=holes.Where(hole=>hole.Width>0&&hole.Height>0).Select(hole=>Rectangle.Inflate(
                Rectangle.FromLTRB((int)Math.Floor(hole.Left*(double)SampleWidth/image.Width),
                    (int)Math.Floor(hole.Top*(double)SampleHeight/image.Height),
                    (int)Math.Ceiling(hole.Right*(double)SampleWidth/image.Width),
                    (int)Math.Ceiling(hole.Bottom*(double)SampleHeight/image.Height)),1,1)).ToArray();
            bool Side(int oldX,int currentX)
            {
                var patch=new Rectangle(oldX-1,oldFrame.Top+3,3,oldFrame.Height-6);
                var currentPatch=new Rectangle(currentX-1,current.Top+3,3,current.Height-6);
                return !sampleHoles.Any(hole=>hole.IntersectsWith(currentPatch))&&
                    Line(expected,oldX,oldFrame.Top+3,oldFrame.Bottom-3,true)&&
                    Line(actual,currentX,current.Top+3,current.Bottom-3,true)&&
                    ContourMatches(expected,actual,patch,oldFrame,current);
            }
            return (Side(oldFrame.Left,current.Left)?1:0)|(Side(oldFrame.Right-1,current.Right-1)?2:0);
        }

        // 2026-10-21 Steve Peng：手動外框原只在設定座標裁切後比對，視窗移動或面板縮放時會漏掉。
        // 已選矩形與當前畫面的角框都可提議位置；每個候選仍須符合已存四角，不能只因座標相同放行。
        // 輸入完整當前畫面、手動樣本及幾何候選；輸出符合樣本的外框與文字框，均為畫面座標。
        // ponytail: 候選數沿用 SceneRegionDetector 的 32 區上限；只有實際設定超過此數量時才需提高。
        // 2026-10-31 Steve Peng：同一私有clone內的S2共用試驗未通過效能門檻，該路徑保持撤回。
        // 2026-11-01 Steve Peng：功能：逐一驗證登錄外框，輸入為當幀原圖、候選及可選的同幀邊緣表，輸出為外框／文字範圍與原因。
        // 共用表只能由本次ObserveFrame持有；未傳者沿原路，自身登錄及重建crop仍各自取樣，不改角落／尺寸／歧義規則。
        internal static bool TryLocateAnywhere(Bitmap image, TranslationRegion region, IReadOnlyList<TranslationRegion> candidates,
            out Rectangle frame, out Rectangle text, out string reason,Size? expectedSourceSize=null,long? captureId=null,
            Dictionary<(Bitmap Frame, Rectangle Bounds), byte[]> sharedCandidateEdges=null)
        {
            frame = Rectangle.Empty;
            text = Rectangle.Empty;
            reason = "未找到外框特徵";
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            int proposalCount = 0, cropCount = 0, sampleRequests = 0, sampleComputations = 0;
            int candidateEdgeRequests = 0, candidateEdgeComputations = 0, candidateEdgeReuses = 0;
            long sampleTicks = 0;
            Size? sourceSize = null;
            int candidateCount = candidates?.Count ?? 0;
            bool usedShorterDialogue = false;
            void WriteLocateAnalysis(string outcome, Rectangle locatedFrame, Rectangle locatedText, string locationReason, string exceptionType = null)
            {
                if (DiagnosticLog.Current?.Enabled != true) return;
                string templateSha256 = region?.BorderTemplate?.Length > 0
                    ? Convert.ToHexString(SHA256.HashData(region.BorderTemplate)) : null;
                DiagnosticLog.Write("analysis.node", new
                {
                    action = "border.locate_anywhere", capture_id = captureId, region_id = region?.Id,
                    template_sha256 = templateSha256, template_length = region?.BorderTemplate?.Length,
                    source_width = sourceSize?.Width, source_height = sourceSize?.Height, expected_size = expectedSourceSize,
                    candidate_count = candidateCount, proposal_count = proposalCount, crop_count = cropCount,
                    sample_recipe = new { width = SampleWidth, height = SampleHeight, pixel_format = "Format24bppRgb",
                        interpolation = "HighQualityBilinear", pixel_offset = "HighQuality" },
                    sample_requests = sampleRequests, sample_computations = sampleComputations, sample_reuses = candidateEdgeReuses,
                    candidate_edge_requests=candidateEdgeRequests,candidate_edge_computations=candidateEdgeComputations,
                    candidate_edge_reuses=candidateEdgeReuses,shared_candidate_entries=sharedCandidateEdges?.Count??0,
                    candidate_edge_scope=sharedCandidateEdges==null?"not_shared":"current_observe_frame",
                    sample_ticks = sampleTicks, sample_ms = System.Diagnostics.Stopwatch.GetElapsedTime(0, sampleTicks).TotalMilliseconds,
                    outcome, frame=locatedFrame, text=locatedText, reason=locationReason, shorter_dialogue_in_selection=usedShorterDialogue,
                    elapsed_ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    exception_type = exceptionType, scope = sharedCandidateEdges==null?"one_locate_invocation_private_clone":"same_frame_common_candidates"
                });
            }
            byte[] SampleEdges(Bitmap bitmap)
            {
                sampleRequests++;
                sampleComputations++;
                long sampleStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    return Edges(Sample(bitmap));
                }
                finally { sampleTicks += System.Diagnostics.Stopwatch.GetTimestamp() - sampleStarted; }
            }
            try
            {
            var viewport = new Rectangle(Point.Empty, image.Size);
            sourceSize=viewport.Size;
            if (region.BorderTemplate?.Length != TemplateLength)
            { reason = "已存外框特徵不足，請重新框選"; WriteLocateAnalysis("not_located",frame,text,reason); return false; }
            var expected = Edges(region.BorderTemplate);
            var templateLines = InnerLines(expected, TextRectangle(region,
                new Rectangle(0, 0, SampleWidth, SampleHeight)), entireMargin: true);
            if (templateLines.Width <= 0 || templateLines.Height <= 0)
            { reason = "已存外框特徵不足，請重新框選"; WriteLocateAnalysis("not_located",frame,text,reason); return false; }
            // 2026-10-22 Steve Peng：原本直接裁切候選面板，漏掉手動樣本外側留白，移位或縮放時比例因此不符。
            // 改以已存外框線與當前候選推算完整樣本框，再用既有特徵驗證；相同特徵出現在多處時不選任一處。
            var matches = new List<(Rectangle Frame, Rectangle Text, double AuxiliaryDifference)>();
            double AuxiliaryDifference(byte[] edges)
            {
                var lines = InnerLines(edges, templateLines, nearby: true);
                double difference = 0;
                foreach (bool vertical in new[] { true, false })
                    foreach (bool far in new[] { false, true })
                    {
                        bool Connected(byte[] feature, Rectangle box) => Enumerable.Range(-1, 3).Any(delta => Line(feature,
                            (vertical ? (far ? box.Right - 1 : box.Left) : (far ? box.Bottom - 1 : box.Top)) + delta,
                            vertical ? box.Top + 3 : box.Left + 3, vertical ? box.Bottom - 3 : box.Right - 3,
                            vertical, solid: true));
                        if (Connected(expected, templateLines) != Connected(edges, lines)) difference++;
                    }
                var stored = Dividers(expected, templateLines);
                var current = Dividers(edges, lines);
                difference += Math.Abs(stored.Count - current.Count);
                for (int i = 0; i < Math.Min(stored.Count, current.Count); i++) difference += Math.Abs(stored[i] - current[i]);
                return difference;
            }
            double Overlap(Rectangle a, Rectangle b)
            {
                var intersection = Rectangle.Intersect(a, b);
                double area = (double)intersection.Width * intersection.Height;
                return area / ((double)a.Width * a.Height + (double)b.Width * b.Height - area);
            }
            foreach (var candidate in new[] { region }.Concat(candidates ?? Array.Empty<TranslationRegion>()))
            {
                var bounds = ProfileGeometry.ToScreen(candidate.Bounds, viewport);
                if (bounds.Width <= 0 || bounds.Height <= 0 || !viewport.Contains(bounds)) continue;
                // 2026-10-24 Steve Peng：候選 Bounds 含不同厚度的框外留白／色帶，直接拿它當外框會縮錯。
                // 先定位候選自己的四角，再與已存四角對齊，不把候選 padding 當成框線。
                var proposalBounds = bounds;
                proposalCount++;
                // 2026-11-01 Steve Peng：原先每個登錄框都重算同幀共同候選的取樣及邊緣。
                // 共用表只由本次ObserveFrame持有，key綁原圖物件與原像素範圍；只讀byte[]隨呼叫返回釋放參照。
                // 自身登錄候選及template-specific裁圖仍各自驗證，不共用接受結果、不跨影格或改動原Bitmap。
                bool commonCandidate=!ReferenceEquals(candidate,region);
                if(commonCandidate)candidateEdgeRequests++;
                byte[] proposalEdges;
                if(commonCandidate&&sharedCandidateEdges!=null&&sharedCandidateEdges.TryGetValue((image,proposalBounds),out proposalEdges))
                {sampleRequests++;candidateEdgeReuses++;}
                else
                {
                    using var proposal = image.Clone(proposalBounds, PixelFormat.Format24bppRgb);
                    // 2026-10-26 Steve Peng：原位原圖本已符合樣本，重建矩形卻引入縮圖相位誤差。
                    // 原圖四角也成立才加入同一候選集合，仍保留後面的多框歧義拒收。
                    // 2026-11-07 Steve Peng：同一原圖裁片共用唯讀邊緣，定位、原圖四角與排序不重算取樣。
                    proposalEdges=SampleEdges(proposal);
                    if(!commonCandidate&&TryLocate(proposal,region,out _,out var directText,out _,proposalEdges)&&NativeCornersMatch(proposal,region,proposalEdges))
                    {directText.Offset(bounds.Location);matches.Add((bounds,directText,AuxiliaryDifference(proposalEdges)));}
                    if(commonCandidate)
                    {
                        candidateEdgeComputations++;
                        if(sharedCandidateEdges!=null)sharedCandidateEdges[(image,proposalBounds)]=proposalEdges;
                    }
                }
                var candidateNear = ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(TextRectangle(candidate, bounds), proposalBounds),
                    new Rectangle(0, 0, SampleWidth, SampleHeight));
                foreach (var candidateLines in new[] {
                    InnerLines(proposalEdges, candidateNear, entireMargin: true),
                    InnerLines(proposalEdges, new Rectangle(0, 0, SampleWidth, SampleHeight), entireMargin: true) }.Distinct())
                {
                    if (candidateLines.IsEmpty) continue;
                    double cornerLeft = proposalBounds.Left + (double)candidateLines.Left * proposalBounds.Width / SampleWidth;
                    double cornerTop = proposalBounds.Top + (double)candidateLines.Top * proposalBounds.Height / SampleHeight;
                    double scaleX = (double)candidateLines.Width * proposalBounds.Width / SampleWidth / templateLines.Width;
                    double scaleY = (double)candidateLines.Height * proposalBounds.Height / SampleHeight / templateLines.Height;
                    // 2026-10-24 Steve Peng：只比角的局部 L 形曾把窄長地形非等比拉成寬對話框。
                    // 四角間距比例須接近登錄時的選區比例；只容許視窗近比例縮放及15%的邊緣取樣誤差。
                    double originalAspect = region.Bounds.Width * image.Width / (region.Bounds.Height * image.Height);
                    double relativeAspect = scaleX / scaleY / (originalAspect * SampleHeight / SampleWidth);
                    if (!double.IsFinite(relativeAspect) || relativeAspect < .85 || relativeAspect > 1.15)
                    { reason = "外框辨識不確定：四角距離比例不符"; continue; }
                    var sample = Rectangle.FromLTRB(
                        (int)Math.Round(cornerLeft - templateLines.Left * scaleX),
                        (int)Math.Round(cornerTop - templateLines.Top * scaleY),
                        (int)Math.Round(cornerLeft + (SampleWidth - templateLines.Left) * scaleX),
                        (int)Math.Round(cornerTop + (SampleHeight - templateLines.Top) * scaleY));
                    if (sample.Width <= 0 || sample.Height <= 0 || !viewport.Contains(sample)) continue;
                    // 2026-10-26 Steve Peng：縮成96×64的角會丟失已登錄尺寸，讓其他名稱框冒充選單。
                    // 有有效登錄參考時驗當前viewport的兩軸尺寸，沿原兩樣本量化誤差，不新增百分比容許值。
                    if(expectedSourceSize is Size expectedSize&&
                        (Math.Abs(sample.Width-expectedSize.Width)>Math.Ceiling(2d*expectedSize.Width/SampleWidth)||
                         Math.Abs(sample.Height-expectedSize.Height)>Math.Ceiling(2d*expectedSize.Height/SampleHeight)))
                    {reason="外框辨識不確定：來源尺寸與登錄參考不符";continue;}
                    cropCount++;
                    using var crop = image.Clone(sample, PixelFormat.Format24bppRgb);
                    var cropEdges=SampleEdges(crop);
                    if (!TryLocate(crop, region, out _, out var localText, out reason,cropEdges)) continue;
                    if(!NativeCornersMatch(crop,region,cropEdges))
                    {reason="外框辨識不確定：原圖四角兩支方向臂不足";continue;}
                    localText.Offset(sample.Location);
                    if (!matches.Any(match => Overlap(match.Frame, sample) >= .85))
                        matches.Add((sample, localText, AuxiliaryDifference(cropEdges)));
                    break;
                }
            }
            // 2026-11-12 Steve Peng：同一登錄對話會依行數變矮。只在舊框找不到時，用本幀既有候選
            // 核對原選區內的左右邊和原生四角。維持原登錄，不讓其他位置的小框接手。
            if (matches.Count == 0 && expectedSourceSize.HasValue && candidates != null && region.Enabled &&
                !region.AutomaticallyDetected && region.Kind == RegionKind.Dialogue && !region.TextOnlyDetection &&
                !region.ManualSourceBounds.HasValue && region.ManualSourceFragments?.Count is not > 0)
            {
                var registered = ProfileGeometry.ToScreen(region.Bounds, viewport);
                int margin = (int)Math.Ceiling(2d * registered.Width / SampleWidth);
                foreach (var candidate in candidates)
                {
                    var bounds = ProfileGeometry.ToScreen(candidate.Bounds, viewport);
                    if (!registered.Contains(bounds) || bounds.Height >= registered.Height ||
                        bounds.Left - registered.Left > margin || registered.Right - bounds.Right > margin ||
                        matches.Any(match => Overlap(match.Frame, bounds) >= .85))
                        continue;
                    if (TryValidateTrackedLocation(image, region, bounds, out var inner))
                        matches.Add((bounds, inner, 0));
                }
                usedShorterDialogue = matches.Count > 0;
            }
            if (matches.Count == 0) { WriteLocateAnalysis("not_located",frame,text,reason); return false; }
            // 2026-10-24 Steve Peng：相似四角同時出現時，以連線及分隔線排序；它們不替代任何缺角。
            // 完全同型的兩個實框仍有相同分數，維持歧義拒絕；不由儲存座標指定其中一個。
            double best = matches.Min(match => match.AuxiliaryDifference);
            matches = matches.Where(match => Math.Abs(match.AuxiliaryDifference - best) < .01).ToList();
            if (matches.Count > 1)
            { reason = "找到多個相同外框，請移除重複面板或重新設定"; WriteLocateAnalysis("not_located",frame,text,reason); return false; }
            frame = matches[0].Frame;
            text = matches[0].Text;
            reason = null;
            WriteLocateAnalysis("located",frame,text,reason);
            return true;
            }
            catch (Exception ex)
            {
                WriteLocateAnalysis("failed",frame,text,reason,ex.GetType().Name);
                throw;
            }
        }

        // 2026-10-26 Steve Peng：縮圖角點可能由鄰近文字補成；全畫面定位另驗原圖同一接點的兩支 L 臂。
        // 沿用兩樣本相位範圍、五樣本臂長、32差異及Line的65%／缺口條件；不改TryLocate的既有呼叫。
        // 前次已確認的同尺寸位置仍須通過當幀樣本及原生四角，不能直接使用舊座標。
        internal static bool TryValidateTrackedLocation(Bitmap frame, TranslationRegion region, Rectangle bounds, out Rectangle text)
        {
            text = Rectangle.Empty;
            if (region.BorderTemplate?.Length != TemplateLength || bounds.Width <= 0 || bounds.Height <= 0 ||
                !new Rectangle(Point.Empty, frame.Size).Contains(bounds)) return false;
            using var crop = frame.Clone(bounds, PixelFormat.Format24bppRgb);
            var edges = Edges(Sample(crop));
            if (!TryLocate(crop, region, out _, out var local, out _, edges) || !NativeCornersMatch(crop, region, edges)) return false;
            local.Offset(bounds.Location);
            text = local;
            return true;
        }

        private static bool NativeCornersMatch(Bitmap image,TranslationRegion region,byte[] sampledEdges)
        {
            var expected=Edges(region.BorderTemplate);
            var old=InnerLines(expected,TextRectangle(region,new Rectangle(0,0,SampleWidth,SampleHeight)),entireMargin:true);
            var current=InnerLines(sampledEdges,old,nearby:true);if(current.IsEmpty)return false;
            double sx=(double)image.Width/SampleWidth,sy=(double)image.Height/SampleHeight;
            int rx=(int)Math.Ceiling(2*sx),ry=(int)Math.Ceiling(2*sy),lx=Math.Max(5,(int)Math.Ceiling(5*sx)),ly=Math.Max(5,(int)Math.Ceiling(5*sy));
            bool Edge(int x,int y,bool vertical)=>x>0&&y>0&&x<image.Width&&y<image.Height&&Distance(image.GetPixel(x,y),image.GetPixel(vertical?x-1:x,vertical?y:y-1))>=32;
            bool Arm(int x,int y,int direction,bool vertical,int length)
            {
                int hit=0,gap=0,longest=0;
                for(int n=0;n<length;n++)
                {bool found=false;for(int d=-1;d<=1;d++)found|=vertical?Edge(x+d,y+direction*n,true):Edge(x+direction*n,y+d,false);
                    if(found){hit++;gap=0;}else longest=Math.Max(longest,++gap);}
                return hit>=length*.65&&longest<=Math.Max(3,length/5);
            }
            foreach(var c in new[]{(current.Left,current.Top,1,1),(current.Right-1,current.Top,-1,1),
                (current.Left,current.Bottom-1,1,-1),(current.Right-1,current.Bottom-1,-1,-1)})
            {
                int x=(int)Math.Round(c.Item1*sx),y=(int)Math.Round(c.Item2*sy);bool found=false;
                for(int yy=y-ry;yy<=y+ry&&!found;yy++)for(int xx=x-rx;xx<=x+rx&&!found;xx++)
                    found=Arm(xx,yy,c.Item3,false,lx)&&Arm(xx,yy,c.Item4,true,ly);
                if(!found)return false;
            }
            return true;
        }

        private static byte[] Edges(byte[] rgb)
        {
            var result = new byte[SampleWidth * SampleHeight];
            int Difference(int a, int b) => Math.Max(Math.Abs(rgb[a * 3] - rgb[b * 3]),
                Math.Max(Math.Abs(rgb[a * 3 + 1] - rgb[b * 3 + 1]), Math.Abs(rgb[a * 3 + 2] - rgb[b * 3 + 2])));
            for (int y = 1; y < SampleHeight; y++) for (int x = 1; x < SampleWidth; x++)
            {
                int i = y * SampleWidth + x;
                if (Difference(i, i - 1) >= 32) result[i] |= 1;
                if (Difference(i, i - SampleWidth) >= 32) result[i] |= 2;
            }
            return result;
        }

        private static bool Line(byte[] edges, int coordinate, int start, int end, bool vertical, bool solid = false)
        {
            if (coordinate < 1 || coordinate >= (vertical ? SampleWidth : SampleHeight) || end <= start) return false;
            int found = 0, gap = 0, longestGap = 0;
            for (int p = start; p < end; p++)
            {
                bool hit = (edges[vertical ? p * SampleWidth + coordinate : coordinate * SampleWidth + p] & (vertical ? 1 : 2)) != 0;
                if (hit) { found++; gap = 0; } else longestGap = Math.Max(longestGap, ++gap);
            }
            return found >= (end - start) * (solid ? .9 : .65) && longestGap <= (solid ? 1 : Math.Max(3, (end - start) / 5));
        }

        private static Rectangle InnerLines(byte[] edges, Rectangle near, bool nearby = false, bool entireMargin = false)
        {
            bool Corner(int x, int y, int dx, int dy)
            {
                int horizontal = 0, vertical = 0;
                for (int n = 0; n < 5; n++)
                {
                    int px = x + dx * n, py = y + dy * n;
                    if (px < 1 || px >= SampleWidth || py < 1 || py >= SampleHeight) return false;
                    bool h = false, v = false;
                    for (int d = -1; d <= 1; d++)
                    {
                        if (y + d >= 1 && y + d < SampleHeight) h |= (edges[(y + d) * SampleWidth + px] & 2) != 0;
                        if (x + d >= 1 && x + d < SampleWidth) v |= (edges[py * SampleWidth + x + d] & 1) != 0;
                    }
                    if (h) horizontal++; if (v) vertical++;
                }
                return horizontal >= 3 && vertical >= 3;
            }
            int[] Positions(int at, int limit, bool far)
            {
                if (entireMargin) return Enumerable.Range(far ? limit * 3 / 4 : 1,
                    far ? limit - 1 - limit * 3 / 4 : limit / 4).ToArray();
                int distance = nearby ? 2 : 6;
                return Enumerable.Range(Math.Max(1, at - distance),
                    Math.Min(limit - 1, at + distance) - Math.Max(1, at - distance) + 1).ToArray();
            }
            var best = Rectangle.Empty;
            double bestScore = double.MaxValue;
            foreach (int left in Positions(near.Left, SampleWidth, false))
                foreach (int right in Positions(near.Right - 1, SampleWidth, true))
                {
                    if (right - left < 12) continue;
                    foreach (int top in Positions(near.Top, SampleHeight, false))
                    {
                        if (!Corner(left, top, 1, 1) || !Corner(right, top, -1, 1)) continue;
                        foreach (int bottom in Positions(near.Bottom - 1, SampleHeight, true))
                        {
                            if (bottom - top < 8 || !Corner(left, bottom, 1, -1) || !Corner(right, bottom, -1, -1)) continue;
                            double score = Math.Abs(left - near.Left) + Math.Abs(right - near.Right + 1) +
                                Math.Abs(top - near.Top) + Math.Abs(bottom - near.Bottom + 1);
                            if (Line(edges, left, top + 3, bottom - 3, true)) score -= .1;
                            if (Line(edges, right, top + 3, bottom - 3, true)) score -= .1;
                            if (Line(edges, top, left + 3, right - 3, false)) score -= .1;
                            if (Line(edges, bottom, left + 3, right - 3, false)) score -= .1;
                            if (score < bestScore) { bestScore = score; best = Rectangle.FromLTRB(left, top, right + 1, bottom + 1); }
                        }
                    }
                }
            return best;
        }

        private static Rectangle OuterLines(byte[] edges, Rectangle inner)
        {
            int Extent(int at, int direction, bool vertical)
            {
                int limit = vertical ? SampleWidth : SampleHeight;
                int found = at, misses = 0;
                for (int n = 1; n <= 6; n++)
                {
                    int p = at + direction * n;
                    if (p < 1 || p >= limit) return direction < 0 ? 0 : limit - 1;
                    int start = vertical ? inner.Top + 1 : inner.Left + 1;
                    int end = vertical ? inner.Bottom - 1 : inner.Right - 1;
                    if (Line(edges, p, start, Math.Min(end, start + 5), vertical) &&
                        Line(edges, p, Math.Max(start, end - 5), end, vertical)) { found = p; misses = 0; }
                    else if (++misses >= 3) break;
                }
                return found;
            }
            return Rectangle.FromLTRB(Extent(inner.Left, -1, true), Extent(inner.Top, -1, false),
                Extent(inner.Right - 1, 1, true) + 1, Extent(inner.Bottom - 1, 1, false) + 1);
        }

        private static bool ContourMatches(byte[] expected, byte[] actual, Rectangle patch, Rectangle oldFrame, Rectangle newFrame)
        {
            int measured = 0, matched = 0;
            patch.Intersect(new Rectangle(1, 1, SampleWidth - 1, SampleHeight - 1));
            for (int y = patch.Top; y < patch.Bottom; y++) for (int x = patch.Left; x < patch.Right; x++)
            {
                byte edge = expected[y * SampleWidth + x];
                if (edge == 0) continue;
                int ax = (int)Math.Round(newFrame.Left + (x - oldFrame.Left) * (double)(newFrame.Width - 1) / (oldFrame.Width - 1));
                int ay = (int)Math.Round(newFrame.Top + (y - oldFrame.Top) * (double)(newFrame.Height - 1) / (oldFrame.Height - 1));
                bool found = false;
                for (int yy = Math.Max(1, ay - 1); yy <= Math.Min(SampleHeight - 1, ay + 1); yy++)
                    for (int xx = Math.Max(1, ax - 1); xx <= Math.Min(SampleWidth - 1, ax + 1); xx++)
                        found |= (actual[yy * SampleWidth + xx] & edge) == edge;
                measured++; if (found) matched++;
            }
            return measured >= 3 && matched >= measured * .75;
        }

        private static List<double> Dividers(byte[] edges, Rectangle inner)
        {
            // 2026-10-04 Steve Peng：長句的筆畫原會被當成分隔線，換頁即誤判為新外框。
            // 框內分隔線須近乎連續；外框四邊仍沿用原容差，不放寬角落或位置比對。
            var found = new List<double>();
            int previous = -10;
            for (int y = inner.Top + 4; y < inner.Bottom - 4; y++)
                if (Line(edges, y, inner.Left + 3, inner.Right - 3, false, solid: true))
                {
                    if (y - previous > 2) found.Add((double)(y - inner.Top) / inner.Height);
                    previous = y;
                }
            previous = -10;
            for (int x = inner.Left + 4; x < inner.Right - 4; x++)
                if (Line(edges, x, inner.Top + 3, inner.Bottom - 3, true, solid: true))
                {
                    if (x - previous > 2) found.Add(2 + (double)(x - inner.Left) / inner.Width);
                    previous = x;
                }
            return found;
        }

        private static int Distance(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

        internal static byte[] Sample(Bitmap image)
        {
            using var sample = new Bitmap(SampleWidth, SampleHeight, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(sample))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.DrawImage(image, new Rectangle(0, 0, SampleWidth, SampleHeight));
            }
            var pixels = new byte[TemplateLength];
            for (int y = 0; y < SampleHeight; y++)
                for (int x = 0; x < SampleWidth; x++)
                {
                    Color color = sample.GetPixel(x, y);
                    int offset = (y * SampleWidth + x) * 3;
                    pixels[offset] = color.R; pixels[offset + 1] = color.G; pixels[offset + 2] = color.B;
                }
            return pixels;
        }
    }
}
