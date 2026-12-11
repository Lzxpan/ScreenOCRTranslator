using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ScreenOCRTranslator.NumericPrototype;

internal sealed record GlyphObservation(Rectangle Bounds, Rectangle[] InkRuns, char? Candidate,
    float? Confidence, bool Separated, string Reason, int Row = 0, int RawClass = -1, bool Slash = false, Rectangle? LaneRightOperand = null);

internal sealed record NumericObservation(FrameIdentity Identity, GlyphObservation[] Candidates, bool[] Foreground = null,
    string[] SeparatorDecisions = null, Rectangle[] IncompleteSeparatorCrops = null, bool ConfirmGlyphAdvance = false,
    NeighborPalette Neighbor = null)
{
    internal bool HasForeground(Point p)
    {
        var crop=Identity.SourceCrop;
        return Foreground != null && crop.Contains(p) && Foreground[(p.Y-crop.Y)*crop.Width+p.X-crop.X];
    }
}

internal sealed record NumberReadout(string Value, Rectangle Bounds, GlyphObservation[] Glyphs);

internal sealed record NeighborPalette(int Margin, int StrokeRgb, int SurroundRgb, double InteriorShare,
    double SurroundShare, double BackgroundSupport, bool TopClear=false, bool BottomClear=false);

internal enum NumericForeground { N0, N1, N2, Neighbor, NeighborClosedRows }
internal enum DigitSegmentation
{
    Projection, Components, StrokeRows, CutSearch, Fractions, GuardedFractions,
    GapFractions, SteppedFractions, EdgeConfirmedFractions, CompleteSeparatorMargin, CompleteFractionWords,
    CrossCropFractions, ContextualSlash, MissingOperandFractions, ToneBoundFractions, GlyphAdvanceFractions,
    ChromaGuardFractions, PixelRoundedFractions, ClosedOperandFractions
}

internal sealed class LocalDigitReader : IDisposable
{
    private const int Side = 20;
    private readonly InferenceSession inference;
    private readonly bool scaleContrast;
    private readonly NumericForeground foregroundMode;
    private readonly DigitSegmentation segmentation;

    internal LocalDigitReader(string model,bool scaleContrast=false, NumericForeground foregroundMode=NumericForeground.N0,
        DigitSegmentation segmentation=DigitSegmentation.Projection)
        : this(System.IO.File.ReadAllBytes(model),scaleContrast,foregroundMode,segmentation) { }

    internal LocalDigitReader(byte[] model,bool scaleContrast=false, NumericForeground foregroundMode=NumericForeground.N0,
        DigitSegmentation segmentation=DigitSegmentation.Projection)
    {
        this.scaleContrast=scaleContrast;
        this.foregroundMode=foregroundMode;
        this.segmentation=segmentation;
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        inference = new InferenceSession(model, options);
    }

    internal NumericObservation Observe(Bitmap original, FrameIdentity frame, bool trace = false, bool components = false,
        bool explainSeparators = false, int? rowTone = null)
    {
        if (!frame.IsValid || original.Size != frame.SourceSize)
            return new(frame, []);
        return ObservePixels(original,frame.SourceCrop,frame,trace,components,explainSeparators,rowTone);
    }

    // 2026-11-29 Steve Peng：只提供撤銷畫權的證據。已接受的字形不複製、不重畫。
    internal bool HasClosedNumericInk(Bitmap original, Rectangle crop)
    {
        if (crop.Width < 12 || crop.Height < 10 || crop.Width > 1600 || crop.Height > 160 ||
            !new Rectangle(Point.Empty,original.Size).Contains(crop)) return false;
        return ObservePixels(original,crop,default,trace:false,components:false,explainSeparators:false,rowTone:null)
            .Candidates.Any(glyph => glyph is { Candidate: not null, Confidence: >= .97f, Separated: true } &&
                (glyph.Candidate != '0' || HasClosedPocket(glyph)));
    }

