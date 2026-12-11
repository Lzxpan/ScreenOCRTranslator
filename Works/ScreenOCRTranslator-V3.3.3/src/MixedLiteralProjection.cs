using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;
using Tesseract;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = OpenCvSharp.Size;

namespace ScreenOCRTranslator
{
    // 2026-11-29 Steve Peng：僅為已取得譯文的混合正文核對當前原筆畫。
    // 兩次本機讀值同意的原文才有資格繪製。沒有資格的像素包含數字、圖元及辨識不明的筆畫。
    internal sealed class MixedLiteralProjection : IDisposable
    {
        internal sealed record Part(Rectangle Bounds, string Source, string Translation);
        private sealed record Symbol(string Text, Rectangle Bounds, float Confidence);
        private static readonly Regex Digits = new(@"[0-9]+", RegexOptions.CultureInvariant);
        private TesseractEngine engine;
        private bool unavailable;

        internal static bool ContainsNumber(string[] lines) => lines?.Any(line =>
            !string.IsNullOrEmpty(line) && Digits.IsMatch(line.Normalize(NormalizationForm.FormKC))) == true;

        // 2026-11-30 Steve Peng：NN框只提出候選，不能授予框內人物及獨立符號畫權。
        // 當幀八連通筆畫提供實際字高與共同基線；以文字列支持縮小原有候選。
        // 座標相對 crop，未支持的來源仍保存與翻譯，這裡只限制清底及中文呈現。
        // ponytail: 此版本限具純色背景及三個以上分離字形的橫列；其他版面需要另有文字證據。
        internal static Rectangle[] CurrentTextRows(Bitmap bitmap,Rectangle crop,Rectangle[] proposals,
            IReadOnlyList<string> originals,int tolerance,out Rectangle[] uncertain,bool separatedLabels=false,bool joinFragments=false)
        {
            uncertain=Array.Empty<Rectangle>();
            // 2026-11-30 Steve Peng：字形列是當幀視覺證據，不要求回覆先提供日文轉寫。
            // 原文缺省或為英文不等於原圖無文字；字高、基線、背景及筆畫條件保持。
            if(bitmap==null || proposals==null ||
                !new Rectangle(Point.Empty,bitmap.Size).Contains(crop))
                return Array.Empty<Rectangle>();
            var pixels=new TextPanelMap(bitmap,tolerance);
            var canvas=new Rectangle(Point.Empty,crop.Size);
            var result=new List<Rectangle>();
            var retained=new List<(Rectangle Bounds,Point[] Points)>();
            var bodySupport=new List<Rectangle>();
            int minimum=separatedLabels?2:3;
            // 2026-11-30 Steve Peng：同列的NN碎框分別檢查會丟掉末字及濁點。
            // 先以當幀重疊帶、相對基線和短間隔重組；不同列、遠欄仍分開，重組本身不授予畫權。
            var fragments=proposals.Where(canvas.Contains).ToList();
            for(int i=0;i<fragments.Count;i++)
                for(int j=i+1;j<fragments.Count;)
                {
                    var a=fragments[i];var b=fragments[j];
                    int overlap=Math.Min(a.Bottom,b.Bottom)-Math.Max(a.Top,b.Top);
                    int height=Math.Max(a.Height,b.Height);
                    int gap=Math.Max(a.Left-b.Right,b.Left-a.Right);
                    if(overlap>=Math.Min(a.Height,b.Height)*.5 &&
                        Math.Abs(a.Bottom-b.Bottom)<=height*.3 && gap<=height*.75)
                    {
                        fragments[i]=Rectangle.Union(a,b);fragments.RemoveAt(j);j=i+1;
                    }
                    else j++;
                }
            foreach(var proposal in fragments)
            {
                if(proposal.Width<12 || proposal.Height<6)continue;
                var global=proposal;global.Offset(crop.Location);
                var background=pixels.Background(global);
                var ink=new byte[proposal.Width*proposal.Height];int foreground=0;
                for(int y=0,i=0;y<proposal.Height;y++)for(int x=0;x<proposal.Width;x++,i++)
                {
                    var color=pixels.Pixel(global.X+x,global.Y+y);
                    if(Math.Max(Math.Abs(color.R-background.R),Math.Max(Math.Abs(color.G-background.G),Math.Abs(color.B-background.B)))>tolerance)
                    {ink[i]=1;foreground++;}
                }
                if(foreground==0 || foreground>ink.Length*.42)continue;
                var feature=new RegionChangeDetector.Feature {Width=proposal.Width,Height=proposal.Height,Pixels=ink};
                var components=RegionChangeDetector.Components(feature,diagonal:true).ToArray();
                var pieces=components.Select(RegionCursorAnalysis.ComponentBounds).ToList();
                // 2026-11-30 Steve Peng：具、デ等上下分離筆畫曾被當成不同字高，整個標籤無法回貼。
                // 只合併同字寬範圍的短垂直缺口；總高不能容納相鄰完整兩字，原列數及圖元守門不變。
                if(joinFragments)for(int i=0;i<pieces.Count;i++)for(int j=i+1;j<pieces.Count;)
                {
                    var a=pieces[i];var b=pieces[j];var joined=Rectangle.Union(a,b);
                    int overlap=Math.Min(a.Right,b.Right)-Math.Max(a.Left,b.Left);
                    int gap=Math.Max(a.Top-b.Bottom,b.Top-a.Bottom),pieceHeight=Math.Max(a.Height,b.Height);
                    if(gap>=0 && gap<=pieceHeight*.35 && overlap>=Math.Min(a.Width,b.Width)*.5 && joined.Height<=pieceHeight*1.5)
                    {pieces[i]=joined;pieces.RemoveAt(j);j=i+1;}
                    else j++;
                }
                var parts=pieces.ToArray();
                var cores=parts.Where(part=>part.Height>=3 && part.Width>=part.Height*.25 && part.Width<=part.Height*1.5).ToArray();
                if(cores.Length<minimum)continue;
                var heights=cores.Select(part=>part.Height).Order().ToArray();int height=heights[(heights.Length-1)*3/4];
                var bodies=cores.Where(part=>part.Height>=height*.70&&part.Height<=height*1.4).OrderBy(part=>part.Bottom).ToList();
                var supported=new HashSet<Rectangle>();
                while(bodies.Count>0)
                {
                    var seed=bodies[0];var lane=bodies.Where(part=>Math.Abs(part.Bottom-seed.Bottom)<=height*.18).ToArray();
                    bodies.RemoveAll(lane.Contains);
                    var span=lane.Aggregate(Rectangle.Union);
                    if(lane.Length<minimum || span.Width<height*(minimum-.6))continue;
                    supported.UnionWith(lane);
                    foreach(var body in lane) {var support=body;support.Offset(proposal.Location);bodySupport.Add(support);}
                    int right=span.Right+(int)Math.Ceiling(height*.35);
                    // 句尾標點仍須有本幀相鄰筆畫，不能依回覆長度擴到任意留白或獨立欄位。
                    if(originals?.Any(text=>text?.TrimEnd().LastOrDefault() is '？' or '?' or '！' or '!' or '。')==true)
                        foreach(var part in parts.Where(part=>part.Left>=span.Right&&part.Left-span.Right<=height*.35&&
                            part.Width<=height&&part.Height>=height*.5&&part.Bottom<=span.Bottom+height*.18&&
                            part.Top>=span.Top-height*.2))right=Math.Max(right,part.Right);
                    var row=Rectangle.Intersect(new Rectangle(Point.Empty,proposal.Size),Rectangle.FromLTRB(
                        span.Left-Math.Max(1,height/8),span.Top-(int)Math.Ceiling(height*.6),right,
                        span.Bottom+Math.Max(1,height/8)));
                    row.Offset(proposal.Location);
                    if(row.Width>0&&row.Height>0)result.Add(row);
                }
                // 2026-11-30 Steve Peng：相鄰列的排字留白曾吞掉候選邊界上的殘缺圖元。
                // 未獲字形列支持且仍連到候選外的筆畫只授予保護孔；不猜其字元或圖元種類。
                foreach(var part in parts.Where(part=>!supported.Contains(part)))
                {
                    if(part.Left>0&&part.Top>0&&part.Right<proposal.Width&&part.Bottom<proposal.Height)continue;
                    // 來源本身已截到元件時沒有外側證據，不能把殘片視為已確認文字。
                    bool continues=proposal.Left+part.Left==0 || proposal.Top+part.Top==0 ||
                        proposal.Left+part.Right==canvas.Width || proposal.Top+part.Bottom==canvas.Height;
                    for(int y=part.Top;y<part.Bottom&&!continues;y++)
                    for(int x=part.Left;x<part.Right&&!continues;x++)
                    {
                        if(ink[y*proposal.Width+x]==0)continue;
                        for(int dy=-1;dy<=1&&!continues;dy++)for(int dx=-1;dx<=1&&!continues;dx++)
                        {
                            int nx=x+dx,ny=y+dy,gx=global.X+nx,gy=global.Y+ny;
                            if(nx>=0&&ny>=0&&nx<proposal.Width&&ny<proposal.Height ||
                                gx<0||gy<0||gx>=bitmap.Width||gy>=bitmap.Height)continue;
                            var color=pixels.Pixel(gx,gy);
                            continues=Math.Max(Math.Abs(color.R-background.R),Math.Max(Math.Abs(color.G-background.G),
                                Math.Abs(color.B-background.B)))>tolerance;
                        }
                    }
                    if(continues)
                    {
                        var guard=part;guard.Offset(proposal.Location);
                        var component=components.FirstOrDefault(points=>RegionCursorAnalysis.ComponentBounds(points)==part);
                        retained.Add((guard,component?.Select(p=>new Point(p.X+proposal.X,p.Y+proposal.Y)).ToArray()));
                    }
                }
            }
            // 2026-11-30 Steve Peng：重疊候選會截到另一列已完整核對的字形，不能重複當成未知孔。
            // 只消費本幀字形本體的完整包含證據；排字留白及文字列矩形不提供這項豁免。
            // 2026-11-30 Steve Peng：外框的外接矩形曾擋住中間26px文字帶，中文只剩4px高度。
            // 僅當完整元件的所有當幀筆畫都在核准文字區外，略過無實際相交筆畫的矩形孔。
            // 任何筆畫相交、或合併碎片無完整元件對應時，保留原矩形保護；不新增畫權。
            uncertain=retained.Where(part=>!bodySupport.Any(body=>body.Contains(part.Bounds)) &&
                (part.Points==null || part.Points.Any(point=>result.Any(area=>area.Contains(point)))))
                .Select(part=>part.Bounds).Distinct().ToArray();
            return result.Distinct().ToArray();
        }

