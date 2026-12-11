using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator.NumericPrototype;

internal static class GlyphSegmentation
{
    internal sealed record Piece(Rectangle[] Ink, int Row, bool Slash);

    // Work on the same N0 foreground. The rectangle is only the view into the
    // capture. A cut is represented by original runs, never by painted pixels.
    internal static Piece[] Find(byte[] foreground, Rectangle crop, DigitSegmentation method)
    {
        var all = new List<Rectangle>();
        for (int y=0; y<crop.Height; y++)
        {
            int start=-1;
            for (int x=0; x<=crop.Width; x++)
            {
                if (x<crop.Width && foreground[y*crop.Width+x]!=0)
                {
                    if (start<0) start=x;
                }
                else if (start>=0)
                {
                    all.Add(new(crop.Left+start,crop.Top+y,x-start,1));
                    start=-1;
                }
            }
        }

        bool searchCuts = method >= DigitSegmentation.CutSearch;
        Rectangle[][] separators=[];
        if (searchCuts)
        {
            // Candidate diagonal tracks compete only on visible narrow runs.
            // A broad nearby character is not allowed to supply a missing
            // stroke to the track. This also permits diagonal pixel-font steps.
            var thin=all.Where(r=>r.Width<=Math.Clamp(crop.Height/8,3,10)).ToArray();
            separators=Connected(thin,true).Where(stroke=>IsSlash(stroke)).ToArray();
        }
        bool guarded=method==DigitSegmentation.GuardedFractions;
        if(guarded && separators.Length==0) return [];
        var reserved=separators.SelectMany(x=>x).ToHashSet();
        var shapes=Connected(all.Where(r=>!reserved.Contains(r)).ToArray(),searchCuts && !guarded)
            .Select(ink=>(ink,box:ink.Aggregate(Rectangle.Union),slash:false))
            .Concat(separators.Select(ink=>(ink,box:ink.Aggregate(Rectangle.Union),slash:true)))
            .OrderByDescending(x=>x.box.Height).ThenBy(x=>x.box.Y).ThenBy(x=>x.box.X);
        var rows=new List<(Rectangle anchor,List<Piece> items)>();
        foreach (var shape in shapes)
        {
            var box=shape.box;
            int row=rows.FindIndex(r=>Aligned(box,r.anchor));
            if(row<0)
            {
                row=rows.Count;
                rows.Add((box,[]));
            }
            rows[row].items.Add(new(shape.ink,row,shape.slash));
        }
        return rows.OrderBy(r=>r.anchor.Top)
            .SelectMany(r=>r.items.OrderBy(piece=>piece.Ink.Min(run=>run.Left))).ToArray();
    }

    internal static bool Aligned(Rectangle a, Rectangle b)
    {
        int h=Math.Max(a.Height,b.Height);
        return Math.Min(a.Bottom,b.Bottom)-Math.Max(a.Top,b.Top)>=.72*Math.Min(a.Height,b.Height) &&
            Math.Abs((a.Top+a.Height*.5)-(b.Top+b.Height*.5))<=Math.Max(1,h*.27);
    }

    private static bool IsSlash(Rectangle[] stroke,bool stepped=false,int? operandHeight=null,int minimumRows=6)
    {
        var area=stroke.Aggregate(Rectangle.Union);
        int h=area.Height;
        if (h<minimumRows || stroke.Length!=h || area.Width<.54*h || area.Width>1.94*h ||
            stroke.Any(r=>r.Width>Math.Max(2,.36*(operandHeight ?? h))) &&
                !(stepped && operandHeight.HasValue && ExactPixelStaircase(stroke,Math.Max(2,.36*operandHeight.Value))))
            return false;
        double Centre(Rectangle r)=>r.Left+r.Width*.5;
        double first=Centre(stroke[0]),last=Centre(stroke[^1]);
        if (first-last<.42*h)
            return false;
        bool straight=true;
        for (int row=0;row<h;row++)
        {
            double expected=first+(last-first)*row/(h-1);
            if (stroke[row].Y!=area.Top+row ||
                (row>0 && Centre(stroke[row])-Centre(stroke[row-1])>1))
                return false;
            if(Math.Abs(Centre(stroke[row])-expected)>Math.Max(1.25,h*.08))
                straight=false;
        }
        if(straight || !stepped) return straight;
        // Nearest-neighbor enlargement duplicates each horizontal stroke.
        // Test its physical middle rather than fitting the first and last
        // duplicated row. Separate components cannot form a separator.
        var steps=new List<(double X,double Y)>();
        for(int start=0;start<h;)
        {
            var line=stroke[start];
            int end=start+1;
            while(end<h && line.X==stroke[end].X && line.Width==stroke[end].Width) end++;
            if(end-start>Math.Max(2,h/3) || end<h && line.Left>stroke[end].Right+1)
                return false;
            steps.Add((Centre(line),(start+end-1)*.5));
            start=end;
        }
        return steps.Count>=3 && steps.All(step=>Math.Abs(step.X-
            (first+(last-first)*(step.Y-steps[0].Y)/(steps[^1].Y-steps[0].Y)))<=Math.Max(1.25,h*.08));
    }