    // 2026-11-29 Steve Peng：保護當幀可疑數字的實際範圍，低信心鄰字也可留在原畫。
    // 此結果只縮小畫區。推論字元可核對明示數值，數值本身永遠不交給繪製。
    internal (Rectangle Bounds, string Confirmed)[] NumericPaintHoles(Bitmap original, Rectangle crop,
        bool keepMoneyUnit = false, bool guardUnreported = false, int minimumGlyphs = 1)
    {
        // 2026-11-29 Steve Peng：高倍率多列對話可能超過原高度門檻。維持原掃描面積上限，
        // 讓實際數字所在的分列讀取不因整個面板較高而被略過。
        if (crop.Width<12 || crop.Width>1600 || crop.Height<10 || crop.Height>320 ||
            (long)crop.Width*crop.Height>1600*160 ||
            !new Rectangle(Point.Empty,original.Size).Contains(crop))
            return Array.Empty<(Rectangle,string)>();
        var row=ObservePixels(original,crop,default,trace:false,components:false,explainSeparators:false,rowTone:null);
        var glyphs=row.Candidates;
        var holes=new List<(Rectangle,string)>();
        bool MayBeNumeric(GlyphObservation glyph) => glyph is {Separated:true,RawClass:>=0 and <10,Confidence:>=.40f};
        // 2026-11-29 Steve Peng：只縮小畫權。未滿數字接受門檻的可疑字形仍應受保護。
        bool Guardable(GlyphObservation glyph) => glyph is { Separated:true, RawClass:>=0 and <10 } &&
            (glyph.Candidate.HasValue && glyph.Confidence>=.97f || guardUnreported && glyph.Confidence>=.90f);

        for (int i=0;i<glyphs.Length;i++)
        {
            if (!MayBeNumeric(glyphs[i])) continue;
            var start=i;
            while (i+1<glyphs.Length&&MayBeNumeric(glyphs[i+1])&&glyphs[i+1].Row==glyphs[i].Row)
            {
                var previous=glyphs[i].Bounds;
                var next=glyphs[i+1].Bounds;
                int height=Math.Min(previous.Height,next.Height);
                if (next.Left<previous.Right || next.Left-previous.Right>height*.50 ||
                    Math.Abs(next.Top-previous.Top)>height*.25 || Math.Abs(next.Bottom-previous.Bottom)>height*.25)
                    break;
                i++;
            }
            var group=glyphs[start..(i+1)];
            if (group.Length < minimumGlyphs || !group.Any(Guardable)) continue;
            var bounds=group.Select(g=>g.Bounds).Aggregate(Rectangle.Union);
            var accepted=group.All(g=>g.Candidate.HasValue&&g.Confidence>=.97f)
                ? new string(group.Select(g=>g.Candidate.Value).ToArray()) : null;
            if (keepMoneyUnit)
            {
                // 2026-11-29 Steve Peng：貨幣單位的緊鄰筆畫亦保留。無法分離時不核准整列回貼。
                var unit=i+1<glyphs.Length ? glyphs[i+1] : null;
                int height=bounds.Height;
                bool separate=unit is { Separated:true, RawClass:10 } &&
                    unit.Row==glyphs[i].Row && unit.Bounds.Left>=bounds.Right &&
                    unit.Bounds.Left-bounds.Right<=height*.45 &&
                    Math.Abs(unit.Bounds.Top-bounds.Top)<=height*.20 &&
                    Math.Abs(unit.Bounds.Bottom-bounds.Bottom)<=height*.20;
                if (separate) bounds=Rectangle.Union(bounds,unit.Bounds);
                else accepted=null;
            }
            if (guardUnreported)
            {
                // 未回報數值時，若下一筆與數字字高、基線、字距相合而分類不確定，
                // 或緊貼數字且可能屬於單位，保留實際範圍。這些筆畫不得被當成已確認數值。
                var adjacent = i + 1 < glyphs.Length ? glyphs[i + 1] : null;
                var last = glyphs[i].Bounds;
                int height = last.Height;
                if (adjacent is { Separated: true, RawClass: 10 } && adjacent.Row == glyphs[i].Row &&
                    adjacent.Bounds.Left >= bounds.Right &&
                    Math.Abs(adjacent.Bounds.Top - last.Top) <= height * .25 &&
                    Math.Abs(adjacent.Bounds.Bottom - last.Bottom) <= height * .25 &&
                    (adjacent.Bounds.Left - bounds.Right <= height * .12 ||
                     adjacent.Confidence < .70f && adjacent.Bounds.Width >= last.Width * .75 &&
                     adjacent.Bounds.Width <= last.Width * 1.4 && adjacent.Bounds.Left - bounds.Right <= height * .50))
                {
                    bounds = Rectangle.Union(bounds, adjacent.Bounds);
                    accepted = null;
                }
            }
            int guard = guardUnreported ? Math.Clamp(bounds.Height / 17, 1, 3) : 1;
            var box=Rectangle.Intersect(crop,Rectangle.Inflate(bounds,guard,guard));
            box.Offset(-crop.X,-crop.Y);
            holes.Add((box,accepted));
        }
        return holes.ToArray();
    }

    internal NumericObservation ReadInlineModelCrop(Bitmap panel) => ObservePixels(panel,
        new Rectangle(Point.Empty,panel.Size),default,trace:false,components:false,explainSeparators:false,rowTone:null) with { ConfirmGlyphAdvance=true };

    // Model-only classification of a crop whose source boundary has already been checked.
    // This returns a value, not any frame identity or paint permission.
    internal string ReadCompleteModelCrop(Bitmap image)
    {
        var crop = new Rectangle(Point.Empty, image.Size);
        var observation = ObservePixels(image, crop, default, trace: true, components: false,
            explainSeparators: false, rowTone: null);
        var values = Readouts(observation).Take(2).ToArray();
        return observation.Foreground != null && values.Length == 1 &&
            observation.Candidates.All(glyph => glyph.Separated && glyph.Candidate.HasValue) &&
            values[0].Glyphs.SelectMany(glyph => glyph.InkRuns).Sum(run => run.Width * run.Height) ==
                observation.Foreground.Count(pixel => pixel) ? values[0].Value : null;
    }

    // 2026-11-28 Steve Peng：混合行首的數字可能和日文字使用同一格距。
    // 僅處理已確認當幀行內的前綴，以後方非數字字形的格距核對，不改獨立數值的分組門檻。
    internal NumberReadout ReadLeadingModelCrop(Bitmap image)
    {
        var crop = new Rectangle(Point.Empty, image.Size);
        var observation = ObservePixels(image,crop,default,trace:true,components:false,explainSeparators:false,rowTone:null);
        var glyphs = observation.Candidates;
        int length = Array.FindIndex(glyphs,glyph => !glyph.Candidate.HasValue);
        if (length is < 1 or > 5 || observation.Foreground == null ||
            glyphs[length] is not { RawClass: 10, Confidence: >= .90f, Separated: true } ||
            glyphs.Skip(length).Any(glyph => glyph.Candidate.HasValue) ||
            glyphs.Any(glyph=>glyph.Row!=glyphs[0].Row)) return null;
        var leading = glyphs[..length];
        var next = glyphs[length].Bounds;
        var last = leading[^1].Bounds;
        int pitch = next.Left-last.Left;
        int height = Math.Min(next.Height,last.Height);
        if (next.Left<=last.Right || pitch<height*.8 || pitch>height*1.65 ||
            leading.Any(glyph=>!glyph.Separated || Math.Abs(glyph.Bounds.Top-next.Top)>height*.15 ||
                Math.Abs(glyph.Bounds.Bottom-next.Bottom)>height*.15) ||
            leading.Zip(leading.Skip(1),(a,b) => b.Bounds.Left<=a.Bounds.Right ||
                Math.Abs(b.Bounds.Left-a.Bounds.Left-pitch)>height*.20).Any(disagree=>disagree)) return null;
        var bounds = leading.Select(glyph=>glyph.Bounds).Aggregate(Rectangle.Union);
        int foreground = 0;
        for (int y=0; y<crop.Height; y++)
            for (int x=0; x<next.Left; x++)
                if (observation.Foreground[y*crop.Width+x]) foreground++;
        if (leading.SelectMany(glyph=>glyph.InkRuns).Sum(run=>run.Width*run.Height)!=foreground) return null;
        return new(new string(leading.Select(glyph=>glyph.Candidate.Value).ToArray()),bounds,leading);
    }

