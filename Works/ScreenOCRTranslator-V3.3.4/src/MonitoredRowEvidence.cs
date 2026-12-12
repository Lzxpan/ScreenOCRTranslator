using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;

namespace ScreenOCRTranslator
{
    // 2026-11-11 Steve Peng：監看只用這裡的正文比較更新內容。原圖保留不變；
    // 每列用原解析度、相位底色與雙向筆畫支持。畫權及畫面退場仍是各自的結論。
    internal static class MonitoredRowEvidence
    {
        internal enum Content { Unknown, Same, Changed }
        internal sealed record RowScore(int InkBefore, int InkAfter, int Lost, int Added, int Outside, int Hidden, int Exposed,
            Point Alignment, double TextDifference, Rectangle LocalGlyphBounds = default, double LocalGlyphDifference = 0);
        internal sealed record Result(Content Content, bool Gone, bool Occluded, double Difference, RowScore[] Rows, string Reason);
        internal sealed record Source(Rectangle Domain, Rectangle[] Rows, Rectangle[] Items, Rectangle[] Graphics, byte[] Gray, sbyte[] Ink, bool[] Excluded,
            byte[] Background, int Contrast, Rectangle SelectorBounds = default, bool RegisteredBody = false)
        {
            [Newtonsoft.Json.JsonIgnore]
            internal Rectangle[] DialogueGraphics { get; init; } = Array.Empty<Rectangle>();
            internal sbyte[] OriginalInk { get; init; }
        }

        // The source owns its arrays and does not retain or mutate the bitmap. Domain is expressed in
        // the selected viewport's pixel coordinates. A separate crop may have a different origin.
        internal static Source Read(Bitmap image, Rectangle crop, Point origin, IReadOnlyList<Rectangle> textRows,
            IReadOnlyList<Rectangle> graphics, int backgroundTolerance)
        {
            if (image == null || crop.Width < 2 || crop.Height < 2 || !new Rectangle(Point.Empty, image.Size).Contains(crop)) return null;
            var domain = new Rectangle(origin, crop.Size);
            int width = crop.Width, height = crop.Height;
            var gray = new byte[checked(width * height)];
            var excluded = new bool[gray.Length];
            if (graphics != null)
                foreach (var graphic in graphics)
                {
                    var hole = Rectangle.Intersect(domain, graphic);
                    for (int y = hole.Top; y < hole.Bottom; ++y)
                        Array.Fill(excluded, true, (y - origin.Y) * width + hole.Left - origin.X, hole.Width);
                }
            var bins = new int[64];
            var totals = new int[64];
            var bits = image.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                var pixels = new byte[width * 3];
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(bits.Scan0 + y * bits.Stride, pixels, 0, pixels.Length);
                    int row = y * width;
                    for (int x = 0, p = 0; x < width; x++, p += 3)
                    {
                        int v = (77 * pixels[p + 2] + 150 * pixels[p + 1] + 29 * pixels[p] + 128) >> 8;
                        gray[row + x] = (byte)v;
                        if (excluded[row + x]) continue;
                        int bin = (Parity(x + origin.X, y + origin.Y) << 4) + (v >> 4);
                        bins[bin]++;
                        totals[bin] += v;
                    }
                }
            }
            finally { image.UnlockBits(bits); }