    // 2026-11-26 Steve Peng：斜線放大後，轉角的一列會比原線多一個像素格。
    // 只在已有兩側數字時接受規則的等距階梯。原始筆畫和座標全部保留。
    private static bool ExactPixelStaircase(Rectangle[] stroke,double limit)
    {
        bool SameRun(Rectangle a,Rectangle b)=>a.Left==b.Left && a.Width==b.Width;
        int unit=1;
        while(unit<stroke.Length && SameRun(stroke[0],stroke[unit])) unit++;
        if(unit<2 || stroke.Length%unit!=0 || stroke.Length/unit<6 ||
            stroke[0].Width>limit || stroke[^1].Width>limit) return false;
        for(int i=0;i<stroke.Length;i+=unit)
        {
            var r=stroke[i];
            if(r.Width%unit!=0 || r.Width>limit+unit) return false;
            for(int j=1;j<unit;j++)
                if(!SameRun(r,stroke[i+j])) return false;
            if(i==0) continue;
            int shift=stroke[i-unit].Left-r.Left;
            if(shift!=unit && (shift!=0 || i+unit!=stroke.Length)) return false;
        }
        return true;
    }

    private static Rectangle[][] Connected(Rectangle[] ink, bool diagonal)
    {
        var parent=Enumerable.Range(0,ink.Length).ToArray();
        int Root(int i)
        {
            while(parent[i]!=i) { parent[i]=parent[parent[i]]; i=parent[i]; }
            return i;
        }
        int slack=diagonal?1:0;
        for(int i=1;i<ink.Length;i++)
        {
            var run=ink[i];
            for(int prior=i-1;prior>=0 && run.Y-ink[prior].Y<=1;prior--)
            {
                var other=ink[prior];
                if(run.Y!=other.Y && run.Left<other.Right+slack && other.Left<run.Right+slack)
                    parent[Root(i)]=Root(prior);
            }
        }
        return ink.Select((r,i)=>(r,root:Root(i))).GroupBy(x=>x.root).Select(g=>g.Select(x=>x.r).ToArray()).ToArray();
    }