    private NumericObservation ObservePixels(Bitmap original, Rectangle crop, FrameIdentity frame, bool trace,
        bool components, bool explainSeparators, int? rowTone)
    {
        int width = crop.Width, height = crop.Height;
        bool verifyRowMargins=foregroundMode==NumericForeground.NeighborClosedRows;
        NeighborPalette neighbor=null;
        var contrast = foregroundMode switch
        {
            NumericForeground.N0 => GlobalContrast(original,crop),
            NumericForeground.Neighbor or NumericForeground.NeighborClosedRows =>
                NeighborContrast(original,crop,out neighbor,verifyRowMargins) ?? GlobalContrast(original,crop),
            _ => LocalContrast(original,crop,foregroundMode==NumericForeground.N2)
        };
        if (contrast == null)
            return new(frame, [new(crop, [], null, null, false, "ambiguous_background")]);

        var originalInk=contrast;
        if(rowTone is int shade)
        {
            var gray=Gray(original,crop);
            var (background,_)=DominantGray(gray);
            // Isolate this row only for recognizing shapes. Always audit the
            // full unfiltered foreground before reporting a complete value.
            originalInk=segmentation>=DigitSegmentation.ChromaGuardFractions
                ? ColorInk(original,crop,gray,background)
                : Array.ConvertAll(gray,v=>(byte)(v==background?0:1));
            contrast=Array.ConvertAll(gray,v=>(byte)(v==shade?Math.Abs(v-background):0));
        }

        bool HasInk(int x, int y) => contrast[y * width + x] != 0;
        var foreground = trace ? Array.ConvertAll(contrast, value => value!=0) : null;
        bool confirmAdvance = segmentation >= DigitSegmentation.GlyphAdvanceFractions;
        NumericObservation ReadPieces(DigitSegmentation method)
        {
            var group = GlyphSegmentation.Find(contrast, crop, method);
            var isolated = group.Select(piece =>
            {
                var box = piece.Ink.Aggregate(Rectangle.Union);
                bool classified = !piece.Slash && IsIsolated(box,crop,neighbor);
                return new GlyphObservation(box,piece.Ink,null,null,classified,
                    piece.Slash?"diagonal_separator":classified?"unclassified":"not_isolated",
                    piece.Row,Slash:piece.Slash);
            }).ToList();
            Predict(isolated,Enumerable.Range(0,isolated.Count).Where(i=>isolated[i].Separated).ToList(),
                (box,x,y)=>contrast[(box.Y-crop.Y+y)*width+box.X-crop.X+x]/255f,clippedInk:true);
            return new(frame,isolated.ToArray(),foreground,ConfirmGlyphAdvance:confirmAdvance);
        }
        if (segmentation is DigitSegmentation.StrokeRows or DigitSegmentation.CutSearch or DigitSegmentation.Fractions)
            return ReadPieces(segmentation);
        var rowInk = new bool[height];
        for (int y = 0; y < height; y++)
        {
            int count = 0;
            for (int x = 0; x < width && count < 2; x++)
                if (HasInk(x, y)) count++;
            rowInk[y] = count >= 2;
        }
#if B8_CONNECTED_STROKE
        // 2026-11-26 Steve Peng：投影會切斷實際相連的一像素筆畫，保留該列但不填補空白。
        ExtendRows(1, height, 1);
        ExtendRows(height - 2, -1, -1);
        void ExtendRows(int first, int end, int stride)
        {
            // 2026-11-26 Steve Peng：實際相連的斜接與端點可保留，空列及未連接像素仍分隔。
            for (int y = first; y != end; y += stride)
            {
                if (rowInk[y] || !rowInk[y - stride]) continue;
                for (int x = 0; x < width; x++)
                {
                    if (!HasInk(x, y)) continue;
                    if (HasInk(x, y - stride) || x > 0 && HasInk(x - 1, y - stride) ||
                        x + 1 < width && HasInk(x + 1, y - stride)) rowInk[y] = true;
                    break;
                }
            }
        }
#endif
        var results = new List<GlyphObservation>();
        var eligible = new List<int>();
        foreach (var (top, bottom) in Runs(rowInk))
        {
            var columnInk = new bool[width];
            for (int y = top; y < bottom; y++)
                for (int x = 0; x < width; x++)
                    columnInk[x] |= HasInk(x, y);
            foreach (var (left, right) in Runs(columnInk))
            {
                var footprint = new List<Rectangle>();
                for (int y = top; y < bottom; y++)
                {
                    int start = -1;
                    for (int x = left; x <= right; x++)
                    {
                        if (x < right && HasInk(x, y))
                        {
                            if (start < 0) start = x;
                        }
                        else if (start >= 0)
                        {
                            footprint.Add(new Rectangle(crop.X + start, crop.Y + y, x - start, 1));
                            start = -1;
                        }
                    }
                }
                var runs = footprint.ToArray();
                foreach (var part in components || segmentation == DigitSegmentation.Components ? SplitIndependentInk(runs):new[] { runs })
                {
                    var box = part.Aggregate(Rectangle.Union);
                    bool separated = IsIsolated(box,crop,neighbor);
                    if (separated) eligible.Add(results.Count);
                    results.Add(new(box, part, null, null, separated,
                        separated ? "unclassified" : "not_isolated", crop.Top+top));
                }
            }
        }
        Predict(results,eligible,(box,x,y) => contrast[(box.Y-crop.Y+y)*width+box.X-crop.X+x]/255f);
        List<string> decisions=explainSeparators?[]:null;
        Action<string> explain=decisions==null?null:decisions.Add;
        List<Rectangle> incomplete=segmentation>=DigitSegmentation.CompleteSeparatorMargin?[]:null;
        bool gapSearch=segmentation>=DigitSegmentation.GapFractions;
        if (gapSearch || segmentation==DigitSegmentation.GuardedFractions)
        {
            bool crossCrop=segmentation>=DigitSegmentation.CrossCropFractions;
            bool contextualSlash=segmentation>=DigitSegmentation.ContextualSlash;
            var split=ReadPieces(gapSearch?DigitSegmentation.StrokeRows:segmentation);
            // Projection can provide complete operands on both sides of a
            // wide blank gap. Prefer it when it preserves disconnected strokes.
            NumericObservation[] sources=crossCrop?
                [new(frame,results.ToArray(),foreground,ConfirmGlyphAdvance:confirmAdvance),split]:[split];
            foreach(var alternative in sources)
            {
                var words=Readouts(alternative).ToArray();
                var separators=gapSearch
                    ? GlyphSegmentation.BetweenValues(contrast,crop,words,explain,
                        stepped:segmentation>=DigitSegmentation.SteppedFractions,
                        closedMargin:segmentation>=DigitSegmentation.EdgeConfirmedFractions,
                        clipped:incomplete==null?null:incomplete.Add,
                        contextualSlash:contextualSlash,
                        roundOperandGap:segmentation>=DigitSegmentation.PixelRoundedFractions, source:original)
                    : alternative.Candidates.Where(g=>g.Slash);
                foreach (var slash in separators)
                {
                    var span=slash.Bounds;
                    var resolved=gapSearch
                        ? alternative with { Candidates=alternative.Candidates.Where(g=>!span.Contains(g.Bounds)).ToArray() }
                        : alternative;
                    bool completeWords=segmentation>=DigitSegmentation.CompleteFractionWords;
                    if (GlyphSegmentation.ReadFraction(resolved,slash,words,out var digits,explain,
                        completeWords,results,crossCrop,contextualSlash)==null)
                        continue;
                    var pieces=digits.Append(slash).ToArray();
                    var bounds=pieces.Select(g=>g.Bounds).Aggregate(Rectangle.Union);
                    if(gapSearch && !GlyphSegmentation.WholeInk(originalInk,crop,bounds,pieces))
                    {
                        explain?.Invoke($"incomplete physical foreground {bounds}");
                        continue;
                    }
                    if(segmentation>=DigitSegmentation.ClosedOperandFractions &&
                        !HasClosedOperandEdges(original,bounds,pieces,
                            Math.Min(digits[0].Bounds.Height,digits[^1].Bounds.Height)))
                    {
                        explain?.Invoke($"unresolved foreground beyond operand edges {bounds}");
                        continue;
                    }
                    var crossing=results.Where(g=>g.Bounds.IntersectsWith(bounds)).ToArray();
                    // Leave the original reading in place if it contains a conflicting
                    // accepted digit. An unfinished alternative never changes projection.
                    if (crossing.Any(g=>g.Candidate.HasValue && !digits.Any(a=>
                        a.Candidate==g.Candidate && a.Bounds.Contains(g.Bounds))))
                    {
                        explain?.Invoke($"conflicting projection digit {bounds}");
                        continue;
                    }
                    results.RemoveAll(g=>g.Bounds.IntersectsWith(bounds));
                    results.AddRange(pieces.OrderBy(g=>g.Bounds.Left)
                        .Select(g=>completeWords?g with { Row=slash.Row }:g));
                }
            }
        }
        return new(frame,results.ToArray(),foreground,decisions?.ToArray(),incomplete?.ToArray(),confirmAdvance,neighbor);
    }