            var background = new byte[4];
            for (int parity = 0; parity < background.Length; parity++)
            {
                int best = parity << 4;
                for (int bin = best + 1; bin < (parity + 1) << 4; bin++)
                    if (bins[bin] > bins[best]) best = bin;
                background[parity] = bins[best] == 0 ? (byte)0 : (byte)(totals[best] / bins[best]);
            }
            var ink = new sbyte[gray.Length];
            // Same luminance tolerance family used for the existing source map. Keep the strength of
            // a stroke for local confirmation, rather than assigning meaning to a single RGB delta.
            int contrast = Math.Max(12, backgroundTolerance / 2);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x;
                    int difference = gray[i] - background[Parity(x + origin.X, y + origin.Y)];
                    if (Math.Abs(difference) >= contrast)
                        ink[i] = (sbyte)Math.Clamp(difference, -127, 127);
                }
            return new Source(domain, Bands(domain, textRows), textRows?.ToArray() ?? Array.Empty<Rectangle>(), graphics?.ToArray() ?? Array.Empty<Rectangle>(), gray, ink, excluded, background, contrast);
        }

        // 2026-11-29 Steve Peng：文字框上緣曾把彩色裝飾邊納入清底。
        // 當幀頂部連續的寬花紋須與內文筆畫及底色分開，才從畫權扣除該帶。
        internal static Rectangle FindDialogueTopGraphic(Source source)
        {
            var canvas = new Rectangle(Point.Empty, source.Domain.Size);
            if (source.Items.Length == 0 || canvas.Width < 40) return Rectangle.Empty;
            int firstHeight = source.Items.OrderBy(box => box.Top).First().Height;
            int limit = Math.Min(canvas.Height / 3, firstHeight / 2);
            if (limit < 3) return Rectangle.Empty;
            int backgroundMargin = Math.Max(6, source.Contrast / 3);
            int strongInk = Math.Max(96, source.Contrast * 3);
            uint tones = 0;
            for (int y = 0; y < limit; y++)
            {
                int backdrop = 0, strokes = 0;
                uint rowTones = 0;
                for (int x = 0; x < canvas.Width; x++)
                {
                    int value = source.Gray[y * canvas.Width + x];
                    int phase = Parity(x + source.Domain.X, y + source.Domain.Y);
                    int distance = Math.Abs(value - source.Background[phase]);
                    if (distance < backgroundMargin) backdrop++;
                    if (distance >= strongInk) strokes++;
                    rowTones |= 1u << (value >> 4);
                }
                if (strokes > 0 || backdrop > canvas.Width / 2)
                    return y >= 2 && backdrop >= 3 * canvas.Width / 4 && strokes > 0 &&
                        System.Numerics.BitOperations.PopCount(tones) >= 3
                        ? new Rectangle(0, 0, canvas.Width, y) : Rectangle.Empty;
                tones |= rowTones;
            }
            return Rectangle.Empty;
        }

        // 2026-11-11 Steve Peng：先證明完整輪廓與正文留白，才保護游標側的半段間隙。
        // 判穩與回貼共用此範圍；游標內的明暗變化不逐點重新分類。
        internal static Rectangle MenuSelectorProtection(RegionCursorAnalysis.Candidate selector, Rectangle body)
        {
            var shape = selector.Bounds;
            return selector.Side == "Left"
                ? Rectangle.FromLTRB(shape.Left,shape.Top,shape.Right+(body.Left-shape.Right)/2,shape.Bottom)
                : Rectangle.FromLTRB(shape.Left-(shape.Left-body.Right)/2,shape.Top,shape.Right,shape.Bottom);
        }

        // 窄裁圖看不到整個游標。快速觀察也從當幀相鄰區域證明形狀，再映射回原文字範圍。
        internal static Source ReadClippedMenuSelector(Bitmap image, Rectangle domain, Rectangle[] items, long capture,
            int backgroundTolerance, Rectangle[] selectorBands = null)
        {
            if (items.Length < 2) return null;
            int margin = items.Select(item=>item.Height).Order().ElementAt(items.Length/2);
            var search = Rectangle.Intersect(Rectangle.Inflate(domain,margin,0),new Rectangle(Point.Empty,image.Size));
            if (search == domain || !search.Contains(domain)) return null;
            // 檢測框可能上下重疊。只將游標定位用的文字框限在已確認的行帶，
            // 正文比較仍讀取完整原圖與原項目，避免捨去濁點或字尾。
            var selectorItems = selectorBands == null ? items : items.Select(item =>
                Rectangle.Intersect(item, selectorBands.FirstOrDefault(band => band.Contains(item.Left, item.Top + item.Height / 2))))
                .ToArray();
            var evidence = Read(image,search,search.Location,selectorItems,null,backgroundTolerance);
            var (bodies, selector) = FindCurrentMenuSelector(evidence,capture);
            if (selector?.IndicatorAvailable != true) return null;
            var confirmed = selector.Candidates.Single(candidate=>candidate.Decision=="Confirmed");
            var graphic = MenuSelectorProtection(confirmed,bodies[confirmed.ItemIndex]);
            graphic.Offset(search.Location);
            return Read(image,domain,domain.Location,items,new[]{graphic},backgroundTolerance) with { SelectorBounds=graphic };
        }

        // A current contour and a clear gap from a complete item establish the role.
        // Both images establish the role independently. Keep the actual component's runs.
        internal static Source WithCurrentMenuSelector(Source source, long capture)
        {
            if (source == null) return null;
            var (items, selector) = FindCurrentMenuSelector(source,capture);
            if (selector?.IndicatorAvailable != true) return source;
            var excluded=(bool[])source.Excluded.Clone();
            var footprint=selector.Footprint.Aggregate(Rectangle.Union);
            foreach(var existing in source.Graphics)
            {
                var rect=existing;
                rect.Offset(-source.Domain.X,-source.Domain.Y);
                if (!rect.IntersectsWith(footprint) || items.Any(rect.IntersectsWith)) continue;
                rect=Rectangle.Intersect(rect,new Rectangle(Point.Empty,source.Domain.Size));
                for(int y=rect.Top;y<rect.Bottom;y++) Array.Fill(excluded,false,y*source.Domain.Width+rect.Left,rect.Width);
            }
            int width=source.Domain.Width,height=source.Domain.Height;
            foreach(var run in selector.Footprint)
                for(int x=run.Left;x<run.Right;x++)
                {
                    int y=run.Top,i=y*width+x,sign=Math.Sign(source.Ink[i]);
                    excluded[i]=true;
                    // Only actual co-polarity ink can extend the proven contour. A second
                    // sample must remain inside its measured bounds, including the pale spine edge.
                    bool Include(int nx,int ny)
                    {
                        if (nx<0 || ny<0 || nx>=width || ny>=height) return false;
                        int at=ny*width+nx;
                        if (Math.Sign(source.Ink[at])!=sign) return false;
                        foreach (var item in items)
                            if (item.Contains(nx,ny)) return false;
                        excluded[at]=true;
                        return true;
                    }
                    void Fringe(int nx,int ny)
                    {
                        if (!Include(nx,ny) || !footprint.Contains(nx,ny)) return;
                        if (nx>footprint.Left) Include(nx-1,ny);
                        if (nx+1<footprint.Right) Include(nx+1,ny);
                        if (ny>footprint.Top) Include(nx,ny-1);
                        if (ny+1<footprint.Bottom) Include(nx,ny+1);
                    }
                    Fringe(x-1,y);Fringe(x+1,y);Fringe(x,y-1);Fringe(x,y+1);
                }
            footprint.Offset(source.Domain.Location);
            return source with { Excluded=excluded, SelectorBounds=footprint };
        }

        // Wrapped lines alone are insufficient evidence of a manual layout conflict.
        internal static int ConfirmMenuItemBands(Source source,long capture)
        {
            if (source == null) return 0;
            var (items,selector)=FindCurrentMenuSelector(source,capture,findPhysicalBands:true);
            return selector?.IndicatorAvailable == true ? items.Length : 0;
        }

        internal static (Rectangle[] Items,RegionCursorAnalysis.Observation Selector) FindCurrentMenuSelector(Source source,long capture,
            bool findPhysicalBands=false)
        {
            int width=source.Domain.Width,height=source.Domain.Height;
            var mask=new byte[source.Ink.Length];
            for (int i=0;i<mask.Length;i++)
                if (Math.Abs((int)source.Ink[i])>=source.Contrast*2) mask[i]=1;
            var feature=new RegionChangeDetector.Feature { Width=width, Height=height, Pixels=mask };
            // An edge-connected component may be a frame corner or clipped glyph, so it
            // cannot prove a complete menu item. Only the temporary layout proof omits it.
            // Removing whole components does not change any of the remaining ones.
            // Reuse the remaining components only for this mask and this observation.
            var components=new List<(List<Point> Points,Rectangle Bounds)>();
            foreach(var component in RegionChangeDetector.Components(feature))
            {
                var bounds=RegionCursorAnalysis.ComponentBounds(component);
                if(bounds.Left>0 && bounds.Top>0 && bounds.Right<width && bounds.Bottom<height)
                    components.Add((component,bounds));
                else
                    foreach(var point in component) mask[point.Y*width+point.X]=0;
            }
            var existing=source.Items.Select(item => {item.Offset(-source.Domain.X,-source.Domain.Y);return item;}).ToArray();
            RegionCursorAnalysis.Observation Find(Rectangle[] rows) =>
                RegionCursorAnalysis.Analyze(feature,rows,capture,verifiedSlots:true,alignPointerSpine:true,components:components);
            if (!findPhysicalBands && existing.Length>=2 && Find(existing) is { IndicatorAvailable:true } known)
                return (existing,known);

            // 2026-11-11 Steve Peng：游標被併進其中一列的安全框時，原框不能提供正文左邊界。
            // 取同欄其他列支持的起點，在現有列框內用當幀完整連通筆畫確認正文；
            // 只供原游標形狀與間隙判斷，沒有從送圖或正文比較捨去任何列框。
            if (!findPhysicalBands && existing.Length>=3)
            {
                int start=existing.Select(item=>item.Left).Order().ElementAt(existing.Length/2);
                if(existing.All(item=>item.Left<=start+item.Height && start<item.Right))
                {
                    var bodies=existing.Select(item=>components.Select(part=>part.Bounds).Where(box=>box.Left>=start &&
                        item.Contains(box.Left+box.Width/2,box.Top+box.Height/2)).Aggregate(Rectangle.Empty,
                            (union,box)=>union.IsEmpty?box:Rectangle.Union(union,box))).ToArray();
                    if (bodies.All(body=>!body.IsEmpty) && Find(bodies) is { IndicatorAvailable:true } snapped)
                        return (bodies,snapped);
                }
            }

            var bands=new List<Rectangle>();
            int gap=Math.Max(2,height/80);
            for(int y=0;y<height;y++)
            {
                int left=width,right=0,count=0;
                for(int x=0;x<width;x++)
                {
                    if(mask[y*width+x]==0) continue;
                    left=Math.Min(left,x);right=x+1;count++;
                }
                if(count<Math.Max(3,width/40) || right-left>width*.9) continue;
                var line=Rectangle.FromLTRB(left,y,right,y+1);
                if(bands.Count>0 && y-bands[^1].Bottom<=gap)
                    bands[^1]=Rectangle.Union(bands[^1],line);
                else bands.Add(line);
            }
            if(bands.Count<2 || bands.Count>12) return (Array.Empty<Rectangle>(),null);
            int typical=bands.Select(row=>row.Height).Order().ElementAt(bands.Count/2);
            if(typical<4 || bands.Any(row=>row.Height<typical*.65 || row.Height>typical*1.4))
                return (Array.Empty<Rectangle>(),null);
            var centers=bands.Select(row=>row.Top+row.Height*.5).ToArray();
            var pitches=centers.Zip(centers.Skip(1),(a,b)=>b-a).ToArray();
            double pitch=pitches.Order().ElementAt(pitches.Length/2);
            if(pitch<typical || pitches.Any(p=>Math.Abs(p-pitch)>typical*.3))
                return (Array.Empty<Rectangle>(),null);
            int commonStart=bands.Select(row=>row.Left).Order().ElementAt(bands.Count/2);
            var items=bands.Select(row=>Rectangle.FromLTRB(Math.Max(row.Left,commonStart),
                row.Top,row.Right,row.Bottom)).ToArray();
            if(items.Any(item=>item.Width<typical || item.Width>typical*5)) return (Array.Empty<Rectangle>(),null);
            return (items,Find(items));
        }

        internal static bool SameForReuse(Source stored, Source current, double tolerance) =>
            CompareForReuse(stored, current, tolerance).Content == Content.Same;

        // 2026-11-22 Steve Peng：先用實際用戶區比例對齊已確認的各列，再以既有容差
        // 雙向核對各列；保留新影格的原尺寸繪製座標，也不沿用被裁掉的欄位。
        internal static Result CompareResizedParagraph(Source prior, Source current, Size before, Size after, double tolerance)
        {
            if (prior==null || current==null || before.IsEmpty || after.IsEmpty || before==after ||
                prior.Rows.Length<2 || prior.Rows.Length!=current.Rows.Length) return null;
            double scale=(double)before.Height/after.Height;
            if (scale<.8 || scale>1.25 || Math.Abs(before.Width-after.Width*scale)>2) return null;
            var scaled=ScaleForComparison(current,Point.Empty,Point.Empty,scale);
            if (!SceneRegionDetector.SimilarBounds(prior.Domain,scaled.Domain)) return null;
            bool AllRowsMatch(Result result) => result.Content==Content.Same &&
                result.Rows.All(row=>row.InkBefore>0 && row.InkAfter>0);
            var forward=Compare(prior,scaled,tolerance);
            if (!AllRowsMatch(forward)) return null;
            var reverse=Compare(current,ScaleForComparison(prior,Point.Empty,Point.Empty,1/scale),tolerance);
            return AllRowsMatch(reverse) ? forward with { Reason="viewport_scaled_rows_same" } : null;
        }

        // 2026-11-11 Steve Peng：先試原解析度；必要時依排除圖元後的墨跡外框對齊位移與小幅等比縮放。
        // 比較仍涵蓋完整字帶、舊空白及新墨跡。縮放僅用於評分，原圖、送圖與回貼座標不受影響。
        internal static Result CompareForReuse(Source stored, Source current, double tolerance,
            bool verifyVisibleRightEdge = false)
        {
            if (stored == null || current == null) return Compare(stored,current,tolerance);
            Source Offset(Source source,int dx,int dy)
            {
                if(dx==0 && dy==0) return source;
                Rectangle Map(Rectangle box) { box.Offset(dx,dy); return box; }
                return source with { Domain=Map(source.Domain),Rows=source.Rows.Select(Map).ToArray(),
                    Items=source.Items.Select(Map).ToArray() };
            }
            var first=TextSupport(stored);
            var second=Offset(TextSupport(current),stored.Domain.X-current.Domain.X,stored.Domain.Y-current.Domain.Y);
            var native=Compare(first,second,tolerance);
            if (native.Content == Content.Same)
                return verifyVisibleRightEdge ? RecheckVisibleDialogueEdge(first,second,native,tolerance) : native;

            var before=InkBounds(first);
            var after=InkBounds(second);
            if (before.IsEmpty || after.IsEmpty ||
                !SceneRegionDetector.SimilarBounds(new Rectangle(Point.Empty,before.Size),new Rectangle(Point.Empty,after.Size)))
                return native;

            var moved=Offset(second,before.Left-after.Left,before.Top-after.Top);
            var translated=Compare(first,moved,tolerance);
            if (translated.Content == Content.Same) return translated with { Reason="translated_rows_same" };

            if (before.Width<2 || before.Height<2 || after.Width<2 || after.Height<2) return translated;
            // The longer axis gives a less quantized scale estimate. Both axes must agree
            // within the rounded text edges; never stretch only one axis to fit clipped text.
            double scale=before.Width>=before.Height ? (double)before.Width/after.Width : (double)before.Height/after.Height;
            if (scale==1 || Math.Abs(before.Width-after.Width*scale)>2 ||
                Math.Abs(before.Height-after.Height*scale)>2) return translated;

            var resized=ScaleForComparison(second,after.Location,before.Location,scale);
            var scaled=Compare(first,resized,tolerance);
            return scaled.Content == Content.Same ? scaled with { Reason="scaled_rows_same" } : translated;
        }

        // 2026-11-29 Steve Peng：自動單列對話裁切少一格留白時，用對齊後兩幀實際筆畫補驗右側換字。
        // 要求舊筆畫流失與新筆畫增加同時成立。結果只更新內容身分，沒有繪製資格。
        internal static Result RecheckVisibleDialogueEdge(Source prior,Source current,Result result,double tolerance)
        {
            if (result is not {Content:Content.Same, Rows:[{Lost:>0,Added:>0} row]} ||
                prior.Items.Length!=1 || current.Items.Length!=1 ||
                prior.Graphics.Length!=0 || current.Graphics.Length!=0 ||
                prior.DialogueGraphics.Length!=0 || current.DialogueGraphics.Length!=0)
                return result;
            var glyph=CompareVisibleGlyphs(prior,current,prior.Rows[0],row.Alignment,tolerance,
                allowRightEdgeReplacement:true);
            return glyph.Bounds.IsEmpty ? result : result with
            {
                Content=Content.Changed, Reason="visible_dialogue_edge_replacement",
                Rows=new[]{row with {LocalGlyphBounds=glyph.Bounds, LocalGlyphDifference=glyph.Difference}}
            };
        }

        // 兩次擷取沿用同一正文映射。只取消框外不同圖元包絡對可見性的否決；
        // 框外原筆畫仍參與評分，真空槽的新增字也不能被遮掉。
        internal static Result CompareOutsideGraphicMask(Source prior, Source current, double tolerance)
        {
            if(prior==null||current==null||prior.Domain!=current.Domain||prior.Items.Length<2||
                !prior.Items.SequenceEqual(current.Items))return null;
            var domain=prior.Domain;
            Source KeepTextMask(Source source)
            {
                var mask=new bool[source.Excluded.Length];
                foreach(var item in source.Items)
                {
                    var area=Rectangle.Intersect(item,domain);
                    for(int y=area.Top;y<area.Bottom;y++)
                    {
                        int at=Index(domain,area.Left,y);
                        Array.Copy(source.Excluded,at,mask,at,area.Width);
                    }
                }
                return source with {Excluded=mask};
            }
            var result=Compare(KeepTextMask(prior),KeepTextMask(current),tolerance);
            return result.Content==Content.Same?result with {Reason="aligned_menu_body_outside_graphics"}:null;
        }

        internal static Result CompareDialogueBodies(Source prior, Source current, double tolerance)
        {
            if(prior?.RegisteredBody!=true||current==null||prior.Items.Length==0||
                !prior.Items.All(current.Domain.Contains)||!current.Items.All(prior.Domain.Contains))
                return Compare(prior,current,tolerance);
            var items=prior.Items.Concat(current.Items).Distinct().ToArray();
            var first=TextSupport(prior,items);
            var second=TextSupport(current,items) with {Rows=first.Rows};
            var body=Compare(first,second,tolerance);
            if(body.Content==Content.Same)return body;
            // 正文字帶消失也可能只是外框暫時遮擋；退場仍以整份來源證據為準。
            if(body.Gone||!body.Rows.Any(row=>row.InkBefore>0))
            {
                var full=Compare(prior,current,tolerance);
                if(full.Gone||!body.Rows.Any(row=>row.InkBefore>0))return full;
            }
            return body with {Gone=false,Reason=body.Content==Content.Changed?"registered_dialogue_text_score":body.Reason};
        }

        private static Source TextSupport(Source source, Rectangle[] items = null)
        {
            var areas=items??source.Items;
            if(areas.Length==0 || areas.Length==1 && areas[0].Contains(source.Domain)) return source;
            var ink=new sbyte[source.Ink.Length];
            foreach(var item in areas)
            {
                var area=Rectangle.Intersect(item,source.Domain);
                if(area.Width<=0) continue;
                for(int y=area.Top;y<area.Bottom;y++)
                {
                    int start=Index(source.Domain,area.Left,y);
                    Array.Copy(source.Ink,start,ink,start,area.Width);
                }
            }
            return source with { Ink=ink,OriginalInk=source.OriginalInk??source.Ink,
                Rows=items==null?source.Rows:Bands(source.Domain,areas) };
        }

        // 2026-12-01 Steve Peng：對話內的選擇箭頭原被整列矩形包住，閃滅即被當成換字。
        // 輸入為當幀已對齊的文字來源；以完整輪廓、實際字帶及留白沿用既有游標分析。
        // 只確認唯一圖元，不猜選項答案、不改原圖，也不授予清底畫權。
        internal static Source WithDialogueSelector(Source source)
        {
            if (source == null || source.Rows.Length < 2) return source;
            var feature = new RegionChangeDetector.Feature { Width = source.Domain.Width, Height = source.Domain.Height,
                Pixels = source.Ink.Select(ink => (byte)(Math.Abs((int)ink) >= source.Contrast * 2 ? 1 : 0)).ToArray() };
            var parts = RegionChangeDetector.Components(feature)
                .Select(points => (Points: points, Bounds: RegionCursorAnalysis.ComponentBounds(points))).ToArray();
            var proven = new List<RegionCursorAnalysis.Observation>();
            foreach (var pointer in parts.Where(part => RegionCursorAnalysis.IsPointer(part.Points, part.Bounds)))
            {
                var items = source.Rows.Select(row =>
                {
                    row.Offset(-source.Domain.X, -source.Domain.Y);
                    return parts.Where(part => part.Bounds != pointer.Bounds &&
                        row.Contains(part.Bounds.Left + part.Bounds.Width / 2, part.Bounds.Top + part.Bounds.Height / 2))
                        .Select(part => part.Bounds).Aggregate(Rectangle.Empty,
                            (area, part) => area.IsEmpty ? part : Rectangle.Union(area, part));
                }).Where(row => !row.IsEmpty).ToArray();
                var observed = RegionCursorAnalysis.Analyze(feature, items, 1, verifiedSlots: true,
                    alignPointerSpine: true, components: parts);
                if (observed.IndicatorAvailable) proven.Add(observed);
            }
            if (proven.Count != 1) return source;
            var accepted = proven[0];
            var mask = (bool[])source.Excluded.Clone();
            foreach (var run in accepted.Footprint)
                for (int x = run.Left; x < run.Right; x++) mask[run.Top * feature.Width + x] = true;
            var bounds = accepted.Footprint.Aggregate(Rectangle.Union);
            bounds.Offset(source.Domain.Location);
            return source with { Excluded = mask, SelectorBounds = bounds,
                DialogueGraphics = source.DialogueGraphics.Append(bounds).Distinct().ToArray() };
        }

        private static (Source Current, Result Score)? RecheckDialogueSelector(Source prior, Source current, double tolerance)
        {
            if (prior == null || current == null || prior.Domain != current.Domain || prior.Rows.Length != current.Rows.Length)
                return null;
            var before = WithDialogueSelector(prior);
            var after = WithDialogueSelector(current);
            if (before.SelectorBounds.IsEmpty && after.SelectorBounds.IsEmpty) return null;
            var maskBefore = (bool[])before.Excluded.Clone();
            var maskAfter = (bool[])after.Excluded.Clone();
            for (int y = 0; y < prior.Domain.Height; y++)
                for (int x = 0; x < prior.Domain.Width; x++)
                {
                    int at = y * prior.Domain.Width + x;
                    var point = new Point(x + prior.Domain.X, y + prior.Domain.Y);
                    bool a = before.SelectorBounds.Contains(point) && before.Excluded[at] && prior.Ink[at] != 0;
                    bool b = after.SelectorBounds.Contains(point) && after.Excluded[at] && current.Ink[at] != 0;
                    if (!a && !b) continue;
                    // 另一幀必須是已確認的同類指標或當幀底色；不能用舊箭頭遮罩掩蓋新字。
                    if (a && !b && current.Ink[at] != 0 || b && !a && prior.Ink[at] != 0) return null;
                    maskBefore[at] = maskAfter[at] = true;
                }
            var result = Compare(before with { Excluded = maskBefore }, after with { Excluded = maskAfter }, tolerance);
            return result.Content == Content.Same
                ? (after with { Excluded = maskAfter }, result with { Reason = "current_dialogue_selector_and_body_same" }) : null;
        }

        // 2026-11-14 Steve Peng：同一對話前後幀可能只有一側認出已知圖元，讓遮罩邊緣成為未知字形。
        // 依正文行位移對齊，用原容差在另一側重認原圖特徵，再核對整段正文。舊基準不因補比而改寫。
        internal static (Source Current, Result Score) RecheckDialogueGraphics(Source prior, Source current,
            Result initial, double tolerance)
        {
            if (initial.Content != Content.Same && RecheckDialogueSelector(prior, current, tolerance) is { } selector)
                return selector;
            bool missingCurrent = initial.Reason == "newly_visible_ink_unverifiable";
            bool missingPrior = initial.Reason == "masked_ink_unverifiable";
            if ((!missingCurrent && !missingPrior) || prior == null || current == null ||
                initial.Rows.Length != prior.Rows.Length || initial.Rows.Any(row => row.Outside != 0))
                return (current, initial);

            var known = missingCurrent ? prior : current;
            var unverified = missingCurrent ? current : prior;
            if (known.DialogueGraphics.Length == 0) return (current, initial);
            var matched = new List<Rectangle>();
            foreach (var graphic in known.DialogueGraphics)
            {
                if (!known.Domain.Contains(graphic)) continue;
                for (int line = 0; line < prior.Rows.Length; ++line)
                {
                    var score = initial.Rows[line];
                    if ((missingCurrent ? score.Exposed : score.Hidden) == 0) continue;
                    var old = graphic;
                    if (missingPrior) old.Offset(-score.Alignment.X, -score.Alignment.Y);
                    if (!prior.Rows[line].Contains(old.Left + old.Width / 2, old.Top + old.Height / 2)) continue;
                    var aligned = old;
                    aligned.Offset(score.Alignment);
                    var candidate = missingCurrent ? aligned : old;
                    if (!unverified.Domain.Contains(candidate) || unverified.Graphics.Any(candidate.IntersectsWith) ||
                        Compare(PointerPatch(known, graphic, old.Location), PointerPatch(unverified, candidate, old.Location),
                            tolerance).Content != Content.Same) continue;
                    matched.Add(candidate);
                    break;
                }
            }
            if (matched.Count == 0) return (current, initial);

            var mask = (bool[])unverified.Excluded.Clone();
            foreach (var graphic in matched)
                for (int y = graphic.Top; y < graphic.Bottom; ++y)
                    Array.Fill(mask, true, Index(unverified.Domain, graphic.Left, y), graphic.Width);
            var verified = unverified with { Excluded = mask, Graphics = unverified.Graphics.Concat(matched).Distinct().ToArray(),
                DialogueGraphics = unverified.DialogueGraphics.Concat(matched).Distinct().ToArray() };
            var body = missingCurrent ? Compare(prior, verified, tolerance) : Compare(verified, current, tolerance);
            return body.Content == Content.Same
                ? (missingCurrent ? verified : current, body with { Reason = "aligned_dialogue_body_and_graphic" }) : (current, initial);
        }

        // 2026-11-19 Steve Peng：沿用已保存的原圖筆畫，只取不含保護孔的實際欄位。
        internal static Source ReadVisibleField(Source source, Rectangle field)
        {
            if (source==null || field.Width<2 || field.Height<2 || !source.Domain.Contains(field) ||
                source.Graphics.Any(field.IntersectsWith)) return null;
            return PointerPatch(source,field,Point.Empty);
        }

        private static Source PointerPatch(Source source, Rectangle box, Point origin)
        {
            var domain = new Rectangle(origin, box.Size);
            var ink = new sbyte[box.Width * box.Height];
            var gray = new byte[ink.Length];
            for (int y = 0; y < box.Height; ++y)
            {
                int start = Index(source.Domain, box.Left, box.Top + y);
                Array.Copy(source.Ink, start, ink, y * box.Width, box.Width);
                Array.Copy(source.Gray, start, gray, y * box.Width, box.Width);
            }
            return new(domain, new[] { domain }, Array.Empty<Rectangle>(), Array.Empty<Rectangle>(), gray, ink,
                new bool[ink.Length], source.Background, source.Contrast);
        }

        // 2026-11-12 Steve Peng：只供已顯示對話的快撤。以可比較正文的原設定比例判斷。
        // 比較已排除舊頭像及箭頭。舊圖元範圍新露出的未知像素不能抵銷已確認的正文變動。
        internal static Result VisibleBodyReplacement(Source prior, Source current, double tolerance)
        {
            if (prior.Items.Length==0) return null;
            var body=Compare(TextSupport(prior),TextSupport(current),tolerance);
            return body.Content==Content.Changed && body.Rows.Any(row=>
                row.Outside==0 && row.Hidden==0 && row.InkBefore>0 &&
                (row.TextDifference>tolerance || !row.LocalGlyphBounds.IsEmpty)) ? body : null;
        }

        // 2026-11-14 Steve Peng：舊選單仍有一列留在畫面時，整框未退場也可能已換頁。
        // 在原槽內對齊，確認原正文有超過相同容差的失去筆畫；只有新增游標墨跡不足以撤畫。
        internal static Result VisibleMenuReplacement(Source prior, Source current, double tolerance)
        {
            if (prior.Items.Length == 0 || current == null) return null;
            var body = Compare(TextSupport(prior), TextSupport(current), tolerance);
            return body.Content == Content.Changed && body.Rows.Any(row => row.Outside == 0 && row.Hidden == 0 &&
                row.Exposed == 0 && row.InkBefore > 0 && row.TextDifference > tolerance && row.Lost > row.InkBefore * tolerance)
                ? body : null;
        }

        // 2026-11-13 Steve Peng：純驚嘆號列可留原樣。先依當幀排除區與底色建立筆畫，
        // 再核對每個連通元件都屬於同一水平列的「直筆＋分離圓點」。額外或不明筆畫仍走正常派送。
        internal static bool OnlyRepeatedExclamationMarks(Source source, double tolerance)
        {
            if (source == null || source.Rows.Length != 1 || source.Domain.Width <= source.Domain.Height) return false;
            var domain = source.Domain;
            var mask = source.Ink.Select((ink, i) => !source.Excluded[i] && ink != 0 ? (byte)1 : (byte)0).ToArray();
            var feature = new RegionChangeDetector.Feature { Width = domain.Width, Height = domain.Height, Pixels = mask };
            var parts = RegionChangeDetector.Components(feature).Select(RegionCursorAnalysis.ComponentBounds).OrderBy(box => box.Left).ToArray();
            if (parts.Length < 6) return false;
            var reference = parts[0].Top < parts[1].Top ? parts[0] : parts[1];
            var referenceDot = parts[0].Top < parts[1].Top ? parts[1] : parts[0];
            if (parts.Length % 2 != 0)
            {
                var tail = parts[^1];
                if (tail.Width <= tail.Height || tail.Left <= parts[^2].Right || tail.Top < reference.Top ||
                    tail.Bottom > referenceDot.Bottom + 1) return false;
                int Count(int top, int bottom) => Enumerable.Range(top, bottom - top)
                    .Sum(y => Enumerable.Range(tail.Left, tail.Width).Count(x => mask[y * domain.Width + x] != 0));
                int middle = tail.Top + tail.Height / 2;
                if (Count(tail.Top, middle) <= Count(middle, tail.Bottom)) return false;
                parts = parts[..^1]; // A detached, downward-pointing continuation marker.
            }
            bool Similar(int value, int expected, int scale) => Math.Abs(value - expected) <= scale * tolerance + 1;
            for (int i = 0; i < parts.Length; i += 2)
            {
                var stem = parts[i];
                var dot = parts[i + 1];
                if (stem.Top > dot.Top) (stem, dot) = (dot, stem);
                if (stem.Width >= stem.Height || dot.Width > stem.Width || dot.Height >= stem.Height ||
                    dot.Right <= stem.Left || dot.Left >= stem.Right ||
                    dot.Top <= stem.Bottom || dot.Top - stem.Bottom > stem.Width ||
                    !Similar(dot.Left - stem.Left, referenceDot.Left - reference.Left, stem.Width) ||
                    !Similar(dot.Right - stem.Right, referenceDot.Right - reference.Right, stem.Width) ||
                    !Similar(dot.Top - stem.Bottom, referenceDot.Top - reference.Bottom, stem.Height) ||
                    !Similar(dot.Height, referenceDot.Height, stem.Height) ||
                    i + 2 < parts.Length && parts[i + 2].Left < stem.Right ||
                    !Similar(stem.Top, reference.Top, stem.Height) || !Similar(stem.Height, reference.Height, stem.Height) ||
                    !Similar(stem.Width, reference.Width, stem.Width))
                    return false;
            }
            return true;
        }

        // 比較兩份同一 viewport 座標下的完整選單列。只有逐列範圍可比時，
        // 才能把外接框新露出的背景／框角與選項正文分開。
        internal static Result CompareCompleteMenuItems(Source prior, Source current, double tolerance)
        {
            if(prior==null || current==null || prior.Items.Length<2 || prior.Items.Length!=current.Items.Length ||
                !prior.Items.Zip(current.Items).All(pair=>current.Domain.Contains(pair.First) && prior.Domain.Contains(pair.Second) &&
                    SceneRegionDetector.SimilarBounds(pair.First,pair.Second)))
                return null;
            var rows=Compare(TextSupport(prior),TextSupport(current),tolerance);
            return rows.Content==Content.Same?rows with { Reason="aligned_complete_menu_items" }:null;
        }

        // 2026-11-29 Steve Peng：以現行 viewport 像素對齊共用正文及句尾，確認新出現／消失的完整尾字。
        // 只有同列已知筆畫形狀、實際目前背景與完整文字範圍均成立才回傳 Changed。結果不授與繪製資格。
        internal static Result RecheckDialogueTrailingGlyph(Bitmap frame, Source prior, Source current,
            int backgroundTolerance, double tolerance, Func<Source,Rectangle,bool> confirmNewGlyph = null)
        {
            if (prior == null || current == null || prior.Rows.Length != 1 || current.Rows.Length != 1 ||
                prior.Graphics.Length != 0 || current.Graphics.Length != 0 ||
                prior.DialogueGraphics.Length != 0 || current.DialogueGraphics.Length != 0 ||
                prior.Domain.Right == current.Domain.Right) return null;
            bool added=current.Domain.Right>prior.Domain.Right;
            var wide=added?current.Domain:prior.Domain;
            var narrow=added?prior.Domain:current.Domain;
            var shared=Rectangle.Intersect(prior.Domain,current.Domain);
            var full=Rectangle.Union(prior.Domain,current.Domain);
            int newWidth=wide.Right-narrow.Right;
            if (shared.Width < 4*shared.Height || newWidth<shared.Height/2 || newWidth>shared.Height*1.25 ||
                Math.Abs(prior.Domain.Left-current.Domain.Left)>shared.Height/8 ||
                Math.Abs(prior.Domain.Top-current.Domain.Top)>shared.Height/8 ||
                Math.Abs(prior.Domain.Bottom-current.Domain.Bottom)>shared.Height/8)
                return null;
            var visible=Read(frame,full,full.Location,null,null,backgroundTolerance);
            if (visible==null || prior.Background.Zip(visible.Background)
                    .Any(pair=>Math.Abs(pair.First-pair.Second)>=prior.Contrast)) return null;
            var seed=ReadVisibleField(prior,shared);
            var prefix=ReadVisibleField(visible,shared);
            var core=Compare(seed,prefix,tolerance);
            if (core.Content!=Content.Same || core.Rows is not [var original] ||
                original.Lost!=0 || original.Added!=0 || original.Alignment!=Point.Empty) return null;
            var end=Rectangle.FromLTRB(narrow.Right,wide.Top,wide.Right,wide.Bottom);
            var tail=ReadVisibleField(added?visible:prior,end);
            var tailInk=InkBounds(tail);
            var known=InkBounds(prefix);
            int h=known.Height;
            int baseline=known.Bottom;
            // 2026-11-29 Steve Peng：縮放時行首微弱裝飾可拉高整列外框，讓完整尾字被判得太短。
            // 共用正文已核對相同，僅以尾字前相鄰原筆畫讀字高及基線。原比例與尾字核對保持。
            if (h>0 && tailInk.Height<h*.86)
            {
                var nearby=Rectangle.FromLTRB(Math.Max(known.Left,known.Right-3*h),known.Top,known.Right,known.Bottom);
                var adjacent=InkBounds(ReadVisibleField(prefix,nearby));
                if (adjacent.Height>0 && adjacent.Width>=2*adjacent.Height)
                {
                    h=adjacent.Height;
                    baseline=nearby.Top+adjacent.Bottom;
                }
            }
            if (h==0 || tailInk.IsEmpty || tailInk.Right>=end.Width || tailInk.Left==0 ||
                tailInk.Width<h*.45 || tailInk.Width>h*1.2 || tailInk.Height<h*.86 ||
                Math.Abs(end.Top+tailInk.Bottom-(shared.Top+baseline))>h/8 ||
                end.Left+tailInk.Left-(shared.Left+known.Right)>h/3 ||
                !added && !InkBounds(ReadVisibleField(visible,end)).IsEmpty)
                return null;
            int width=prefix.Domain.Width;
            var columns=new bool[width];
            for(int y=known.Top;y<known.Bottom;y++)for(int x=known.Left;x<known.Right;x++)
                if(prefix.Ink[y*width+x]!=0) columns[x]=true;
            var endGlyph=ReadVisibleField(tail,tailInk);
            for(int x=known.Left;x<known.Right;)
            {
                if(!columns[x]) { x++; continue; }
                int right=x+1;
                while(right<known.Right&&columns[right]) right++;
                if(right-x==tailInk.Width && x>known.Left && right<known.Right)
                {
                    var reference=ReadVisibleField(prefix,Rectangle.FromLTRB(x,known.Top,right,known.Bottom));
                    var box=InkBounds(reference);
                    if(box.Size==tailInk.Size)
                    {
                        var glyph=ReadVisibleField(reference,box);
                        if(glyph.Ink.Zip(endGlyph.Ink).All(pair=>Math.Sign(pair.First)==Math.Sign(pair.Second)))
                        {
                            return Confirmed(added?"verified_dialogue_right_glyph_added":"verified_dialogue_right_glyph_removed");
                        }
                    }
                }
                x=right;
            }
            tailInk.Offset(end.Location);
            if (added && confirmNewGlyph?.Invoke(visible,tailInk)==true)
                return Confirmed("locally_read_dialogue_right_glyph_added");
            return null;

            Result Confirmed(string reason)
            {
                int changed=endGlyph.Ink.Count(value=>value!=0);
                int originalCount=original.InkBefore+(added?0:changed);
                int currentCount=original.InkAfter+(added?changed:0);
                double difference=(double)changed/(originalCount+currentCount);
                return new(Content.Changed,false,false,difference,
                    new[]{original with {InkBefore=originalCount,InkAfter=currentCount,Added=added?changed:0,
                        Lost=added?0:changed,TextDifference=difference}},reason);
            }
        }


        // 2026-11-29 Steve Peng：原比較只掃上次確認的列。下一列進入擴大的裁圖時，即使舊列沒變仍停在未知。
        // 用當幀完整原圖驗同一列及其下的分隔空白和獨立正文。結果只核對有新來源，不授與畫權。
        internal static Result RecheckDialogueAddedRow(Bitmap frame, Source prior, Source current,
            int backgroundTolerance, double tolerance, Func<Source,Rectangle,bool> confirmNewRow)
        {
            if (prior == null || current == null || prior.Rows.Length < 1 ||
                // 2026-11-30 Steve Peng：同一列可含數個模型碎框；新增列資格核對實際筆畫列，不核對候選總數。
                current.Rows.Length != prior.Rows.Length + 1 ||
                prior.Graphics.Length != 0 || current.Graphics.Length != 0 ||
                prior.DialogueGraphics.Length != 0 || current.DialogueGraphics.Length != 0 ||
                prior.Excluded.Contains(true) || current.Excluded.Contains(true) ||
                current.Domain.Bottom <= prior.Domain.Bottom || current.Domain.Height > 160 ||
                current.Domain.Width > 1200) return null;

            var visible = Read(frame,current.Domain,current.Domain.Location,null,null,backgroundTolerance);
            if (visible == null || prior.Background.Zip(visible.Background)
                .Any(pair=>Math.Abs(pair.First-pair.Second)>=prior.Contrast)) return null;

            var oldInk = InkBounds(prior);
            var shared = Rectangle.Intersect(prior.Domain,current.Domain);
            // 2026-11-30 Steve Peng：34px 的來源行框不等於16px 的真實字形。
            // 保留單列舊行為，多列只用最後確認來源中每列實際筆畫的高度中位數。
            // 內容比較及下一列連續覆核不變，這裡不授予畫權。
            var glyphHeights=prior.Rows.Select(row=>ReadVisibleField(prior,row))
                .Where(field=>field!=null).Select(field=>InkBounds(field).Height).Where(height=>height>0).Order().ToArray();
            int rowHeight=prior.Rows.Length==1?oldInk.Height:glyphHeights.Length==prior.Rows.Length?glyphHeights[glyphHeights.Length/2]:0;
            if (oldInk.IsEmpty || rowHeight<=0 || !shared.Contains(oldInk) || oldInk.Width < rowHeight*4 ||
                current.Domain.Bottom-prior.Domain.Bottom < rowHeight/2 ||
                current.Domain.Bottom-prior.Domain.Bottom > rowHeight*1.5) return null;

            int nextTop = oldInk.Bottom;
            int width = visible.Domain.Width;
            while (nextTop < visible.Domain.Bottom &&
                !visible.Ink.AsSpan((nextTop-visible.Domain.Top)*width,width).ContainsAnyExcept((sbyte)0)) nextTop++;
            int gap = nextTop-oldInk.Bottom;
            if (gap > rowHeight || nextTop >= visible.Domain.Bottom) return null;
            if (gap == 0)
            {
                // 兩列緊鄰時仍須有前景分隔。檢查八鄰接，不把同一個跨界筆畫當成下一列。
                int after = (nextTop-visible.Domain.Top)*width;
                int before = after-width;
                for (int x=0;x<width;x++)
                {
                    if (visible.Ink[after+x]==0) continue;
                    if (visible.Ink[before+x]!=0 || x>0 && visible.Ink[before+x-1]!=0 ||
                        x+1<width && visible.Ink[before+x+1]!=0) return null;
                }
            }

            // 只核對兩幀都有的舊列。裁框新增的外緣未參與證明，也不取得畫權。
            var leadArea = Rectangle.FromLTRB(shared.Left,shared.Top,shared.Right,oldInk.Bottom);
            var leading = Compare(ReadVisibleField(prior,leadArea),ReadVisibleField(visible,leadArea),tolerance);
            if (leading is not { Content:Content.Same, Occluded:false, Rows:[var original] } ||
                original.Alignment != Point.Empty || original.InkBefore == 0 || original.InkAfter == 0) return null;

            var lowerArea = Rectangle.FromLTRB(visible.Domain.Left,nextTop,visible.Domain.Right,visible.Domain.Bottom);
            var lower = ReadVisibleField(visible,lowerArea);
            if (lower == null) return null;
            var text = InkBounds(lower);
            if (text.IsEmpty) return null;
            text.Offset(lowerArea.Location);
            var last = current.Items.OrderBy(item=>item.Top).Last();
            if (text.Height < rowHeight*.65 || text.Height > rowHeight*1.35 ||
                text.Width < rowHeight*3 || text.Left < oldInk.Left-rowHeight/4 ||
                text.Left > oldInk.Left+rowHeight*.8 || text.Right > (prior.Rows.Length==1?oldInk.Right:visible.Domain.Right) ||
                text.Bottom >= lowerArea.Bottom || !Rectangle.Inflate(last,2,2).Contains(text) ||
                !confirmNewRow(visible,text)) return null;

            int added = lower.Ink.Count(value=>value!=0);
            return new(Content.Changed,false,false,(double)added/(original.InkBefore+original.InkAfter+added),
                new[]{original,new RowScore(0,added,0,added,0,0,0,Point.Empty,1)},"verified_dialogue_row_added");
        }

        private static Rectangle InkBounds(Source source)
        {
            int left=source.Domain.Right,top=source.Domain.Bottom,right=source.Domain.Left,bottom=source.Domain.Top;
            for(int y=source.Domain.Top;y<source.Domain.Bottom;y++)
                for(int x=source.Domain.Left;x<source.Domain.Right;x++)
                {
                    int i=Index(source.Domain,x,y);
                    if(source.Ink[i]==0 || source.Excluded[i]) continue;
                    left=Math.Min(left,x); top=Math.Min(top,y);
                    right=Math.Max(right,x+1); bottom=Math.Max(bottom,y+1);
                }
            return right>left && bottom>top ? Rectangle.FromLTRB(left,top,right,bottom) : Rectangle.Empty;
        }

        private static Source ScaleForComparison(Source source,Point from,Point to,double scale)
        {
            Rectangle Map(Rectangle box) => Rectangle.FromLTRB(
                to.X+(int)Math.Floor((box.Left-from.X)*scale), to.Y+(int)Math.Floor((box.Top-from.Y)*scale),
                to.X+(int)Math.Ceiling((box.Right-from.X)*scale), to.Y+(int)Math.Ceiling((box.Bottom-from.Y)*scale));
            var target=Map(source.Domain);
            var ink=new sbyte[target.Width*target.Height];
            var gray=new byte[ink.Length];
            var excluded=new bool[ink.Length];
            var original=source.OriginalInk==null?null:new sbyte[ink.Length];
            for(int y=target.Top;y<target.Bottom;y++)
                for(int x=target.Left;x<target.Right;x++)
                {
                    int sx=Math.Clamp(from.X+(int)Math.Floor((x-to.X+.5)/scale),source.Domain.Left,source.Domain.Right-1);
                    int sy=Math.Clamp(from.Y+(int)Math.Floor((y-to.Y+.5)/scale),source.Domain.Top,source.Domain.Bottom-1);
                    int i=Index(source.Domain,sx,sy), j=Index(target,x,y);
                    ink[j]=source.Ink[i]; gray[j]=source.Gray[i]; excluded[j]=source.Excluded[i];
                    if(original!=null)original[j]=source.OriginalInk[i];
                }
            return source with { Domain=target, Rows=source.Rows.Select(Map).ToArray(), Items=source.Items.Select(Map).ToArray(),
                Gray=gray, Ink=ink, OriginalInk=original, Excluded=excluded };
        }

        private static int Parity(int x, int y) => (x & 1) | ((y & 1) << 1);

        private static Rectangle[] Bands(Rectangle domain, IReadOnlyList<Rectangle> items)
        {
            var spans = new List<Rectangle>();
            if (items != null)
                foreach (var item in items.OrderBy(item => item.Top))
                {
                    var row = Rectangle.Intersect(domain, item);
                    if (row.Width == 0 || row.Height == 0) continue;
                    if (spans.Count != 0 && row.Top < spans[^1].Bottom &&
                        Math.Min(row.Bottom, spans[^1].Bottom) - row.Top >= Math.Min(row.Height, spans[^1].Height) / 2)
                        spans[^1] = Rectangle.Union(spans[^1], row);
                    else spans.Add(row);
                }
            if (spans.Count < 2) return new[] { domain };
            var rows = new Rectangle[spans.Count];
            int top = domain.Top;
            for (int i = 0; i < rows.Length; ++i)
            {
                int bottom = i + 1 == rows.Length ? domain.Bottom : (spans[i].Bottom + spans[i + 1].Top) / 2;
                rows[i] = Rectangle.FromLTRB(domain.Left, top, domain.Right, bottom);
                top = bottom;
            }
            return rows;
        }

        // Both directions are scored over complete mapped bands, including previously empty space.
        // Translation is selected for the whole row. Individual strokes cannot choose their own alignment.
        internal static Result Compare(Source prior, Source current, double changeTolerance, bool retirementWithExposedGraphic = false)
        {
            if (prior == null || current == null || !prior.Domain.IntersectsWith(current.Domain))
                return new(Content.Unknown, false, false, 0, Array.Empty<RowScore>(), "source_mapping_unavailable");

            var scores = new List<RowScore>(prior.Rows.Length);
            int oldBackground = 0, replacedBackground = 0, unmatched = 0, totalInk = 0;
            bool visibleChange = false, ambiguous = false, occluded = false, exposure = false;
            foreach (var row in prior.Rows)
            {
                Point shift = Align(prior, current, row, changeTolerance);
                int before = 0, after = 0, lost = 0, added = 0, outside = 0, hidden = 0, exposed = 0;
                for (int y = row.Top; y < row.Bottom; y++)
                    for (int x = row.Left; x < row.Right; x++)
                    {
                        int i = Index(prior.Domain, x, y);
                        int nx = x + shift.X, ny = y + shift.Y;
                        int old = prior.Ink[i];
                        if (!current.Domain.Contains(nx, ny))
                        {
                            if (old != 0 && !prior.Excluded[i]) outside++;
                            continue;
                        }
                        int j = Index(current.Domain, nx, ny);
                        int next = current.Ink[j];
                        if (prior.Excluded[i] || current.Excluded[j])
                        {
                            // 兩種圖元邊界可以不同。當幀原亮度及筆畫方向仍支持可見的一側，
                            // 這點不構成遮字證據；實際露字或遮字仍保留 Unknown。
                            if (prior.Excluded[i]!=current.Excluded[j] &&
                                Math.Abs(prior.Gray[i]-current.Gray[j])<=Math.Min(prior.Contrast,current.Contrast) &&
                                (old==0||next==0||Math.Sign(old)==Math.Sign(next)))
                            {
                                if ((prior.Excluded[i]?next:old)!=0) { before++; after++; }
                                continue;
                            }
                            if (!prior.Excluded[i] && old != 0) hidden++;
                            if (!current.Excluded[j] && next != 0) exposed++;
                            continue;
                        }
                        if (old == 0)
                        {
                            oldBackground++;
                            if (Math.Abs(prior.Gray[i] - current.Gray[j]) >= prior.Contrast * 2) replacedBackground++;
                        }
                        if (old != 0) before++;
                        if (next != 0) after++;
                        if (Math.Sign(old)==Math.Sign(next)) continue;
                        if (old != 0 && !Nearby(current,nx,ny,old)) lost++;
                        if (next != 0 && !Nearby(prior,x,y,next)) added++;
                    }
                int inkCount=before+after;
                double score=inkCount==0 ? 0 : (double)(lost+added)/inkCount;
                var glyph=score<=changeTolerance && lost+added>0
                    ? CompareVisibleGlyphs(prior,current,row,shift,changeTolerance) : default;
                visibleChange |= score>changeTolerance;
                ambiguous |= outside!=0;
                occluded |= hidden!=0;
                exposure |= exposed!=0;
                scores.Add(new(before,after,lost,added,outside,hidden,exposed,shift,score,glyph.Bounds,glyph.Difference));
                unmatched += lost + added;
                totalInk += before + after;
            }
            // A changed outer crop is not comparable there. A newly exposed stroke cannot confirm
            // the same text, and its absence from the old crop does not by itself prove a new page.
            for (int y = current.Domain.Top; y < current.Domain.Bottom && !ambiguous; ++y)
                for (int x = current.Domain.Left; x < current.Domain.Right; ++x)
                {
                    if (prior.Domain.Contains(x, y)) continue;
                    int i = Index(current.Domain, x, y);
                    if (!current.Excluded[i] && Math.Abs(current.Ink[i]) >= current.Contrast * 2)
                    { ambiguous = true; break; }
                }

            var result = scores.ToArray();
            var text = result.Where(s => s.InkBefore > 0).ToArray();
            double difference = totalInk == 0 ? 0 : (double)unmatched / totalInk;
            // 2026-11-13 Steve Peng：登錄外框已失配時，舊游標底下新露出的地圖不否決全列與底色皆退場的證據。
            // 仍不將露出區算成已確認正文，也不允許略過當幀真正遮住的舊字。
            bool fullyCovered = text.Length > 0 && !occluded && (!exposure || retirementWithExposedGraphic) &&
                text.All(s => s.Outside == 0);
            // Map texture may overlap old ink by chance. Require low retention in both
            // directions together, plus the independently measured background replacement.
            bool noRowsRemain = fullyCovered && text.All(s =>
                (long)s.Lost + s.Added > ((long)s.InkBefore + s.InkAfter) / 2);
            bool gone = noRowsRemain && (text.All(s => s.InkAfter == 0) ||
                oldBackground > 0 && replacedBackground > oldBackground / 2);
            if (gone) return new(Content.Changed, true, false, difference, result, "old_rows_and_background_replaced");
            if (visibleChange)
                return new(Content.Changed,false,occluded,difference,result,"text_band_score_exceeded");
            if (result.Any(row=>!row.LocalGlyphBounds.IsEmpty))
                return new(Content.Changed,false,occluded,difference,result,"visible_local_glyph_changed");
            if (occluded || exposure || ambiguous || totalInk == 0 || text.Length == 0)
                return new(Content.Unknown, false, occluded, difference, result,
                    occluded ? "masked_ink_unverifiable" : exposure ? "newly_visible_ink_unverifiable" : "source_coverage_or_local_support");
            return new(Content.Same, false, false, difference, result, "aligned_rows_same");
        }

        // 2026-11-19 Steve Peng：整列分母會稀釋單字的差異。沿用該列的對齊與同一分數門檻，
        // 複核有留白分隔、完整可見且有文字項目對應的筆畫。使用未裁去筆畫的舊圖與新圖，
        // 避免把本輪模型框的邊緣變動當成換字。圖元遮罩和名稱／數值分欄保持各自的範圍。
        private static (Rectangle Bounds,double Difference) CompareVisibleGlyphs(Source prior,Source current,
            Rectangle row,Point shift,double tolerance,bool allowRightEdgeReplacement = false)
        {
            if(prior.Items.Length==0 || current.Items.Length==0) return default;
            Rectangle Aligned(Rectangle box) { box.Offset(-shift.X,-shift.Y); return box; }
            var area=Rectangle.Intersect(row,Aligned(current.Domain));
            if(area.Width<3 || area.Height<3) return default;
            var old=prior.OriginalInk==null?prior:prior with {Ink=prior.OriginalInk};
            var next=current.OriginalInk==null?current:current with {Ink=current.OriginalInk};
            // 2026-11-28 Steve Peng：兩幀都有全寬邊線且中間有留白時，保留整列評分，
            // 只讓局部字形比較略過分離的邊線，避免邊線將原本分離的字形連成一整列。
            if(area.Width/4>=area.Height)
                area=Rectangle.FromLTRB(area.Left,TextEdge(area.Top,1),area.Right,TextEdge(area.Bottom-1,-1)+1);
            var newItems=current.Items.Select(Aligned).ToArray();
            int typicalHeight=prior.Items.Concat(newItems).Where(area.IntersectsWith)
                .Select(item=>item.Height).DefaultIfEmpty(area.Height).Min();
            int gap=Math.Max(1,typicalHeight/20);
            var occupied=new bool[area.Width];
            for(int y=area.Top;y<area.Bottom;y++)
                for(int x=area.Left;x<area.Right;x++)
                {
                    int i=Index(old.Domain,x,y),j=Index(next.Domain,x+shift.X,y+shift.Y);
                    occupied[x-area.Left] |= !old.Excluded[i] && Math.Abs((int)old.Ink[i])>=2*old.Contrast ||
                        !next.Excluded[j] && Math.Abs((int)next.Ink[j])>=2*next.Contrast;
                }
            for(int left=0;left<occupied.Length;)
            {
                if(!occupied[left]) { left++; continue; }
                int last=left,right=left+1;
                while(right<occupied.Length && right-last<=gap)
                {
                    if(occupied[right])last=right;
                    right++;
                }
                var before=Rectangle.Empty; var after=Rectangle.Empty; var difference=Rectangle.Empty;
                int beforeCount=0,afterCount=0,changed=0,lostCount=0;
                bool masked=false;
                for(int y=area.Top;y<area.Bottom;y++)
                    for(int x=area.Left+left;x<=area.Left+last;x++)
                    {
                        int nx=x+shift.X,ny=y+shift.Y;
                        int i=Index(old.Domain,x,y),j=Index(next.Domain,nx,ny);
                        if(old.Excluded[i] || next.Excluded[j]) { masked=true; continue; }
                        int a=old.Ink[i],b=next.Ink[j];
                        var pixel=new Rectangle(x,y,1,1);
                        bool inkBefore=Math.Abs(a)>=2*old.Contrast,inkAfter=Math.Abs(b)>=2*next.Contrast;
                        if(inkBefore) { Include(ref before,pixel); beforeCount++; }
                        if(inkAfter) { Include(ref after,pixel); afterCount++; }
                        if(Math.Sign(a)==Math.Sign(b))continue;
                        bool lost=inkBefore && !Nearby(next,nx,ny,a);
                        bool added=inkAfter && !Nearby(old,x,y,b);
                        if(lost || added)Include(ref difference,pixel);
                        if(lost)lostCount++;
                        changed+=(lost?1:0)+(added?1:0);
                    }
                left=right;
                if (masked || difference.IsEmpty) continue;
                var interior = Rectangle.Inflate(area, -1, -1);
                if (!interior.Contains(difference) &&
                    (!allowRightEdgeReplacement || difference.Right != area.Right ||
                     !Rectangle.FromLTRB(interior.Left, interior.Top, area.Right, interior.Bottom).Contains(difference) ||
                     after.IsEmpty || before.IsEmpty || !interior.Contains(after) && !interior.Contains(before) ||
                     lostCount <= beforeCount * tolerance || changed - lostCount <= afterCount * tolerance))
                    continue;
                if(!before.IsEmpty && !prior.Items.Any(item=>item.Contains(before)))continue;
                // 快查仍用上一幀文字框。較寬的新字可超出舊框；先確認舊字形在兩幀共同覆蓋處已消失，
                // 不把框外新墨跡單獨算換字。只有新增筆畫時仍需要當幀文字項目完整支持。
                bool priorGlyphChanged=lostCount>beforeCount*tolerance && newItems.Any(item=>item.Contains(before));
                if(!priorGlyphChanged && !after.IsEmpty && !newItems.Any(item=>item.Contains(after)))continue;
                var glyph=before.IsEmpty?after:after.IsEmpty?before:Rectangle.Union(before,after);
                double score=(double)changed/(beforeCount+afterCount);
                if(Math.Max(glyph.Width,glyph.Height)>=Math.Max(3,typicalHeight/3) &&
                    Math.Max(difference.Width,difference.Height)>=Math.Max(2,typicalHeight/8) &&
                    score>tolerance) return (glyph,score);
            }
            return default;

            int TextEdge(int edge,int step)
            {
                int y=edge, limit=Math.Max(1,area.Height/8);
                while(Math.Abs(y-edge)<limit && SharedRow(y,false)) y+=step;
                return y!=edge && SharedRow(y,true) ? y : edge;
            }

            bool SharedRow(int y,bool blank)
            {
                int i=Index(old.Domain,area.Left,y), j=Index(next.Domain,area.Left+shift.X,y+shift.Y);
                int sign=blank?0:Math.Sign(old.Ink[i]);
                if(!blank && sign==0) return false;
                for(int x=0;x<area.Width;x++,i++,j++)
                {
                    if(old.Excluded[i] || next.Excluded[j]) return false;
                    if(blank ? old.Ink[i]!=0 || next.Ink[j]!=0 :
                        old.Ink[i]*sign<2*old.Contrast || next.Ink[j]*sign<2*next.Contrast) return false;
                }
                return true;
            }

            static void Include(ref Rectangle extent, Rectangle pixel) =>
                extent=extent.IsEmpty?pixel:Rectangle.Union(extent,pixel);
        }

        // 2026-11-29 Steve Peng：新附點可能剛好位於舊列界。兩幀列數相同時，只在同一列
        // 擴至當幀已有證據的邊界，沿用原筆畫、排除區及字形門檻。完整域及畫權都不變。
        internal static Result RecheckAddedMenuBandInk(Source prior, Source current, Result initial, double tolerance)
        {
            if (initial.Content != Content.Same || prior == null || current == null ||
                initial.Rows.Length != prior.Rows.Length || current.Rows.Length != prior.Rows.Length)
                return initial;
            for (int i=0; i<initial.Rows.Length; i++)
            {
                var score=initial.Rows[i];
                if (score.Added==0 || score.Lost!=0 || score.Outside!=0 || score.Hidden!=0 || score.Exposed!=0)
                    continue;
                var old=prior.Rows[i];
                var aligned=current.Rows[i];
                aligned.Offset(-score.Alignment.X,-score.Alignment.Y);
                int top=Math.Max(prior.Domain.Top,Math.Min(old.Top,aligned.Top));
                int bottom=Math.Min(prior.Domain.Bottom,Math.Max(old.Bottom,aligned.Bottom));
                if (top==old.Top && bottom==old.Bottom ||
                    old.Top-top+bottom-old.Bottom>Math.Max(1,old.Height/8))
                    continue;
                var band=Rectangle.FromLTRB(old.Left,top,old.Right,bottom);
                var glyph=CompareVisibleGlyphs(prior,current,band,score.Alignment,tolerance);
                if (glyph.Bounds.IsEmpty) continue;
                var rows=initial.Rows.ToArray();
                rows[i]=score with { LocalGlyphBounds=glyph.Bounds, LocalGlyphDifference=glyph.Difference };
                return initial with { Content=Content.Changed, Rows=rows, Reason="current_menu_band_ink_added" };
            }
            return initial;
        }

        private static Point Align(Source prior, Source current, Rectangle row, double changeTolerance)
        {
            int step = Math.Max(1, row.Height / 12);
            (int Matches, int Total) Score(int dx, int dy)
            {
                int matches = 0, total = 0;
                for (int y = row.Top; y < row.Bottom; y += step)
                    for (int x = row.Left; x < row.Right; x += step)
                    {
                        int i = Index(prior.Domain, x, y);
                        int ink = prior.Ink[i];
                        if (prior.Excluded[i] || ink == 0) continue;
                        total++;
                        if (current.Domain.Contains(x + dx, y + dy))
                        {
                            int j = Index(current.Domain, x + dx, y + dy);
                            if (!current.Excluded[j] && (ink > 0 ? current.Ink[j] > 0 : current.Ink[j] < 0)) matches++;
                        }
                    }
                return (matches, total);
            }
            var origin = Score(0, 0);
            if (origin.Total < 4 || origin.Matches >= origin.Total * (1 - changeTolerance)) return Point.Empty;
            int best = origin.Matches;
            Point shift = Point.Empty;
            for (int dy = -1; dy <= 1; ++dy)
                for (int dx = -1; dx <= 1; ++dx)
                {
                    if (dx == 0 && dy == 0) continue;
                    int score = Score(dx, dy).Matches;
                    if (score > best && score >= origin.Total * .75 &&
                        score - origin.Matches >= Math.Max(2, origin.Total * changeTolerance))
                    { best = score; shift = new Point(dx, dy); }
                }
            return shift;
        }

        private static bool Nearby(Source source, int x, int y, int ink)
        {
            var domain = source.Domain;
            for (int dy = -1; dy <= 1; ++dy)
                for (int dx = -1; dx <= 1; ++dx)
                {
                    if (!domain.Contains(x + dx, y + dy)) continue;
                    int i = Index(domain, x + dx, y + dy);
                    if (!source.Excluded[i] && (ink > 0 ? source.Ink[i] > 0 : source.Ink[i] < 0)) return true;
                }
            return false;
        }

        private static int Index(Rectangle domain, int x, int y) => (y - domain.Y) * domain.Width + x - domain.X;
    }
}