    // Use the original ink between two already recognized values. This keeps
    // a diagonal stroke from being joined to a digit or to the adjacent row.
    internal static IEnumerable<GlyphObservation> BetweenValues(byte[] signal,Rectangle crop,NumberReadout[] words,
        Action<string> explain=null,bool stepped=false,bool closedMargin=false,Action<Rectangle> clipped=null,
        bool contextualSlash=false,bool roundOperandGap=false,Bitmap source=null)
    {
        byte At(int x,int y)=>signal[(y-crop.Top)*crop.Width+x-crop.Left];
        for(int i=1;i<words.Length;i++)
        {
            var left=words[i-1];
            var right=words[i];
            int row=left.Glyphs[0].Row;
            if(row!=right.Glyphs[0].Row || !Aligned(left.Bounds,right.Bounds)) continue;
            int h=Math.Min(left.Bounds.Height,right.Bounds.Height);
            int gap=right.Bounds.Left-left.Bounds.Right;
            bool wide=!CanSpanSeparator(gap,h,roundOperandGap);
            if(wide && (source==null || !closedMargin || h<5 || gap<h || gap>5*h))
            {
                explain?.Invoke($"pair {left.Value} {left.Bounds} and {right.Value} {right.Bounds}: unsupported gap {gap}");
                continue;
            }
            var ink=left.Glyphs[^1].InkRuns.Concat(right.Glyphs[0].InkRuns)
                .SelectMany(run=>Enumerable.Range(run.Left,run.Width).Select(x=>At(x,run.Y))).ToArray();
            // ponytail: exact palette support. Leave blended or multicolour
            // separators untyped until they have independent evidence.
            var shade=ink.GroupBy(x=>x).MaxBy(g=>g.Count());
            byte? separatorShade=shade.Key!=0 && shade.Count()>=.90*ink.Length ? shade.Key : null;
            int top=Math.Max(crop.Top+1,Math.Min(left.Bounds.Top,right.Bounds.Top)-h/4);
            int bottom=Math.Min(crop.Bottom-1,Math.Max(left.Bounds.Bottom,right.Bounds.Bottom)+h/4);
#if B8_OPERAND_TONE
            // 2026-11-25 Steve Peng：兩個已辨識字形若各有相同的兩種前景強度，
            // 間隙只准包含兩者共同的主要強度。另一強度及其他筆畫留給原拒收規則。
            if(separatorShade==null && contextualSlash)
            {
                var a=GlyphTones(left.Glyphs[^1]);
                var b=GlyphTones(right.Glyphs[0]);
                if(a.Length==2 && b.Length==2 && a[0].Key!=0 && a[1].Key!=0 &&
                   a[0].Key==b[0].Key && a[1].Key==b[1].Key &&
                   a[0].Count()>a[1].Count() && b[0].Count()>b[1].Count())
                {
                    var tones=Enumerable.Range(top,bottom-top).SelectMany(y=>
                        Enumerable.Range(left.Bounds.Right,gap).Select(x=>At(x,y)))
                        .Where(x=>x!=0).Distinct().Take(2).ToArray();
                    if(tones.Length==1 && tones[0]==a[0].Key)
                        separatorShade=tones[0];
                }
                IGrouping<byte,byte>[] GlyphTones(GlyphObservation glyph) =>
                    glyph.InkRuns.SelectMany(run=>Enumerable.Range(run.Left,run.Width).Select(x=>At(x,run.Y)))
                        .GroupBy(x=>x).OrderByDescending(tone=>tone.Count()).Take(3).ToArray();
            }
#endif
            if(separatorShade is not byte inkValue)
            {
                explain?.Invoke($"pair {left.Value} {left.Bounds} and {right.Value} {right.Bounds}: mixed foreground");
                continue;
            }
            var runs=new List<Rectangle>();
            bool split=false;
            for(int y=top;y<bottom;y++)
            {
                int start=left.Bounds.Right,end=right.Bounds.Left;
                while(start<end && At(start,y)!=inkValue) start++;
                if(start==end) continue;
                while(end>start && At(end-1,y)!=inkValue) end--;
                split|=Enumerable.Range(start,end-start).Any(x=>At(x,y)!=inkValue);
                runs.Add(new(start,y,end-start,1));
            }
            // A short pixel-art slash may use the same thick stroke as
            // its operands. Permit that thickness only between two aligned
            // current-frame words, with a centered, complete diagonal.
            bool useOperandHeight=contextualSlash && runs.Count>=.60*h &&
                Math.Abs((runs[0].Y+runs[^1].Bottom)*.5-(left.Bounds.Top+left.Bounds.Height*.5))<=.15*h;
            int minimumRows=6;
#if B8_SHORT_DIAGONAL
            // 只有兩側已辨識，且筆畫居中並達較短一側字高六成時才可低於六列。
            if(useOperandHeight) minimumRows=5;
#endif
            if(split || runs.Count==0 || !IsSlash(runs.ToArray(),stepped,useOperandHeight?h:null,minimumRows))
            {
                explain?.Invoke($"pair {left.Value} {left.Bounds} and {right.Value} {right.Bounds}: discontinuous diagonal {runs.Count}");
                continue;
            }
            var bounds=runs.Aggregate(Rectangle.Union);
            bool FilledEdge(int y)=>Enumerable.Range(left.Bounds.Right,gap).Any(x=>At(x,y)!=0);
            bool openTop=bounds.Top==crop.Top+1 && (!closedMargin || FilledEdge(crop.Top));
            bool openBottom=bounds.Bottom==crop.Bottom-1 && (!closedMargin || FilledEdge(crop.Bottom-1));
            if(openTop || openBottom)
            {
                // Re-read only the digits and their physically clipped separator,
                // including the margin on the original capture. Accepting the old
                // line's cut-off pixels would leave part of the separator unknown.
                var rowBounds=Rectangle.Union(left.Bounds,right.Bounds);
                clipped?.Invoke(Rectangle.Inflate(rowBounds,2,Math.Max(4,h/3)));
                explain?.Invoke($"pair {left.Value} {left.Bounds} and {right.Value} {right.Bounds}: separator touches crop edge {bounds}");
                continue;
            }
            if(wide && !HasRepeatedFractionLane(source,left.Bounds,right.Bounds,runs.ToArray()))
            {
                explain?.Invoke($"separator {bounds}: wide gap without repeated lane");
                continue;
            }
            yield return new(bounds,runs.ToArray(),null,null,false,"diagonal_separator",row,Slash:true,
                LaneRightOperand:wide?right.Bounds:null);
        }
    }