        // 座標以 textCrop 原點為基準。既有圖元只用來縮小當幀資格，來源回覆不提供像素座標。
        internal Part Project(Bitmap bitmap, Rectangle textCrop, RectangleF[] scopes, Rectangle[] graphics,
            string[] original, string[] translated, bool compact = false)
        {
            if (unavailable || original is not [string paragraph] || translated is not [string result] ||
                scopes == null || scopes.Length == 0)
                return null;
            var ja = paragraph.Normalize(NormalizationForm.FormKC).Split('\n');
            var zh = result.Normalize(NormalizationForm.FormKC).Split('\n');
            if (ja.Length != zh.Length) return null;
            var numbers = ja.SelectMany((line,i)=>Digits.Matches(line).Select(m=>(Index:i, Number:m))).Take(2).ToArray();
            if (numbers.Length != 1) return null;
            var (index,number) = numbers[0];
            var targets = Digits.Matches(zh[index]);
            if (targets.Count != 1 || targets[0].Value != number.Value) return null;
            var target = targets[0];
            var suffix = ja[index][(number.Index+number.Length)..].Trim();
            var translation = zh[index][(target.Index+target.Length)..].Trim();
            // 保留原貨幣與相鄰助詞，兩邊均有同一個可見單位才以已有描述去掉譯文前綴。
            if (suffix.Length > 1 && translation.Length > 1 &&
                ((suffix[0]=='両' && translation[0]=='兩') ||
                 (suffix[0]=='円' && translation[0] is '圓' or '元')))
            {
                suffix = suffix[1..].TrimStart('で').TrimStart();
                translation = translation[1..].TrimStart();
            }
            var possible = ja.Zip(zh,(literal,chinese)=>(Literal:literal.Trim(),Translation:chinese.Trim()))
                .Select((item,i)=> i==index ? (Literal:suffix,Translation:translation, Full:false) :
                    (item.Literal,item.Translation,Full:true))
                .Where(item=>item.Literal.Length>=3 && item.Translation.Length>=2 &&
                    !Digits.IsMatch(item.Literal) && !Digits.IsMatch(item.Translation)).ToArray();
            if (possible.Length==0) return null;
            try
            {
                if (engine == null)
                    engine = new TesseractEngine(Path.Combine(AppContext.BaseDirectory,"tessdata"),"jpn+eng",EngineMode.Default);
                var limits = new Rectangle(Point.Empty,textCrop.Size);
                var pixels = new TextPanelMap(bitmap);
                var candidates = new List<Part>();
                foreach (var area in scopes.Where(area=>!area.IsEmpty).Take(12))
                {
                    var region = ProfileGeometry.ToScreen(area,limits);
                    if (region.Height < 11 || region.Width < region.Height || region.Height > 120) continue;
                    region = Rectangle.Intersect(limits,Rectangle.Inflate(region,2,Math.Max(1,region.Height/12)));
                    foreach (var candidate in possible)
                    {
                        var proof = ReadScope(pixels,textCrop.Location,region,candidate.Literal,
                            compact || candidate.Full);
                        if (proof==null || candidate.Full && proof.Source!=candidate.Literal ||
                            graphics.Any(guard=>guard.IntersectsWith(proof.Bounds))) continue;
                        candidates.Add(proof with { Translation=candidate.Translation });
                    }
                }
                var matches = candidates.Distinct().OrderByDescending(part=>part.Source.Length).ToArray();
                return matches.Length == 1 ? matches[0] : null;
            }
            catch (Exception error) when (error is TesseractException or TypeInitializationException or
                                           DllNotFoundException or FileNotFoundException or BadImageFormatException)
            {
                unavailable = true;
                DiagnosticLog.Write("overlay.mixed_local_reader_unavailable", new { reason=error.GetType().Name });
                return null;
            }
        }

