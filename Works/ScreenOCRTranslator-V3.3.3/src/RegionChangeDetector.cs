using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Linq;

namespace ScreenOCRTranslator
{
    // 2026-10-02 Steve Peng：只比較面板與筆畫外觀，不執行本機 OCR。
    internal static class RegionChangeDetector
    {
        internal sealed class Feature
        {
            public int Width { get; init; }
            public int Height { get; init; }
            public byte[] Pixels { get; init; }
            public bool HasText { get; init; }
            public string Hash { get; init; }
            public string ExactContentHash { get; init; }
            // 2026-10-05 Steve Peng：相對內框的文字群座標隨筆畫保存；舊紀錄缺少此欄仍可重算原图。
            public IReadOnlyList<RectangleF> TextAreas { get; init; }
            public IReadOnlyList<RectangleF> SafeAreas { get; init; }
            public IReadOnlyList<RectangleF> GraphicAreas { get; init; }
            // 2026-10-24 Steve Peng：清框證據原在分群／送圖前遺失，矩形聯集會再次帶回已排除框線。
            // 與 Pixels 同座標的唯讀當次框點；各 Feature 快照共用，不寫入快取或 profile。
            [Newtonsoft.Json.JsonIgnore] public byte[] ExcludedRules { get; init; }
            [Newtonsoft.Json.JsonIgnore] public byte[] Colors { get; init; }
            [Newtonsoft.Json.JsonIgnore] public byte[] Luminance { get; init; }
        }