    // 2026-11-26 Steve Peng：只在當幀的相鄰兩列重現同一斜線、兩側原字
    // 及空白間隔時認可寬欄。既有近距離與完整筆畫核對繼續執行。
    private static bool HasRepeatedFractionLane(Bitmap source, Rectangle left, Rectangle right,
        Rectangle[] runs)
    {
        var slash = runs.Aggregate(Rectangle.Union);
        var row = Rectangle.Union(left, right);
        if (slash.Left - left.Right > Math.Max(2, row.Height / 3) ||
            right.Left <= slash.Right || right.Left - slash.Right > 4 * row.Height)
            return false;
        var gap = Rectangle.FromLTRB(left.Right,row.Top-1,right.Left,row.Bottom+1);
        var sourceRect = new Rectangle(Point.Empty,source.Size);
        if (!sourceRect.Contains(gap) || !gap.Contains(slash)) return false;
        int background = source.GetPixel(slash.Right,slash.Top).ToArgb();
        int ink = source.GetPixel(runs[0].Left,runs[0].Y).ToArgb();
        if (ink == background) return false;
        bool SameLane(int dy)
        {
            var stripe = gap;
            stripe.Offset(0,dy);
            if (!sourceRect.Contains(stripe)) return false;
            for (int y = gap.Top; y < gap.Bottom; y++)
            {
                var stroke = y >= slash.Top && y < slash.Bottom ? runs[y - slash.Top] : Rectangle.Empty;
                for (int x = gap.Left; x < gap.Right; x++)
                {
                    int expected = stroke.Width != 0 && stroke.Left <= x && x < stroke.Right ? ink : background;
                    if (source.GetPixel(x,y+dy).ToArgb() != expected) return false;
                }
            }
            return HasOperand(left,dy) && HasOperand(right,dy);
        }
        bool HasOperand(Rectangle box,int dy)
        {
            for (int y = box.Top; y < box.Bottom; y++)
                for (int x = box.Left; x < box.Right; x++)
                    if (source.GetPixel(x,y+dy).ToArgb() == ink) return true;
            return false;
        }
        if (!SameLane(0)) return false;
        for (int pitch = row.Height+1; pitch <= 2*row.Height; pitch++)
        {
            bool previous = SameLane(-pitch), next = SameLane(pitch);
            if (previous && next || previous && SameLane(-2*pitch) || next && SameLane(2*pitch))
                return true;
        }
        return false;
    }

    internal static bool WholeInk(byte[] signal,Rectangle crop,Rectangle bounds,GlyphObservation[] pieces)
    {
        int expected=pieces.SelectMany(p=>p.InkRuns)
            .Sum(run=>run.Width);
        int actual=0;
        for(int y=bounds.Top;y<bounds.Bottom;y++)
            for(int x=bounds.Left;x<bounds.Right;x++)
                if(signal[(y-crop.Top)*crop.Width+x-crop.Left]!=0) actual++;
        return expected==actual;
    }