    private static bool IsIsolated(Rectangle box,Rectangle crop,NeighborPalette neighbor=null) =>
        box.Height >= 5 && box.Width >= 2 && box.Width <= 1.65 * box.Height &&
        box.Left > crop.Left && box.Right < crop.Right &&
        (box.Top > crop.Top || box.Top==crop.Top && neighbor?.TopClear==true) &&
        (box.Bottom < crop.Bottom || box.Bottom==crop.Bottom && neighbor?.BottomClear==true);

    private static byte[] GlobalContrast(Bitmap original, Rectangle crop)
    {
        var signal=Gray(original,crop);
        var (background,share)=DominantGray(signal);
        if(share<.31) return null;
        for(int i=0;i<signal.Length;i++)
        {
            int d=Math.Abs(signal[i]-background);
            signal[i]=(byte)(d>=21?d:0);
        }
        return signal;
    }

    // 2026-11-25 Steve Peng：數字本身可能是裁區內最常見的顏色。
    // 用同一畫格外圈查證周圍背景，保留裁區內原坐標及可見筆畫。
    // 這項分支只交給數字辨識，不能作為清底或覆蓋原像素的依據。
    private static byte[] NeighborContrast(Bitmap original, Rectangle crop, out NeighborPalette evidence,
        bool verifyRowMargins)
    {
        evidence=null;
        int margin=Math.Clamp(crop.Height/8,2,4);
        var outer=Rectangle.Inflate(crop,margin,margin);
        if(!new Rectangle(Point.Empty,original.Size).Contains(outer)) return null;
        var bgr=Bgr(original,outer);
        int Rgb(int x,int y)
        {
            int index=(y*outer.Width+x)*3;
            return bgr[index] | (bgr[index+1]<<8) | (bgr[index+2]<<16);
        }
        var interior=new Dictionary<int,int>();
        var surround=new Dictionary<int,int>();
        for(int y=0;y<outer.Height;y++)
        for(int x=0;x<outer.Width;x++)
        {
            bool insideX=x>=margin && x<outer.Width-margin;
            bool insideY=y>=margin && y<outer.Height-margin;
            if(!insideX && !insideY) continue;
            var counts=insideX && insideY?interior:surround;
            int color=Rgb(x,y);
            counts[color]=counts.GetValueOrDefault(color)+1;
        }
        var strokes=interior.OrderByDescending(pair=>pair.Value).Take(2).ToArray();
        int area=crop.Width*crop.Height;
        if(strokes.Length!=2 || strokes[0].Value==strokes[1].Value) return null;
        var stroke=strokes[0];
        double insideShare=(double)stroke.Value/area;
        double outsideShare=(double)surround.GetValueOrDefault(stroke.Key)/(2*margin*(crop.Width+crop.Height));
        if(insideShare<.25 || insideShare<2*outsideShare) return null;
        if(surround.Count(pair=>pair.Key!=stroke.Key && pair.Value>=2)<3) return null;
        var adjacent=surround.MaxBy(pair=>pair.Value);
        static int Luminance(int rgb) =>
            (19595*(rgb>>16)+38470*((rgb>>8)&255)+7471*(rgb&255)+32768)>>16;
        if(Math.Abs(Luminance(stroke.Key)-Luminance(adjacent.Key))<21) return null;
        int supported=interior.Where(pair=>pair.Key!=stroke.Key && surround.ContainsKey(pair.Key))
            .Sum(pair=>pair.Value);
        double support=(double)supported/(area-stroke.Value);
        if(support<.90) return null;

        var mask=new byte[area];
        for(int y=0;y<crop.Height;y++)
        for(int x=0;x<crop.Width;x++)
            if(Rgb(x+margin,y+margin)==stroke.Key) mask[y*crop.Width+x]=255;
        // 2026-11-25 Steve Peng：有同畫格的上下列證據才可辨識碰邊筆畫。
        // 原裁區不加新像素。近似字亮度視為不確定，左右邊界保留原限制。
        bool RowMarginClear(int firstRow)
        {
            int strokeLight=Luminance(stroke.Key);
            for(int y=firstRow;y<firstRow+margin;y++)
            for(int x=margin;x<outer.Width-margin;x++)
                if(Math.Abs(Luminance(Rgb(x,y))-strokeLight)<21) return false;
            return true;
        }
        evidence=new(margin,stroke.Key,adjacent.Key,insideShare,outsideShare,support,
            verifyRowMargins && RowMarginClear(0), verifyRowMargins && RowMarginClear(outer.Height-margin));
        return mask;
    }