        // 2026-10-03 Steve Peng：原本等距取樣與最近鄰縮圖會對齊遊戲的 RGB 點陣，
        // 米白背景因而被當成綠色。底色與筆畫共用平均縮圖；送往 API 的原圖不縮小。
        internal static Bitmap CreatePanelSample(Bitmap image, bool smooth = false, int maxWidth = 320, int maxHeight = 240)
        {
            double scale = Math.Min(1, Math.Min((double)maxWidth / image.Width, (double)maxHeight / image.Height));
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            if (!smooth && width == image.Width && height == image.Height)
                return image.Clone(new Rectangle(Point.Empty, image.Size), PixelFormat.Format24bppRgb);
            var sample = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(sample))
            {
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(image, new Rectangle(0, 0, width, height));
            }
            // 2026-10-04 Steve Peng：小選單未縮圖時殘留 CRT 條紋，底色比例會跌破門檻。
            // 所有大小都可採 3x3 平均，僅用於本機特徵；純色文字保留細字，不強制模糊。
            if (!smooth) return sample;
            var bits = sample.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
            var input = new byte[bits.Stride * height];
            try
            {
                Marshal.Copy(bits.Scan0, input, 0, input.Length);
                var output = new byte[input.Length];
                for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int sum = 0, count = 0;
                        for (int yy = Math.Max(0, y - 1); yy <= Math.Min(height - 1, y + 1); yy++)
                            for (int xx = Math.Max(0, x - 1); xx <= Math.Min(width - 1, x + 1); xx++)
                            { sum += input[yy * bits.Stride + xx * 3 + channel]; count++; }
                        output[y * bits.Stride + x * 3 + channel] = (byte)(sum / count);
                    }
                Marshal.Copy(output, 0, bits.Scan0, output.Length);
            }
            finally { sample.UnlockBits(bits); }
            return sample;
        }

        // 輸入為原始區域與已校準底色；輸出受限大小的筆畫遮罩。
        // ponytail: 純色面板啟發式，複雜動態底圖需另做實機相容性驗證。
        public static Feature Analyze(Bitmap image, TranslationRegion region, bool monitored = false, bool preserveResolution = false)
        {
            // 2026-10-04 Steve Peng：320 像素寬使箭頭只剩一兩個變動點；本機文字特徵保留較完整圖形。
            // 2026-10-23 Steve Peng：送圖不再縮小；灰階只在翻譯區確認後由共用上傳編碼器處理。
            // 2026-10-29 Steve Peng：畫權原把512高縮圖誤當原圖域，尺寸不符便撤銷整區。
            // 原尺寸模式只供逐像素繪製安全；既有來源特徵預設仍受限。副本與遮罩僅在本次分析存活。
            int maxWidth=preserveResolution?image.Width:960,maxHeight=preserveResolution?image.Height:512;
            using var sample = CreatePanelSample(image, maxWidth: maxWidth, maxHeight: maxHeight);
            int width = sample.Width, height = sample.Height;
            var bits = sample.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            var raw = new byte[bits.Stride * height];
            try { Marshal.Copy(bits.Scan0, raw, 0, raw.Length); }
            finally { sample.UnlockBits(bits); }
            Color panel = Color.FromArgb(region.PanelColorArgb);
            int rawBackground = 0;
            for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
            {
                int offset = y * bits.Stride + x * 3;
                if (Math.Max(Math.Abs(raw[offset] - panel.B), Math.Max(Math.Abs(raw[offset + 1] - panel.G), Math.Abs(raw[offset + 2] - panel.R))) <= region.BackgroundTolerance) rawBackground++;
            }
            // 底色因條紋不足時才使用平均圖；純色面板不模糊兩像素標點或單像素雜點。
            if ((double)rawBackground / (width * height) < region.MinimumBackgroundFraction)
            {
                using var smoothed = CreatePanelSample(image, smooth: true, maxWidth: maxWidth, maxHeight: maxHeight);
                var filtered = smoothed.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try { Marshal.Copy(filtered.Scan0, raw, 0, raw.Length); }
                finally { smoothed.UnlockBits(filtered); }
            }
            var pixels = new byte[width * height];
            var colors = new byte[pixels.Length];
            var luminances = new byte[pixels.Length];
            var ignored = new bool[pixels.Length];
            int measured = 0, background = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    var point = new PointF((x + .5f) / width, (y + .5f) / height);
                    bool skip = region.Kind == RegionKind.Menu && point.X < region.CursorWidth;
                    foreach (var hole in region.IgnoreAreas) skip |= hole.Contains(point);
                    if (region.MatchedGraphics != null) foreach (var hole in region.MatchedGraphics) skip |= hole.Contains(point);
                    int index = y * width + x;
                    ignored[index] = skip;
                    if (skip) continue;
                    measured++;
                    int offset = y * bits.Stride + x * 3;
                    // 影片壓縮在彩色箭頭旁產生淡色光暈，RGB 最大差會把光暈當新筆畫。
                    // 用亮度與色彩濃度辨識實際筆畫，保留高對比細字，不用全圖變動比例。
                    int luminance=(77*raw[offset+2]+150*raw[offset+1]+29*raw[offset])/256;
                    luminances[index] = (byte)luminance;
                    int panelLuminance=(77*panel.R+150*panel.G+29*panel.B)/256;
                    int chroma=Math.Max(raw[offset],Math.Max(raw[offset+1],raw[offset+2]))-Math.Min(raw[offset],Math.Min(raw[offset+1],raw[offset+2]));
                    int panelChroma=Math.Max(panel.R,Math.Max(panel.G,panel.B))-Math.Min(panel.R,Math.Min(panel.G,panel.B));
                    int distance=region.DetectorTextAreas == null
                        ? Math.Max(Math.Abs(luminance-panelLuminance),Math.Abs(chroma-panelChroma)/2)
                        : Math.Max(Math.Abs(raw[offset]-panel.B),Math.Max(Math.Abs(raw[offset+1]-panel.G),Math.Abs(raw[offset+2]-panel.R)));
                    if (distance <= region.BackgroundTolerance) background++;
                    else
                    {
                        pixels[index] = 1;
                        colors[index] = ColorGroup(raw[offset + 2], raw[offset + 1], raw[offset]);
                    }
                }
            // 孤立單點不當文字；仍保存相鄰的細筆畫及單字變更。
            var cleaned = (byte[])pixels.Clone();
            int ink = 0, edges = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    if (pixels[index] == 0) continue;
                    int neighbours = 0;
                    if (x > 0) neighbours += pixels[index - 1];
                    if (x + 1 < width) neighbours += pixels[index + 1];
                    if (y > 0) neighbours += pixels[index - width];
                    if (y + 1 < height) neighbours += pixels[index + width];
                    if (neighbours == 0 && region.DetectorTextAreas == null) cleaned[index] = 0;
                    else
                    {
                        ink++;
                        if ((x + 1 < width && !ignored[index + 1] && pixels[index + 1] == 0) ||
                            (y + 1 < height && !ignored[index + width] && pixels[index + width] == 0)) edges++;
                    }
                }
            // 2026-10-04 Steve Peng：已登錄外框的內角可能落進文字裁切，空白頁因四角殘影而被送出。
            // 至少三個不同角都出現貼住兩邊的小圖形才移除；保留一般文字與單一短字變更。
            // 2026-10-24 Steve Peng：監看的框上標題原在此被整列裁短，再清線已無法還原。
            // 監看改交 TextRegionMap 依四角與原像素處理；一次性手動預設仍沿用原分析。
            if (region.BorderTemplate.Length > 0 && region.DetectorTextAreas == null && !monitored)
            {
                // 四邊長線可能和角落連在一起，不能只看整個連通區的長寬比。
                // 從貼邊的連續線找出內緣，排除該線外側的外框；不影響框內的小字與數字。
                int trimLeft=0,trimRight=width,trimTop=0,trimBottom=height;
                for(int x=0;x<width;x++)
                    if(x<width*.04||x>=width*.96)
                    {
                        int count=0;for(int y=0;y<height;y++)
                            if(cleaned[y*width+x]!=0 || x>0&&cleaned[y*width+x-1]!=0 || x+1<width&&cleaned[y*width+x+1]!=0)count++;
                        if(count>=height*.8){if(x<width/2)trimLeft=Math.Max(trimLeft,Math.Min(width,x+2));else trimRight=Math.Min(trimRight,Math.Max(0,x-1));}
                    }
                for(int y=0;y<height;y++)
                    if(y<height*.04||y>=height*.96)
                    {
                        int count=0;for(int x=0;x<width;x++)
                            if(cleaned[y*width+x]!=0 || y>0&&cleaned[(y-1)*width+x]!=0 || y+1<height&&cleaned[(y+1)*width+x]!=0)count++;
                        if(count>=width*.8){if(y<height/2)trimTop=Math.Max(trimTop,Math.Min(height,y+2));else trimBottom=Math.Min(trimBottom,Math.Max(0,y-1));}
                    }
                for(int y=0;y<height;y++)for(int x=0;x<width;x++)if(x<trimLeft||x>=trimRight||y<trimTop||y>=trimBottom)cleaned[y*width+x]=0;
                // 貼邊長線與角落屬於外框，不作文字；單一角也需排除，不能等待三個角同時出現。
                byte textColor=Enumerable.Range(0,cleaned.Length).Where(i=>cleaned[i]!=0)
                    .GroupBy(i=>colors[i]).OrderByDescending(g=>g.Count()).Select(g=>g.Key).FirstOrDefault();
                foreach (var points in Components(new Feature { Width = width, Height = height, Pixels = cleaned }))
                {
                    int l = points.Min(p => p.X), t = points.Min(p => p.Y), r = points.Max(p => p.X), b = points.Max(p => p.Y);
                    bool vertical = (l <= 2 || r >= width - 3) && r - l <= Math.Max(4, width * .025) && b - t >= height * .4;
                    bool horizontal = (t <= 2 || b >= height - 3) && b - t <= Math.Max(4, height * .025) && r - l >= width * .4;
                    bool corner = (l <= 1 || r >= width - 2) && (t <= 1 || b >= height - 2) &&
                        r - l < width * .04 && b - t < height * .12;
                    // 框角斜線可能不直接碰到裁切邊；僅排除貼角且異於正文顏色的小框飾。
                    corner |= (l < width*.02 || r >= width*.98) && (t < height*.12 || b >= height*.88) &&
                        r-l < width*.04 && b-t < height*.12 &&
                        points.Count(p=>colors[p.Y*width+p.X]>1 && colors[p.Y*width+p.X]!=textColor)>=points.Count*.75;
                    if (vertical || horizontal || corner) foreach (var p in points) cleaned[p.Y * width + p.X] = 0;
                }
                var cornerParts = Components(new Feature { Width = width, Height = height, Pixels = cleaned })
                    .Where(points => points.Max(p => p.X) - points.Min(p => p.X) < width * .04 &&
                        points.Max(p => p.Y) - points.Min(p => p.Y) < height * .12 &&
                        (points.Min(p => p.X) == 0 || points.Max(p => p.X) == width - 1) &&
                        (points.Min(p => p.Y) == 0 || points.Max(p => p.Y) == height - 1)).ToArray();
                if (cornerParts.Select(p => (p.Min(v => v.X) == 0, p.Min(v => v.Y) == 0)).Distinct().Count() >= 3)
                    foreach (var points in cornerParts) foreach (var point in points) cleaned[point.Y * width + point.X] = 0;
            }
            var result = new Feature
            {
                GraphicAreas = region.MatchedGraphics?.ToArray(),
                Width = width, Height = height, Pixels = cleaned, Colors = colors, Luminance = luminances,
                HasText = measured > 0 && (double)background / measured >= region.MinimumBackgroundFraction && cleaned.Count(p => p != 0) >= 12 && ink >= 12 && edges >= 8,
                Hash = Convert.ToHexString(SHA256.HashData(cleaned))
            };
            var recovered = TextRegionMap.TryLocalContrast(result, region, out var polarity);
            if (polarity.Length > 0)
            {
                for (int index = 0; index < recovered.Pixels.Length; index++)
                    if (recovered.Pixels[index] != 0)
                    {
                        int offset = index / width * bits.Stride + index % width * 3;
                        colors[index] = ColorGroup(raw[offset + 2], raw[offset + 1], raw[offset]);
                    }
                DiagnosticLog.Write("text.local_contrast", new { region_id = region.Id, width, height, polarity });
            }
            return recovered;
        }

        private static byte ColorGroup(int red, int green, int blue)
        {
            int maximum = Math.Max(red, Math.Max(green, blue)), minimum = Math.Min(red, Math.Min(green, blue));
            if (maximum - minimum < 45) return 1;
            double hue = maximum == red ? 60.0 * (green - blue) / (maximum - minimum) :
                maximum == green ? 120 + 60.0 * (blue - red) / (maximum - minimum) : 240 + 60.0 * (red - green) / (maximum - minimum);
            return (byte)(2 + ((int)Math.Round((hue + 360) / 30) % 12));
        }

        public static bool Same(Feature left, Feature right)
        {
            if (left == null || right == null || left.Width != right.Width || left.Height != right.Height || left.HasText != right.HasText) return false;
            if (left.TextAreas != null && right.TextAreas != null && !TextRegionMap.SameAreas(left.TextAreas, right.TextAreas)) return false;
            if (left.ExactContentHash != null || right.ExactContentHash != null)
                if (left.ExactContentHash != right.ExactContentHash) return false;
            // 底色容差與孤立雜點已在 Analyze 排除；留下的相鄰筆畫嚴格比對，
            // 不用整張平均百分比吃掉一個數字或短小標點的改變。
            return left.Pixels.AsSpan().SequenceEqual(right.Pixels);
        }

        // 2026-10-11 Steve Peng：原先另以安全框、讀序及兩成筆畫否決比例；特徵比較恢復以完整固定域計算。
        // 輸入為同尺寸的固定特徵與當次特徵；輸出完整域比例。正式監看原圖使用 SourceChangeFraction，不以此替代 RGB。
        internal static bool WithinObservationTolerance(Feature anchor, Feature current, Feature rawAnchor, Feature rawCurrent, double limit,
            out double supportFraction, out double inkFraction)
        {
            supportFraction = inkFraction = 1;
            if (!(limit >= 0 && limit <= .2) || anchor?.HasText != true || current?.HasText != true ||
                anchor.Width != current.Width || anchor.Height != current.Height ||
                rawAnchor?.Width != anchor.Width || rawAnchor?.Height != anchor.Height ||
                rawCurrent?.Width != anchor.Width || rawCurrent?.Height != anchor.Height) return false;
            int changed = 0;
            for (int index = 0; index < anchor.Pixels.Length; index++)
            {
                if (anchor.Pixels[index] != current.Pixels[index] || rawAnchor.Pixels[index] != rawCurrent.Pixels[index]) changed++;
            }
            supportFraction = inkFraction = (double)changed / anchor.Pixels.Length;
            return supportFraction <= limit;
        }

        // 2026-10-11 Steve Peng：原先監看只看裁切後筆畫，底色及框外字可能繞過或否決 10%；改比較固定完整原圖。
        // 輸入為固定基準與當次 Bitmap；任一 RGB 通道不同或基準位置缺少像素，即算一個像素，輸出不同像素／固定完整面積。
        // 新圖超出基準的空間不擴充分母；不持有輸入，兩個逐列 byte buffer 僅在此呼叫存活，缺圖回傳 1。
        internal static double SourceChangeFraction(Bitmap anchor, Bitmap current)
        {
            if (anchor == null || current == null) return 1;
            var domain = new Rectangle(Point.Empty, anchor.Size);
            var a = anchor.LockBits(domain, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var b = current.LockBits(new Rectangle(Point.Empty, current.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    byte[] ar = new byte[anchor.Width * 3], br = new byte[current.Width * 3];
                    int width = Math.Min(anchor.Width, current.Width), height = Math.Min(anchor.Height, current.Height);
                    long changed = (long)anchor.Width * anchor.Height - (long)width * height;
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(a.Scan0 + y * a.Stride, ar, 0, ar.Length);
                        Marshal.Copy(b.Scan0 + y * b.Stride, br, 0, br.Length);
                        for (int x = 0; x < width * 3; x += 3)
                            if (ar[x] != br[x] || ar[x + 1] != br[x + 1] || ar[x + 2] != br[x + 2]) changed++;
                    }
                    return (double)changed / ((long)anchor.Width * anchor.Height);
                }
                finally { current.UnlockBits(b); }
            }
            finally { anchor.UnlockBits(a); }
        }

        // 2026-10-03 Steve Peng：以整個框選區域的筆畫遮罩計算變動比例；尺寸或文字狀態改變不算小變動。
        public static double ChangeFraction(Feature left, Feature right)
        {
            if (left == null || right == null || left.Width != right.Width || left.Height != right.Height || left.HasText != right.HasText) return 1;
            int changed = 0;
            for (int i = 0; i < left.Pixels.Length; i++)
                if (left.Pixels[i] != right.Pixels[i]) changed++;
            return (double)changed / left.Pixels.Length;
        }

        // 2026-10-16 Steve Peng：完整截圖面積曾稀釋文字變動，RGB 壓縮色差又會誤判尚未穩定。
        // 輸入是已扣除排除圖元的本機筆畫；以兩次文字外接框聯集為分母，回傳不同像素比例。
        // 尺寸／文字存在狀態不同回傳 1；只借用遮罩，不建立或持有額外影像。
        internal static double TextChangeFraction(Feature left, Feature right)
        {
            if(left?.HasText!=true||right?.HasText!=true||left.Width!=right.Width||left.Height!=right.Height)return 1;
            int l=left.Width,t=left.Height,r=0,b=0,changed=0;
            for(int i=0;i<left.Pixels.Length;i++)
            {
                if(left.Pixels[i]!=right.Pixels[i])changed++;
                if(left.Pixels[i]==0&&right.Pixels[i]==0)continue;
                int x=i%left.Width,y=i/left.Width;l=Math.Min(l,x);t=Math.Min(t,y);r=Math.Max(r,x+1);b=Math.Max(b,y+1);
            }
            return r>l&&b>t?(double)changed/((r-l)*(b-t)):1;
        }

        // 2026-10-17 Steve Peng：舊裁圖漏掉換行新增文字；將起始與本輪完整遮罩對齊原畫面座標再比對。
        // 輸入為既有筆畫及各自原位，輸出文字外接矩形內的變動比例；排除孔已由遮罩扣除。
        // 只借用不可變 Feature，不建立影像或保存額外 buffer；尺寸抖動不要求 RGB 完全相同。
        internal static double TextChangeFraction(Feature left,Feature right,Rectangle leftBounds,Rectangle rightBounds)
        {
            if(left?.HasText!=true||right?.HasText!=true||leftBounds.Width<=0||leftBounds.Height<=0||rightBounds.Width<=0||rightBounds.Height<=0)return 1;
            if(leftBounds==rightBounds)return TextChangeFraction(left,right);
            var area=Rectangle.Union(leftBounds,rightBounds);int l=area.Right,t=area.Bottom,r=area.Left,b=area.Top,changed=0;
            bool Ink(Feature f,Rectangle bounds,int x,int y)=>bounds.Contains(x,y)&&f.Pixels[
                (int)((long)(y-bounds.Top)*f.Height/bounds.Height)*f.Width+(int)((long)(x-bounds.Left)*f.Width/bounds.Width)]!=0;
            for(int y=area.Top;y<area.Bottom;y++)for(int x=area.Left;x<area.Right;x++)
            {
                bool a=Ink(left,leftBounds,x,y),c=Ink(right,rightBounds,x,y);if(a!=c)changed++;
                if(!a&&!c)continue;l=Math.Min(l,x);t=Math.Min(t,y);r=Math.Max(r,x+1);b=Math.Max(b,y+1);
            }
            return r>l&&b>t?(double)changed/((r-l)*(b-t)):1;
        }

        // 2026-10-03 Steve Peng：原本比例只除以外框內部；換算為完整框選面積，外框是否存在另由四邊比對確認。
        // 不更動筆畫特徵與快取 hash；持續的小字或數字變更仍由 controller 確認，不能直接套用固定 5%。
        public static double ChangeFraction(Feature left, Feature right, RectangleF textBounds)
            => ChangeFraction(left, right) * textBounds.Width * textBounds.Height;

        // 2026-10-04 Steve Peng：原本先以整張變動比例擋掉游標，尺寸較大的圖示無法被排除。
        // 至少兩列出現相近輪廓的增減，且其餘正文未變，才記錄此遊戲的游標；不設全圖變動上限。
        // ponytail: 首次學習需跨列或完整閃動返回；與文字相連或不規則動畫仍需實際驗收。
        public static bool MenuCursorMoved(Feature left, Feature right, TranslationRegion region)
        {
            if (left == null || right == null || !left.HasText || !right.HasText || left.Width != right.Width || left.Height != right.Height ||
                region.Kind != RegionKind.Menu || region.RowEdges.Count < 3) return false;
            var rows = new System.Collections.Generic.HashSet<int>();
            var removed = new System.Collections.Generic.List<Point>();
            var added = new System.Collections.Generic.List<Point>();
            int rightmost = -1;
            for (int y = 0; y < left.Height; y++) for (int x = 0; x < left.Width; x++)
            {
                int index = y * left.Width + x;
                if (left.Pixels[index] == right.Pixels[index]) continue;
                rightmost = Math.Max(rightmost, x);
                if (left.Pixels[index] != 0) removed.Add(new Point(x, y));
                if (right.Pixels[index] != 0) added.Add(new Point(x, y));
                float position = (y + .5f) / left.Height;
                for (int row = 0; row < region.RowEdges.Count - 1; row++)
                    if (position >= region.RowEdges[row] && position < region.RowEdges[row + 1]) { rows.Add(row); break; }
            }
            var oldCursor = DescribeCursor(removed, left.Width, left.Height);
            var newCursor = DescribeCursor(added, right.Width, right.Height);
            if (rows.Count < 2 || !SimilarCursorOutline(oldCursor, newCursor)) return false;
            // 改變的筆畫右側必須仍有未變的選項正文；一列中的單字或數字改變仍走原本確認。
            foreach (int row in rows)
            {
                bool text = false;
                int top = (int)(region.RowEdges[row] * left.Height), bottom = (int)(region.RowEdges[row + 1] * left.Height);
                for (int y = top; y < bottom && !text; y++) for (int x = 0; x < left.Width; x++)
                    if (x >= Math.Min(oldCursor.X, newCursor.X) * left.Width - 2 && x <= rightmost + 2) continue;
                    else
                    if (left.Pixels[y * left.Width + x] != 0 && right.Pixels[y * left.Width + x] != 0) { text = true; break; }
                if (!text) return false;
            }
            RememberCursor(region, oldCursor);
            RememberCursor(region, newCursor);
            return true;
        }

        // 2026-10-03 Steve Peng：原本只確認換列位置，左側改字也可能被當成游標。
        // 取各高度的左右外緣，不比較內部填色；允許實心／空心、濾鏡及少量縮放差異。
        // 輸入為本次變動點與取樣尺寸；輸出相對位置及 12 段輪廓。過大或少於四點的變動不學習。
        private static CursorFeature DescribeCursor(System.Collections.Generic.List<Point> points, int width, int height, byte color = 0)
        {
            if (points.Count < 4) return null;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0;
            foreach (var point in points) { minX = Math.Min(minX, point.X); minY = Math.Min(minY, point.Y); maxX = Math.Max(maxX, point.X); maxY = Math.Max(maxY, point.Y); }
            var bounds = Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
            if (bounds.Width > width * .5 || bounds.Height > height * .5 || bounds.Width < 3 || bounds.Height < 4) return null;
            var edges = new byte[24];
            for (int bin = 0; bin < 12; bin++)
            {
                edges[bin * 2] = 255;
                foreach (var point in points)
                    if ((point.Y - bounds.Top) * 12 / bounds.Height == bin)
                    {
                        byte x = (byte)((point.X - bounds.Left) * 255 / Math.Max(1, bounds.Width - 1));
                        edges[bin * 2] = Math.Min(edges[bin * 2], x);
                        edges[bin * 2 + 1] = Math.Max(edges[bin * 2 + 1], x);
                    }
            }
            return new CursorFeature { X = (float)bounds.X / width, Y = (float)bounds.Y / height, Width = (float)bounds.Width / width,
                Height = (float)bounds.Height / height, Edges = edges, ColorGroup = color };
        }

        private static bool SimilarCursorOutline(CursorFeature a, CursorFeature b)
        {
            if (a == null || b == null || (a.ColorGroup != 0 && b.ColorGroup != 0 && a.ColorGroup != b.ColorGroup) ||
                Math.Abs((double)a.Width / b.Width - 1) > .25 || Math.Abs((double)a.Height / b.Height - 1) > .25) return false;
            int measured = 0;
            double difference = 0;
            for (int bin = 0; bin < 12; bin++)
            {
                int offset = bin * 2;
                bool emptyA = a.Edges[offset] > a.Edges[offset + 1], emptyB = b.Edges[offset] > b.Edges[offset + 1];
                if (emptyA || emptyB) { if (emptyA != emptyB) difference += 1; continue; }
                difference += (Math.Abs(a.Edges[offset] - b.Edges[offset]) + Math.Abs(a.Edges[offset + 1] - b.Edges[offset + 1])) / 510.0;
                measured++;
            }
            return measured >= 4 && difference / 12 <= .12;
        }

        private static void RememberCursor(TranslationRegion region, CursorFeature cursor)
        {
            if (cursor != null && region.CursorFeatures.Count < 8 && !region.CursorFeatures.Exists(saved =>
                Math.Abs(saved.X - cursor.X) <= .02 && (region.Kind == RegionKind.Menu || Math.Abs(saved.Y - cursor.Y) <= .02) &&
                SimilarCursorOutline(saved, cursor)))
                region.CursorFeatures = new System.Collections.Generic.List<CursorFeature>(region.CursorFeatures) { cursor };
        }

        // 2026-10-03 Steve Peng：小變動回到原畫面後才學習閃動圖示；以該區域相對位置與輪廓保存，沒有通用箭頭圖案。
        public static void LearnBlinkCursor(Feature basis, byte[] changes, TranslationRegion region, Feature alternate = null)
        {
            if (changes == null) return;
            // 從差異所在位置回到完整圖形，保存輪廓，而不是保存一兩個改變的像素。
            foreach (var image in new[] { basis, alternate }.Where(f => f != null && f.Width == basis.Width && f.Height == basis.Height))
                foreach (var points in Components(image, separateColors: true))
                    if (points.Any(p => changes[p.Y * image.Width + p.X] != 0))
                        RememberCursor(region, DescribeCursor(points, image.Width, image.Height,
                            image.Colors?[points[0].Y * image.Width + points[0].X] ?? 0));
        }

        public static bool KnownCursorOnly(Feature left, Feature right, TranslationRegion region)
        {
            if (region.CursorFeatures.Count == 0 || left == null || right == null ||
                !left.HasText || !right.HasText || left.Width != right.Width || left.Height != right.Height) return false;
            return Same(WithoutKnownCursors(left, region), WithoutKnownCursors(right, region));
        }

        // 2026-10-04 Steve Peng：差異可落在彩色圖示內部的暗色陰影；必須回到完整輪廓，不能只取差異點。
        // 同色、同位置、相同粗略內部形狀且其餘文字完全相同，才學習此遊戲的圖示。
        // 相鄰同色字串及內部筆畫改變不學習，避免把數字 8 改成 0 當成游標。
        public static bool LearnContourCursor(Feature left, Feature right, TranslationRegion region)
        {
            var pair = ContourCursor(left, right);
            if (pair == null) return false;
            int count = region.CursorFeatures.Count;
            RememberCursor(region, DescribeCursor(pair, left.Width, left.Height, CursorColor(left, pair)));
            return region.CursorFeatures.Count != count;
        }

        // 2026-10-04 Steve Peng：CRT 將同一圖示拆成不同色邊；取完整連通外形的主要色，保留各遊戲特徵。
        private static byte CursorColor(Feature feature, List<Point> points)
            => feature.Colors == null ? (byte)0 : points.Where(p => feature.Pixels[p.Y * feature.Width + p.X] != 0)
                .GroupBy(p => feature.Colors[p.Y * feature.Width + p.X]).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        private static List<Point> ContourCursor(Feature left, Feature right)
        {
            if (left?.Colors == null || right?.Colors == null || !left.HasText || !right.HasText || left.Width != right.Width || left.Height != right.Height) return null;
            var changes = Enumerable.Range(0,left.Pixels.Length).Where(i=>left.Pixels[i]!=right.Pixels[i]).ToArray();
            if(changes.Length==0)return null;
            // 2026-10-04 Steve Peng：原本依色相拆開箭頭，色邊與內部陰影會造成假變更及反覆取消。
            // 以完整連通外形比對，再確認顏色、內部粗略形狀及其餘文字；不使用整圖變動比例。
            var parts=Components(left).Where(p=>p.Count>=2).ToList();
            var other=Components(right).Where(p=>p.Count>=2).ToList();
            byte dominant=Enumerable.Range(0,left.Pixels.Length).Where(i=>left.Pixels[i]!=0)
                .GroupBy(i=>left.Colors[i]).OrderByDescending(g=>g.Count()).Select(g=>g.Key).FirstOrDefault();
            Rectangle Bounds(List<Point> points)=>Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1);
            List<Point> Complete(List<Point> core,List<List<Point>> all)
            {
                var box=Bounds(core);var near=Rectangle.Inflate(box,2,2);var result=new List<Point>(core);
                foreach(var p in all.Where(p=>p!=core))
                {
                    var b=Bounds(p);
                    if(b.Width<=box.Width&&b.Height<=box.Height&&(b.Width<=box.Width/2||b.Height<=box.Height/2)&&near.IntersectsWith(b))result.AddRange(p);
                }
                return result;
            }
            byte[] Shape(List<Point> points,Rectangle bounds)
            {
                var grid=new byte[64];
                foreach(var p in points)grid[Math.Min(7,(p.Y-bounds.Top)*8/bounds.Height)*8+Math.Min(7,(p.X-bounds.Left)*8/bounds.Width)]=1;
                return grid;
            }
            foreach(var part in parts)
            {
                if(part.Count<12)continue;
                byte color=CursorColor(left,part);
                if(color<=1||color==dominant)continue;
                var bounds=Bounds(part);
                var complete=Complete(part,parts);var completeBounds=Bounds(complete);
                if(!changes.All(i=>completeBounds.Contains(i%left.Width,i/left.Width)))continue;
                var cursor=DescribeCursor(part,left.Width,left.Height,color);
                if(cursor==null)continue;
                // 同列鄰近同色圖形通常是字串；需要保留其內部字元的變更。
                if(parts.Any(p=>p!=part&&CursorColor(left,p)==color&&
                    Bounds(p).Width>=bounds.Width*.4&&Bounds(p).Height>=bounds.Height*.5&&
                    Math.Abs(Bounds(p).Top-bounds.Top)<bounds.Height/3&&
                    Math.Abs(Bounds(p).Left-bounds.Left)<bounds.Height*3))continue;
                foreach(var target in other)
                {
                    if(CursorColor(right,target)!=color)continue;
                    var targetBounds=Bounds(target);
                    var a=Shape(part,bounds);var b=Shape(target,targetBounds);
                    if(Math.Abs(bounds.Left-targetBounds.Left)>2||Math.Abs(bounds.Top-targetBounds.Top)>2||
                        Math.Abs(bounds.Right-targetBounds.Right)>2||Math.Abs(bounds.Bottom-targetBounds.Bottom)>2||
                        a.Where((v,i)=>v!=b[i]).Count()>2||
                        !SimilarCursorOutline(cursor,DescribeCursor(target,right.Width,right.Height,color)))continue;
                    return complete.Concat(Complete(target,other)).Distinct().ToList();
                }
            }
            return null;
        }

        // 2026-10-04 Steve Peng：原本只比較差異量，且已學到的游標沒有從快取及送圖移除。
        // 逐個連通圖形比對該遊戲的輪廓、尺寸和位置，只移除實際命中的圖形，不遮整列。
        // 輸入為筆畫遮罩與區域；輸出新的文字遮罩／命中矩形，原遮罩保持不變。
        public static Feature WithoutKnownCursors(Feature feature, TranslationRegion region)
        {
            if (feature == null || region.CursorFeatures.Count == 0) return feature;
            var pixels = (byte[])feature.Pixels.Clone();
            foreach(var saved in region.CursorFeatures.Where(s=>s.ColorGroup>1))
                if(StoredCursorPresent(feature,saved,region))
                {
                    var bounds=ProfileGeometry.ToScreen(new RectangleF(saved.X,saved.Y,saved.Width,saved.Height),new Rectangle(0,0,feature.Width,feature.Height));
                    for(int y=bounds.Top;y<bounds.Bottom;y++)for(int x=bounds.Left;x<bounds.Right;x++)pixels[y*feature.Width+x]=0;
                }
            var parts=Components(feature).ToList();
            foreach (var points in parts)
            {
                var cursor = DescribeCursor(points, feature.Width, feature.Height,
                    CursorColor(feature,points));
                var saved=cursor==null?null:region.CursorFeatures.FirstOrDefault(saved => saved.Width * feature.Width >= 3 &&
                    Math.Abs(saved.X - cursor.X) <= .02 &&
                    (region.Kind == RegionKind.Menu || Math.Abs(saved.Y - cursor.Y) <= .02) && SimilarCursorOutline(saved, cursor));
                if (saved != null)
                {
                    var bounds=ProfileGeometry.ToScreen(CursorRectangle(cursor,saved,region),new Rectangle(0,0,feature.Width,feature.Height));
                    // 符合已學輪廓後使用保存的完整圖示範圍，內部灰色陰影不另算文字。
                    // 對話保留已存與本次外形的聯集；選單跟隨本次實際游標位置。
                    for(int y=bounds.Top;y<bounds.Bottom;y++)for(int x=bounds.Left;x<bounds.Right;x++)pixels[y*feature.Width+x]=0;
                }
            }
            return new Feature { Width = feature.Width, Height = feature.Height, Pixels = pixels, Colors = feature.Colors,
                HasText = feature.HasText && pixels.Count(p => p != 0) >= 12, Hash = Convert.ToHexString(SHA256.HashData(pixels)), TextAreas = feature.TextAreas,
                ExactContentHash = feature.ExactContentHash,
                SafeAreas = feature.SafeAreas,
                GraphicAreas = feature.GraphicAreas,
                ExcludedRules = feature.ExcludedRules,
                Luminance = feature.Luminance };
        }

        public static List<RectangleF> CursorAreas(Feature feature, TranslationRegion region)
        {
            var result = feature?.GraphicAreas?.ToList() ?? new List<RectangleF>();
            if (feature == null || region.CursorFeatures.Count == 0) return result;
            foreach(var saved in region.CursorFeatures.Where(s=>s.ColorGroup>1))
                if(StoredCursorPresent(feature,saved,region))result.Add(new RectangleF(saved.X,saved.Y,saved.Width,saved.Height));
            foreach (var points in Components(feature))
            {
                var cursor=DescribeCursor(points,feature.Width,feature.Height,CursorColor(feature,points));
                var saved=cursor==null?null:region.CursorFeatures.FirstOrDefault(s=>Math.Abs(s.X-cursor.X)<=.02&&
                    (region.Kind==RegionKind.Menu||Math.Abs(s.Y-cursor.Y)<=.02)&&SimilarCursorOutline(s,cursor));
                if(saved!=null)
                {
                    var bounds=CursorRectangle(cursor,saved,region);
                    if(!result.Contains(bounds))result.Add(bounds);
                }
            }
            return result;
        }

        private static bool StoredCursorPresent(Feature feature,CursorFeature saved,TranslationRegion region)
        {
            if(region.Kind==RegionKind.Menu)return false; // 選單使用下方實際列槽與連通圖形定位。
            var bounds=ProfileGeometry.ToScreen(new RectangleF(saved.X,saved.Y,saved.Width,saved.Height),new Rectangle(0,0,feature.Width,feature.Height));
            var points=new List<Point>();
            for(int y=bounds.Top;y<bounds.Bottom;y++)for(int x=bounds.Left;x<bounds.Right;x++)if(feature.Pixels[y*feature.Width+x]!=0)points.Add(new Point(x,y));
            return SimilarCursorOutline(saved,DescribeCursor(points,feature.Width,feature.Height,saved.ColorGroup));
        }

        private static RectangleF CursorRectangle(CursorFeature actual,CursorFeature saved,TranslationRegion region)
        {
            float y=saved.Y;
            if(region.Kind==RegionKind.Menu)
            {
                // 2026-10-04 Steve Peng：列槽邊界不等於游標位移；原換算留下箭頭筆畫，造成重送。
                // 已確認相同輪廓後直接使用目前圖示位置，送圖、快取及覆蓋孔洞共用此結果。
                y=actual.Y;
            }
            y=Math.Clamp(y,0,1-saved.Height);
            var learned = new RectangleF(saved.X,y,saved.Width,saved.Height);
            // 2026-10-04 Steve Peng：濾鏡使色邊移動一兩個像素，固定舊矩形會留下箭頭外緣。
            // 只在輪廓命中後合併本次實際外形，不擴大為整列或固定百分比排除區。
            return RectangleF.Union(learned, new RectangleF(actual.X,actual.Y,actual.Width,actual.Height));
        }

        // 首次閃動必須是與其餘文字分開的小圖形，並等到原畫面返回才記錄。
        // 持續變更的字或數字只等待一般穩定時間；不以全圖變動比例延後。
        public static bool BlinkCandidate(Feature basis, Feature changed)
        {
            if (basis == null || changed == null || !basis.HasText || !changed.HasText ||
                basis.Width != changed.Width || basis.Height != changed.Height) return false;
            var points = new List<Point>();
            bool removed = false, added = false;
            for (int i = 0; i < basis.Pixels.Length; i++)
                if (basis.Pixels[i] != changed.Pixels[i])
                { points.Add(new Point(i % basis.Width, i / basis.Width)); removed |= basis.Pixels[i] != 0; added |= changed.Pixels[i] != 0; }
            if (points.Count == 0) return false;
            if(ContourCursor(basis,changed)!=null)return true;
            if (removed && added) return false;
            var cursor = DescribeCursor(points, basis.Width, basis.Height);
            if (cursor == null || cursor.Width / cursor.Height < .2 || cursor.Width / cursor.Height > 5) return false;
            var bounds = ProfileGeometry.ToScreen(new RectangleF(cursor.X, cursor.Y, cursor.Width, cursor.Height),
                new Rectangle(0, 0, basis.Width, basis.Height));
            var around = Rectangle.Inflate(bounds, 2, 2);
            around.Intersect(new Rectangle(0, 0, basis.Width, basis.Height));
            for (int y = around.Top; y < around.Bottom; y++) for (int x = around.Left; x < around.Right; x++)
                if (!bounds.Contains(x, y) && (basis.Pixels[y * basis.Width + x] != 0 || changed.Pixels[y * basis.Width + x] != 0)) return false;
            return true;
        }

        internal static IEnumerable<List<Point>> Components(Feature feature, bool separateColors = false, bool diagonal = false)
        {
            var visited = new bool[feature.Pixels.Length];
            var pending = new Queue<int>();
            for (int i = 0; i < feature.Pixels.Length; i++)
            {
                if (visited[i] || feature.Pixels[i] == 0) continue;
                var points = new List<Point>();
                visited[i] = true; pending.Enqueue(i);
                while (pending.Count > 0)
                {
                    int at = pending.Dequeue(), x = at % feature.Width, y = at / feature.Width;
                    points.Add(new Point(x, y));
                    void Visit(int n) { if (!visited[n] && feature.Pixels[n] != 0 &&
                        (!separateColors || feature.Colors == null || feature.Colors[n] == feature.Colors[at]))
                        { visited[n] = true; pending.Enqueue(n); } }
                    if (x > 0) Visit(at - 1); if (x + 1 < feature.Width) Visit(at + 1);
                    if (y > 0) Visit(at - feature.Width); if (y + 1 < feature.Height) Visit(at + feature.Width);
                    if (diagonal && y > 0)
                    {
                        if (x > 0) Visit(at - feature.Width - 1);
                        if (x + 1 < feature.Width) Visit(at - feature.Width + 1);
                    }
                    if (diagonal && y + 1 < feature.Height)
                    {
                        if (x > 0) Visit(at + feature.Width - 1);
                        if (x + 1 < feature.Width) Visit(at + feature.Width + 1);
                    }
                }
                yield return points;
            }
        }
    }
}