    internal static string ReadFraction(NumericObservation observation, GlyphObservation slash,
        NumberReadout[] numbers, out GlyphObservation[] digits,Action<string> explain=null,
        bool completeWords=false,IEnumerable<GlyphObservation> projection=null,bool panelSpacing=false,
        bool contextualSlash=false)
    {
        digits=[];
        if(!slash.Slash) return null;
        var spot=slash.Bounds;
        double limit=panelSpacing?1.56:1.40;
        if(contextualSlash) limit=1/.60;
        bool Near(NumberReadout word,int gap,bool provenLane=false) =>
            gap>=0 && (provenLane || gap<=Math.Max(2,panelSpacing?2.0*word.Bounds.Height:spot.Height*.42)) &&
            Aligned(spot,word.Bounds) && word.Glyphs[0].Row==slash.Row &&
            word.Bounds.Height>=spot.Height*.63 && word.Bounds.Height<=spot.Height*limit;
        var left=numbers.Where(w=>Near(w,spot.Left-w.Bounds.Right)).ToArray();
        var right=numbers.Where(w=>Near(w,w.Bounds.Left-spot.Right,w.Bounds==slash.LaneRightOperand)).ToArray();
        bool split = left.Length == 2 && right.Length == 2 && completeWords && contextualSlash &&
            HasAlignedFractionAdvance(left, spot, right);
        if ((left.Length != 1 || right.Length != 1) && !split)
        {
            explain?.Invoke($"separator {spot}: adjacent number word counts {left.Length}/{right.Length}");
            return null;
        }
        var leftDigits = left.SelectMany(word => word.Glyphs).OrderBy(glyph => glyph.Bounds.Left).ToList();
        var rightDigits = right.SelectMany(word => word.Glyphs).OrderBy(glyph => glyph.Bounds.Left).ToList();
        if(completeWords)
        {
            var candidates=observation.Candidates.Concat(projection ?? []).ToArray();
            if(!ExtendFractionWord(leftDigits,candidates,before:true) ||
               !ExtendFractionWord(rightDigits,candidates,before:false))
            {
                explain?.Invoke($"separator {spot}: adjacent unresolved foreground");
                return null;
            }
        }
        var used=leftDigits.Concat(rightDigits).ToArray();
        var bounds=used.Select(g=>g.Bounds).Append(spot).Aggregate(Rectangle.Union);
        if(observation.Candidates.Any(g=>g!=slash && g.Bounds.IntersectsWith(bounds) &&
            !used.Contains(g) && !(completeWords && used.Any(d=>ContainsInk(d,g)))))
        {
            explain?.Invoke($"separator {spot}: competing foreground candidate {bounds}");
            return null;
        }
        digits=used;
        return new string(leftDigits.Select(g=>g.Candidate.Value).ToArray())+"/"+
            new string(rightDigits.Select(g=>g.Candidate.Value).ToArray());
    }

    // 2026-11-26 Steve Peng：字距拆成兩組時，只在斜線與兩側筆畫有共同字距時接回。
    // 外層仍須核對原像素、完整邊界，並拒收重疊或有競爭筆畫的候選。
    private static bool HasAlignedFractionAdvance(NumberReadout[] left, Rectangle slash, NumberReadout[] right)
    {
        var digits = left.Concat(right).ToArray();
        if (digits.Any(word => word.Glyphs.Length != 1))
            return false;
        var boxes = digits.Select(word => word.Bounds).ToArray();
        int height = boxes.Min(box => box.Height);
        double rowTolerance = Math.Max(1, .12 * height);
        if (height < 8 || boxes.Max(box => box.Top) - boxes.Min(box => box.Top) > rowTolerance ||
            boxes.Max(box => box.Bottom) - boxes.Min(box => box.Bottom) > rowTolerance)
            return false;
        var ordered = boxes.Append(slash).OrderBy(box => box.Left).ToArray();
        double Center(Rectangle box) => (box.Left + box.Right) * .5;
        var steps = ordered.Zip(ordered.Skip(1), (a, b) =>
            b.Left >= a.Right ? Center(b) - Center(a) : 0).ToArray();
        return steps.Min() >= .8 * height && steps.Max() <= 1.65 * height &&
            steps.Max() - steps.Min() <= .20 * height;
    }