    private static byte[] LocalContrast(Bitmap original, Rectangle crop, bool color)
    {
        // Same neighborhood and confidence rule for N1/N2. An ambiguous tile supplies
        // no foreground evidence. This experiment cannot grant paint permission.
        int width=crop.Width,height=crop.Height;
        int tile=Math.Clamp(height/2,12,32);
        var signal=color?Bgr(original,crop):Gray(original,crop);
        var result=new byte[width*height];
        var keys=new int[result.Length];
        for(int i=0;i<keys.Length;i++)
            keys[i]=color?(signal[3*i]>>4)|((signal[3*i+1]>>4)<<4)|((signal[3*i+2]>>4)<<8):signal[i]>>3;
        var histogram=new int[color?4096:32];
        for(int top=0;top<height;top+=tile)
        for(int left=0;left<width;left+=tile)
        {
            int bottom=Math.Min(height,top+tile),right=Math.Min(width,left+tile);
            int y0=Math.Max(0,top-tile/2),y1=Math.Min(height,bottom+tile/2);
            int x0=Math.Max(0,left-tile/2),x1=Math.Min(width,right+tile/2);
            Array.Clear(histogram);
            int best=0;
            for(int y=y0;y<y1;y++)
            for(int x=x0;x<x1;x++)
            {
                int key=keys[y*width+x];
                if(++histogram[key]>histogram[best]) best=key;
            }
            int support=histogram[best];
            if(support<.31*(y1-y0)*(x1-x0)) continue;
            int sb=0,sg=0,sr=0;
            for(int y=y0;y<y1;y++)
            for(int x=x0;x<x1;x++)
            {
                int i=y*width+x;
                if(keys[i]!=best) continue;
                if(color)
                {
                    sb+=signal[3*i];
                    sg+=signal[3*i+1];
                    sr+=signal[3*i+2];
                }
                else sb+=signal[i];
            }
            int b=sb/support,g=sg/support,r=sr/support;
            int threshold=support*2>=(y1-y0)*(x1-x0)?14:21;
            for(int y=top;y<bottom;y++)
            for(int x=left;x<right;x++)
            {
                int i=y*width+x;
                int delta=color?Math.Max(Math.Abs(signal[3*i]-b),
                    Math.Max(Math.Abs(signal[3*i+1]-g),Math.Abs(signal[3*i+2]-r))):Math.Abs(signal[i]-b);
                if(delta>=threshold) result[i]=(byte)delta;
            }
        }
        return result;
    }