        // 2026-11-29 Steve Peng：以當幀右側候選、可見相鄰原文及兩種灰階視圖核對尾字。
        // 只證明來源是文字，不授與任何像素畫權。
        internal bool ConfirmDialogueTail(MonitoredRowEvidence.Source line,Rectangle glyph,long captureId)
        {
            if (unavailable) return false;
            var clip=line.Domain;
            if (clip.Width>18*clip.Height) return false;
            glyph.Offset(-clip.X,-clip.Y);
            var gray=new byte[line.Gray.Length];
            var binary=new byte[gray.Length];
            for (int y=0,i=0;y<clip.Height;y++)
            for (int x=0;x<clip.Width;x++,i++)
            {
                int parity=((clip.X+x)&1)|(((clip.Y+y)&1)<<1);
                int delta=Math.Abs(line.Gray[i]-line.Background[parity]);
                gray[i]=(byte)(255-Math.Min(255,2*delta));
                binary[i]=(byte)(delta>=30?0:255);
            }
            bool accepted=false;
            string firstTail=null,secondTail=null;
            Symbol[] a=null,b=null;
            bool usedTailContext=false,usedGlyphRead=false;
            var started=System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                engine ??= new TesseractEngine(Path.Combine(AppContext.BaseDirectory,"tessdata"),"jpn+eng",EngineMode.Default);
                using var first=Mat.FromPixelData(clip.Height,clip.Width,MatType.CV_8UC1,gray);
                using var second=Mat.FromPixelData(clip.Height,clip.Width,MatType.CV_8UC1,binary);
                a=Read(first,2,0).TakeLast(4).ToArray();
                b=Read(second,3,0).TakeLast(4).ToArray();
                accepted=Verify(a,b);
                // 2026-11-29 Steve Peng：整行縮放後的辨讀可能合併鄰字框。兩解都定位到同一尾字時，
                // 依本幀真實空白欄縮至句尾小段再核對一次。原字元、分數及位置條件均保持。
                if (!accepted && a.Length==4 && b.Length==4 && a[^1].Text==b[^1].Text &&
                    a[^1].Confidence>=90 && b[^1].Confidence>=90 && IsJapanese(a[^1].Text))
                {
                    int start=Math.Max(0,glyph.Left-4*glyph.Height);
                    int limit=glyph.Left-2*glyph.Height;
                    for (;start<limit;start++)
                    {
                        bool blank=true;
                        for (int y=0;y<clip.Height;y++)
                            if (line.Ink[y*clip.Width+start]!=0) {blank=false;break;}
                        if (blank) break;
                    }
                    if (start<limit)
                    {
                        var tail=new OpenCvSharp.Rect(start,0,clip.Width-start,clip.Height);
                        using var shortGray=new Mat(first,tail);
                        using var shortBinary=new Mat(second,tail);
                        var localA=Read(shortGray,2,start).TakeLast(4).ToArray();
                        var localB=Read(shortBinary,3,start).TakeLast(4).ToArray();
                        usedTailContext=true;
                        if (Verify(a,localB)) { b=localB;accepted=true; }
                        else if (Verify(localA,b)) { a=localA;accepted=true; }
                        else if (Verify(localA,localB)) { a=localA;b=localB;accepted=true; }
                        else if (a[^2].Text==b[^2].Text && IsJapanese(a[^2].Text) &&
                            a[^2].Confidence>=90 && b[^2].Confidence>=90)
                        {
                            // 鄰字在兩個完整視圖都讀成同字，但辨讀框可能合併。只能在原筆畫
                            // 已定位的尾字內獨立讀取。這項結果只能更新來源身分，不能清底。
                            var glyphCrop=new OpenCvSharp.Rect(glyph.X,glyph.Y,glyph.Width,glyph.Height);
                            using var oneGray=new Mat(first,glyphCrop);
                            using var oneBinary=new Mat(second,glyphCrop);
                            usedGlyphRead=true;
                            var oneA=Read(oneGray,3,0,PageSegMode.SingleChar);
                            var oneB=Read(oneBinary,4,0,PageSegMode.SingleChar);
                            accepted=oneA is [var literal] && oneB is [var agreement] &&
                                literal.Text==a[^1].Text && agreement.Text==literal.Text &&
                                literal.Confidence>=90 && agreement.Confidence>=90;
                        }
                    }
                }
                firstTail=string.Concat(a.Select(symbol=>symbol.Text));
                secondTail=string.Concat(b.Select(symbol=>symbol.Text));
                return accepted;
            }
            catch (Exception error) when (error is TesseractException or TypeInitializationException or
                DllNotFoundException or FileNotFoundException or BadImageFormatException ||
                error is System.Reflection.TargetInvocationException {InnerException:DllNotFoundException or FileNotFoundException or BadImageFormatException})
            {
                unavailable=true;
                return false;
            }
            finally
            {
                if (DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("region.dialogue_tail_local_read",new {capture_id=captureId,clip,glyph,
                        first_tail=firstTail,second_tail=secondTail,accepted,usedTailContext,usedGlyphRead,first_symbols=a,second_symbols=b,
                        elapsed_ms=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds});
            }

            static bool IsJapanese(string symbol)=>symbol.Length==1 &&
                symbol[0] is >= '\u3041' and <= '\u30fa' or >= '\u4e00' and <= '\u9fff';
            bool Verify(Symbol[] first,Symbol[] second) => first.Length==4 && second.Length==4 &&
                first.Zip(second).All(pair=>pair.First.Text==pair.Second.Text) &&
                first.Concat(second).All(symbol=>symbol.Confidence>=90 && IsJapanese(symbol.Text)) &&
                Fits(first[^1]) && Fits(second[^1]) && first[^2].Bounds.Right<=glyph.Left && second[^2].Bounds.Right<=glyph.Left;
            bool Fits(Symbol symbol)
            {
                int overlap=Area(Rectangle.Intersect(symbol.Bounds,glyph));
                return overlap>=Area(glyph)*.85 && overlap>=Area(symbol.Bounds)*.8;
            }
        }

