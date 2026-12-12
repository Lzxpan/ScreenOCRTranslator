using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace ScreenOCRTranslator
{
    // 2026-10-23 Steve Peng：原本只按文字距離合併，跨底色或框線仍會變成同一送圖。
    // 只讀當次 RGB；提供底色、字色與兩文字框的分隔檢查，不修改原圖或持有跨影格狀態。
    // ponytail: 沿用 BackgroundTolerance 與量化眾數；圖案／漸層底圖仍需另外驗證，不能當成純色面板。
    internal sealed class TextPanelMap
    {
        private readonly byte[] rgb;
        private readonly int width, height, tolerance;
        private readonly Func<int, int, bool> analysisInk;
        private readonly Func<int, int, bool> excludedRule;
        private readonly Dictionary<Rectangle, Color> backgrounds = new();
        private readonly Dictionary<Rectangle, Color[]> nativePatterns = new();
        private Rectangle Client => new(Point.Empty, new Size(width, height));

        internal TextPanelMap(Bitmap image, int tolerance = 36)
            : this(image, tolerance, null) { }

        // 2026-10-24 Steve Peng：原 RGB 暗列可能是前段已確認的 CRT 底色，不能在送圖時又當框線。
        // 監看呼叫可借用同次分析的前景支持；未提供者維持原判斷。委派僅存活於當次 map，不保存影格。
        internal TextPanelMap(Bitmap image, int tolerance, Func<int, int, bool> analysisInk)
            : this(image, tolerance, analysisInk, null) { }

        internal TextPanelMap(Bitmap image, int tolerance, Func<int, int, bool> analysisInk, Func<int, int, bool> excludedRule)
        {
            width = image.Width; height = image.Height; this.tolerance = tolerance;
            this.analysisInk = analysisInk;
            this.excludedRule = excludedRule;
            using var copy = image.Clone(Client, PixelFormat.Format24bppRgb);
            var data = copy.LockBits(Client, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            rgb = new byte[checked(width * height * 3)];
            try { for (int y = 0; y < height; y++) Marshal.Copy(data.Scan0 + y * data.Stride, rgb, y * width * 3, width * 3); }
            finally { copy.UnlockBits(data); }
        }

        internal Color Pixel(int x, int y)
        { int p = (y * width + x) * 3; return Color.FromArgb(rgb[p + 2], rgb[p + 1], rgb[p]); }

        private static int Difference(Color a, Color b) => Math.Max(Math.Abs(a.R - b.R),
            Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

        // 2026-10-26 Steve Peng：CRT的2×2底色相位曾被RGB長線誤判成分隔線，拆開同句並拒送首行。
        // 各相位沿既有16階眾數且須嚴格多數，兩軸都變色；同相位沿原BackgroundTolerance，不平滑或改寫送圖。
        private Color[] NativePattern(Rectangle box, Func<int,int,bool> include = null, bool tolerateQuantization = false)
        {
            if(include==null&&nativePatterns.TryGetValue(box,out var known))return known;
            var palette=new Color[4];var total=new int[4];var matched=new int[4];
            // 2026-11-23 Steve Peng：四相位逐格讀取各自同奇偶的像素，省下其餘三相的重掃。
            // 每相位的讀取順序、首個 RGB、同票規則和嚴格多數檢查維持相同。
            for(int phase=0;phase<4;phase++)
                palette[phase]=Mode(box,include,Color.Empty,sampled:false,nativePhase:phase);
            for(int y=box.Top;y<box.Bottom;y++)for(int x=box.Left;x<box.Right;x++)
            {if(include!=null&&!include(x,y))continue;int at=(x&1)|((y&1)<<1);total[at]++;if(tolerateQuantization?Difference(Pixel(x,y),palette[at])<=Math.Min(12,tolerance):
                ColorKey(Pixel(x,y))==ColorKey(palette[at]))matched[at]++;}
            bool valid=Enumerable.Range(0,4).All(i=>matched[i]>total[i]-matched[i])&&
                (ColorKey(palette[0])!=ColorKey(palette[1])||ColorKey(palette[2])!=ColorKey(palette[3]))&&
                (ColorKey(palette[0])!=ColorKey(palette[2])||ColorKey(palette[1])!=ColorKey(palette[3]));
            var result=valid?palette:null;
            if(include==null)nativePatterns[box]=result;
            return result;
        }

        // 2026-10-31 Steve Peng：影片CRT底色被逐像素回貼檢查當成未知圖元，產生940個假孔。
        // 只從本幀文字裁圖及已知圖元以外取樣；沿用原2×2相位、嚴格多數及RGB容差。
        // 無有效相位就回傳null，不能據此授予未知內容畫權；陣列只存活於本次繪製。
        // 2026-11-29 Steve Peng：逐像素 LINQ 搜尋會為每個取樣點配置委派，改用同一組矩形的索引檢查。
        // 僅移除取樣時的配置。仍使用當幀原色、相同排除區和相同背景判定。
        internal Color[] BackgroundPattern(Rectangle box,IReadOnlyList<Rectangle> excluded,bool tolerateQuantization=false)
        {
            bool Include(int x, int y)
            {
                for (int i = 0; i < excluded.Count; i++)
                    if (excluded[i].Contains(x, y)) return false;
                return true;
            }

            return NativePattern(Rectangle.Intersect(box,Client),Include,tolerateQuantization);
        }

        // 2026-11-29 Steve Peng：地圖上的白字可被偵測成完整正文框，但同框底下仍有機體。
        // 當幀必須有原底色支持，才沿用整段清底。不同顏色的未知內容繼續保留原畫。
        internal bool HasCurrentPaintBackdrop(Rectangle field, double minimum)
        {
            field = Rectangle.Intersect(field, Client);
            if (field.Width <= 0 || field.Height <= 0) return false;
            // 2026-11-29 Steve Peng 插值筆畫的暗邊可能搶到量化色組的第一個顏色。
            // 此處以本幀實際出現最多的顏色核對原底色。其餘取色仍保留既有色組。
            var background = Mode(field, null, Color.Empty, sampled: false, exact: true);
            int limit = Math.Min(12, tolerance);
            int support = 0, required = (int)Math.Ceiling((long)field.Width * field.Height * minimum);
            for (int y = field.Top; y < field.Bottom; y++)
                for (int x = field.Left; x < field.Right; x++)
                {
                    int p = (y * width + x) * 3;
                    if (Math.Max(Math.Abs(rgb[p] - background.B),
                            Math.Max(Math.Abs(rgb[p + 1] - background.G), Math.Abs(rgb[p + 2] - background.R))) <= limit &&
                        ++support >= required) return true;
                }
            return NativePattern(field, tolerateQuantization: true) != null;
        }

        internal bool NativeBackground(Color[] pattern,int x,int y)=>pattern!=null&&
            IsBackdrop(x,y,default,pattern);

        internal bool IsBackdrop(int x,int y,Color solid,Color[] pattern) =>
            Difference(Pixel(x,y),pattern==null?solid:pattern[(x&1)|((y&1)<<1)])<=tolerance;

        private static int ColorKey(Color color)=>ColorKey(color.R,color.G,color.B);
        private static int ColorKey(byte r, byte g, byte b)=>(r>>4)<<8|(g>>4)<<4|(b>>4);

        private Color Mode(Rectangle area, Func<int, int, bool> include, Color fallback, bool sampled, int nativePhase = -1, bool exact = false)
        {
            // 2026-11-22 Steve Peng：原本逐像素建立 Color 並對同一色階查表兩次。
            // 只記第一次的原圖位移與計數。勝出時仍回傳原 RGB，保留同票順序與空區回退。
            var histogram = new Dictionary<int, (int Count, int FirstPixel)>();
            int bestCount = 0, bestPixel = -1, stepX = sampled ? Math.Max(1, (area.Width + 31) / 32) : 1,
                stepY = sampled ? Math.Max(1, (area.Height + 31) / 32) : 1;
            int startX = area.Left, startY = area.Top;
            if (nativePhase >= 0)
            {
                startX += (startX & 1) ^ (nativePhase & 1);
                startY += (startY & 1) ^ (nativePhase >> 1);
                stepX = stepY = 2;
            }
            for (int y = startY; y < area.Bottom; y += stepY) for (int x = startX; x < area.Right; x += stepX)
            {
                if (include != null && !include(x, y)) continue;
                int pixel = (y * width + x) * 3;
                int key = exact ? (rgb[pixel + 2] << 16) | (rgb[pixel + 1] << 8) | rgb[pixel]
                    : ColorKey(rgb[pixel + 2], rgb[pixel + 1], rgb[pixel]);
                ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(histogram, key, out bool exists);
                if (!exists) bucket.FirstPixel = pixel;
                if (++bucket.Count > bestCount) { bestCount = bucket.Count; bestPixel = bucket.FirstPixel; }
            }
            return bestPixel < 0 ? fallback : Color.FromArgb(rgb[bestPixel + 2], rgb[bestPixel + 1], rgb[bestPixel]);
        }

        internal Color Background(Rectangle box, Rectangle? sampleBounds = null)
        {
            box = Rectangle.Intersect(box, Client);
            if (box.IsEmpty) return Color.Empty;
            if (!sampleBounds.HasValue && backgrounds.TryGetValue(box, out var known)) return known;
            var around = Rectangle.Intersect(Rectangle.Inflate(box, Math.Max(2, box.Height / 3), Math.Max(2, box.Height / 3)), Client);
            // 2026-11-25 Steve Peng：同幀內框補證的底色只取框內環帶，避免與整幀取樣快取混用。
            if (sampleBounds is Rectangle limit)
                return Mode(Rectangle.Intersect(around, limit), (x, y) => !box.Contains(x, y), Color.Empty, sampled: false);
            // CRT 週期網點會與等距取樣鎖相；完整統計仍回傳原圖實際 RGB，不改送圖像素。
            var fallback = Mode(box, null, Pixel(box.Left, box.Top), sampled: false);
            return backgrounds[box] = Mode(around, (x, y) => !box.Contains(x, y), fallback, sampled: false);
        }

        internal (Color Background, Color Foreground) Colors(Rectangle box, RegionChangeDetector.Feature feature = null,
            Func<int,int,bool> includeInk = null)
        {
            box = Rectangle.Intersect(box, Client);
            if (box.IsEmpty) return (Color.Empty, Color.Empty);
            var background = Background(box);
            bool Ink(int x, int y) => Difference(Pixel(x, y), background) > tolerance &&
                (includeInk == null || includeInk(x,y)) &&
                (feature == null || feature.Pixels[(int)((long)y * feature.Height / height) * feature.Width +
                    (int)((long)x * feature.Width / width)] != 0);
            bool Core(int x,int y)
            {
                if(!Ink(x,y))return false;
                int neighbours=(x>0&&Difference(Pixel(x-1,y),background)>tolerance?1:0)+
                    (x+1<width&&Difference(Pixel(x+1,y),background)>tolerance?1:0)+
                    (y>0&&Difference(Pixel(x,y-1),background)>tolerance?1:0)+
                    (y+1<height&&Difference(Pixel(x,y+1),background)>tolerance?1:0);
                return neighbours>=3;
            }
            // 只為取色優先採筆畫內部；不刪除細字、網點或改寫任何原圖／來源遮罩。
            var foreground=Mode(box,Core,Color.Empty,sampled:false);
            return (background,foreground.IsEmpty?Mode(box,Ink,Color.Empty,sampled:false):foreground);
        }

        // 2026-11-01 Steve Peng：來源分組原只量整段；監看可彙總同次面板檢查內部成本，預設caller不產生紀錄。
        internal bool SamePanel(Rectangle a, Rectangle b, Rectangle? ruleBounds = null,Action<string,double> measured=null,
            Action<Rectangle,bool,bool?,long,long> queryMeasured=null, Color[] confirmedBackdrop=null, Rectangle? sampleBounds=null)
        {
            long started=measured==null?0:Stopwatch.GetTimestamp();
            a = Rectangle.Intersect(a, Client); b = Rectangle.Intersect(b, Client);
            if (a.IsEmpty || b.IsEmpty) return true;
            Color first = Background(a, sampleBounds), second = Background(b, sampleBounds);
            measured?.Invoke("background",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if ((sampleBounds.HasValue && (first.IsEmpty || second.IsEmpty)) || Difference(first, second) > tolerance) return false;
            // 標題與內文的外接矩形可能包住旁邊上框線，即使兩者間沒有一條完整分隔線。
            // 2026-10-26 Steve Peng：自動NN的3px留邊曾把正文下方外框借作兩段中間的分隔線。
            // 有原始正文域時只在該域驗外部線段；底色、兩段間框線guard及其他呼叫的原行為不變。
            started=measured==null?0:Stopwatch.GetTimestamp();
            Func<int,int,bool> confirmed = confirmedBackdrop == null
                ? (x,y) => a.Contains(x,y) || b.Contains(x,y)
                : (x,y) => a.Contains(x,y) || b.Contains(x,y) || NativeBackground(confirmedBackdrop,x,y);
            bool excluded=HasExcludedRule(Rectangle.Intersect(Rectangle.Union(a,b),ruleBounds??Client),
                confirmed,measured:measured,queryMeasured:queryMeasured);
            measured?.Invoke("excluded_rule",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if(excluded)return false;
            started=measured==null?0:Stopwatch.GetTimestamp();
            var pattern=confirmedBackdrop??NativePattern(Rectangle.Union(a,b));
            measured?.Invoke("native_pattern",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            bool Different(int x, int y) => (analysisInk == null || analysisInk(x, y)) &&
                !NativeBackground(pattern,x,y)&&
                Difference(Pixel(x, y), first) > tolerance && Difference(Pixel(x, y), second) > tolerance;
            bool Rule(Rectangle gap, bool horizontal)
            {
                gap = Rectangle.Intersect(gap, Client);
                if (gap.Width < 1 || gap.Height < 1) return false;
                int span = horizontal ? gap.Width : gap.Height;
                for (int line = horizontal ? gap.Top : gap.Left; line < (horizontal ? gap.Bottom : gap.Right); line++)
                {
                    int run = 0;
                    for (int p = horizontal ? gap.Left : gap.Top; p < (horizontal ? gap.Right : gap.Bottom); p++)
                    {
                        run = Different(horizontal ? p : line, horizontal ? line : p) ? run + 1 : 0;
                        if (run >= Math.Max(4, (int)Math.Ceiling(span * .8))) return true;
                    }
                }
                return false;
            }
            int left = Math.Min(a.Left, b.Left), right = Math.Max(a.Right, b.Right),
                top = Math.Min(a.Top, b.Top), bottom = Math.Max(a.Bottom, b.Bottom);
            started=measured==null?0:Stopwatch.GetTimestamp();
            bool separated=a.Bottom <= b.Top && Rule(Rectangle.FromLTRB(left, a.Bottom, right, b.Top), true) ||
                b.Bottom <= a.Top && Rule(Rectangle.FromLTRB(left, b.Bottom, right, a.Top), true) ||
                a.Right <= b.Left && Rule(Rectangle.FromLTRB(a.Right, top, b.Left, bottom), false) ||
                b.Right <= a.Left && Rule(Rectangle.FromLTRB(b.Right, top, a.Left, bottom), false);
            measured?.Invoke("gap_rule",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return !separated;
        }

        // 2026-10-26 Steve Peng：自動分群的繩狀框每一像素欄皆斷續，原直線run漏掉0005／0006中央雙框。
        // 只供自動候選補證：至少4原像素寬、沿原80%支持，且框帶須在文字兩端外各延伸一字高。
        // 沿用原底色／CRT相位排除；單字長筆畫不具兩端延伸，手動來源與快捷不呼叫此補證。
        internal bool HasExtendedRuleBetween(Rectangle a, Rectangle b)
        {
            a=Rectangle.Intersect(a,Client);b=Rectangle.Intersect(b,Client);if(a.IsEmpty||b.IsEmpty)return false;
            var first=Background(a);var second=Background(b);var pattern=NativePattern(Rectangle.Union(a,b));
            bool Different(int x,int y)=>!NativeBackground(pattern,x,y)&&Difference(Pixel(x,y),first)>tolerance&&Difference(Pixel(x,y),second)>tolerance;
            foreach(bool horizontal in new[]{true,false})
            {
                Rectangle gap;
                if(horizontal)
                {
                    if(a.Bottom>b.Top&&b.Bottom>a.Top)continue;
                    gap=Rectangle.FromLTRB(Math.Min(a.Left,b.Left),Math.Min(a.Bottom,b.Bottom),Math.Max(a.Right,b.Right),Math.Max(a.Top,b.Top));
                }
                else
                {
                    if(a.Right>b.Left&&b.Right>a.Left)continue;
                    gap=Rectangle.FromLTRB(Math.Min(a.Right,b.Right),Math.Min(a.Top,b.Top),Math.Max(a.Left,b.Left),Math.Max(a.Bottom,b.Bottom));
                }
                int across=horizontal?gap.Height:gap.Width,span=horizontal?gap.Width:gap.Height;
                int extend=Math.Max(a.Height,b.Height),band=Math.Min(across,Math.Max(4,Math.Min(a.Height,b.Height)));
                if(across<4||span<4)continue;
                int start=(horizontal?gap.Left:gap.Top)-extend,end=(horizontal?gap.Right:gap.Bottom)+extend;
                if(start<0||end>(horizontal?width:height))continue;
                // 2026-11-28 Steve Peng：相鄰框帶視窗原會重掃幾乎相同的像素。滑動時只移除舊邊並加入新邊。
                // 保留每個視窗的四像素支持，以及原前段、中段、後段百分比與容差。
                int sideStart = horizontal ? gap.Top : gap.Left;
                int windows = across - band + 1;
                var before = new int[windows];
                var middle = new int[windows];
                var after = new int[windows];
                for (int p = start; p < end; p++)
                {
                    var counts = p < start + extend ? before : p >= end - extend ? after : middle;
                    bool HasInk(int q) => Different(horizontal ? p : q, horizontal ? q : p);
                    int support = 0;
                    for (int q = sideStart; q < sideStart + band; q++)
                        if (HasInk(q)) support++;
                    if (support >= 4) counts[0]++;
                    for (int i = 1; i < windows; i++)
                    {
                        if (HasInk(sideStart + i - 1)) support--;
                        if (HasInk(sideStart + i + band - 1)) support++;
                        if (support >= 4) counts[i]++;
                    }
                }
                int edgeMinimum = (int)Math.Ceiling(extend * .8);
                int middleMinimum = (int)Math.Ceiling(span * .8);
                for (int i = 0; i < windows; i++)
                    if (before[i] >= edgeMinimum && after[i] >= edgeMinimum && middle[i] >= middleMinimum)
                        return true;
            }
            return false;
        }

        internal Rectangle[] Groups(IEnumerable<Rectangle> boxes)
        {
            var groups = new List<List<Rectangle>>();
            foreach (var box in boxes.Where(b => b.Width > 0 && b.Height > 0))
            {
                var joined = groups.Where(g => g.Any(other => SamePanel(other, box))).ToArray();
                if (joined.Length == 0) groups.Add(new() { box });
                else { joined[0].Add(box); foreach (var group in joined.Skip(1)) { joined[0].AddRange(group); groups.Remove(group); } }
            }
            return groups.Select(g => g.Aggregate(Rectangle.Union)).OrderBy(b => b.Top).ThenBy(b => b.Left).ToArray();
        }

        internal Rectangle InkBounds(Rectangle box, Func<int, int, bool> confirmed)
        {
            box = Rectangle.Intersect(box, Client);
            Color background = Background(box);
            int left=box.Right,top=box.Bottom,right=box.Left,bottom=box.Top;
            for(int y=box.Top;y<box.Bottom;y++)for(int x=box.Left;x<box.Right;x++)
                if(confirmed(x,y)&&Difference(Pixel(x,y),background)>tolerance)
                {left=Math.Min(left,x);top=Math.Min(top,y);right=Math.Max(right,x+1);bottom=Math.Max(bottom,y+1);}
            return right>left&&bottom>top?Rectangle.FromLTRB(left,top,right,bottom):Rectangle.Empty;
        }

        // 2026-10-24 Steve Peng：正向遮罩已排除的框線，仍可能被文字矩形聯集帶回送圖。
        // 只檢查原像素裁圖是否跨到線段，不用此結果判定外框；CRT 較暗底色仍屬同一面板。
        // 2026-11-02 Steve Peng：原本只有掃描耗時；同次監看可加總實際訪問量及提前返回，不逐像素記錄。
        // queryMeasured輸入：原圖clamp後矩形、knownOnly、結果(null表示開始)、已知／未知掃描次數；未傳者維持原判斷。
        internal bool HasExcludedRule(Rectangle box, Func<int,int,bool> confirmed, bool knownOnly=false,Action<string,double> measured=null,
            Action<Rectangle,bool,bool?,long,long> queryMeasured=null, Func<Rectangle,bool,bool> allowRuleFringe=null)
        {
            long started=measured==null?0:Stopwatch.GetTimestamp();
            box=Rectangle.Intersect(box,Client);
            long area=(long)Math.Max(0,box.Width)*Math.Max(0,box.Height);
            queryMeasured?.Invoke(box,knownOnly,null,0,0);
            // 已經由本次框結構確認的排除點，不因矩形聯集或 CRT 斷線而重新成為可送出的內容。
            if(excludedRule!=null)
                for(int y=box.Top;y<box.Bottom;y++)for(int x=box.Left;x<box.Right;x++)
                if(excludedRule(x,y) && allowRuleFringe?.Invoke(new Rectangle(x,y,1,1),true)!=true)
                {measured?.Invoke("known_mask_scan",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                    queryMeasured?.Invoke(box,knownOnly,true,(long)(y-box.Top)*box.Width+x-box.Left+1,0);return true;}
            measured?.Invoke("known_mask_scan",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            long knownPixels=excludedRule==null?0:area;
            if(knownOnly){queryMeasured?.Invoke(box,knownOnly,false,knownPixels,0);return false;}
            var background=Background(box);
            Color[] pattern=null;bool patternChecked=false;
            started=measured==null?0:Stopwatch.GetTimestamp();
            long inspectedPixels = 0;
            int contrast = Math.Max(64,tolerance*2);
            foreach(bool horizontal in new[]{true,false})
            {
                int span=horizontal?box.Width:box.Height,lines=horizontal?box.Height:box.Width;
                // 2026-11-28 Steve Peng：行長容不下原有連續像素門檻時，未知框線無法成立。
                // 已知圖元與框線先照舊查完，查詢計數改為真正檢查的像素。
                int required = Math.Max(32, (int)Math.Ceiling(span * .5));
                if (span < required) continue;
                for(int line=0;line<lines;line++)
                {
                    int run=0;
                    for(int p=0;p<span;p++)
                    {
                        int x=box.Left+(horizontal?p:line),y=box.Top+(horizontal?line:p);
                        run=!confirmed(x,y)&&(analysisInk==null||analysisInk(x,y))&&
                            Difference(Pixel(x,y),background)>contrast?run+1:0;
                        if(run>=required)
                        {
                            if(!patternChecked){pattern=NativePattern(box);patternChecked=true;}
                            bool backdrop=pattern!=null;
                            for(int at=p-run+1;at<=p&&backdrop;at++)backdrop=NativeBackground(pattern,
                                box.Left+(horizontal?at:line),box.Top+(horizontal?line:at));
                            if(!backdrop && allowRuleFringe?.Invoke(horizontal
                                    ? new Rectangle(box.Left+p-run+1,box.Top+line,run,1)
                                    : new Rectangle(box.Left+line,box.Top+p-run+1,1,run),false)!=true)
                            {
                                measured?.Invoke("unconfirmed_rule_scan",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                                queryMeasured?.Invoke(box,knownOnly,true,knownPixels,inspectedPixels+(long)line*span+p+1);return true;}
                            run=0;
                        }
                    }
                }
                inspectedPixels += area;
            }
            measured?.Invoke("unconfirmed_rule_scan",Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            queryMeasured?.Invoke(box,knownOnly,false,knownPixels,inspectedPixels);
            return false;
        }

        internal Rectangle[] TextBands(Rectangle box, Func<int,int,bool> confirmed,
            Func<Rectangle,bool> blocksJoin=null)
        {
            var bands=new List<Rectangle>();
            for(int y=box.Top;y<box.Bottom;y++)
            {
                var row=InkBounds(new Rectangle(box.Left,y,box.Width,1),confirmed);
                if(row.IsEmpty)continue;
                if(bands.Count>0&&bands[^1].Bottom==y)bands[^1]=Rectangle.Union(bands[^1],row);
                else bands.Add(row);
            }
            int gap=bands.Count==0?0:Math.Max(2,bands.Max(b=>b.Height)/2);
            for(int i=1;i<bands.Count;)
            {
                var union=Rectangle.Union(bands[i-1],bands[i]);
                if(bands[i].Top-bands[i-1].Bottom<=gap&&blocksJoin?.Invoke(union)!=true&&!HasExcludedRule(union,confirmed))
                {bands[i-1]=union;bands.RemoveAt(i);}
                else i++;
            }
            return bands.ToArray();
        }
    }
}