    private static byte[] Bgr(Bitmap original, Rectangle crop)
    {
        var result=new byte[checked(crop.Width*crop.Height*3)];
        using var part=original.Clone(crop,PixelFormat.Format24bppRgb);
        var bits=part.LockBits(new Rectangle(Point.Empty,part.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            for(int y=0;y<crop.Height;y++)
                Marshal.Copy(bits.Scan0+y*bits.Stride,result,y*crop.Width*3,crop.Width*3);
        }
        finally { part.UnlockBits(bits); }
        return result;
    }

    private static byte[] ColorInk(Bitmap original, Rectangle crop, byte[] gray, int background)
    {
        // The gray tone selects the row for recognition. Keep chroma-only
        // foreground in the same source crop when auditing its full footprint.
        var bgr = Bgr(original,crop);
        int ColorAt(int index)
        {
            int offset = index*3;
            return bgr[offset] | (bgr[offset+1]<<8) | (bgr[offset+2]<<16);
        }
        var counts = new Dictionary<int,int>();
        int modalColor = 0, modalCount = 0;
        for(int index=0; index<gray.Length; index++)
        {
            if(gray[index]!=background) continue;
            int color = ColorAt(index);
            int count = counts.GetValueOrDefault(color)+1;
            counts[color] = count;
            if(count<=modalCount) continue;
            modalColor = color;
            modalCount = count;
        }
        var ink = new byte[gray.Length];
        for(int index=0; index<ink.Length; index++)
            ink[index]=(byte)(ColorAt(index)==modalColor?0:1);
        return ink;
    }

    private static bool HasClosedOperandEdges(Bitmap original,Rectangle bounds,GlyphObservation[] pieces,int glyphHeight)
    {
        // Use the same half-height spacing considered by ExtendFractionWord.
        // The original capture can contain neighboring ink outside an OCR crop.
        var band=Rectangle.Inflate(bounds,(glyphHeight+1)/2+1,0);
        if(!new Rectangle(Point.Empty,original.Size).Contains(band)) return false;
        var gray=Gray(original,band);
        var (background,share)=DominantGray(gray);
        return share>=.31 &&
            GlyphSegmentation.WholeInk(ColorInk(original,band,gray,background),band,band,pieces);
    }

    // An x projection can join nearby shapes that do not touch. Keep the
    // original projection when independent glyphs are not supported.
    private static Rectangle[][] SplitIndependentInk(Rectangle[] ink)
    {
        var broad=ink.Aggregate(Rectangle.Union);
        if(ink.Length<2 || broad.Width<broad.Height) return [ink];
        var parent=Enumerable.Range(0,ink.Length).ToArray();
        int Root(int i)
        {
            while(parent[i]!=i) { parent[i]=parent[parent[i]]; i=parent[i]; }
            return i;
        }
        for(int i=1;i<ink.Length;i++)
            for(int prior=i-1;prior>=0&&ink[i].Y-ink[prior].Y<=1;prior--)
                if(ink[i].Y!=ink[prior].Y&&ink[i].Left<=ink[prior].Right&&ink[prior].Left<=ink[i].Right)
                    parent[Root(prior)]=Root(i);
        var covers=ink.Select((r,i)=>(Run:r,Root:Root(i))).GroupBy(p=>p.Root)
            .Select(g=>g.Select(p=>p.Run).ToArray())
            .Select(runs=>(Runs:runs,Box:runs.Aggregate(Rectangle.Union)))
            .Where(p=>p.Box.Height>=Math.Max(5,broad.Height*.47) && p.Box.Width>=2 &&
                p.Box.Width<=1.65*p.Box.Height).OrderBy(p=>p.Box.Left).ToArray();
        if(covers.Length<2 || covers.Sum(p=>p.Runs.Sum(r=>r.Width))<ink.Sum(r=>r.Width)*.85) return [ink];
        return covers.Select(p=>p.Runs).ToArray();
    }

    internal GlyphObservation OracleCrop(Bitmap source, Rectangle context, Rectangle bounds, Point[] verifiedInk)
    {
        if(!context.Contains(bounds) || verifiedInk.Length==0 || verifiedInk.Any(p=>!bounds.Contains(p)))
            throw new ArgumentException("Oracle crop must be independently labelled inside its source ROI.");
        var (background,_) = DominantGray(Gray(source,context));
        var values=Gray(source,bounds);
        var support=new bool[values.Length];
        foreach(var p in verifiedInk) support[(p.Y-bounds.Y)*bounds.Width+p.X-bounds.X]=true;
        var results=new List<GlyphObservation> { new(bounds,[],null,null,true,"oracle") };
        Predict(results,[0],(_,x,y) =>
        {
            int i=y*bounds.Width+x;
            return support[i] ? Math.Abs(values[i]-background)/255f : 0f;
        });
        return results[0];
    }

    private void Predict(List<GlyphObservation> results, List<int> eligible, Func<Rectangle,int,int,float> alphaAt,
        bool clippedInk=false, bool pointSample=false)
    {
        // Bound each inference tensor. Every ROI retains unclassified source evidence.
        foreach (var batch in eligible.Chunk(256))
        {
            var input = new DenseTensor<float>(new[] { batch.Length, 1, Side, Side });
            for (int i = 0; i < batch.Length; i++)
            {
                var glyph = results[batch[i]];
                var box = glyph.Bounds;
                bool[] mask = null;
                if (clippedInk)
                {
                    mask = new bool[checked(box.Width*box.Height)];
                    foreach (var run in glyph.InkRuns)
                        Array.Fill(mask,true,(run.Y-box.Y)*box.Width+run.X-box.X,run.Width);
                }
                float Signal(int x,int y) => mask == null || mask[y*box.Width+x] ? alphaAt(box,x,y) : 0;
                double scale = (Side - 4.0) / Math.Max(box.Width, box.Height);
                int w = Math.Max(1, (int)Math.Round(box.Width * scale));
                int h = Math.Max(1, (int)Math.Round(box.Height * scale));
                int ox = (Side - w) / 2, oy = (Side - h) / 2;
                float peak=0;
                if(scaleContrast)
                    for(int y=0;y<box.Height;y++)
                    for(int x=0;x<box.Width;x++)
                        peak=Math.Max(peak,Signal(x,y));
                float amplitude=peak>0?1/peak:1;
                float Alpha(int x,int y) => amplitude*Signal(x,y);
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    double sx = Math.Clamp((x + .5) * box.Width / w - .5, 0, box.Width - 1);
                    double sy = Math.Clamp((y + .5) * box.Height / h - .5, 0, box.Height - 1);
                    if (pointSample)
                    {
                        input[i, 0, oy + y, ox + x] = Alpha((int)Math.Floor(sx + .5), (int)Math.Floor(sy + .5));
                        continue;
                    }
                    int x0 = (int)sx, y0 = (int)sy;
                    int x1 = Math.Min(box.Width - 1, x0 + 1), y1 = Math.Min(box.Height - 1, y0 + 1);
                    double dx = sx - x0, dy = sy - y0;
                    input[i, 0, oy + y, ox + x] = (float)((1 - dy) * ((1 - dx) * Alpha(x0, y0) + dx * Alpha(x1, y0)) +
                        dy * ((1 - dx) * Alpha(x0, y1) + dx * Alpha(x1, y1)));
                }
            }
            using var output = inference.Run([NamedOnnxValue.CreateFromTensor("glyph", input)]);
            var logits = output.Single().AsTensor<float>();
            if (!logits.Dimensions.SequenceEqual(new[] { batch.Length, 11 }))
                throw new InvalidOperationException("Unexpected digit model output.");
            for (int i = 0; i < batch.Length; i++)
            {
                var order = Enumerable.Range(0, 11).OrderByDescending(c => logits[i, c]).ToArray();
                int best = order[0];
                double top = logits[i, best];
                double sum = order.Sum(c => Math.Exp(logits[i, c] - top));
                float confidence = (float)(1 / sum);
                float runner = (float)(Math.Exp(logits[i, order[1]] - top) / sum);
                var old = results[batch[i]];
                bool plausible = best < 10 && confidence >= .90f && confidence - runner >= .25f;
                bool missingPocket = plausible && best is (6 or 8) && old.InkRuns.Length > 0 &&
                    !HasClosedPocket(old);
                plausible &= !missingPocket;
                results[batch[i]] = old with { Candidate = plausible ? (char)('0' + best) : null,
                    Confidence = confidence, Reason = missingPocket ? "missing_closed_pocket" :
                    plausible ? "digit_proposal" : "unknown_or_non_digit",
                    RawClass=best };
            }
        }
        if (pointSample) return;

        // 2026-11-29 Steve Peng：極小原字經插值後可能失去點陣筆畫。原讀法已確認的結果繼續保留。
        // 只複核同一當幀的小字區，兩種輸入須判為同一數字，並維持 .97 門檻與原筆畫檢查。
        var rechecks = eligible.Where(index => results[index] is
            { Candidate: not null, Confidence: >= .90f and < .97f, Bounds: { Width: <= 12, Height: <= 12 } }).ToArray();
        if (rechecks.Length == 0) return;
        var alternatives = rechecks.Select(index => results[index]).ToList();
        Predict(alternatives, Enumerable.Range(0, alternatives.Count).ToList(), alphaAt, clippedInk, pointSample:true);
        for (int i = 0; i < rechecks.Length; i++)
            if (alternatives[i].Candidate == results[rechecks[i]].Candidate && alternatives[i].Confidence >= .97f)
                results[rechecks[i]] = alternatives[i];
    }