        internal Rectangle[] ConfirmStatusLabels(Bitmap bitmap,Rectangle crop,Rectangle[] rows,string[] original)
        {
            var checkedRows = new Rectangle[rows.Length];
            if (unavailable || rows.Length != original.Length ||
                crop.Width is < 12 or > 240 || crop.Height is < 32 or > 680 ||
                !new Rectangle(Point.Empty, bitmap.Size).Contains(crop)) return checkedRows;
            try
            {
                engine ??= new TesseractEngine(Path.Combine(AppContext.BaseDirectory,"tessdata"),"jpn+eng",EngineMode.Default);
                var pixels = new TextPanelMap(bitmap);
                var background = pixels.Background(crop);
                int Gray(Color color) => (color.R * 4899 + color.G * 9617 + color.B * 1868 + 8192) >> 14;
                int bg = Gray(background);
                var gray = new byte[crop.Width * crop.Height];
                var binary = new byte[gray.Length];
                for (int y = 0, i = 0; y < crop.Height; y++) for (int x = 0; x < crop.Width; x++, i++)
                {
                    int delta = Math.Abs(Gray(pixels.Pixel(crop.Left + x, crop.Top + y)) - bg);
                    gray[i] = (byte)(255 - Math.Min(255, 2 * delta));
                    binary[i] = (byte)(delta >= 30 ? 0 : 255);
                }
                using var first = Mat.FromPixelData(crop.Height, crop.Width, MatType.CV_8UC1, gray);
                using var second = Mat.FromPixelData(crop.Height, crop.Width, MatType.CV_8UC1, binary);
                // 2026-11-29 Steve Peng 同一欄的完整行距可補上單獨裁字時缺少的文字線索。
                // 兩種分行方式核對後仍須回到各自原畫的筆畫。兩列的字不能互相借用。
                var lane = (SparseText: Read(first,1,0,PageSegMode.SparseText),
                    SingleBlock: Read(second,1,0,PageSegMode.SingleBlock));
                for (int row = 0; row < rows.Length; row++)
                    checkedRows[row] = ConfirmStatusLabel(pixels,bitmap.Size,crop,rows[row],original[row],lane);
            }
            catch (Exception error) when (error is TesseractException or TypeInitializationException or
                DllNotFoundException or FileNotFoundException or BadImageFormatException ||
                error is System.Reflection.TargetInvocationException {InnerException:DllNotFoundException or FileNotFoundException or BadImageFormatException})
            {
                unavailable = true;
            }
            return checkedRows;
        }