    // A slash with one or more accepted digits on each side may still be
    // incomplete. Follow same-row neighboring ink before reporting a value.
    private static bool ExtendFractionWord(List<GlyphObservation> word,GlyphObservation[] candidates,bool before)
    {
        while(true)
        {
            var end=before?word[0].Bounds:word[^1].Bounds;
            int spacing=Math.Max(1,(int)Math.Round(end.Height*.30));
            var neighbors=candidates.Where(g=>
            {
                var box=g.Bounds;
                int gap=before?end.Left-box.Right:box.Left-end.Right;
                return !g.Slash && g.InkRuns.Length>0 && gap>=0 && gap<=end.Height*.50 &&
                    box.Height>=end.Height*.72 && box.Height<=end.Height*1.4 && Aligned(end,box);
            }).ToArray();
            if(neighbors.Length==0) return true;
            var accepted=neighbors.Where(g=>g.Candidate.HasValue)
                .MaxBy(g=>g.InkRuns.Sum(r=>r.Width));
            if(accepted==null ||
                (before?end.Left-accepted.Bounds.Right:accepted.Bounds.Left-end.Right)>spacing ||
                neighbors.Any(g=>!ContainsInk(accepted,g) ||
                g.Candidate.HasValue && g.Candidate!=accepted.Candidate))
                return false;
            word.Insert(before?0:word.Count,accepted);
        }
    }

    private static bool ContainsInk(GlyphObservation owner,GlyphObservation piece) =>
        owner.Bounds.Contains(piece.Bounds) && piece.InkRuns.All(r=>
            owner.InkRuns.Any(p=>p.Y==r.Y && p.Left<=r.Left && p.Right>=r.Right));

    // Both operands were read in different windows of the same original
    // frame. Re-read only their shared line and require clean panel margins.
    internal static (Rectangle Crop,int? Tone)[] CrossCropWindows(Bitmap source, NumericObservation[] observations,
        bool findMissingOperand=false,bool findToneBoundRow=false,bool roundOperandGap=false)
    {
        if(observations.Length<2)return [];
        var capture=observations[0].Identity;
        if(!capture.IsValid || source.Size!=capture.SourceSize || observations.Any(o=>
            o.Identity with { SourceCrop=capture.SourceCrop }!=capture)) return [];
        var extent=new Rectangle(Point.Empty,source.Size);
        var covers=observations.Select(o=>o.Identity.SourceCrop).ToArray();
        var words=observations.SelectMany(LocalDigitReader.Readouts)
            .Select(word=>word.Bounds).Distinct().OrderBy(box=>box.Left).ToArray();
        var windows=new HashSet<(Rectangle Crop,int? Tone)>();
        foreach(var left in words)
        foreach(var right in words)
        {
            int gap=right.Left-left.Right, height=Math.Min(left.Height,right.Height);
            if(!CanSpanSeparator(gap,height,roundOperandGap) ||
               Math.Abs(left.Top-right.Top)>Math.Max(1,height*.12) ||
               Math.Abs(left.Bottom-right.Bottom)>Math.Max(1,height*.12)) continue;
            var line=Rectangle.Union(left,right);
            if(covers.Any(crop=>crop.Contains(line))) continue;
            var trial=Rectangle.Inflate(line,Math.Max(2,height/6),Math.Max(2,height/7));
            if(!extent.Contains(trial) || windows.Contains((trial,null))) continue;
            var gray=LocalDigitReader.Gray(source,trial);
            var (background,share)=LocalDigitReader.DominantGray(gray);
            int w=trial.Width, h=trial.Height;
            if(share<.48 || !Enumerable.Range(0,w).All(x=>
                gray[x]==background && gray[(h-1)*w+x]==background)) continue;
            windows.Add((trial,null));
        }
        if(findMissingOperand)
        {
            var nearEdge=observations.SelectMany(o=>LocalDigitReader.Readouts(o)
                .Where(word=>word.Bounds.Left-o.Identity.SourceCrop.Left<=Math.Max(2,word.Bounds.Height/4))
                .Select(word=>word.Bounds)).ToHashSet();
            IEnumerable<Rectangle> clippedNeighbor=findToneBoundRow ? observations.SelectMany(o=>LocalDigitReader.Readouts(o)
                .Where(word=>o.Candidates.Any(g=>g.InkRuns.Length>0 && g.Bounds.Left==o.Identity.SourceCrop.Left &&
                    g.Bounds.Right<=word.Bounds.Left && word.Bounds.Left-g.Bounds.Right<=word.Bounds.Height/2 &&
                    Aligned(g.Bounds,word.Bounds))).Select(word=>word.Bounds)) : [];
            foreach(var anchor in nearEdge.Concat(clippedNeighbor).Distinct())
            {
                if(nearEdge.Contains(anchor) && MissingOperandWindow(source,extent,anchor,false,out _) is Rectangle trial &&
                    !covers.Any(c=>c.Contains(trial)))
                    windows.Add((trial,null));
                else if(findToneBoundRow && MissingOperandWindow(source,extent,anchor,true,out var tone) is Rectangle row)
                    windows.Add((row,tone));
            }
        }
        return windows.OrderBy(r=>r.Crop.Top).ThenBy(r=>r.Crop.Left).ToArray();
    }