    // 2026-11-26 Steve Peng：B8 會把左側開口的 3 判成 8。只在當幀
    // 筆畫至少留下一個封閉內部空間時接受 8，保留原遮罩及未確認候選。
    private static bool HasClosedPocket(GlyphObservation glyph)
    {
        var box = glyph.Bounds;
        int width = box.Width + 2, height = box.Height + 2;
        var blocked = new bool[checked(width * height)];
        foreach (var run in glyph.InkRuns)
            Array.Fill(blocked, true, (run.Y - box.Y + 1) * width + run.X - box.X + 1, run.Width);
        var pending = new Queue<int>();
        Visit(0);
        while (pending.TryDequeue(out int i))
        {
            int x = i % width;
            if (x > 0) Visit(i - 1);
            if (x + 1 < width) Visit(i + 1);
            if (i >= width) Visit(i - width);
            if (i < blocked.Length - width) Visit(i + width);
        }
        // 4-connectivity keeps pixel-art diagonal outlines closed.
        return Array.IndexOf(blocked, false) >= 0;

        void Visit(int i)
        {
            if (blocked[i]) return;
            blocked[i] = true;
            pending.Enqueue(i);
        }
    }

    internal static IEnumerable<NumberReadout> Readouts(NumericObservation observation)
    {
        var current=new List<GlyphObservation>();
        var candidates=observation.Candidates;
        for(int i=0;i<candidates.Length;i++)
        {
            var glyph=candidates[i];
            if(current.Count>0)
            {
                var previous=current[^1];
                int distance=glyph.Bounds.Left-previous.Bounds.Right;
                bool wideGap=distance>Math.Max(1,Math.Round(Math.Min(previous.Bounds.Height,glyph.Bounds.Height)*.30));
                if(glyph.Candidate==null || glyph.Row!=previous.Row || distance<0 ||
                    wideGap && (!observation.ConfirmGlyphAdvance ||
                        !ConsistentAdvance(candidates,i-2) && !ConsistentAdvance(candidates,i-1) &&
                        !ConsistentInlinePair(candidates,i)))
                {
                    yield return Group(current);
                    current.Clear();
                }
            }
            if(glyph.Candidate.HasValue) current.Add(glyph);
        }
        if(current.Count>0) yield return Group(current);

        static NumberReadout Group(List<GlyphObservation> glyphs) =>
            new(new string(glyphs.Select(g=>g.Candidate.Value).ToArray()),
                glyphs.Select(g=>g.Bounds).Aggregate(Rectangle.Union),glyphs.ToArray());
    }