        private Rectangle ConfirmStatusLabel(TextPanelMap pixels,System.Drawing.Size fullSize,Rectangle crop,Rectangle region,string original,
            (Symbol[] First, Symbol[] Second) lane)
        {
            if (unavailable || string.IsNullOrWhiteSpace(original) || !new Rectangle(Point.Empty,crop.Size).Contains(region))
                return Rectangle.Empty;
            var expected=original.Normalize(NormalizationForm.FormKC).Trim();
            if (expected.Length<3 || Digits.IsMatch(expected)) return Rectangle.Empty;
            try
            {
                engine ??= new TesseractEngine(Path.Combine(AppContext.BaseDirectory,"tessdata"),"jpn+eng",EngineMode.Default);
                // 2026-11-29 Steve Peng：讀值可查看原字周圍的當幀留白，但只能核准原欄位內的筆畫。
                var available=new Rectangle(new Point(-crop.X,-crop.Y),fullSize);
                var context=Rectangle.Intersect(available,Rectangle.Inflate(region,2,2));
                Symbol[] InRow(Symbol[] symbols) => symbols.Where(symbol => region.IntersectsWith(symbol.Bounds) &&
                    symbol.Bounds.Top + symbol.Bounds.Height / 2 >= region.Top &&
                    symbol.Bounds.Top + symbol.Bounds.Height / 2 < region.Bottom).Select(symbol =>
                {
                    var bounds = symbol.Bounds;
                    bounds.Offset(-context.X, -context.Y);
                    return symbol with { Bounds = bounds };
                }).ToArray();
                var proof=ReadScope(pixels,crop.Location,context,expected,compact:true,
                    seeds:(InRow(lane.First),InRow(lane.Second)));
                bool confirmed=proof?.Source==expected && region.Contains(proof.Bounds);
                DiagnosticLog.Write("overlay.status_label_source_proof",new {region,context,expected,
                    observed=proof?.Source,confirmed});
                return confirmed ? proof.Bounds : Rectangle.Empty;
            }
            catch (Exception error) when (error is TesseractException or TypeInitializationException or
                DllNotFoundException or FileNotFoundException or BadImageFormatException ||
                error is System.Reflection.TargetInvocationException {InnerException:DllNotFoundException or FileNotFoundException or BadImageFormatException})
            {
                unavailable=true;
                return Rectangle.Empty;
            }
        }