    // Pixel boxes use integer endpoints; rounding the span limit covers
    // subpixel quantization. The isolated diagonal and full-ink tests still apply.
    private static bool CanSpanSeparator(int gap,int height,bool roundUpperBound)
    {
        double limit=2.8*height;
        return height>=5 && gap>=.5*height && gap<=(roundUpperBound?Math.Ceiling(limit):limit);
    }

    // A detected right operand can be the only part covered by the detector.
    // Search one nearby closed ink band for the original slash before re-reading.
    // A proposed crop cannot grant a value or paint permission on its own.
    private static Rectangle? MissingOperandWindow(Bitmap source,Rectangle extent,Rectangle anchor,
        bool isolateTone,out int? tone)
    {
        tone=null;
        int h=anchor.Height;
        if(h<8) return null;
        int margin=Math.Max(3,h/3);
        int rightMargin=isolateTone?2*h:margin;
        var field=Rectangle.FromLTRB(anchor.Left-5*h,anchor.Top-margin,
            anchor.Right+rightMargin,anchor.Bottom+margin);
        if(!extent.Contains(field)) return null;
        var gray=LocalDigitReader.Gray(source,field);
        var (background,share)=LocalDigitReader.DominantGray(gray);
        if(share<.48) return null;
        int w=field.Width;
        if(isolateTone)
        {
            var shades=Enumerable.Range(anchor.Top-field.Top,anchor.Height)
                .SelectMany(y=>Enumerable.Range(anchor.Left-field.Left,anchor.Width).Select(x=>gray[y*w+x]))
                .Where(v=>v!=background).Distinct().Take(2).ToArray();
            if(shades.Length!=1 || Math.Abs(shades[0]-background)<21) return null;
            tone=shades[0];
        }
        int? selected=tone;
        bool Ink(int x,int y)=>selected is int shade ? gray[y*w+x]==shade : gray[y*w+x]!=background;
        bool ClosedRow(int y)=>!Enumerable.Range(0,w).Any(x=>Ink(x,y));
        int top=Enumerable.Range(0,margin).Reverse().FirstOrDefault(ClosedRow,-1);
        int bottom=Enumerable.Range(anchor.Bottom-field.Top,margin).FirstOrDefault(ClosedRow,-1);
        if(top<0 || bottom<0) return null;
        var cols=Enumerable.Range(0,w).Select(x=>Enumerable.Range(top+1,bottom-top-1).Any(y=>Ink(x,y))).ToArray();
        int first=Array.IndexOf(cols,true);
        int last=Array.LastIndexOf(cols,true);
        int right=anchor.Left-field.Left;
        int edge=Array.FindLastIndex(cols,right-1,right,value=>value);
        if(first<Math.Max(2,h*3/4) || edge<first || right-edge>Math.Max(3,h/2) || cols[^1]) return null;
        int start=edge;
        while(start>first && cols[start-1]) start--;
        if(start-first<h/2) return null;
        var runs=new List<Rectangle>();
        for(int y=top+1;y<bottom;y++)
        {
            var xs=Enumerable.Range(start,edge-start+1).Where(x=>Ink(x,y)).ToArray();
            if(xs.Length==0) continue;
            if(xs[^1]-xs[0]+1!=xs.Length) return null;
            runs.Add(new Rectangle(xs[0],y,xs.Length,1));
        }
        if(runs.Count<.60*h || !IsSlash(runs.ToArray(),stepped:true,operandHeight:h)) return null;
        return Rectangle.FromLTRB(field.Left+first-2,field.Top+top,
            isolateTone?Math.Min(field.Right,field.Left+last+3):field.Right,field.Top+bottom+1);
    }
}