    // Use a repeated advance measured from three neighboring accepted glyphs.
    // The normal ink gap stays in force for isolated pairs and interrupted rows.
    private static bool ConsistentAdvance(GlyphObservation[] glyphs,int start)
    {
        if(start<0 || start+2>=glyphs.Length) return false;
        var a=glyphs[start];
        var b=glyphs[start+1];
        var c=glyphs[start+2];
        if(a.Candidate==null || b.Candidate==null || c.Candidate==null ||
           a.Row!=b.Row || a.Row!=c.Row) return false;
        var left=a.Bounds;
        var middle=b.Bounds;
        var right=c.Bounds;
        int h=Math.Min(left.Height,Math.Min(middle.Height,right.Height));
        if(h<8 || left.Right>middle.Left || middle.Right>right.Left ||
            Math.Max(left.Width,Math.Max(middle.Width,right.Width))<.90*h ||
            Math.Min(left.Width,Math.Min(middle.Width,right.Width))>.75*h)
            return false;
        double dy=Math.Max(1,.12*h);
        if(Math.Max(left.Top,Math.Max(middle.Top,right.Top))-Math.Min(left.Top,Math.Min(middle.Top,right.Top))>dy ||
           Math.Max(left.Bottom,Math.Max(middle.Bottom,right.Bottom))-Math.Min(left.Bottom,Math.Min(middle.Bottom,right.Bottom))>dy)
            return false;
        static double Center(Rectangle r)=>(r.Left+r.Right)*.5;
        double first=Center(middle)-Center(left);
        double second=Center(right)-Center(middle);
        return Math.Min(first,second)>=.8*h && Math.Max(first,second)<=1.65*h &&
            Math.Abs(first-second)<=.20*h;
    }

    // 2026-11-29 Steve Peng：行內窄數字的墨跡間距可能過大。兩側各有當幀非數字
    // 字形且能證明同一字距時，才重組恰好兩個已認讀的數字。獨立相鄰欄位不套用。
    private static bool ConsistentInlinePair(GlyphObservation[] glyphs, int right)
    {
        if (right < 2 || right + 1 >= glyphs.Length) return false;
        var first = glyphs[right - 1];
        var second = glyphs[right];
        var left = glyphs[right - 2];
        var next = glyphs[right + 1];
        if (first is not { Candidate: not null, Separated: true } ||
            second is not { Candidate: not null, Separated: true } ||
            left is not { RawClass: 10, Confidence: >= .80f, Separated: true } ||
            next is not { RawClass: 10, Confidence: >= .80f, Separated: true } ||
            left.Row != first.Row || next.Row != first.Row) return false;
        var a = first.Bounds;
        var b = second.Bounds;
        var p = left.Bounds;
        var n = next.Bounds;
        int height = Math.Min(a.Height,b.Height);
        if (height < 8 || Math.Min(a.Width,b.Width) > height * .55 ||
            Math.Max(a.Width,b.Width) < height * .70 ||
            Math.Min(p.Height,n.Height) < height * .80 ||
            Math.Abs(a.Top-b.Top) > height * .12 ||
            Math.Max(p.Bottom,Math.Max(b.Bottom,n.Bottom))-Math.Min(p.Bottom,Math.Min(a.Bottom,n.Bottom)) > height * .12 ||
            p.Right >= a.Left || a.Right >= b.Left || b.Right >= n.Left) return false;
        static double Center(Rectangle r) => (r.Left+r.Right) * .5;
        double pitch = Center(b)-Center(a);
        return pitch >= .85*height && pitch <= 1.40*height &&
            Math.Abs(Center(a)-Center(p)-pitch) <= .17*height &&
            Math.Abs(Center(n)-Center(b)-pitch) <= .17*height;
    }

    internal static byte[] Gray(Bitmap original, Rectangle crop)
    {
        var result=new byte[checked(crop.Width*crop.Height)];
        using var part=original.Clone(crop,PixelFormat.Format24bppRgb);
        var bits=part.LockBits(new Rectangle(Point.Empty,part.Size),ImageLockMode.ReadOnly,PixelFormat.Format24bppRgb);
        try
        {
            var row=new byte[crop.Width*3];
            for(int y=0;y<crop.Height;y++)
            {
                Marshal.Copy(bits.Scan0+y*bits.Stride,row,0,row.Length);
                for(int x=0;x<crop.Width;x++)
                {
                    int p=x*3;
                    result[y*crop.Width+x]=(byte)((19595*row[p+2]+38470*row[p+1]+7471*row[p]+32768)>>16);
                }
            }
        }
        finally { part.UnlockBits(bits); }
        return result;
    }

    internal static (int Value,double Share) DominantGray(byte[] signal)
    {
        var history=new int[256];
        foreach(byte x in signal)history[x]++;
        int most=history.Max();
        return (Array.IndexOf(history,most),(double)most/signal.Length);
    }

    private static IEnumerable<(int Start, int End)> Runs(bool[] flags)
    {
        int start = -1;
        for (int i = 0; i <= flags.Length; i++)
        {
            if (i < flags.Length && flags[i])
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                yield return (start, i);
                start = -1;
            }
        }
    }

    public void Dispose() => inference.Dispose();
}