        private Part ReadScope(TextPanelMap pixels, System.Drawing.Point origin, Rectangle region, string expected, bool compact,
            (Symbol[] First, Symbol[] Second)? seeds = null)
        {
            int width=region.Width, height=region.Height;
            if (width<11 || height<11 || width>24*height) return null;
            var colors=new int[checked(width*height)];
            var frequencies=new Dictionary<int,int>();
            for (int y=0;y<height;y++)
            for (int x=0;x<width;x++)
            {
                int color=pixels.Pixel(origin.X+region.X+x,origin.Y+region.Y+y).ToArgb()&0xffffff;
                colors[y*width+x]=color;
                frequencies[color]=frequencies.GetValueOrDefault(color)+1;
            }
            var dominant=frequencies.MaxBy(pair=>pair.Value);
            if (dominant.Value<.58*colors.Length) return null;
            int Gray(int color) => ((color>>16)*4899+((color>>8)&255)*9617+(color&255)*1868+8192)>>14;
            int background=Gray(dominant.Key);
            var ink=new byte[colors.Length];
            var firstSignal=new byte[colors.Length];
            var secondSignal=new byte[colors.Length];
            var blankColumns=new bool[width];
            Array.Fill(blankColumns,true);
            for (int i=0;i<colors.Length;i++)
            {
                if (colors[i]!=dominant.Key) { ink[i]=255; blankColumns[i%width]=false; }
                int delta=Math.Abs(Gray(colors[i])-background);
                firstSignal[i]=(byte)(255-Math.Min(255,delta*2));
                secondSignal[i]=(byte)(delta>=30?0:255);
            }
            using var first=Mat.FromPixelData(height,width,MatType.CV_8UC1,firstSignal);
            using var second=Mat.FromPixelData(height,width,MatType.CV_8UC1,secondSignal);
            using var mask=Mat.FromPixelData(height,width,MatType.CV_8UC1,ink);
            using var labels=new Mat();
            using var stats=new Mat();
            using var centers=new Mat();
            int count=Cv2.ConnectedComponentsWithStats(mask,labels,stats,centers,PixelConnectivity.Connectivity8,MatType.CV_32S);
            if (count<=1 || !labels.GetArray(out int[] ids)) return null;
            var scope = new Rectangle(0,0,width,height);
            var fromLane = seeds is { } pair
                ? FindPrefix(pair.First,pair.Second,expected,ids,stats,count,scope) ??
                    MatchSeparatedStatusRow(pair.First,pair.Second,expected,scope,ink,blankColumns)
                : null;
            var firstRead=fromLane?.Source==expected ? Array.Empty<Symbol>() : Read(first,2,0);
            var secondRead=fromLane?.Source==expected ? Array.Empty<Symbol>() : Read(second,3,0);
            var best=fromLane?.Source==expected ? fromLane : FindPrefix(firstRead,secondRead,expected,ids,stats,count,scope);
            if (best==null)
            {
                // 優先用當幀前景後的實際空白欄作有限重讀。保留全部原圖元件供資格覆核。
                for (int x=2,budget=3;x<width-height&&budget>0;x++)
                {
                    if (!blankColumns[x] || blankColumns[x+1] || blankColumns.Take(x).All(value=>value)) continue;
                    using var a=new Mat(first,new OpenCvSharp.Rect(x,0,width-x,height));
                    using var b=new Mat(second,new OpenCvSharp.Rect(x,0,width-x,height));
                    best=FindPrefix(Read(a,2,x),Read(b,3,x),expected,ids,stats,count,new Rectangle(0,0,width,height));
                    budget--;
                    if (best!=null) break;
                }
            }
            if (best==null && compact)
            {
                var native = Read(first,1,0);
                for (int i=0;i<=expected.Length-3&&best==null;i++)
                    best=FindPrefix(native,firstRead,expected[i..],ids,stats,count,scope);
            }
            if (best==null) return null;
            var bounds=best.Bounds;
            bounds.Offset(region.Location);
            return best with { Bounds=bounds };
        }

        // 2026-11-29 Steve Peng：整欄兩種讀法都讀對時，OCR 的漢字外框仍可能跨到下一格。
        // 只在當幀三個以上清楚分離、完整可見的字槽逐一得到兩次支持時，用實際筆畫範圍。
        // 輸入遮罩來自原圖；有相連、缺字或歸屬歧義時回到原本回貼限制。
        private static Part MatchSeparatedStatusRow(Symbol[] first, Symbol[] second, string expected,
            Rectangle scope, byte[] ink, bool[] blankColumns)
        {
            if (expected.Length < 3 || first.Length != expected.Length || second.Length != expected.Length) return null;
            var glyphs = new List<Rectangle>();
            for (int left = 0; left < scope.Width; )
            {
                if (blankColumns[left]) { left++; continue; }
                int right = left + 1;
                while (right < scope.Width && !blankColumns[right]) right++;
                int top = scope.Height, bottom = 0;
                for (int y = 0; y < scope.Height; y++)
                    for (int x = left; x < right; x++)
                        if (ink[y * scope.Width + x] != 0)
                        {
                            top = Math.Min(top, y);
                            bottom = Math.Max(bottom, y + 1);
                        }
                var glyph = Rectangle.FromLTRB(left, top, right, bottom);
                if (!Rectangle.Inflate(scope,-1,-1).Contains(glyph) || glyph.Height < scope.Height / 2 ||
                    glyph.Width < glyph.Height * .55 || glyph.Width > glyph.Height * 1.3)
                    return null;
                glyphs.Add(glyph);
                left = right;
            }
            if (glyphs.Count != expected.Length) return null;
            for (int i = 0; i < glyphs.Count; i++)
            {
                bool Supports(Symbol symbol) => symbol.Confidence >= 90 && Literal(symbol) &&
                    symbol.Text[0] == expected[i] &&
                    Area(Rectangle.Intersect(symbol.Bounds,glyphs[i])) * 5 >= Area(glyphs[i]) * 2;
                if (!Supports(first[i]) || !Supports(second[i])) return null;
            }
            return new Part(glyphs.Aggregate(Rectangle.Union),expected,null);
        }

        private Symbol[] Read(Mat signal, int scale, int offset, PageSegMode mode=PageSegMode.SingleLine)
        {
            using var large=new Mat();
            using var padded=new Mat();
            Cv2.Resize(signal,large,new Size(signal.Width*scale,signal.Height*scale),0,0,InterpolationFlags.Nearest);
            Cv2.CopyMakeBorder(large,padded,8,8,8,8,BorderTypes.Constant,new Scalar(255));
            if (!Cv2.ImEncode(".png",padded,out var png)) return Array.Empty<Symbol>();
            using var source=Pix.LoadFromMemory(png);
            using var page=engine.Process(source,mode);
            using var cursor=page.GetIterator();
            if (cursor == null) return Array.Empty<Symbol>();
            var list=new List<Symbol>();
            const PageIteratorLevel level=PageIteratorLevel.Symbol;
            cursor.Begin();
            do
            {
                var text=cursor.GetText(level);
                if (!string.IsNullOrEmpty(text) && cursor.TryGetBoundingBox(level,out var b))
                    list.Add(new Symbol(text,Rectangle.FromLTRB(
                        offset+(int)Math.Floor((b.X1-8)/(double)scale),(int)Math.Floor((b.Y1-8)/(double)scale),
                        offset+(int)Math.Ceiling((b.X2-8)/(double)scale),(int)Math.Ceiling((b.Y2-8)/(double)scale)),
                        cursor.GetConfidence(level)));
            } while (cursor.Next(level));
            return list.ToArray();
        }

        private static bool Literal(Symbol symbol) => symbol.Text.Length==1 &&
            (symbol.Text[0] is >= '\u3041' and <= '\u30fa' or >= '\u4e00' and <= '\u9fff') &&
            !"ロ口〇工エニ一二三十日目コノしへ".Contains(symbol.Text[0]);

        private static Part FindPrefix(Symbol[] first, Symbol[] second, string expected, int[] ids,
            Mat stats,int count,Rectangle image)
        {
            var reserved=first.Concat(second).Where(symbol=>!Literal(symbol)).Select(symbol=>symbol.Bounds).ToArray();
            int[] Cover(Rectangle area)
            {
                area=Rectangle.Intersect(image,area);
                var coverage=new int[count];
                for (int y=area.Top;y<area.Bottom;y++)
                for (int x=area.Left;x<area.Right;x++)
                    coverage[ids[y*image.Width+x]]++;
                return coverage;
            }
            var proofs=new List<Part>();
            for (int start=0;start<first.Length;start++)
            {
                var owned=new HashSet<int>();
                Rectangle combined=Rectangle.Empty;
                int previous=-1;
                for (int k=0;k<expected.Length&&start+k<first.Length;k++)
                {
                    var a=first[start+k];
                    if (a.Confidence<90 || !Literal(a) || a.Text[0]!=expected[k]) break;
                    var pair=Enumerable.Range(0,second.Length).Where(i=>second[i].Text==a.Text &&
                        second[i].Confidence>=90 && Area(Rectangle.Intersect(a.Bounds,second[i].Bounds))>=.65*Math.Min(Area(a.Bounds),Area(second[i].Bounds)))
                        .Take(2).ToArray();
                    if (pair.Length!=1 || previous>=0 && pair[0]!=previous+1) break;
                    var origin=Cover(a.Bounds);
                    var check=Cover(second[pair[0]].Bounds);
                    var components=Enumerable.Range(1,count-1).Where(id=>origin[id]>=.65*stats.At<int>(id,4) &&
                                                                          check[id]>=.65*stats.At<int>(id,4)).ToArray();
                    if (components.Length==0 || components.Any(owned.Contains)) break;
                    var supported=components.Select(id=>new Rectangle(stats.At<int>(id,0),stats.At<int>(id,1),
                        stats.At<int>(id,2),stats.At<int>(id,3))).Aggregate(Rectangle.Union);
                    if (reserved.Any(box=>box.IntersectsWith(supported)) ||
                        !combined.IsEmpty && supported.Left-combined.Right > .40*image.Height) break;
                    if (!Rectangle.Inflate(image,-1,-1).Contains(supported)) break;
                    owned.UnionWith(components);
                    combined=combined.IsEmpty?supported:Rectangle.Union(combined,supported);
                    previous=pair[0];
                    if (k<2) continue;
                    var overlap=Cover(combined);
                    if (Enumerable.Range(1,count-1).Any(id=>overlap[id]>0&&!owned.Contains(id))) continue;
                    proofs.Add(new Part(combined,expected[..(k+1)],null));
                }
            }
            var longest=proofs.Select(proof=>proof.Source.Length).DefaultIfEmpty(0).Max();
            var unique=proofs.Where(proof=>proof.Source.Length==longest).Distinct().Take(2).ToArray();
            return unique.Length==1?unique[0]:null;
        }

        // 2026-11-29 Steve Peng：無法完整覆核字串時，仍可在同一正文區內使用當幀純背景。
        // 這個範圍不獲准覆蓋任何原筆畫。翻譯及整段來源仍獨立保存在原快取。
        internal static Part BlankCaption(Bitmap bitmap, Rectangle crop, Rectangle[] graphics,
            string[] source, string[] translated, int stylePadding)
        {
            if (source is not [string original] || translated is not [string headline] ||
                crop.Width is < 90 or > 820 || crop.Height is < 55 or > 165) return null;
            original=original.Normalize(NormalizationForm.FormKC);
            var numbers=Digits.Matches(original);
            if (numbers.Count!=1 || !original.Contains('\n')) return null;
            var local=headline.Normalize(NormalizationForm.FormKC);
            var translatedNumbers=Digits.Matches(local);
            if (translatedNumbers.Count>1 ||
                translatedNumbers.Count==1 && translatedNumbers[0].Value!=numbers[0].Value) return null;
            var literal=local.Split('\n').FirstOrDefault(row=>!Digits.IsMatch(row));
            if (literal!=null && local.Contains('\n') && translatedNumbers.Count>0)
                local=literal.Trim();
            else if (translatedNumbers.Count>0)
            {
                int separator=local.LastIndexOfAny(new[]{'，','、',','});
                if (separator<translatedNumbers[0].Index+translatedNumbers[0].Length) return null;
                local=local[(separator+1)..].Trim();
            }
            if (local.Length<3 || Digits.IsMatch(local)) return null;
            var lines=local.Split('\n');
            if (lines.Length>2 || lines.Any(string.IsNullOrWhiteSpace)) return null;
            var pixels=new TextPanelMap(bitmap);
            int background=pixels.Background(crop).ToArgb();
            var blockers=new int[(crop.Height+1)*crop.Width];
            for(int y=0;y<crop.Height;y++)
            for(int x=0;x<crop.Width;x++)
            {
                bool occupied=pixels.Pixel(crop.Left+x,crop.Top+y).ToArgb()!=background ||
                    graphics.Any(box=>box.Contains(x,y));
                blockers[(y+1)*crop.Width+x]=blockers[y*crop.Width+x]+(occupied?1:0);
            }

            // ponytail: bounded local scan. Larger or non-planar panels use the normal secure fallback.
            int longest=lines.Max(line=>line.Length);
            for(int font=19;font>=11;font--)
            {
                int height=lines.Length*(font+3)+2*stylePadding;
                int width=(int)Math.Ceiling(font*(longest*.94+1))+2*stylePadding;
                if (height>crop.Height-2 || width>crop.Width-2) continue;
                for(int y=1;y+height<crop.Height;y++)
                {
                    int run=0;
                    for(int x=1;x<crop.Width-1;x++)
                    {
                        run=blockers[(y+height)*crop.Width+x]==blockers[y*crop.Width+x]?run+1:0;
                        if (run==width)
                            return new Part(new Rectangle(x+1-run,y,run,height),original,local);
                    }
                }
            }
            return null;
        }

        private static int Area(Rectangle box) => Math.Max(0,box.Width)*Math.Max(0,box.Height);
        public void Dispose() => engine?.Dispose();
    }
}

