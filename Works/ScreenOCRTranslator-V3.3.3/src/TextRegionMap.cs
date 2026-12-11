using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Security.Cryptography;

namespace ScreenOCRTranslator
{
    // 2026-10-05 Steve Peng：原本整個框內圖形都參與文字比較與覆蓋。
    // 共用連通筆畫及列排列，只有明顯大於同列字形的圖像才排除；未知筆畫保留。
    // 輸入、輸出座標均相對外框內緣，原 Bitmap 不修改；不持有或保存影格。
    // ponytail: 圖形排列啟發式，與文字同尺寸且同列的未知圖示保守保留；OCR 模型須另有品質證據才引入。
    internal static class TextRegionMap
    {
        internal static RegionChangeDetector.Feature Analyze(Bitmap image, TranslationRegion region)
            => Select(RegionChangeDetector.Analyze(image, region), region);

        // 2026-10-23 Steve Peng：外框及內部分隔線原會成為文字群的最外筆畫。
        // 僅監看傳入原圖時移除連續長直線；工作副本在本次分析使用，不修改原 Feature／原圖。
        private static RegionChangeDetector.Feature WithoutPanelRules(RegionChangeDetector.Feature source,TranslationRegion region,Bitmap image)
            => WithoutPanelRulesCore(source,region,image);

        // 保留原三參數檢查入口；完整外框證據只由持有同次原圖／文字矩形的監看呼叫提供。
        private static RegionChangeDetector.Feature WithoutPanelRulesCore(RegionChangeDetector.Feature source,TranslationRegion region,Bitmap image,
            (Bitmap Image,Rectangle TextBounds)? monitoredFrame=null,RegionChangeDetector.Feature rawFeature=null)
        {
            var pixels=(byte[])source.Pixels.Clone();
            byte[] excludedRules=null;
            int width=source.Width,height=source.Height;
            // 沿用登錄外框的邊緣密度檢查；CRT 會把直框切成短段，單看連續 run 留下整欄殘影。
            int left=0,right=width;
            for(int x=0;x<width;x++)if(x<width*.04||x>=width*.96)
            {
                int count=0;for(int y=0;y<height;y++)if(source.Pixels[y*width+x]!=0)count++;
                if(count>=height*.8){if(x<width/2)left=Math.Max(left,x+2);else right=Math.Min(right,x-1);}
            }
            // 2026-10-24 Steve Peng：上邊框與標題可能共列，整列前移會刪掉標題。
            // 水平邊僅由下方 RemoveRuns 清除實際連續線段，同列其他筆畫保留。
            for(int y=0;y<height;y++)for(int x=0;x<width;x++)
                if(x<left||x>=right)pixels[y*width+x]=0;
            bool cornerFrame=RegionBorderDetector.TryGetTemplateCornerBounds(region,out var corners);
            var sourcePalette=cornerFrame?new TextPanelMap(image,region.BackgroundTolerance):null;
            var central=Rectangle.Inflate(new Rectangle(Point.Empty,image.Size),-Math.Max(1,image.Width/10),-Math.Max(1,image.Height/10));
            if(central.IsEmpty)central=new Rectangle(Point.Empty,image.Size);
            var textPalette=cornerFrame?sourcePalette.Colors(central,source):(Background:Color.Empty,Foreground:Color.Empty);
            int Difference(Color a,Color b)=>Math.Max(Math.Abs(a.R-b.R),Math.Max(Math.Abs(a.G-b.G),Math.Abs(a.B-b.B)));
            bool SameInkColor(Color a,Color b)
            {
                int Chroma(Color c)=>Math.Max(c.R,Math.Max(c.G,c.B))-Math.Min(c.R,Math.Min(c.G,c.B));
                bool firstNeutral=Chroma(a)<=region.BackgroundTolerance,secondNeutral=Chroma(b)<=region.BackgroundTolerance;
                float hue=Math.Abs(a.GetHue()-b.GetHue());
                return firstNeutral&&secondNeutral||!firstNeutral&&!secondNeutral&&Math.Min(hue,360-hue)<=30;
            }
            int frameSamples=0,sameTextSamples=0;
            if(cornerFrame)foreach(var corner in new[]{new Point(corners.Left,corners.Top),new Point(corners.Right-1,corners.Top),
                new Point(corners.Left,corners.Bottom-1),new Point(corners.Right-1,corners.Bottom-1)})
                for(int y=Math.Max(0,corner.Y-2);y<=Math.Min(RegionBorderDetector.SampleHeight-1,corner.Y+2);y++)
                    for(int x=Math.Max(0,corner.X-2);x<=Math.Min(RegionBorderDetector.SampleWidth-1,corner.X+2);x++)
                    {
                        int at=(y*RegionBorderDetector.SampleWidth+x)*3;
                        var color=Color.FromArgb(region.BorderTemplate[at],region.BorderTemplate[at+1],region.BorderTemplate[at+2]);
                        if(Difference(color,textPalette.Background)<=region.BackgroundTolerance)continue;
                        frameSamples++;if(SameInkColor(color,textPalette.Foreground))sameTextSamples++;
                    }
            bool distinctTextColor=frameSamples>=3&&frameSamples-sameTextSamples>=Math.Max(3,frameSamples*.2)&&!textPalette.Foreground.IsEmpty;
            double frameTop=cornerFrame?(corners.Top/(double)RegionBorderDetector.SampleHeight-region.TextBounds.Top)/region.TextBounds.Height*height:0;
            var caption=cornerFrame?(region.DetectorSafeAreas??new List<RectangleF>()).Select(area=>
                ProfileGeometry.ToScreen(area,new Rectangle(0,0,width,height))).Where(box=>
                    box.Top<frameTop-2&&box.Bottom>frameTop&&box.Height>=8&&box.Height<height*.3&&
                    box.Width<width*.6&&box.Left>width*.03&&box.Right<width*.97).ToArray():Array.Empty<Rectangle>();
            // 2026-10-24 Steve Peng：RGB 縮圖及平均會丟失 1px 框，連通部件外接框也看不到內部分隔線。
            // 當次正向 Feature 以 Any-pool 保留所有前景，再用既有方向支持、角框容差及短 L 驗框種子。
            // 暫存只在本次分析存活；不改原圖、API 尺寸、固定 ID 或已學圖元。caption 保護沿用上方結果。
            if(cornerFrame)
            {
                double panelScale=Math.Min(1,Math.Min(320.0/width,240.0/height));
                int panelWidth=Math.Max(1,(int)Math.Round(width*panelScale)),
                    panelHeight=Math.Max(1,(int)Math.Round(height*panelScale));
                var panelInk=new byte[panelWidth*panelHeight];
                // 2026-10-24 Steve Peng：已排除的頁尾／圖元孔曾被計成缺框，令 CRT 左框留在整欄裁圖。
                // 支持率及最長缺口只計可觀測點，仍用原 65%／20% 門檻；部分可見的 pool 格保留觀測。
                // 觀測格只在本次驗框使用，不改原圖、文字遮罩或已登錄排除範圍。
                var observed=new bool[panelInk.Length];
                var observationAreas=region.IgnoreAreas.Concat(region.MatchedGraphics??Array.Empty<RectangleF>())
                    .Concat(source.GraphicAreas??Array.Empty<RectangleF>()).Where(area=>!area.IsEmpty).ToArray();
                var observationHoles=observationAreas.Select(area=>ProfileGeometry.ToScreen(area,new Rectangle(0,0,width,height))).ToArray();
                for(int y=0;y<height;y++)for(int x=0;x<width;x++)
                {
                    int at=(int)((long)y*panelHeight/height)*panelWidth+(int)((long)x*panelWidth/width);
                    if(!ContainsPixel(observationHoles,x,y))observed[at]=true;
                    if(source.Pixels[y*width+x]!=0)
                        panelInk[at]=1;
                }
                var directionEdges=new byte[panelInk.Length];
                for(int y=0;y<panelHeight;y++)for(int x=0;x<panelWidth;x++)
                {
                    int at=y*panelWidth+x;
                    if(panelInk[at]!=(x>0?panelInk[at-1]:0))directionEdges[at]|=1;
                    if(panelInk[at]!=(y>0?panelInk[at-panelWidth]:0))directionEdges[at]|=2;
                    // 2026-10-24 Steve Peng：上／左原已將圖外當底色，右／底少了同樣轉換，校準尺寸改變時會漏框。
                    // 補齊對稱方向證據，沿用原四角、支持率、缺口與 caption 保護，不以挑選裁圖相位規避。
                    if(x==panelWidth-1&&panelInk[at]!=0)directionEdges[at]|=1;
                    if(y==panelHeight-1&&panelInk[at]!=0)directionEdges[at]|=2;
                }
                bool DirectionEdge(int x,int y,bool vertical)=>x>=0&&x<panelWidth&&y>=0&&y<panelHeight&&
                    (directionEdges[y*panelWidth+x]&(vertical?1:2))!=0;
                bool Observable(int x,int y)=>x>=0&&x<panelWidth&&y>=0&&y<panelHeight&&observed[y*panelWidth+x];
                bool SupportedLine(int coordinate,bool vertical)
                {
                    int span=vertical?panelHeight:panelWidth,visible=0,found=0,gap=0,longestGap=0;
                    for(int p=0;p<span;p++)
                    {
                        bool hit=false,seen=false;
                        for(int d=-1;d<=1;d++)
                        {
                            bool available=vertical?Observable(coordinate+d,p):Observable(p,coordinate+d);
                            seen|=available;hit|=available&&(vertical?DirectionEdge(coordinate+d,p,true):DirectionEdge(p,coordinate+d,false));
                        }
                        if(!seen)continue;
                        visible++;
                        if(hit){found++;gap=0;}else longestGap=Math.Max(longestGap,++gap);
                    }
                    return visible>0&&found>=visible*.65&&longestGap<=Math.Max(3,visible/5);
                }
                bool ShortCorner(int x,int y,int dx,int dy)
                {
                    int horizontal=0,vertical=0;
                    for(int n=0;n<5;n++)
                    {
                        bool h=false,v=false;
                        for(int d=-1;d<=1;d++)
                        {h|=DirectionEdge(x+dx*n,y+d,false);v|=DirectionEdge(x+d,y+dy*n,true);}
                        if(h)horizontal++;if(v)vertical++;
                    }
                    return horizontal>=3&&vertical>=3;
                }
                bool Joined(int x,int y)=>ShortCorner(x,y,1,1)||ShortCorner(x,y,1,-1)||
                    ShortCorner(x,y,-1,1)||ShortCorner(x,y,-1,-1);
                var verticalLines=Enumerable.Range(0,panelWidth).Where(x=>SupportedLine(x,true)).ToArray();
                var horizontalLines=Enumerable.Range(0,panelHeight).Where(y=>SupportedLine(y,false)).ToArray();
                double firstX=(corners.Left/(double)RegionBorderDetector.SampleWidth-region.TextBounds.Left)/region.TextBounds.Width*panelWidth,
                    lastX=((corners.Right-1)/(double)RegionBorderDetector.SampleWidth-region.TextBounds.Left)/region.TextBounds.Width*panelWidth,
                    firstY=(corners.Top/(double)RegionBorderDetector.SampleHeight-region.TextBounds.Top)/region.TextBounds.Height*panelHeight,
                    lastY=((corners.Bottom-1)/(double)RegionBorderDetector.SampleHeight-region.TextBounds.Top)/region.TextBounds.Height*panelHeight,
                    xMargin=3.0*panelWidth/RegionBorderDetector.SampleWidth/region.TextBounds.Width,
                    yMargin=3.0*panelHeight/RegionBorderDetector.SampleHeight/region.TextBounds.Height;
                var anchorX=verticalLines.Where(x=>Math.Abs(x-firstX)<=xMargin||Math.Abs(x-lastX)<=xMargin).ToArray();
                var anchorY=horizontalLines.Where(y=>Math.Abs(y-firstY)<=yMargin||Math.Abs(y-lastY)<=yMargin).ToArray();
                var useX=verticalLines.Where(x=>anchorX.Contains(x)||anchorY.Any(y=>Joined(x,y))).ToArray();
                var useY=horizontalLines.Where(y=>anchorY.Contains(y)||anchorX.Any(x=>Joined(x,y))).ToArray();
                var verticalSeed=new bool[panelWidth];var horizontalSeed=new bool[panelHeight];
                foreach(int x in useX)for(int d=-1;d<=1;d++)if(x+d>=0&&x+d<panelWidth)verticalSeed[x+d]=true;
                foreach(int y in useY)for(int d=-1;d<=1;d++)if(y+d>=0&&y+d<panelHeight)horizontalSeed[y+d]=true;
                // 2026-10-24 Steve Peng：裁窄的斜花邊分散各欄，單線支持不足而殘留在文字 crop。
                // 只補沒有 anchor 的已知框邊，以原容差帶及 65%／20% 驗證方向；還須部件碰到同側原圖邊界。
                // clippedSeed 僅本次分析存活，不把靠近框邊的正文當框，也不改 caption、guard 或已學圖元門檻。
                var clippedSeed=new byte[panelInk.Length];
                int? verifiedSides=null;
                void SeedClippedBoundary(double center,double margin,bool vertical,int side,int[] anchors)
                {
                    if(anchors.Any(at=>Math.Abs(at-center)<=margin))return;
                    int across=vertical?panelWidth:panelHeight,span=vertical?panelHeight:panelWidth,
                        first=Math.Max(0,(int)Math.Ceiling(center-margin)),last=Math.Min(across-1,(int)Math.Floor(center+margin));
                    int visible=0,found=0,gap=0,longestGap=0;
                    for(int p=0;p<span;p++)
                    {
                        bool hit=false,seen=false;
                        for(int at=first;at<=last;at++)
                        {
                            bool available=vertical?Observable(at,p):Observable(p,at);
                            seen|=available;hit|=available&&(vertical?DirectionEdge(at,p,true):DirectionEdge(p,at,false));
                        }
                        if(!seen)continue;
                        visible++;
                        if(hit){found++;gap=0;}else longestGap=Math.Max(longestGap,++gap);
                    }
                    if(visible==0||found<visible*.65||longestGap>Math.Max(3,visible/5))
                    {
                        // 2026-10-24 Steve Peng：0012 裁內框後的短片段不足 65%，但同次完整外框仍可驗證。
                        // 沿用原 Line／ContourMatches 門檻，僅為缺 anchor 的左右裁邊補證；下方仍須元件碰同側。
                        // 不改原圖、caption、guard 或文字範圍，缺少同次完整影像時維持原判斷。
                        if(!vertical||monitoredFrame==null||image.Size!=monitoredFrame.Value.TextBounds.Size)return;
                        verifiedSides??=RegionBorderDetector.VerifiedVerticalSides(monitoredFrame.Value.Image,region,
                            monitoredFrame.Value.TextBounds,observationAreas.Concat(RegionChangeDetector.CursorAreas(rawFeature??source,region)).Distinct().ToArray());
                        if((verifiedSides.Value&side)==0)return;
                    }
                    for(int p=0;p<span;p++)for(int at=first;at<=last;at++)
                    {
                        if(!(vertical?DirectionEdge(at,p,true):DirectionEdge(p,at,false)))continue;
                        for(int d=-1;d<=1;d++)if(at+d>=0&&at+d<across)
                            clippedSeed[vertical?p*panelWidth+at+d:(at+d)*panelWidth+p]|=(byte)side;
                    }
                }
                SeedClippedBoundary(firstX,xMargin,true,1,anchorX);
                SeedClippedBoundary(lastX,xMargin,true,2,anchorX);
                SeedClippedBoundary(firstY,yMargin,false,4,anchorY);
                SeedClippedBoundary(lastY,yMargin,false,8,anchorY);
                // 2026-10-24 Steve Peng：舊 fallback 把整列花瓣當標題；寬度限制又刪掉真寬標題。
                // 僅未確認 caption 需有實際筆畫伸出當次已驗頂框種子行；明示 NN caption 不變。
                // 同份原尺度 component 同時供標題與去框，僅本次呼叫存活，不另外掃描影像或保存圖形。
                var components=RegionChangeDetector.Components(source).ToArray();
                if(caption.Length==0)
                {
                    var topFrameSeed=new bool[panelHeight];
                    foreach(int y in anchorY.Where(y=>Math.Abs(y-firstY)<=yMargin))
                        for(int d=-1;d<=1;d++)if(y+d>=0&&y+d<panelHeight)topFrameSeed[y+d]=true;
                    var title=new List<Rectangle>();
                    foreach(var item in components.Select(points=>(Points:points,Box:Rectangle.FromLTRB(
                        points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1)))
                        .Where(item=>item.Box.Top<frameTop&&item.Box.Bottom>frameTop&&item.Box.Height>=8&&item.Box.Height<height*.3&&
                            item.Box.Width<item.Box.Height*3&&item.Box.Left>width*.03&&item.Box.Right<width*.97&&
                            item.Points.Any(p=>!topFrameSeed[(int)((long)p.Y*panelHeight/height)]))
                        .OrderBy(item=>item.Box.Left))
                    {
                        var box=item.Box;
                        if(title.Count>0&&box.Left-title[^1].Right<=Math.Max(8,Math.Max(box.Height,title[^1].Height)))
                            title[^1]=Rectangle.Union(title[^1],box);
                        else title.Add(box);
                    }
                    caption=title.Select(box=>Rectangle.Intersect(Rectangle.Inflate(box,Math.Max(2,box.Height/4),Math.Max(2,box.Height/4)),
                        new Rectangle(0,0,width,height))).ToArray();
                }
                foreach(var points in components)
                {
                    int clipped=(points.Any(p=>p.X==0)?1:0)|(points.Any(p=>p.X==width-1)?2:0)|
                        (points.Any(p=>p.Y==0)?4:0)|(points.Any(p=>p.Y==height-1)?8:0);
                    if(!points.Any(p=>verticalSeed[(int)((long)p.X*panelWidth/width)]||
                        horizontalSeed[(int)((long)p.Y*panelHeight/height)]||
                        (clippedSeed[(int)((long)p.Y*panelHeight/height)*panelWidth+(int)((long)p.X*panelWidth/width)]&clipped)!=0))continue;
                    foreach(var point in points)if(!caption.Any(box=>box.Contains(point)))
                    {
                        int at=point.Y*width+point.X;
                        pixels[at]=0;(excludedRules??=new byte[pixels.Length])[at]=1;
                    }
                }
            }
            void RemoveRuns(bool horizontal)
            {
                int span=horizontal?width:height,lines=horizontal?height:width;
                var edges=horizontal?region.ColumnEdges:region.RowEdges;
                float cellSpan=region.Kind==RegionKind.Menu&&edges?.Count>1?
                    Enumerable.Range(1,edges.Count-1).Max(i=>edges[i]-edges[i-1])*span:span;
                int minimum=Math.Max(32,(int)Math.Ceiling(Math.Min(span*.65,cellSpan*.9)));
                for(int line=0;line<lines;line++)
                {
                    // 2026-10-24 Steve Peng：依已驗證四角映回框線位置，只清原圖實際線段。
                    // 不清同列短字筆；沒有四角樣本時，不因接近頂端就刪掉合法長橫筆。
                    float origin=horizontal?region.TextBounds.Top:region.TextBounds.Left,
                        extent=horizontal?region.TextBounds.Height:region.TextBounds.Width;
                    int sampleSpan=horizontal?RegionBorderDetector.SampleHeight:RegionBorderDetector.SampleWidth;
                    double first=((horizontal?corners.Top:corners.Left)/(double)sampleSpan-origin)/extent*lines,
                        last=((horizontal?corners.Bottom-1:corners.Right-1)/(double)sampleSpan-origin)/extent*lines;
                    bool frameLine=cornerFrame&&(Math.Abs(line-first)<=3.0*lines/sampleSpan/extent||
                        Math.Abs(line-last)<=3.0*lines/sampleSpan/extent);
                    double cornerLeft=cornerFrame?(corners.Left/(double)RegionBorderDetector.SampleWidth-region.TextBounds.Left)/region.TextBounds.Width*width:0,
                        cornerRight=cornerFrame?((corners.Right-1)/(double)RegionBorderDetector.SampleWidth-region.TextBounds.Left)/region.TextBounds.Width*width:0;
                    int start=0;
                    for(int p=0;p<=span;p++)
                    {
                        bool ink=p<span&&source.Pixels[horizontal?line*width+p:p*width+line]!=0;
                        if(ink)continue;
                        bool cornerStub=horizontal&&frameLine&&(p<=cornerLeft+3.0*width/RegionBorderDetector.SampleWidth/region.TextBounds.Width||
                            start>=cornerRight-3.0*width/RegionBorderDetector.SampleWidth/region.TextBounds.Width);
                        // 2026-10-24 Steve Peng：落在量化框緣附近不代表短橫筆是框線，金額字底曾因此被裁掉。
                        // 真短框段仍需接邊／角支撐；一般長線沿用原 minimum，不以寬框帶刪除正文。
                        if(p-start>=minimum||
                            frameLine&&(start==0||p==span||cornerStub)&&p-start>=2)
                        {
                            // 孤立長橫筆不是框線；須碰到圖邊、連接直框，或兩側另有文字才移除。
                            bool before=false,after=false,linked=false;
                            int edge=Math.Max(2,lines/20),depth=Math.Max(4,lines/20);
                            for(int at=start;at<p&&!before;at++)for(int side=0;side<line-edge;side++)
                                if(source.Pixels[horizontal?side*width+at:at*width+side]!=0){before=true;break;}
                            for(int at=start;at<p&&!after;at++)for(int side=line+edge+1;side<lines;side++)
                                if(source.Pixels[horizontal?side*width+at:at*width+side]!=0){after=true;break;}
                            foreach(int end in new[]{start,p-1})foreach(int direction in new[]{-1,1})
                            {
                                int side=line+direction*depth;
                                if(side>=0&&side<lines&&source.Pixels[horizontal?side*width+end:end*width+side]!=0)linked=true;
                            }
                            if(start==0||p==span||linked||before&&after||frameLine)
                                for(int at=start;at<p;at++)
                                {
                                    int x=horizontal?at:line,y=horizontal?line:at;
                                    // 框飾與正文異色時，靠近框緣的正文長橫筆仍是文字，不因角框量化誤差刪掉。
                                    bool textColor=distinctTextColor&&x>width*.05&&x<width*.95&&Difference(
                                        sourcePalette.Pixel((int)((long)x*image.Width/width),(int)((long)y*image.Height/height)),
                                        textPalette.Foreground)<=region.BackgroundTolerance;
                                    if(!textColor&&!caption.Any(box=>box.Contains(x,y)))pixels[y*width+x]=0;
                                }
                        }
                        start=p+1;
                    }
                }
            }
            RemoveRuns(true);RemoveRuns(false);
            if(source.Colors?.Length==pixels.Length)
            {
                var palette=sourcePalette??new TextPanelMap(image,region.BackgroundTolerance);
                var foreground=palette.Colors(new Rectangle(Point.Empty,image.Size),
                    new RegionChangeDetector.Feature {Width=width,Height=height,Pixels=pixels}).Foreground;
                bool Foreign(Point p)
                {
                    var c=palette.Pixel((int)((long)p.X*image.Width/width),(int)((long)p.Y*image.Height/height));
                    return Math.Max(Math.Abs(c.R-foreground.R),Math.Max(Math.Abs(c.G-foreground.G),Math.Abs(c.B-foreground.B)))>region.BackgroundTolerance;
                }
                foreach(var points in RegionChangeDetector.Components(new RegionChangeDetector.Feature {Width=width,Height=height,Pixels=pixels}))
                {
                    int l=points.Min(p=>p.X),t=points.Min(p=>p.Y),r=points.Max(p=>p.X),b=points.Max(p=>p.Y);
                    if(caption.Any(box=>box.IntersectsWith(Rectangle.FromLTRB(l,t,r+1,b+1))))continue;
                    // 2026-10-26 Steve Peng：引號232點恰有174點為RGB字緣，75%異色判斷誤刪整字。
                    // 自動原子文字域內，沿既有三鄰筆畫核心驗同正文色；只補文字正證，圖元孔與框線guard不變。
                    // 2026-10-26 Steve Peng：手動TextOnly正文同樣可能有彩色字緣，原Auto限定誤刪句首標點30點。
                    // 明示無框Dialogue內沿同一正文核心補證，不擴及Menu或快捷未傳監看原圖的分支。
                    bool textDomain=region.TextOnlyDetection&&(region.AutomaticallyDetected?
                        region.DetectorSafeAreas?.Any(area=>ProfileGeometry.ToScreen(area,new Rectangle(0,0,width,height))
                            .Contains(Rectangle.FromLTRB(l,t,r+1,b+1)))==true:
                        region.Kind==RegionKind.Dialogue&&region.BorderTemplate.Length==0);
                    bool textCore=textDomain&&points.Any(p=>!Foreign(p)&&
                        (p.X>0&&pixels[p.Y*width+p.X-1]!=0?1:0)+(p.X+1<width&&pixels[p.Y*width+p.X+1]!=0?1:0)+
                        (p.Y>0&&pixels[(p.Y-1)*width+p.X]!=0?1:0)+(p.Y+1<height&&pixels[(p.Y+1)*width+p.X]!=0?1:0)>=3);
                    if((l<width*.1||r>=width*.9)&&(t<height*.08||b>=height*.92)&&r-l<width*.25&&b-t<height*.1&&
                        !foreground.IsEmpty&&!textCore&&points.Count(Foreign)>=points.Count*.75)
                        foreach(var point in points)pixels[point.Y*width+point.X]=0;
                }
                // 2026-10-25 Steve Peng：已知圖形孔外的分離藍框片曾混入正文，整欄聯集又包回已排框點而被 guard 拒送。
                // 只補同孔邊、原框點同軸同色且當次原圖方向證據成立的實體部件；不擴孔、不擦整帶、不改 guard。
                // ponytail: 僅原生同尺寸 Feature 補證；縮放座標先保留，待有對應原圖反例再擴充映射。
                if(width==image.Width&&height==image.Height&&excludedRules!=null&&!foreground.IsEmpty)
                {
                    var nativeClient=new Rectangle(0,0,width,height);
                    var holes=region.IgnoreAreas.Concat(region.MatchedGraphics??Array.Empty<RectangleF>())
                        .Concat(source.GraphicAreas??Array.Empty<RectangleF>()).Where(area=>!area.IsEmpty)
                        .Select(area=>ProfileGeometry.ToScreen(area,nativeClient)).Where(box=>box.Width>0&&box.Height>0).ToArray();
                    var parts=RegionChangeDetector.Components(new RegionChangeDetector.Feature {Width=width,Height=height,Pixels=pixels}).ToArray();
                    var boxes=parts.Select(points=>Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),
                        points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1)).ToArray();
                    var body=parts.Select(points=>points.Count(Foreign)<points.Count*.75).ToArray();
                    // 原框證據只取一次，新增歸屬點不再作下一部件的 seed；所有陣列只在本次分析存活。
                    var rules=Enumerable.Range(0,excludedRules.Length).Where(at=>excludedRules[at]!=0)
                        .Select(at=>new Point(at%width,at/width)).ToArray();
                    bool rimEstablished=false;
                    for(int i=0;i<parts.Length;i++)
                    {
                        var points=parts[i];var box=boxes[i];
                        if(body[i]||caption.Any(area=>area.IntersectsWith(box))||
                            Enumerable.Range(0,parts.Length).Any(j=>j!=i&&body[j]&&Aligned(box,boxes[j])))continue;
                        bool proven=false;
                        foreach(var hole in holes)for(int side=0;side<4&&!proven;side++)
                        {
                            bool vertical=side<2;
                            bool SameSide(Point p)=>side==0?p.X<hole.Left&&p.Y>=hole.Top&&p.Y<hole.Bottom:
                                side==1?p.X>=hole.Right&&p.Y>=hole.Top&&p.Y<hole.Bottom:
                                side==2?p.Y<hole.Top&&p.X>=hole.Left&&p.X<hole.Right:
                                p.Y>=hole.Bottom&&p.X>=hole.Left&&p.X<hole.Right;
                            bool Touch(Point p)=>side==0?p.X==hole.Left-1:side==1?p.X==hole.Right:side==2?p.Y==hole.Top-1:p.Y==hole.Bottom;
                            if(!points.All(SameSide)||!points.Any(Touch))continue;
                            int visible=0,found=0,gap=0,longest=0;
                            for(int at=vertical?hole.Top:hole.Left;at<(vertical?hole.Bottom:hole.Right);at++)
                            {
                                var a=side==0?new Point(hole.Left-2,at):side==1?new Point(hole.Right,at):
                                    side==2?new Point(at,hole.Top-2):new Point(at,hole.Bottom);
                                var b=side==0?new Point(hole.Left-1,at):side==1?new Point(hole.Right+1,at):
                                    side==2?new Point(at,hole.Top-1):new Point(at,hole.Bottom+1);
                                if(!nativeClient.Contains(a)||!nativeClient.Contains(b)||holes.Any(area=>area.Contains(a)||area.Contains(b)))continue;
                                visible++;
                                if(Difference(palette.Pixel(a.X,a.Y),palette.Pixel(b.X,b.Y))>=32){found++;gap=0;}
                                else longest=Math.Max(longest,++gap);
                            }
                            if(visible==0||found<visible*.65||longest>Math.Max(3,visible/5))continue;
                            var support=rules.Where(SameSide).Where(p=>vertical?p.X>=box.Left&&p.X<box.Right:p.Y>=box.Top&&p.Y<box.Bottom).ToArray();
                            if(!support.Any(Touch)||points.Any(p=>!support.Any(q=>vertical?q.X==p.X:q.Y==p.Y)))continue;
                            int same=points.Count(p=>support.Any(q=>(vertical?q.X==p.X:q.Y==p.Y)&&
                                Difference(palette.Pixel(p.X,p.Y),palette.Pixel(q.X,q.Y))<=region.BackgroundTolerance));
                            if(same>=points.Count*.75)proven=true;
                        }
                        if(proven)
                        {
                            rimEstablished=true;
                            foreach(var point in points){int at=point.Y*width+point.X;pixels[at]=0;excludedRules[at]=1;}
                        }
                    }
                    // 2026-10-25 Steve Peng：殘框歸屬修正後，平均分析的純背景外緣仍令來源多出一列。
                    // 只在本次殘框補證成立時檢查原部件四邊；整邊須均一且每點完全等於自身相位空白，未知／弱尾保留。
                    // 先收集再清正向副本，不遞迴、不新增 Rule，不改原圖、固定 ID 或既有其他選單路徑。
                    if(rimEstablished)
                    {
                        var boundary=new HashSet<Point>();
                        bool Observable(int x,int y)=>nativeClient.Contains(x,y)&&!holes.Any(area=>area.Contains(x,y))&&excludedRules[y*width+x]==0;
                        foreach(var points in RegionChangeDetector.Components(new RegionChangeDetector.Feature {Width=width,Height=height,Pixels=pixels}))
                        {
                            var box=Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1);
                            if(caption.Any(area=>area.IntersectsWith(box))||!points.Any(p=>Observable(p.X,p.Y)&&!Foreign(p)))continue;
                            bool SamePhaseBackground(int x,int y,int dx,int dy)
                            {
                                if(!Observable(x,y))return false;
                                int sx=dx>0?box.Right+1:dx<0?box.Left-2:x,sy=dy>0?box.Bottom+1:dy<0?box.Top-2:y;
                                var colors=new List<Color>();
                                for(int nx=sx,ny=sy;Observable(nx,ny)&&pixels[ny*width+nx]==0;nx+=dx,ny+=dy)colors.Add(palette.Pixel(nx,ny));
                                for(int period=1;period*3<=colors.Count;period++)
                                {
                                    bool repeated=true;
                                    for(int at=period;at<colors.Count;at++)
                                        if(colors[at].ToArgb()!=colors[at%period].ToArgb()){repeated=false;break;}
                                    if(!repeated)continue;
                                    int offset=dx!=0?(x-sx)*dx:(y-sy)*dy;
                                    return palette.Pixel(x,y).ToArgb()==colors[(offset%period+period)%period].ToArgb();
                                }
                                return false;
                            }
                            bool Row(int y,int dy)=>Observable(box.Left,y)&&Enumerable.Range(box.Left,box.Width).All(x=>Observable(x,y)&&
                                palette.Pixel(x,y).ToArgb()==palette.Pixel(box.Left,y).ToArgb()&&SamePhaseBackground(x,y,0,dy));
                            bool Column(int x,int dx)=>Observable(x,box.Top)&&Enumerable.Range(box.Top,box.Height).All(y=>Observable(x,y)&&
                                palette.Pixel(x,y).ToArgb()==palette.Pixel(x,box.Top).ToArgb()&&SamePhaseBackground(x,y,dx,0));
                            bool top=Row(box.Top,-1),bottom=Row(box.Bottom-1,1),leftEdge=Column(box.Left,-1),rightEdge=Column(box.Right-1,1);
                            foreach(var point in points)
                                if(top&&point.Y==box.Top||bottom&&point.Y==box.Bottom-1||leftEdge&&point.X==box.Left||rightEdge&&point.X==box.Right-1)boundary.Add(point);
                        }
                        foreach(var point in boundary)pixels[point.Y*width+point.X]=0;
                    }
                }
            }
            return new RegionChangeDetector.Feature {Width=width,Height=height,Pixels=pixels,Colors=source.Colors,Luminance=source.Luminance,
                HasText=pixels.Count(p=>p!=0)>=12,Hash=Convert.ToHexString(SHA256.HashData(pixels)),
                TextAreas=source.TextAreas,SafeAreas=source.SafeAreas,GraphicAreas=source.GraphicAreas,ExcludedRules=excludedRules};
        }

        // 2026-10-09 Steve Peng：人物背景上的正文原會與場景連成大片，單一底色不足時無法建立文字特徵。
        // 只為失敗的自動模型區取局部亮／暗對比，仍須通過既有同列字形檢查；成功的原特徵不變。
        // 輸入為 Analyze 的亮度與模型座標；輸出為完整候選筆畫及支持極性，原圖不修改。
        // 積分表及驗證副本只在本次呼叫使用，不保存影格、不建立圖元樣本，未知筆畫不因驗證副本而刪除。
        internal static RegionChangeDetector.Feature TryLocalContrast(RegionChangeDetector.Feature source,
            TranslationRegion region, out string polarity)
        {
            polarity = string.Empty;
            if (source == null || source.HasText || region?.AutomaticallyDetected != true ||
                region.DetectorTextAreas == null || source.Luminance?.Length != source.Pixels.Length) return source;
            int width = source.Width, height = source.Height, stride = width + 1;
            var viewport = new Rectangle(0, 0, width, height);
            var boxes = (region.DetectorSafeAreas ?? region.DetectorTextAreas)
                .Select(area => Rectangle.Intersect(ProfileGeometry.ToScreen(area, viewport), viewport))
                .Where(box => box.Width > 0 && box.Height > 0).ToArray();
            if (boxes.Length == 0) return source;
            var holes = region.IgnoreAreas.Concat(region.MatchedGraphics ?? Array.Empty<RectangleF>()).ToArray();
            var ignored = new bool[source.Pixels.Length];
            var integral = new int[stride * (height + 1)];
            var counts = new int[integral.Length];
            for (int y = 0; y < height; y++)
            {
                int row = 0, count = 0;
                for (int x = 0; x < width; x++)
                {
                    // Analyze 未量測的忽略區亮度為 0；不能當成黑色背景拉低周圍均值。
                    var point = new PointF((x + .5f) / width, (y + .5f) / height);
                    bool skip = holes.Any(hole => hole.Contains(point)) ||
                        region.Kind == RegionKind.Menu && point.X < region.CursorWidth;
                    ignored[y * width + x] = skip;
                    if (!skip) { row += source.Luminance[y * width + x]; count++; }
                    integral[(y + 1) * stride + x + 1] = integral[y * stride + x + 1] + row;
                    counts[(y + 1) * stride + x + 1] = counts[y * stride + x + 1] + count;
                }
            }
            foreach (int direction in new[] { 1, -1 })
            {
                var pixels = new byte[source.Pixels.Length];
                bool supported = false;
                foreach (var box in boxes)
                {
                    int radius = Math.Max(3, box.Height / 2);
                    var local = new byte[box.Width * box.Height];
                    for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    {
                        if (ignored[y * width + x]) continue;
                        int left = Math.Max(box.Left, x - radius), right = Math.Min(box.Right, x + radius + 1);
                        int top = Math.Max(box.Top, y - radius), bottom = Math.Min(box.Bottom, y + radius + 1);
                        int sum = integral[bottom * stride + right] - integral[top * stride + right] -
                            integral[bottom * stride + left] + integral[top * stride + left];
                        int count = counts[bottom * stride + right] - counts[top * stride + right] -
                            counts[bottom * stride + left] + counts[top * stride + left];
                        if (count == 0) continue;
                        int mean = sum / count;
                        if ((source.Luminance[y * width + x] - mean) * direction <= region.BackgroundTolerance) continue;
                        local[(y - box.Top) * box.Width + x - box.Left] = 1;
                        pixels[y * width + x] = 1;
                    }
                    // 跨越行框上下邊界的背景只從結構驗證副本移除；完整候選 pixels 仍保留它的筆畫。
                    var evidence = new RegionChangeDetector.Feature { Width = box.Width, Height = box.Height,
                        Pixels = local, HasText = true, TextAreas = new[] { new RectangleF(0, 0, 1, 1) } };
                    foreach (var points in RegionChangeDetector.Components(evidence).ToArray())
                        if (points.Any(point => point.Y == 0) && points.Any(point => point.Y == box.Height - 1))
                            foreach (var point in points) local[point.Y * box.Width + point.X] = 0;
                    supported |= SelectAutomatic(evidence, requireRowSupport: true).HasText;
                }
                if (!supported || pixels.Count(pixel => pixel != 0) < 12) continue;
                polarity = direction > 0 ? "bright" : "dark";
                return new RegionChangeDetector.Feature { Width = width, Height = height, Pixels = pixels,
                    HasText = true, Hash = Convert.ToHexString(SHA256.HashData(pixels)),
                    Colors = source.Colors, Luminance = source.Luminance, GraphicAreas = source.GraphicAreas,
                    TextAreas = source.TextAreas, SafeAreas = source.SafeAreas };
            }
            return source;
        }

        internal static RegionChangeDetector.Feature Select(RegionChangeDetector.Feature source, TranslationRegion region = null,
            Action<Rectangle> graphicExcluded = null, bool holesOnly = false, Bitmap monitoredImage = null,
            (Bitmap Image,Rectangle TextBounds)? monitoredFrame=null,RegionChangeDetector.Feature rawFeature=null,
            bool wholeGraphicComponents=false,Action<Rectangle,int> confirmedGraphic=null,Action<string,object> analysisPhase=null)
        {
            if (source == null || !source.HasText) return source;
            var observation = source;
            if (monitoredImage != null) source = WithoutPanelRulesCore(source,region,monitoredImage,monitoredFrame,rawFeature);
            analysisPhase?.Invoke("text.select.source_rules.panel",new {monitored=monitoredImage!=null});
            // 2026-10-09 Steve Peng：模型安全框外的筆畫曾連到正文，使整個連筆詞被誤判成大型圖形。
            // 只在本次圖形判斷副本保留原子安全框；原特徵、已學圖元及 IgnoreAreas 的排除不變。
            var componentSource=source;
            var domain=new Rectangle(0,0,source.Width,source.Height);
            var atoms=region?.DetectorSafeAreas?.Select(area=>ProfileGeometry.ToScreen(area,domain)).ToArray()??Array.Empty<Rectangle>();
            if(region?.DetectorSafeAreas!=null&&!wholeGraphicComponents)
            {
                var local=(byte[])source.Pixels.Clone();
                for(int y=0;y<source.Height;y++)for(int x=0;x<source.Width;x++)
                    if(!ContainsPixel(atoms,x,y))local[y*source.Width+x]=0;
                componentSource=new RegionChangeDetector.Feature {Width=source.Width,Height=source.Height,Pixels=local,HasText=source.HasText};
            }
            var parts = RegionChangeDetector.Components(componentSource).Select(points => new
            {
                Points = points,
                Bounds = Rectangle.FromLTRB(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X) + 1, points.Max(p => p.Y) + 1)
            }).ToArray();
            var glyphs = parts.Where(p => p.Points.Count >= 4 && p.Bounds.Height >= 4 &&
                p.Bounds.Height <= source.Height * .65 && p.Bounds.Width <= p.Bounds.Height * 2.5 &&
                (p.Bounds.Width <= p.Bounds.Height * .4 || p.Points.Count < p.Bounds.Width * p.Bounds.Height * .82)).ToArray();
            var aligned = glyphs.Where(a => glyphs.Any(b => a != b && Aligned(a.Bounds, b.Bounds))).ToArray();
            int glyphHeight = aligned.Length >= 2 ? aligned.Select(p => p.Bounds.Height).OrderBy(h => h).ElementAt(aligned.Length / 2) : 0;
            // 2026-10-09 Steve Peng：碎筆畫的中位高度曾把同群連筆大字當成圖形挖除。
            // 只提高受支持行內圖形比較的字高：沿用 NN 相近高度與分行條件；原字高仍供離群框、卡片與分組使用。
            var supportedRows=atoms.Where(a=>atoms.Any(b=>a!=b && Math.Min(a.Height,b.Height)>=Math.Max(a.Height,b.Height)*.67 &&
                (a.Bottom<=b.Top || b.Bottom<=a.Top))).ToArray();
            var rowHeights=supportedRows.Select(a=>a.Height).OrderBy(h=>h).ToArray();
            int graphicHeight=rowHeights.Length>=2?Math.Max(glyphHeight,rowHeights[rowHeights.Length/2]):glyphHeight;
            analysisPhase?.Invoke("text.select.source_rules.components",new {parts_count=parts.Length,glyph_count=glyphs.Length,glyph_height=glyphHeight});
            var excluded = new List<Rectangle>();
            var graphicHeights=confirmedGraphic==null?null:new Dictionary<Rectangle,int>();
            var embeddedLetters = new List<(Rectangle Box, RegionChangeDetector.Feature Letters)>();
            if (glyphHeight > 0)
                foreach (var part in parts)
                {
                    // 同尺寸字形、卡片大字、標點不排除；至少同時超過文字字高與寬度才當圖像。
                    int referenceHeight=supportedRows.Any(row=>row.Contains(part.Bounds))?graphicHeight:glyphHeight;
                    bool large = part.Bounds.Height > referenceHeight * 2.1 && part.Bounds.Width > referenceHeight * 1.6 &&
                        part.Points.Count > (long)part.Bounds.Width * part.Bounds.Height * .5;
                    if (!large) continue;
                    // 頭像貼著卡片時兩者可能連通；先找內嵌矩形卡片的筆畫，不能將整張頭像留在覆蓋區。
                    if (TryNestedCardLetters(source, part.Bounds, glyphHeight, out var cardLetters))
                    {
                        excluded.Add(part.Bounds); embeddedLetters.Add((part.Bounds, cardLetters)); continue;
                    }
                    if (TryEmbeddedLetters(source, part.Bounds, out var letters))
                    {
                        excluded.Add(part.Bounds); embeddedLetters.Add((part.Bounds, letters)); continue;
                    }
                    var box = Rectangle.Intersect(Rectangle.Inflate(part.Bounds, 2, 2), new Rectangle(0, 0, source.Width, source.Height));
                    // 若圖像與獨立文字重疊，保留整個圖形，避免裁掉圖示／卡片上的可翻譯文字。
                    if (aligned.Any(p => box.Contains(p.Bounds))) continue;
                    excluded.Add(box);
                    if(graphicHeights!=null)graphicHeights[box]=referenceHeight;
                }
            analysisPhase?.Invoke("text.select.source_rules.large_graphics",new {excluded_count=excluded.Count,embedded_count=embeddedLetters.Count});
            // 2026-10-19 Steve Peng：只取既有圖形孔的呼叫不再重跑後半文字分群與hash；孔的特徵判斷及順序不變。
            if (holesOnly)
            {
                foreach (var box in excluded.Where(box => !embeddedLetters.Any(item => item.Box == box)))
                {
                    graphicExcluded?.Invoke(box);
                    if(graphicHeights?.TryGetValue(box,out int height)==true)confirmedGraphic(box,height);
                }
                return source;
            }
            var pixels = (byte[])source.Pixels.Clone();
            foreach (var box in excluded)
            {
                if(!embeddedLetters.Any(item=>item.Box==box))graphicExcluded?.Invoke(box);
                for (int y = box.Top; y < box.Bottom; y++) Array.Clear(pixels, y * source.Width + box.Left, box.Width);
            }
            foreach (var item in embeddedLetters)
                for (int y = 0; y < item.Box.Height; y++) for (int x = 0; x < item.Box.Width; x++)
                    if (item.Letters.Pixels[y * item.Box.Width + x] != 0) pixels[(item.Box.Y + y) * source.Width + item.Box.X + x] = 1;
            var remaining = new RegionChangeDetector.Feature
            {
                Width = source.Width, Height = source.Height, Pixels = pixels, Colors = source.Colors, Luminance = source.Luminance,
                ExcludedRules = source.ExcludedRules,
                // 2026-10-16 Steve Peng：既有頭像排除只清了分析遮罩，未傳到送圖及浮窗。
                // 監看對話保留已確認的大圖形孔；內嵌文字及單次手動翻譯沿用原結果。
                GraphicAreas = region.Kind==RegionKind.Dialogue&&(region.AutomaticallyDetected||region.BorderTemplate.Length>0)?
                    (source.GraphicAreas??Array.Empty<RectangleF>()).Concat(excluded.Where(box=>!embeddedLetters.Any(item=>item.Box==box))
                        .Select(box=>ProfileGeometry.ToRelative(box,new Rectangle(0,0,source.Width,source.Height)))).Distinct().ToArray():source.GraphicAreas,
                HasText = source.HasText && pixels.Count(p => p != 0) >= 12,
                Hash = Convert.ToHexString(SHA256.HashData(pixels))
            };
            // 列和大圖形分開後，保留文字群實際橫向邊界；濁點、標點和未知短筆畫跟同群一起保留。
            var kept = RegionChangeDetector.Components(remaining).Where(p => p.Count >= 2).Select(p =>
                Rectangle.FromLTRB(p.Min(v => v.X), p.Min(v => v.Y), p.Max(v => v.X) + 1, p.Max(v => v.Y) + 1)).ToList();
            var groups = new List<Rectangle>();
            int gap = Math.Max(4, glyphHeight > 0 ? glyphHeight * 2 : 16);
            analysisPhase?.Invoke("text.select.source_rules.remaining",new {kept_count=kept.Count,gap});
            // 2026-10-24 Steve Peng：原 RGB 的 CRT 暗列曾將同一段正文拆開，濁點落在兩段裁圖外。
            // 面板分隔與前段底色使用同次未清框分析；不把已清除的框線當成底色，也不擴大來源格。
            // 2026-11-12 Steve Peng：每個像素原先重讀 Bitmap 寬高，兩次 GDI+ 呼叫放大了框線掃描成本。
            // 同一次 Select 的原圖尺寸固定，沿用相同的整數換算與每一項面板檢查。
            var monitoredBounds = new Rectangle(Point.Empty, monitoredImage?.Size ?? Size.Empty);
            var panels = monitoredImage == null ? null : new TextPanelMap(monitoredImage, region.BackgroundTolerance,
                (x,y) => observation.Pixels[(int)((long)y * observation.Height / monitoredBounds.Height) * observation.Width +
                    (int)((long)x * observation.Width / monitoredBounds.Width)] != 0,
                (x,y) => source.ExcludedRules != null && source.ExcludedRules[
                    (int)((long)y * source.Height / monitoredBounds.Height) * source.Width +
                    (int)((long)x * source.Width / monitoredBounds.Width)] != 0);
            analysisPhase?.Invoke("text.select.source_rules.panel_map",new {has_panels=panels!=null});
            // 2026-11-02 Steve Peng：先量原矩形映射與已知排除掃描，記錄只活到本次Select返回，不共用判斷結果。
            var originalRanges=analysisPhase==null?null:new HashSet<Rectangle>();
            var mappingExamples=analysisPhase==null?null:new List<(Rectangle Input,Rectangle Mapped)>();
            int originalQueries=0,originalRepeats=0;
            Rectangle Original(Rectangle box)
            {
                if(originalRanges!=null){originalQueries++;if(!originalRanges.Add(box))originalRepeats++;}
                var mapped=ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(box, domain), monitoredBounds);
                if(mappingExamples!=null&&mappingExamples.Count<4)mappingExamples.Add((box,mapped));
                return mapped;
            }
            long separationTicks=0;int separationQueries=0;
            var panelCosts=analysisPhase==null?null:new Dictionary<string,(int Count,double Ms)>();
            var ruleQueries=analysisPhase==null?null:new List<(Rectangle Box,bool KnownOnly,bool Result,long Known,long Unknown)>();
            int ruleStarted=0;
            var fullPanelQueries=analysisPhase==null?null:new HashSet<(Rectangle,Rectangle)>();
            int fullPanelRepeats=0;
            void RuleMeasured(Rectangle box,bool knownOnly,bool? result,long known,long unknown)
            {if(result==null)ruleStarted++;else ruleQueries.Add((box,knownOnly,result.Value,known,unknown));}
            void PanelMeasured(string action,double ms)
            {panelCosts.TryGetValue(action,out var cost);panelCosts[action]=(cost.Count+1,cost.Ms+ms);}
            bool Separated(Rectangle left, Rectangle right)
            {
                long started=analysisPhase==null?0:Stopwatch.GetTimestamp();
                bool separated=excluded.Any(e => Rectangle.Union(left, right).IntersectsWith(e) && !(e.Contains(left) && e.Contains(right)));
                if(!separated&&panels!=null)
                {
                    var originalLeft=Original(left);var originalRight=Original(right);
                    if(fullPanelQueries!=null&&!fullPanelQueries.Add((originalLeft,originalRight)))fullPanelRepeats++;
                    separated=!panels.SamePanel(originalLeft,originalRight,measured:analysisPhase==null?null:PanelMeasured,
                        queryMeasured:analysisPhase==null?null:RuleMeasured);
                }
                if(analysisPhase!=null){separationTicks+=Stopwatch.GetTimestamp()-started;separationQueries++;}
                return separated;
            }
            int Row(Rectangle box) => region?.Kind != RegionKind.Menu ? 0 :
                Math.Max(0, region.RowEdges.FindLastIndex(edge => edge <= (box.Top + box.Height / 2f) / source.Height)) * (region.ColumnEdges.Count - 1) +
                Math.Max(0, region.ColumnEdges.FindLastIndex(edge => edge <= (box.Left + box.Width / 2f) / source.Width));
            try
            {
            foreach (var part in kept.OrderBy(p => p.Top).ThenBy(p => p.Left))
            {
                var matches = groups.Select((box, index) => (box, index)).Where(v =>
                    Rectangle.Inflate(v.box, gap, Math.Max(8, glyphHeight * 2)).IntersectsWith(part) &&
                    Row(v.box) == Row(part) &&
                    !Separated(v.box, part)).ToArray();
                if (matches.Length == 0) { groups.Add(part); continue; }
                Rectangle merged = part;
                foreach (var match in matches) merged = Rectangle.Union(merged, match.box);
                foreach (var match in matches.OrderByDescending(v => v.index)) groups.RemoveAt(match.index);
                groups.Add(merged);
            }
            // 沒有確定圖像將文字分隔時，整段對話沿用單一回覆；只有跨圖像才分成有 ID 的文字群。
            bool mergedAgain;
            do
            {
                mergedAgain = false;
                for (int i = 0; i < groups.Count && !mergedAgain; i++)
                    for (int j = i + 1; j < groups.Count; j++)
                    {
                        var combined = Rectangle.Union(groups[i], groups[j]);
                        if (Row(groups[i]) != Row(groups[j]) || Separated(groups[i], groups[j])) continue;
                        groups[i] = combined; groups.RemoveAt(j); mergedAgain = true; break;
                    }
            } while (mergedAgain);
            }
            finally
            {
            // 只在已啟用的分析紀錄加總；重疊統計與小量矩形例子在熱迴圈外，不多掃一次影像。
            if(analysisPhase!=null)
            {
            var distinctRules=new HashSet<(Rectangle,bool)>();int exactRepeats=0,overlapOnly=0;
            foreach(var query in ruleQueries)
            {
                if(distinctRules.Contains((query.Box,query.KnownOnly)))exactRepeats++;
                else
                {if(distinctRules.Any(q=>q.Item2==query.KnownOnly&&q.Item1.IntersectsWith(query.Box)))overlapOnly++;
                    distinctRules.Add((query.Box,query.KnownOnly));}
            }
            analysisPhase.Invoke("text.select.source_rules.grouping",new {groups_count=groups.Count,separation_queries=separationQueries,
                separation_ms=separationTicks*1000d/Stopwatch.Frequency,
                query_stats=new {started=ruleStarted,completed=ruleQueries.Count,incomplete=ruleStarted-ruleQueries.Count,
                    exact_range_repeats=exactRepeats,first_seen_overlapping_ranges=overlapOnly,distinct_ranges=distinctRules.Count,
                    full_panel_pair_repeats=fullPanelRepeats,distinct_panel_pairs=fullPanelQueries.Count,
                    original_mapping_requests=originalQueries,original_mapping_repeated_inputs=originalRepeats,
                    // 2026-11-02 Steve Peng：固定效能閘未過，已撤回局部遮罩查詢省算，僅保留診斷。
                    known_mask_reuses=0,known_mask_entries=0,
                    known_mask_pixel_visits=ruleQueries.Sum(q=>q.Known),unconfirmed_scan_pixel_visits=ruleQueries.Sum(q=>q.Unknown),
                    early_true=ruleQueries.Count(q=>q.Result),clear=ruleQueries.Count(q=>!q.Result),
                    scope="one_Select_invocation",input_width=source.Width,input_height=source.Height,
                    original_width=monitoredImage?.Width,original_height=monitoredImage?.Height,
                    excluded_mask_present=source.ExcludedRules!=null,background_tolerance=region.BackgroundTolerance,
                    mapping_examples=mappingExamples.Select(q=>new {input=q.Input,mapped=q.Mapped}).ToArray(),
                    query_examples=ruleQueries.Take(4).Select(q=>new {bounds=q.Box,known_only=q.KnownOnly,result=q.Result}).ToArray()},
                panel_costs=panelCosts?.ToDictionary(pair=>pair.Key,pair=>new {count=pair.Value.Count,elapsed_ms=pair.Value.Ms})});
            }
            }
            var client = new Rectangle(0, 0, source.Width, source.Height);
            var areas = groups.OrderBy(b => b.Top).ThenBy(b => b.Left).Select(b =>
                Rectangle.Intersect(Rectangle.Inflate(b, 4, 4), client)).Where(b => b.Width > 0 && b.Height > 0)
                .Select(b => ProfileGeometry.ToRelative(b, client)).ToArray();
            var result = new RegionChangeDetector.Feature
            {
                Width = remaining.Width, Height = remaining.Height, Pixels = remaining.Pixels, Colors = remaining.Colors, Luminance = remaining.Luminance,
                HasText = remaining.HasText, Hash = remaining.Hash, TextAreas = areas, GraphicAreas = remaining.GraphicAreas,
                ExcludedRules = remaining.ExcludedRules
            };
            if (region?.Kind == RegionKind.Menu)
                result = new RegionChangeDetector.Feature { Width=result.Width,Height=result.Height,Pixels=result.Pixels,
                    Colors=result.Colors,Luminance=result.Luminance,HasText=result.HasText,Hash=result.Hash,
                    TextAreas=MenuCells(region),SafeAreas=areas,GraphicAreas=result.GraphicAreas,ExcludedRules=result.ExcludedRules };
            // 固定格子包含空白項，不採用 SelectAutomatic 刪除空格後的 ID 排列。
            if (region?.AutomaticallyDetected == true)
            {
                var supported = SelectAutomatic(result);
                if (region.Kind != RegionKind.Menu) return supported;
                if (!supported.HasText) return new RegionChangeDetector.Feature { Width=result.Width,Height=result.Height,Pixels=result.Pixels,
                    Colors=result.Colors,Luminance=result.Luminance,HasText=false,Hash=result.Hash,TextAreas=result.TextAreas,
                    SafeAreas=result.SafeAreas,GraphicAreas=result.GraphicAreas,ExcludedRules=result.ExcludedRules };
            }
            return result;
        }

        // 2026-10-05 Steve Peng：原本自動文字群連卡片上的單一大字也會送出。
        // 自動群須有同列多字的排列與足夠橫向筆畫；少字／特殊群留給手動框選，正文整群仍完整保留。
        // 這是既有圖形結構檢查，不是 OCR 字數；不刪保存區域、原圖或快取，手動區域不套用。
        internal static RegionChangeDetector.Feature SelectAutomatic(RegionChangeDetector.Feature source, bool requireRowSupport = false, bool diagonal = false)
        {
            var client = new Rectangle(0, 0, source.Width, source.Height);
            var kept = new List<RectangleF>();
            foreach (var area in source.TextAreas)
            {
                var box = ProfileGeometry.ToScreen(area, client);
                // 留白使既有字高檢查不將緊貼文字的裁切當成整塊圖形；坐標只用於本機結構檢查。
                int margin = Math.Max(4, box.Height / 2), height = box.Height + margin * 2;
                var pixels = new byte[box.Width * height];
                for (int y = 0; y < box.Height; y++)
                    Array.Copy(source.Pixels, (box.Top + y) * source.Width + box.Left, pixels, (y + margin) * box.Width, box.Width);
                var group = new RegionChangeDetector.Feature { Width = box.Width, Height = height, Pixels = pixels, HasText = true };
                if (!SceneRegionDetector.HasTextStructure(group, requireRowSupport, diagonal)) continue;
                bool enough = SceneRegionDetector.TextRows(group, diagonal).Any(row =>
                {
                    int left = box.Width, right = -1;
                    for (int y = row.Top; y < row.Bottom; y++) for (int x = 0; x < box.Width; x++)
                        if (pixels[y * box.Width + x] != 0) { left = Math.Min(left, x); right = Math.Max(right, x); }
                    return right - left + 1 >= row.Height * 1.4;
                });
                if (enough) kept.Add(area);
            }
            if (kept.Count == source.TextAreas.Count) return source;
            var selected = new byte[source.Pixels.Length];
            foreach (var area in kept)
            {
                var box = ProfileGeometry.ToScreen(area, client);
                for (int y = box.Top; y < box.Bottom; y++) Array.Copy(source.Pixels, y * source.Width + box.Left, selected, y * source.Width + box.Left, box.Width);
            }
            return new RegionChangeDetector.Feature { Width = source.Width, Height = source.Height, Pixels = selected,
                Colors = source.Colors, Luminance = source.Luminance, TextAreas = kept,
                GraphicAreas = source.GraphicAreas, ExcludedRules = source.ExcludedRules,
                HasText = kept.Count > 0 && source.HasText, Hash = Convert.ToHexString(SHA256.HashData(selected)) };
        }

        private static bool Aligned(Rectangle left, Rectangle right)
        {
            int high = Math.Max(left.Height, right.Height), low = Math.Min(left.Height, right.Height);
            int gap = Math.Max(left.Left, right.Left) - Math.Min(left.Right, right.Right);
            return low >= high * .65 && gap >= -2 && gap <= high * 2 &&
                Math.Min(left.Bottom, right.Bottom) - Math.Max(left.Top, right.Top) >= low * .6;
        }

        // 2026-10-05 Steve Peng：卡片的大片底色會把內部大字包成同一連通區。
        // 少量亮度層次中的內部筆畫保守保留；多層次照片不靠此條件偽裝成文字。
        private static bool TryEmbeddedLetters(RegionChangeDetector.Feature source, Rectangle box, out RegionChangeDetector.Feature letters, bool borderedCard = false)
        {
            letters = null;
            if (source.Luminance == null) return false;
            var levels = new int[16];
            for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                levels[Luminance(source, x, y, borderedCard) / 16]++;
            int substantial = levels.Count(n => n > (long)box.Width * box.Height * .025);
            if (substantial < 2 || (!borderedCard && substantial > 3)) return false;
            int dominant = Array.IndexOf(levels, levels.Max()) * 16 + 8;
            var pixels = new byte[box.Width * box.Height];
            for (int y = 0; y < box.Height; y++) for (int x = 0; x < box.Width; x++)
                if (Math.Abs(Luminance(source, box.X + x, box.Y + y, borderedCard) - dominant) >= 40) pixels[y * box.Width + x] = 1;
            var nested = new RegionChangeDetector.Feature { Width = box.Width, Height = box.Height, Pixels = pixels, HasText = true };
            var candidates = RegionChangeDetector.Components(nested).Where(p => p.Count >= 4).Where(points =>
            {
                var glyph = Rectangle.FromLTRB(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X) + 1, points.Max(p => p.Y) + 1);
                return glyph.Height >= 3 && glyph.Height <= box.Height * (borderedCard ? 1 : .85) &&
                    glyph.Width >= glyph.Height * .25 && glyph.Width <= glyph.Height * 1.6 &&
                    points.Count < glyph.Width * glyph.Height * .8 && glyph.Left > (borderedCard ? -1 : 1) && glyph.Top > (borderedCard ? -1 : 1) &&
                    glyph.Right <= box.Width - (borderedCard ? 0 : 2) && glyph.Bottom <= box.Height - (borderedCard ? 0 : 2);
            }).ToArray();
            if (!SceneRegionDetector.HasTextStructure(nested) && !candidates.Any(p => p.Max(v => v.Y) - p.Min(v => v.Y) >= box.Height * .25)) return false;
            var selected = new byte[pixels.Length];
            foreach (var points in candidates) foreach (var point in points) selected[point.Y * box.Width + point.X] = 1;
            if (selected.Count(p => p != 0) < 12) return false;
            letters = new RegionChangeDetector.Feature { Width = box.Width, Height = box.Height, Pixels = selected, HasText = true };
            return true;
        }

        // 2026-10-05 Steve Peng：原本頭像與卡片共用連通區時只能保留或排除整塊。
        // 以同色平行邊與上下邊驗證內嵌矩形，再在矩形內找字形；恢復字形而非頭像或卡片外框。
        // 色相不指定遊戲配色，座標相對原特徵；沒有四邊或可辨識筆畫時不宣稱找到卡片。
        private static bool TryNestedCardLetters(RegionChangeDetector.Feature source, Rectangle graph, int glyphHeight,
            out RegionChangeDetector.Feature letters)
        {
            letters = null;
            if (source.Colors == null || source.Luminance == null) return false;
            var selected = new byte[graph.Width * graph.Height];
            int minimum = Math.Max(10, (int)Math.Ceiling(glyphHeight * 1.3));
            bool At(int x, int y, byte color) => x >= graph.Left && x < graph.Right && y >= graph.Top && y < graph.Bottom &&
                source.Colors[y * source.Width + x] == color;
            foreach (byte color in RegionChangeDetector.Components(source, separateColors: true)
                .Where(points => points.Count >= minimum && points.Any(p => graph.Contains(p)))
                .Select(points => source.Colors[points[0].Y * source.Width + points[0].X]).Where(c => c > 1).Distinct())
            {
                var sides = new List<Rectangle>();
                for (int x = graph.Left; x < graph.Right; x++)
                {
                    int start = -1;
                    for (int y = graph.Top; y <= graph.Bottom; y++)
                    {
                        bool ink = y < graph.Bottom && (At(x - 1, y, color) || At(x, y, color) || At(x + 1, y, color));
                        if (ink && start < 0) start = y;
                        if (ink || start < 0) continue;
                        if (y - start >= minimum)
                        {
                            var run = new Rectangle(x, start, 1, y - start);
                            int adjacent = sides.FindLastIndex(side => side.Right == x && Math.Abs(side.Top - start) <= 2 && Math.Abs(side.Bottom - y) <= 2);
                            if (adjacent >= 0) sides[adjacent] = Rectangle.Union(sides[adjacent], run); else sides.Add(run);
                        }
                        start = -1;
                    }
                }
                bool Horizontal(int left, int right, int y) => Enumerable.Range(left, right - left + 1).Count(x =>
                    At(x, y - 1, color) || At(x, y, color) || At(x, y + 1, color)) >= (right - left + 1) * .75;
                var edges = sides.Where(side => side.Width <= Math.Max(4, side.Height * .2)).ToArray();
                for (int i = 0; i < edges.Length; i++) for (int j = i + 1; j < edges.Length; j++)
                {
                    var left = edges[i]; var right = edges[j];
                    int l = left.Left + left.Width / 2, r = right.Left + right.Width / 2;
                    int top = Math.Max(left.Top, right.Top), bottom = Math.Min(left.Bottom, right.Bottom) - 1, height = bottom - top + 1;
                    if (height < minimum || height < Math.Max(left.Height, right.Height) * .8 || r - l < height * .6 || r - l > height * 2.5) continue;
                    int search = Math.Max(2, height / 8), first = -1, last = -1;
                    for (int y = Math.Max(graph.Top, top - 2); y <= Math.Min(bottom, top + search); y++)
                        if (Horizontal(l, r, y)) { first = y; break; }
                    for (int y = Math.Min(graph.Bottom - 1, bottom + 2); y >= Math.Max(first + minimum, bottom - search); y--)
                        if (Horizontal(l, r, y)) { last = y; break; }
                    if (first < 0 || last <= first + minimum) continue;
                    var interior = Rectangle.FromLTRB(l + 3, first + 3, r - 2, last - 2);
                    if (interior.Width < 8 || interior.Height < 8 || !TryEmbeddedLetters(source, interior, out var found, borderedCard: true)) continue;
                    for (int y = 0; y < interior.Height; y++) for (int x = 0; x < interior.Width; x++)
                        if (found.Pixels[y * interior.Width + x] != 0)
                            selected[(interior.Top - graph.Top + y) * graph.Width + interior.Left - graph.Left + x] = 1;
                }
            }
            if (selected.Count(p => p != 0) < 12) return false;
            letters = new RegionChangeDetector.Feature { Width = graph.Width, Height = graph.Height, Pixels = selected, HasText = true };
            return true;
        }

        private static int Luminance(RegionChangeDetector.Feature source, int x, int y, bool smooth)
        {
            if (!smooth) return source.Luminance[y * source.Width + x];
            int sum = 0, count = 0;
            for (int yy = Math.Max(0, y - 1); yy <= Math.Min(source.Height - 1, y + 1); yy++)
                for (int xx = Math.Max(0, x - 1); xx <= Math.Min(source.Width - 1, x + 1); xx++) { sum += source.Luminance[yy * source.Width + xx]; count++; }
            return sum / count;
        }

        internal static int ReplyCount(TranslationRegion region, IReadOnlyList<RectangleF> areas)
        {
            // 2026-10-08 Steve Peng：對話子框只限制安全送圖／繪製，不再拆開同一段落的翻譯；選單仍逐項配對。
            // 2026-10-16 Steve Peng：自動群跨越已確認面板時，各來源段落分別配對；手動及單一段落仍維持一段。
            return region.Kind == RegionKind.Menu ? MenuCells(region).Count :
                region.AutomaticallyDetected && region.DetectorTextAreas?.Count > 1 ? region.DetectorTextAreas.Count : 1;
        }

        // 2026-10-11 Steve Peng：原單欄列槽擴為固定列×欄格子，空白格仍有身份；不依當頁文字壓縮格子。
        // 輸入為已驗證的 0..1 分隔位置，輸出按列再按欄的原圖相對範圍。
        internal static IReadOnlyList<RectangleF> MenuCells(TranslationRegion region)
        {
            var cells = new List<RectangleF>();
            var columns = region.ColumnEdges ?? new List<float> { 0, 1 };
            for (int row = 0; row < region.RowEdges.Count - 1; row++)
                for (int column = 0; column < columns.Count - 1; column++)
                    cells.Add(new RectangleF(columns[column], region.RowEdges[row], columns[column + 1] - columns[column], region.RowEdges[row + 1] - region.RowEdges[row]));
            return cells;
        }

        // 已核對的雙欄可留真正空格，兩張裁圖與回貼沿同一組實體行的首末界。
        internal static bool HasSparseMenuColumns(int items,Func<int,bool> empty)
        {
            if(items<8||items%2!=0)return false;
            int left=0,right=0;
            for(int i=0;i<items;i+=2)
            {
                bool l=empty(i),r=empty(i+1);
                if(l&&r)return false;
                if(!l)left++;
                if(!r)right++;
            }
            return left>=3&&right>=3&&left+right<items;
        }

        internal static void AlignMenuColumnHeights(Rectangle[] columns)
        {
            int top=columns.Min(box=>box.Top),bottom=columns.Max(box=>box.Bottom);
            for(int i=0;i<columns.Length;i++)
                columns[i]=Rectangle.FromLTRB(columns[i].Left,top,columns[i].Right,bottom);
        }

        // 2026-10-13 Steve Peng：原格子及模型 bbox 曾同時決定送圖、起點及擦除，短 bbox 會留下原文字尾。
        // 輸入為 inner 原圖及相同 0..1 座標的安全／回覆／保護框；輸出按原 ID 的實際來源筆畫完整外接框。
        // Menu 保留固定列×欄及 Empty 空格；Dialogue 預設整段一框，多段提示只分配來源群，不裁短文字尾。
        // 空白或底色無法確認時回 Empty，不以整格替代；RGB 暫存只在此呼叫存在，不持有或修改原 Bitmap。
        internal static IReadOnlyList<RectangleF> SourceTextAreas(Bitmap image, TranslationRegion region,
            IReadOnlyList<RectangleF> safeAreas=null,IReadOnlyList<RectangleF> replyAreas=null,
            IReadOnlyList<RectangleF> protectedAreas=null,RegionChangeDetector.Feature sourceFeature=null, bool monitored = false)
        {
            if(region==null)throw new ArgumentNullException(nameof(region));
            // 2026-10-19 Steve Peng：自動整塊回覆由 LLM 提供欄位；浮窗重定位時採同一欄位提示，不退回固定 MenuCells。
            // 手動選單及未提供回覆範圍仍使用原固定格子；圖元、底色及游標孔仍沿用本函式既有檢查。
            var logical=monitored&&!region.AutomaticallyDetected&&region.Kind==RegionKind.Dialogue&&replyAreas==null&&sourceFeature?.TextAreas?.Count>0?
                sourceFeature.TextAreas:region.AutomaticallyDetected&&replyAreas?.Count>0?replyAreas:
                region.Kind==RegionKind.Menu?MenuCells(region):
                replyAreas?.Count>0?replyAreas:region.AutomaticallyDetected&&region.DetectorTextAreas?.Count>1?
                    region.DetectorTextAreas:new[]{new RectangleF(0,0,1,1)};
            var result=new RectangleF[logical.Count];
            if(image==null||image.Width<=0||image.Height<=0||result.Length==0)return result;
            var client=new Rectangle(Point.Empty,image.Size);
            var hints=logical.Select(area=>area.IsEmpty?Rectangle.Empty:
                Rectangle.Intersect(ProfileGeometry.ToScreen(area,client),client)).ToArray();
            var domains=hints.ToArray();
            if(region.Kind!=RegionKind.Menu)
                for(int i=0;i<hints.Length;i++)
                {
                    if(hints[i].IsEmpty)continue;
                    if(hints.Length==1){domains[i]=client;continue;}
                    var hint=hints[i];float x=hint.Left+hint.Width/2f,y=hint.Top+hint.Height/2f;
                    int left=0,right=client.Right,top=0,bottom=client.Bottom;bool ambiguous=false;
                    for(int j=0;j<hints.Length;j++)if(j!=i&&!hints[j].IsEmpty)
                    {
                        var other=hints[j];float ox=other.Left+other.Width/2f,oy=other.Top+other.Height/2f;
                        bool sameRow=Math.Abs(oy-y)<Math.Min(hint.Height,other.Height)/2f;
                        if(sameRow)
                        {
                            if(Math.Abs(ox-x)<1){ambiguous=true;break;}
                            int edge=(int)Math.Round((x+ox)/2);
                            if(ox<x)left=Math.Max(left,edge);else right=Math.Min(right,edge);
                        }
                        else
                        {
                            int edge=(int)Math.Round((y+oy)/2);
                            if(oy<y)top=Math.Max(top,edge);else bottom=Math.Min(bottom,edge);
                        }
                    }
                    domains[i]=ambiguous?Rectangle.Empty:Rectangle.FromLTRB(left,top,right,bottom);
                }
            // 2026-10-14 Steve Peng：原列格先裁斷字底，再把前項字尾當成下一項起點。
            // Menu 改掃完整欄內的字形群，以群的垂直中心分配原列 ID；不改分隔設定、安全框或圖元孔。
            // 各欄的字形列及外接框只在本次呼叫暫存；Dialogue 繼續使用原段落 domains。
            // 2026-10-15 Steve Peng：自動選單已有當頁原圖行界；整欄掃描曾被 CRT 雜點串成跨列來源。
            // 自動格子各自定位完整筆畫，手動登錄的跨列字形校正維持原行為。
            bool menu=region.Kind==RegionKind.Menu&&!region.AutomaticallyDetected;
            int columns=menu?(region.ColumnEdges?.Count??2)-1:0;
            var scanDomains=menu?Enumerable.Range(0,columns).Select(column=>
                new Rectangle(hints[column].Left,0,hints[column].Width,image.Height)).ToArray():domains;
            var sourceSafety=safeAreas??region.DetectorSafeAreas??region.DetectorTextAreas;
            if(sourceSafety==null)
            {
                var local=Analyze(image,region);
                if(local?.HasText!=true)return result;
                sourceSafety=local.SafeAreas??local.TextAreas;
            }
            // 2026-10-14 Steve Peng：已校準登錄內框仍有 1px 框線殘影，原被當成對話左界與字尾。
            // 僅排除該裁圖最外緣；一般手動翻譯沒有 BorderTemplate，自動來源也沿用原範圍。
            var sourceDomain=!region.AutomaticallyDetected&&region.BorderTemplate.Length>0?Rectangle.Inflate(client,-1,-1):client;
            // 2026-10-24 Steve Peng：合法 Top=0 標題已通過四角／同源幾何，固定內縮一像素仍會截掉首列。
            // 僅監看且有當次正向文字證據時保留頂列；框線仍由 Confirmed/ExcludedRules 排除，其他三邊不變。
            if(monitored&&sourceFeature?.HasText==true&&region.TextBounds.Top==0)sourceDomain=Rectangle.FromLTRB(
                sourceDomain.Left,client.Top,sourceDomain.Right,sourceDomain.Bottom);
            var atoms=(sourceSafety??new[]{new RectangleF(0,0,1,1)})
                .Where(area=>!area.IsEmpty).Select(area=>Rectangle.Intersect(ProfileGeometry.ToScreen(area,client),sourceDomain))
                .Where(area=>area.Width>0&&area.Height>0).ToArray();
            var protectedList=region.IgnoreAreas.Concat(region.MatchedGraphics??Array.Empty<RectangleF>()).ToList();
            if(protectedAreas!=null)protectedList.AddRange(protectedAreas);
            else if(region.CursorFeatures.Count>0)
                protectedList.AddRange(RegionChangeDetector.CursorAreas(RegionChangeDetector.Analyze(image,region),region));
            if(region.Kind==RegionKind.Menu)
            {
                if(region.CursorWidth>0)protectedList.Add(new RectangleF(0,0,region.CursorWidth,1));
                // 2026-10-24 Steve Peng：前導色塊猜測會把綠色正文編號 1 當箭頭，造成來源漏字。
                // 監看只信明確排除／當前圖元命中／已學游標；一次性手動原有路徑保持。
                if(!monitored)protectedList.AddRange(LeadingGraphics(image,logical,(region.ColumnEdges?.Count??2)-1,
                    Color.FromArgb(region.PanelColorArgb),region.BackgroundTolerance,includeClipped:true,
                    allowCrossRow:!region.AutomaticallyDetected));
            }
            var holes=protectedList.Where(area=>!area.IsEmpty).Distinct()
                .Select(area=>Rectangle.Intersect(ProfileGeometry.ToScreen(area,client),client)).ToArray();
            // 2026-10-16 Steve Peng：登錄選單的 CRT 網點曾串起整欄，使五個固定 ID 都歸到中間一列。
            // 只為本機定位重用既有 3x3 平均圖；送圖仍取原像素，單次手動翻譯及自動區域沿用原流程。
            // 2026-10-31 Steve Peng：S3 先分量同格式 clone 與逐列讀取成本；此分析圖不作送圖來源。
            // 診斷只記格式、stride 與時間，不記像素；RGB 陣列仍限本次同步呼叫使用。
            long copyStarted=Stopwatch.GetTimestamp();
            bool smoothedMenu=menu&&(region.BorderTemplate.Length>0||monitored);
            using var source=smoothedMenu?
                RegionChangeDetector.CreatePanelSample(image,smooth:true,maxWidth:image.Width,maxHeight:image.Height):
                image.Clone(client,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            long copied=Stopwatch.GetTimestamp();
            var data=source.LockBits(client,System.Drawing.Imaging.ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var rgb=new byte[source.Width*source.Height*3];
            try{for(int y=0;y<source.Height;y++)System.Runtime.InteropServices.Marshal.Copy(data.Scan0+y*data.Stride,rgb,y*source.Width*3,source.Width*3);}
            finally{source.UnlockBits(data);}
            long readCompleted=Stopwatch.GetTimestamp();
            if(DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("analysis.node",new {action="source.rgb_read",region_id=region.Id,
                    elapsed_ms=Stopwatch.GetElapsedTime(copyStarted,readCompleted).TotalMilliseconds,outcome="completed",
                    parameters=new {input_width=image.Width,input_height=image.Height,input_format=image.PixelFormat.ToString(),
                        output_format=source.PixelFormat.ToString(),stride=data.Stride,row_bytes=source.Width*3,
                        row_padding=Math.Abs(data.Stride)-source.Width*3,menu,monitored,
                        logical_count=result.Length,safe_atom_count=atoms.Length,protected_count=holes.Length,
                        clone_count=smoothedMenu?0:1,analysis_bitmap_created=1,
                        copy_method=smoothedMenu?"panel_sample":"clone",copy_ms=Stopwatch.GetElapsedTime(copyStarted,copied).TotalMilliseconds,
                        read_ms=Stopwatch.GetElapsedTime(copied,readCompleted).TotalMilliseconds}});
            int Pixel(int x,int y){int p=(y*source.Width+x)*3;return rgb[p]|rgb[p+1]<<8|rgb[p+2]<<16;}
            int Difference(int pixel,int background)=>Math.Max(Math.Abs((pixel&255)-(background&255)),
                Math.Max(Math.Abs((pixel>>8&255)-(background>>8&255)),Math.Abs((pixel>>16&255)-(background>>16&255))));
            int calibrated=region.PanelColorArgb&0xffffff;
            var confirmed=sourceFeature;
            var menuPanels=monitored&&menu?new TextPanelMap(source,region.BackgroundTolerance):null;
            // 2026-10-29 Steve Peng：手動監看對話的弱色字緣原被底色容差排除，緊裁時會遺失。
            // 沿用選單的原圖強筆畫補證；單次快捷、自動對話及未確認來源維持原判斷。
            var original=monitored&&sourceFeature?.HasText==true&&(region.Kind==RegionKind.Menu||
                region.Kind==RegionKind.Dialogue&&!region.AutomaticallyDetected&&region.BorderTemplate?.Length>0)?
                new TextPanelMap(image,region.BackgroundTolerance):null;
            for(int i=0;i<scanDomains.Length;i++)
            {
                var domain=Rectangle.Intersect(scanDomains[i],client);
                if(domain.Width<=0||domain.Height<=0)continue;
                bool Included(int x,int y)=>ContainsPixel(atoms,x,y)&&!ContainsPixel(holes,x,y);
                int majority=0,votes=0,total=0,exact=0,calibratedCount=0;
                for(int y=domain.Top;y<domain.Bottom;y++)for(int x=domain.Left;x<domain.Right;x++)if(Included(x,y))
                {int pixel=Pixel(x,y);if(votes==0)majority=pixel;votes+=pixel==majority?1:-1;total++;}
                if(total==0)continue;
                for(int y=domain.Top;y<domain.Bottom;y++)for(int x=domain.Left;x<domain.Right;x++)if(Included(x,y))
                {int pixel=Pixel(x,y);if(pixel==majority)exact++;if(Difference(pixel,calibrated)<=region.BackgroundTolerance)calibratedCount++;}
                // 2026-10-13 Steve Peng：CRT 原像素在安全框內沒有過半相同底色，已確認文字仍被另一套底色判斷擋住。
                // 底色可信時仍取完整 RGB 筆畫；否則只重用當次已確認前景，保留安全框、固定 ID 及所有圖元孔。
                // 前景遮罩只借用本次 Feature；沒有正向證據時保持 Empty，不取整個 ROI 充當文字。
                bool backgroundVerified=exact>total/2||calibratedCount>total/2;
                if(!backgroundVerified)
                {
                    confirmed??=Analyze(image,region);
                    if(confirmed?.HasText!=true||confirmed.Width<=0||confirmed.Height<=0||
                        confirmed.Pixels?.LongLength!=(long)confirmed.Width*confirmed.Height)continue;
                }
                int background=exact>total/2?majority:calibrated;
                // 本機平均圖不能拿原圖最亮 RGB 作底色，否則 CRT 暗列會串成整欄。
                // 只在監看選單重用當次平均圖的底色，仍須通過正向文字遮罩及安全框。
                if(menuPanels!=null){background=menuPanels.Background(domain).ToArgb()&0xffffff;backgroundVerified=true;}
                int left=domain.Right,top=domain.Bottom,right=domain.Left,bottom=domain.Top,ink=0;
                var bands=menu?new List<(Rectangle Bounds,int Ink)>():null;
                // 2026-10-23 Steve Peng：監看原先依 RGB 重找筆畫，把已清除的外框線重新送出。
                // 監看必須同時落在本次正向文字遮罩；單次快捷翻譯不傳 monitored，保持原裁切。
                bool Confirmed(int x,int y)
                {
                    if (!monitored || confirmed == null) return true;
                    int fx=(int)((long)x*confirmed.Width/image.Width),fy=(int)((long)y*confirmed.Height/image.Height);
                    if(confirmed.ExcludedRules!=null&&confirmed.ExcludedRules[fy*confirmed.Width+fx]!=0)return false;
                    int margin=confirmed.Width==image.Width&&confirmed.Height==image.Height?0:1;
                    for(int yy=Math.Max(0,fy-margin);yy<=Math.Min(confirmed.Height-1,fy+margin);yy++)
                        for(int xx=Math.Max(0,fx-margin);xx<=Math.Min(confirmed.Width-1,fx+margin);xx++)
                            if(confirmed.Pixels[yy*confirmed.Width+xx]!=0)return true;
                    return false;
                }
                // 2026-10-24 Steve Peng：去框後的緊框曾再裁掉 0012 原字旁的低幅 RGB 尾緣。
                // 不改前景門檻／分類，只保留原 bbox 已確認筆畫相鄰一像素、顏色介於該筆畫與原底色間的尾緣。
                // 僅監看 Menu 與已登錄手動對話的正向來源；沿用安全框、欄界及孔，一次聯集，不遞迴擴張。
                Rectangle CompleteBounds(Rectangle bounds)
                {
                    if(original==null||bounds.IsEmpty)return bounds;
                    var backgroundColor=original.Background(domain);var expanded=bounds;
                    var ring=Rectangle.Intersect(Rectangle.Inflate(bounds,1,1),domain);
                    int Delta(Color a,Color b)=>Math.Max(Math.Abs(a.R-b.R),Math.Max(Math.Abs(a.G-b.G),Math.Abs(a.B-b.B)));
                    bool Between(byte value,byte a,byte b)=>value>=Math.Min(a,b)&&value<=Math.Max(a,b);
                    bool Excluded(int x,int y)=>confirmed.ExcludedRules!=null&&confirmed.ExcludedRules[
                        (int)((long)y*confirmed.Height/image.Height)*confirmed.Width+(int)((long)x*confirmed.Width/image.Width)]!=0;
                    // 2026-10-25 Steve Peng：單一底色不能表示 CRT 交錯相位，原圖強字緣也可能未被前景遮罩保留。
                    // 原補邊未接受時，以框外已排除圖元的空白精確重複三週期取各點底色；原容差及強筆畫條件不變。
                    // 只補原 bbox 外一圈；seed/anchor 固定在原 bbox，空白可觀測域不當成正向文字或貼回範圍。
                    bool PatternAttached(int x,int y)
                    {
                        int dx=x<bounds.Left?-1:x>=bounds.Right?1:0,dy=dx!=0?0:y<bounds.Top?-1:1;
                        var observable=Rectangle.Intersect(domain,sourceDomain);
                        bool Phase(int px,int py,out Color background)
                        {
                            int sx=dx>0?bounds.Right+1:dx<0?bounds.Left-2:px,sy=dy>0?bounds.Bottom+1:dy<0?bounds.Top-2:py;
                            var colors=new List<Color>();
                            for(int nx=sx,ny=sy;observable.Contains(nx,ny)&&!ContainsPixel(holes,nx,ny)&&
                                !Excluded(nx,ny)&&!Confirmed(nx,ny);nx+=dx,ny+=dy)colors.Add(original.Pixel(nx,ny));
                            for(int period=1;period*3<=colors.Count;period++)
                            {
                                bool repeated=true;
                                for(int index=period;index<period*3;index++)
                                    if(colors[index].ToArgb()!=colors[index%period].ToArgb()){repeated=false;break;}
                                if(!repeated)continue;
                                int offset=dx!=0?(px-sx)*dx:(py-sy)*dy;
                                background=colors[(offset%period+period)%period];return true;
                            }
                            background=Color.Empty;return false;
                        }
                        bool Strong(int px,int py)=>Phase(px,py,out var background)&&Delta(original.Pixel(px,py),background)>region.BackgroundTolerance;
                        if(!Phase(x,y,out var candidateBackground))return false;
                        var candidate=original.Pixel(x,y);int candidateDelta=Delta(candidate,candidateBackground);
                        if(candidateDelta==0||candidateDelta>region.BackgroundTolerance)return false;
                        for(int sy=Math.Max(bounds.Top,y-1);sy<Math.Min(bounds.Bottom,y+2);sy++)
                            for(int sx=Math.Max(bounds.Left,x-1);sx<Math.Min(bounds.Right,x+2);sx++)
                            {
                                if(!Included(sx,sy)||Excluded(sx,sy)||!Strong(sx,sy))continue;
                                var seed=original.Pixel(sx,sy);
                                if(!Between(candidate.R,seed.R,candidateBackground.R)||!Between(candidate.G,seed.G,candidateBackground.G)||
                                    !Between(candidate.B,seed.B,candidateBackground.B))continue;
                                if(Confirmed(sx,sy))return true;
                                for(int ay=Math.Max(bounds.Top,sy-1);ay<Math.Min(bounds.Bottom,sy+2);ay++)
                                    for(int ax=Math.Max(bounds.Left,sx-1);ax<Math.Min(bounds.Right,sx+2);ax++)
                                        if(Included(ax,ay)&&!Excluded(ax,ay)&&Confirmed(ax,ay)&&Strong(ax,ay))return true;
                            }
                        return false;
                    }
                    for(int y=ring.Top;y<ring.Bottom;y++)for(int x=ring.Left;x<ring.Right;x++)
                    {
                        if(bounds.Contains(x,y)||!Included(x,y))continue;
                        int fx=(int)((long)x*confirmed.Width/image.Width),fy=(int)((long)y*confirmed.Height/image.Height);
                        if(confirmed.ExcludedRules!=null&&confirmed.ExcludedRules[fy*confirmed.Width+fx]!=0)continue;
                        var pixel=original.Pixel(x,y);int delta=Delta(pixel,backgroundColor);
                        bool attached=false;
                        bool legacyCandidate=delta>0&&delta<=region.BackgroundTolerance;
                        for(int yy=Math.Max(bounds.Top,y-1);legacyCandidate&&yy<Math.Min(bounds.Bottom,y+2)&&!attached;yy++)
                            for(int xx=Math.Max(bounds.Left,x-1);xx<Math.Min(bounds.Right,x+2);xx++)
                            {
                                if(!Included(xx,yy)||!Confirmed(xx,yy))continue;
                                var seed=original.Pixel(xx,yy);
                                if(Delta(seed,backgroundColor)<=region.BackgroundTolerance||
                                    !Between(pixel.R,seed.R,backgroundColor.R)||!Between(pixel.G,seed.G,backgroundColor.G)||
                                    !Between(pixel.B,seed.B,backgroundColor.B))continue;
                                attached=true;break;
                            }
                        if(!attached)attached=PatternAttached(x,y);
                        if(attached)expanded=Rectangle.Union(expanded,new Rectangle(x,y,1,1));
                    }
                    // 2026-10-25 Steve Peng：平均圖的鄰列筆畫曾把原生背景首末列帶入來源框。
                    // 保留原掃描包絡與弱尾補齊；只收掉原圖兩軸週期都可證的整條背景邊，不改 Feature、原圖或 guard。
                    // ponytail: 僅同尺寸監看 Menu 的原始首末邊各查一次；縮放或多圈背景先保留，待有反例再擴充。
                    bool NativeBackgroundRow(int edgeY)
                    {
                        var observable=Rectangle.Intersect(domain,sourceDomain);
                        int edgeLeft=expanded.Left,edgeRight=expanded.Right;
                        if(edgeLeft>=edgeRight||!observable.Contains(edgeLeft,edgeY)||!observable.Contains(edgeRight-1,edgeY))return false;
                        bool Blocked(int px,int py)=>ContainsPixel(holes,px,py)||Excluded(px,py);
                        bool Blank(int px,int py)=>observable.Contains(px,py)&&!Blocked(px,py)&&!Confirmed(px,py);
                        Color Predict(Color[] pattern,int period,int offset)=>pattern[(offset%period+period)%period];
                        bool Learn(int sampleX,int sampleY,int stepX,int stepY,bool verifyBlank,out Color[] pattern,out int period)
                        {
                            var colors=new List<Color>();
                            for(int px=sampleX,py=sampleY;Blank(px,py);px+=stepX,py+=stepY)
                            {
                                if(verifyBlank&&!Witness(px,py))break;
                                colors.Add(original.Pixel(px,py));
                            }
                            for(int size=1;size*3<=colors.Count;size++)
                            {
                                bool repeated=true;
                                for(int sampleIndex=size;sampleIndex<colors.Count;sampleIndex++)
                                    if(colors[sampleIndex].ToArgb()!=colors[sampleIndex%size].ToArgb()){repeated=false;break;}
                                if(repeated){pattern=colors.Take(size).ToArray();period=size;return true;}
                            }
                            pattern=null;period=0;return false;
                        }
                        bool Witness(int px,int py)
                        {
                            bool up=Learn(px,py-2,0,-1,false,out var above,out int upPeriod),
                                down=Learn(px,py+2,0,1,false,out var below,out int downPeriod);
                            if(!up&&!down)return false;
                            var expected=up?Predict(above,upPeriod,-2):Predict(below,downPeriod,-2);
                            if(up&&down&&expected.ToArgb()!=Predict(below,downPeriod,-2).ToArgb())return false;
                            return original.Pixel(px,py).ToArgb()==expected.ToArgb();
                        }
                        int leftSample=edgeLeft-2,rightSample=edgeRight+1;
                        if(!Learn(leftSample,edgeY,-1,0,true,out var leftPattern,out int leftPeriod)||
                            !Learn(rightSample,edgeY,1,0,true,out var rightPattern,out int rightPeriod))return false;
                        for(int px=edgeLeft;px<edgeRight;px++)
                        {
                            if(Blocked(px,edgeY))return false;
                            var expected=Predict(leftPattern,leftPeriod,leftSample-px);
                            if(expected.ToArgb()!=Predict(rightPattern,rightPeriod,px-rightSample).ToArgb()||
                                original.Pixel(px,edgeY).ToArgb()!=expected.ToArgb())return false;
                        }
                        return true;
                    }
                    if(region.Kind==RegionKind.Menu&&confirmed.Width==image.Width&&confirmed.Height==image.Height&&expanded.Height>1)
                    {
                        // 兩個旗標都讀原 expanded；不以已收掉的列作證，也不重新掃描而丟掉框內原筆畫。
                        bool topBackground=NativeBackgroundRow(expanded.Top),bottomBackground=NativeBackgroundRow(expanded.Bottom-1);
                        int firstRow=expanded.Top+(topBackground?1:0),lastRow=expanded.Bottom-(bottomBackground?1:0);
                        if(firstRow<lastRow)expanded=Rectangle.FromLTRB(expanded.Left,firstRow,expanded.Right,lastRow);
                    }
                    return expanded;
                }
                for(int y=domain.Top;y<domain.Bottom;y++)
                {
                    int rowLeft=domain.Right,rowRight=domain.Left,rowInk=0;
                    for(int x=domain.Left;x<domain.Right;x++)
                        if(Included(x,y)&&Confirmed(x,y)&&(backgroundVerified?Difference(Pixel(x,y),background)>region.BackgroundTolerance:
                            confirmed.Pixels[(int)((long)y*confirmed.Height/image.Height)*confirmed.Width+
                                (int)((long)x*confirmed.Width/image.Width)]!=0))
                        {rowLeft=Math.Min(rowLeft,x);rowRight=Math.Max(rowRight,x+1);rowInk++;}
                    if(rowInk==0)continue;
                    left=Math.Min(left,rowLeft);top=Math.Min(top,y);right=Math.Max(right,rowRight);bottom=y+1;ink+=rowInk;
                    if(!menu)continue;
                    var rowBox=Rectangle.FromLTRB(rowLeft,y,rowRight,y+1);
                    if(bands.Count>0&&bands[^1].Bounds.Bottom==y)
                        bands[^1]=(Rectangle.Union(bands[^1].Bounds,rowBox),bands[^1].Ink+rowInk);
                    else bands.Add((rowBox,rowInk));
                }
                if(!menu)
                {
                    if(ink>=2&&right>left&&bottom>top)
                        result[i]=ProfileGeometry.ToRelative(CompleteBounds(Rectangle.FromLTRB(left,top,right,bottom)),client);
                    continue;
                }
                // 濁點等分離小筆畫只併入最近、同 X 範圍且間距小的相鄰主字群，避免移到前一項。
                for(int b=0;b<bands.Count;b++)
                {
                    var mark=bands[b];int target=-1,nearest=int.MaxValue;
                    for(int adjacent=Math.Max(0,b-1);adjacent<=Math.Min(bands.Count-1,b+1);adjacent++)
                    {
                        if(adjacent==b)continue;
                        var body=bands[adjacent].Bounds;
                        int gap=adjacent<b?mark.Bounds.Top-body.Bottom:body.Top-mark.Bounds.Bottom;
                        if(mark.Bounds.Height*2>body.Height||gap>Math.Max(1,body.Height/4)||
                            mark.Bounds.Left>=body.Right||mark.Bounds.Right<=body.Left||gap>=nearest)continue;
                        target=adjacent;nearest=gap;
                    }
                    if(target<0)continue;
                    bands[target]=(Rectangle.Union(bands[target].Bounds,mark.Bounds),bands[target].Ink+mark.Ink);
                    bands.RemoveAt(b);b=-1;
                }
                int rows=logical.Count/columns;
                var rowBounds=new Rectangle[rows];var rowCounts=new int[rows];
                foreach(var band in bands)
                {
                    float center=(band.Bounds.Top+band.Bounds.Bottom)/2f;
                    for(int row=0;row<rows;row++)
                    {
                        var cell=hints[row*columns+i];
                        if(cell.IsEmpty||center<cell.Top||center>=cell.Bottom)continue;
                        rowBounds[row]=rowBounds[row].IsEmpty?band.Bounds:Rectangle.Union(rowBounds[row],band.Bounds);
                        rowCounts[row]+=band.Ink;break;
                    }
                }
                for(int row=0;row<rows;row++)if(rowCounts[row]>=2&&!rowBounds[row].IsEmpty)
                    result[row*columns+i]=ProfileGeometry.ToRelative(CompleteBounds(rowBounds[row]),client);
            }
            return result;
        }

        internal static bool SameAreas(IReadOnlyList<RectangleF> left, IReadOnlyList<RectangleF> right)
            => left == null || right == null ? left == null && right == null : left.SequenceEqual(right);

        // 2026-10-11 Steve Peng：初次選單的前導圖元可能被模型文字框包含，尚未學到游標時會被背景擦掉。
        // 輸入為完整原圖、按列再按欄的候選格子及底色；三列正文左界一致，且獨立前導圖形有三角輪廓或異色才保護。
        // 回傳原圖相對矩形，只供本次分類及排字遮罩使用；不修改 Bitmap、CursorWidth、CursorFeatures 或保存圖元。
        internal static IReadOnlyList<RectangleF> LeadingGraphics(Bitmap image, IReadOnlyList<RectangleF> cells,
            int columns, Color panel, int tolerance, bool includeClipped=false, bool allowCrossRow=false,
            IReadOnlyList<RectangleF> textAtoms=null,RegionChangeDetector.Feature currentFeature=null,bool coloredOnly=false,
            Action<Rectangle,string,double,string> roleEvidence=null,bool allowIsolatedMonochromeLead=false)
        {
            var result = new List<RectangleF>();
            if (image == null || cells == null || columns < 1 || cells.Count % columns != 0 ||
                cells.Count / columns < 3&&textAtoms==null || cells.Count > 100) return result;
            var feature = currentFeature??RegionChangeDetector.Analyze(image, new TranslationRegion { PanelColorArgb = panel.ToArgb(),
                BackgroundTolerance = tolerance, DetectorTextAreas = new List<RectangleF> { new(0,0,1,1) } });
            if (!feature.HasText) return result;
            var domain = new Rectangle(0,0,feature.Width,feature.Height);
            // 2026-10-13 Steve Peng：不限色連通範圍會把彩色箭頭與首字黏連，裁切邊角也曾被誤當游標。
            // 原範圍確認至少三列正文；分色範圍補充完整彩色箭頭，輸出本次相對圖元孔。
            // includeClipped 只為擦除／繪製保護彩色邊角；預設只回完整游標，維持 Scene 分類呼叫的正向證據。
            // Feature 與連通點只供本次同步判斷，不保存原圖或變更已學游標特徵。
            (List<Point> Points,Rectangle Bounds,byte Color)[] localParts(bool separateColors) =>
                RegionChangeDetector.Components(feature,separateColors).Where(points=>points.Count>=8).Select(points=>(
                    Points:points,Bounds:Rectangle.FromLTRB(points.Min(p=>p.X),points.Min(p=>p.Y),points.Max(p=>p.X)+1,points.Max(p=>p.Y)+1),
                    Color:points.GroupBy(p=>feature.Colors[p.Y*feature.Width+p.X]).OrderByDescending(group=>group.Count()).First().Key)).ToArray();
            var parts=localParts(false);
            var graphicParts=parts.Concat(localParts(true).Where(part=>part.Color>1)).ToArray();
            // 2026-10-14 Steve Peng：登錄選單的字形跨過列線時，原完整包含判斷漏掉整列，游標也無法定位。
            // 監控以字形中心分列，左右仍須留在同欄；一般手動翻譯及自動分類沿用原判斷。
            bool InCell(Rectangle cell,Rectangle box)=>cell.Contains(box)||allowCrossRow&&
                box.Left>=cell.Left&&box.Right<=cell.Right&&cell.Contains(new Point(box.Left+box.Width/2,box.Top+box.Height/2));
            bool Triangle(IReadOnlyList<Point> points,Rectangle box)
            {
                if (box.Width<box.Height*.25 || box.Width>box.Height*1.5 || points.Count<(long)box.Width*box.Height*.3) return false;
                // 2026-10-11 Steve Peng：普通中文字的外接輪廓可能像三角形；寬掃描列還須連續填滿，避免正文被當成箭頭。
                // 保留本次 BackgroundTolerance；不以提高門檻刪除細筆畫，僅補上實心前導三角的正面證據。
                if (points.GroupBy(point=>point.Y).Any(row=>{
                    int span=row.Max(point=>point.X)-row.Min(point=>point.X)+1;
                    return span>=box.Width*.5 && row.Count()<span*.8;
                })) return false;
                (int Left,int Right) Band(double from,double to)
                {
                    var rows=points.Where(p=>p.Y>=box.Top+box.Height*from && p.Y<box.Top+box.Height*to)
                        .GroupBy(p=>p.Y).Select(row=>(Left:row.Min(p=>p.X),Right:row.Max(p=>p.X)+1)).ToArray();
                    if(rows.Length==0)return (box.Right,box.Left);
                    return (rows.Select(row=>row.Left).Order().ElementAt(rows.Length/2),
                        rows.Select(row=>row.Right).Order().ElementAt(rows.Length/2));
                }
                var top=Band(.1,.25);var middle=Band(.4,.6);var bottom=Band(.75,.9);
                int width=middle.Right-middle.Left;
                return width>=box.Width*.8 && top.Right-top.Left<=width*.8 && bottom.Right-bottom.Left<=width*.8 &&
                    Math.Abs(top.Left-middle.Left)<=box.Width*.2 && Math.Abs(bottom.Left-middle.Left)<=box.Width*.2 &&
                    top.Right<=middle.Right-box.Width*.18 && bottom.Right<=middle.Right-box.Width*.18;
            }
            // 2026-10-26 Steve Peng：首次監看尚未學游標；舊異色前導猜測會誤刪綠色數字1。
            // 監看只接受原三角輪廓全部條件，且當前NN同列必須有右側正文；不以異色單獨作證。
            // 此正向證據使用緊裁前RGB，不修改已學特徵；原非監看三列／異色分支保持。
            if(textAtoms!=null)
            {
                var atoms=textAtoms.Where(a=>!a.IsEmpty).Select(a=>ProfileGeometry.ToScreen(a,domain)).ToArray();
                // CRT把同一實心箭頭分到數個色群；只重合其行包絡內已存在的RGB前景，不補背景點或放寬實心門檻。
                // 彩色箭頭以同色輪廓定界，不能把相連的黑色首字弱邊併入其包絡。
                bool threeTextRows=cells.Count/columns>=3;
                var isolatedRow=allowIsolatedMonochromeLead&&atoms.Length==1?atoms[0]:Rectangle.Empty;
                var leading=localParts(true).Where(part=>part.Color>1).Concat(parts.Where(part=>part.Color<=1&&
                    (!coloredOnly&&threeTextRows||!isolatedRow.IsEmpty)))
                    .Select(part=>(part.Bounds,part.Color,Points:part.Points.GroupBy(p=>p.Y).SelectMany(row=>
                        Enumerable.Range(row.Min(p=>p.X),row.Max(p=>p.X)-row.Min(p=>p.X)+1)
                            .Where(x=>feature.Pixels[row.Key*feature.Width+x]!=0).Select(x=>new Point(x,row.Key))).ToList()));
                int Direction(IReadOnlyList<Point> points,Rectangle box)
                {
                    for(int turn=0;turn<4;turn++)
                    {
                        var rotated=points.Select(p=>{int x=p.X-box.Left,y=p.Y-box.Top;return turn switch{
                            1=>new Point(y,box.Width-1-x),2=>new Point(box.Width-1-x,box.Height-1-y),
                            3=>new Point(box.Height-1-y,x),_=>new Point(x,y)};}).ToArray();
                        var bounds=new Rectangle(Point.Empty,turn%2==0?box.Size:new Size(box.Height,box.Width));
                        if(Triangle(rotated,bounds))return turn;
                    }
                    return -1;
                }
                foreach(var part in leading)
                {
                    bool isolatedLead=part.Color<=1&&(coloredOnly||!threeTextRows);
                    // 2026-11-28 Steve Peng：自動單列可能把同色指標含入文字框，導致清底覆蓋指標。
                    // 同幀確認實心尖端、完整前導輪廓、右側留白及後續筆畫，再沿用既有送圖與繪製保護。
                    if(isolatedLead)
                    {
                        var box=part.Bounds;
                        int gap=Math.Max(2,(int)Math.Ceiling(box.Height*.08));
                        int after=box.Right+gap;
                        if(!isolatedRow.Contains(box)||after>=isolatedRow.Right||
                            !RegionCursorAnalysis.IsPointer(part.Points,box))continue;
                        bool separated=true;
                        for(int y=isolatedRow.Top;y<isolatedRow.Bottom&&separated;y++)
                            for(int x=isolatedRow.Left;x<after;x++)
                                if(!box.Contains(x,y)&&feature.Pixels[y*feature.Width+x]!=0){separated=false;break;}
                        if(!separated||parts.Where(other=>other.Bounds.Left>=after&&isolatedRow.Contains(other.Bounds)&&
                            other.Bounds.Height>=box.Height*.5&&
                            Math.Min(other.Bounds.Bottom,box.Bottom)-Math.Max(other.Bounds.Top,box.Top)>=box.Height*.5)
                            .Take(2).Count()!=2)continue;
                    }
                    int direction=Direction(part.Points,part.Bounds);
                    if(direction<0||isolatedLead&&direction!=0)continue;
                    // 已知欄界內取正文支持，不能用另一欄的文字替本欄圖案作證。
                    var column=cells.Take(columns).Select(a=>ProfileGeometry.ToScreen(a,domain)).FirstOrDefault(a=>
                        part.Bounds.Left+part.Bounds.Width/2>=a.Left&&part.Bounds.Left+part.Bounds.Width/2<a.Right);
                    if(isolatedLead||atoms.Any(atom=>atom.Left>=column.Left&&atom.Right<=column.Right&&
                        (direction==0?atom.Right>part.Bounds.Right:atom.Left<part.Bounds.Left||atom.Top<part.Bounds.Top)&&part.Bounds.Height>=atom.Height*.5&&
                        part.Bounds.Height<=atom.Height*1.6&&part.Bounds.Width<=atom.Height*2&&
                        (Math.Min(atom.Bottom,part.Bounds.Bottom)-Math.Max(atom.Top,part.Bounds.Top)>=part.Bounds.Height*.5||
                            direction!=0&&atom.Bottom<=part.Bounds.Top&&part.Bounds.Top-atom.Bottom<=atom.Height)))
                    {
                        // 2026-11-10 Steve Peng：原輪廓只要求旁邊有字，字內的三角筆畫也會通過。
                        // 先在原色連通點及未扣洞文字框核對整個候選。前導／末端只碰邊時仍可沿用既有證據。
                        double textSupport = 0;
                        foreach (var atom in isolatedLead?Array.Empty<Rectangle>():atoms)
                        {
                            if (atom.Left < column.Left || atom.Right > column.Right || !atom.IntersectsWith(part.Bounds)) continue;
                            int shoulder = Math.Max(2, atom.Height / 8);
                            bool insideBody = part.Bounds.Left >= atom.Left + shoulder && part.Bounds.Right <= atom.Right - shoulder;
                            if (!insideBody) continue;
                            double covered = (double)part.Points.Count(atom.Contains) / part.Points.Count;
                            textSupport = Math.Max(textSupport, covered);
                        }
                        if (textSupport >= .5)
                        {
                            roleEvidence?.Invoke(part.Bounds, textSupport >= .8 ? "Text" : "Ambiguous",
                                textSupport, "triangle_inside_uncut_text_atom");
                            continue;
                        }
                        // 右側緊鄰正文；不能把前導箭頭的兩像素擦除邊距伸進首字弱邊。
                        var box=Rectangle.FromLTRB(Math.Max(domain.Left,part.Bounds.Left-2),Math.Max(domain.Top,part.Bounds.Top-2),
                            part.Bounds.Right,Math.Min(domain.Bottom,part.Bounds.Bottom+2));
                        if(box.Width>0&&box.Height>0)
                        {
                            roleEvidence?.Invoke(box, "Graphic", textSupport,
                                isolatedLead?"separated_monochrome_leading_triangle":"triangle_at_text_edge");
                            result.Add(ProfileGeometry.ToRelative(box,domain));
                        }
                    }
                }
                return result.Distinct().ToArray();
            }
            for(int column=0;column<columns;column++)
            {
                var body=new List<(int Left,int Height,byte Color)>();
                for(int row=0;row<cells.Count/columns;row++)
                {
                    var cell=ProfileGeometry.ToScreen(cells[row*columns+column],domain);
                    var letters=parts.Where(part=>InCell(cell,part.Bounds) && part.Bounds.Height>=Math.Max(6,cell.Height*.25) &&
                        part.Bounds.Height<=cell.Height*.9 && part.Bounds.Width<=part.Bounds.Height*2.5 &&
                        !Triangle(part.Points,part.Bounds)).OrderBy(part=>part.Bounds.Left).ToArray();
                    var pairs=letters.Where(a=>letters.Any(b=>a!=b && a.Bounds.Right<=b.Bounds.Left &&
                        b.Bounds.Left-a.Bounds.Right<=Math.Max(a.Bounds.Height,b.Bounds.Height)*2 &&
                        Math.Min(a.Bounds.Height,b.Bounds.Height)>=Math.Max(a.Bounds.Height,b.Bounds.Height)*.6 &&
                        Math.Min(a.Bounds.Bottom,b.Bounds.Bottom)-Math.Max(a.Bounds.Top,b.Bounds.Top)>=Math.Min(a.Bounds.Height,b.Bounds.Height)*.5)).ToArray();
                    if(pairs.Length==0)continue;
                    var first=pairs[0];
                    body.Add((first.Bounds.Left,first.Bounds.Height,first.Color));
                }
                if(body.Count<3)continue;
                int left=body.Select(item=>item.Left).Order().ElementAt(body.Count/2);
                int height=body.Select(item=>item.Height).Order().ElementAt(body.Count/2);
                var aligned=body.Where(item=>Math.Abs(item.Left-left)<=Math.Max(3,height*.35)).ToArray();
                if(aligned.Length<3)continue;
                byte textColor=aligned.GroupBy(item=>item.Color).OrderByDescending(group=>group.Count()).First().Key;
                for(int row=0;row<cells.Count/columns;row++)
                {
                    var cell=ProfileGeometry.ToScreen(cells[row*columns+column],domain);
                    foreach(var part in graphicParts.Where(part=>InCell(cell,part.Bounds) && part.Bounds.Right<=left-2 &&
                        part.Bounds.Height<=height*1.6 && part.Bounds.Width<=height*2))
                    {
                        var padded=Rectangle.Inflate(part.Bounds,2,2);
                        bool interior=padded.Left>domain.Left && padded.Top>domain.Top &&
                            padded.Right<domain.Right && padded.Bottom<domain.Bottom;
                        // 彩色截斷邊角只作保護孔；正常黑色正文碰到邊界時仍是正文，不能當成圖元。
                        bool clipped=includeClipped && part.Color>1 && part.Color!=textColor &&
                            (part.Bounds.Left==domain.Left || part.Bounds.Top==domain.Top ||
                                part.Bounds.Right==domain.Right || part.Bounds.Bottom==domain.Bottom);
                        if(!clipped && (!interior || part.Bounds.Height<height*.5 || part.Bounds.Width<height*.25 ||
                            !(Triangle(part.Points,part.Bounds) || part.Color>1 && part.Color!=textColor)))continue;
                        // 2026-10-15 Steve Peng：原只讓正文跨列，第一列箭頭碰到列線仍被漏掉或裁成半個。
                        // 登錄監控以箭頭中心歸列並保留完整輪廓，左右仍限同欄；一般手動翻譯沿用原列框。
                        var box=Rectangle.Intersect(padded,allowCrossRow?new Rectangle(cell.Left,domain.Top,cell.Width,domain.Height):cell);
                        result.Add(ProfileGeometry.ToRelative(box,domain));
                    }
                }
            }
            return result.Distinct().ToArray();
        }

        // 2026-10-11 Steve Peng：固定選單格子原被當成小變動支撐範圍，空白處新增字元會被整格面積稀釋。
        // 只供監看容忍判斷：取固定基準各文字範圍內的現有筆畫聯集與原 4px 邊距；不改 ID、送圖或浮窗遮罩。
        // 輸入為本次基準特徵，輸出為其相對座標；只建立本次矩形清單，不保存圖片或擴大 SafeAreas。
        internal static IReadOnlyList<RectangleF> ObservationAreas(RegionChangeDetector.Feature source)
        {
            var areas = new List<RectangleF>();
            if (source?.Pixels == null || source.Width <= 0 || source.Height <= 0) return areas;
            var domain = new Rectangle(0, 0, source.Width, source.Height);
            foreach (var logical in source.TextAreas ?? Array.Empty<RectangleF>())
            {
                var box = Rectangle.Intersect(ProfileGeometry.ToScreen(logical, domain), domain);
                int left = box.Right, top = box.Bottom, right = box.Left, bottom = box.Top;
                for (int y = box.Top; y < box.Bottom; y++) for (int x = box.Left; x < box.Right; x++)
                    if (source.Pixels[y * source.Width + x] != 0)
                    { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x + 1); bottom = Math.Max(bottom, y + 1); }
                if (right <= left || bottom <= top) continue;
                var support = Rectangle.Intersect(Rectangle.Inflate(Rectangle.FromLTRB(left, top, right, bottom), 4, 4), domain);
                areas.Add(ProfileGeometry.ToRelative(support, domain));
            }
            return areas;
        }

        internal static bool SameRowMapping(RegionChangeDetector.Feature left, RegionChangeDetector.Feature right)
        {
            if (left == null || right == null || left.Width != right.Width || left.Height != right.Height) return false;
            var a=left.TextAreas; var b=right.TextAreas;
            if(a==null||b==null)return a==null&&b==null;
            if(a.Count!=b.Count)return false;
            if(a.Count<2)return true;
            var domain=new Rectangle(0,0,left.Width,left.Height);
            for(int i=0;i<a.Count;i++)
            {
                var old=ProfileGeometry.ToScreen(a[i],domain);var current=ProfileGeometry.ToScreen(b[i],domain);
                var common=Rectangle.Intersect(old,current);
                if(common.IsEmpty)return false;
                bool ink=false;
                for(int y=common.Top;y<common.Bottom;y++)for(int x=common.Left;x<common.Right;x++)
                    ink|=left.Pixels[y*left.Width+x]!=0&&right.Pixels[y*right.Width+x]!=0;
                if(!ink)return false;
                // 2026-10-07 Steve Peng：共同字形不足以保證 row_ID；各列不得吸收或遺失其他列的有效筆畫。
                for(int y=0;y<left.Height;y++)for(int x=0;x<left.Width;x++)
                    if(left.Pixels[y*left.Width+x]!=0 && old.Contains(x,y)!=current.Contains(x,y))return false;
            }
            return true;
        }

        // 2026-10-06 Steve Peng：模型文字區域直接作共同遮罩，不再以少字／橫排規則否決。
        // 2026-11-01 Steve Peng：原紀錄只有整段來源遮罩耗時；只在監看且log啟用時分段，結果與判斷不變。
        // 分段資料只存活於本次呼叫，完成計算後才寫入；不保存Bitmap、像素或跨capture狀態。
        internal static RegionChangeDetector.Feature SelectDetected(RegionChangeDetector.Feature source, TranslationRegion region,
            RegionChangeDetector.Feature rawFeature = null, Bitmap monitoredImage = null,
            (Bitmap Image,Rectangle TextBounds)? monitoredFrame=null,bool singleDialogue=false,
            long diagnosticCaptureId=0,string diagnosticOperation=null, Action<RectangleF> confirmedPointer=null)
        {
            bool trace=monitoredImage!=null&&DiagnosticLog.Current?.Enabled==true;
            long analysisStarted=Stopwatch.GetTimestamp(),phaseStarted=analysisStarted;
            var phases=trace?new List<(string Action,long Started,long Ended,object Parameters)>():null;
            int inputWidth=source?.Width??0,inputHeight=source?.Height??0;
            string analysisOutcome="completed";
            void Phase(string action,object parameters)
            {
                long ended=Stopwatch.GetTimestamp();
                phases?.Add((action,phaseStarted,ended,parameters));phaseStarted=ended;
            }
            try
            {
            if (source == null) return null;
            bool localText=region.DetectorTextAreas==null;
            if(localText)
            {
                source=Select(source,region,monitoredImage:monitoredImage,monitoredFrame:monitoredFrame,rawFeature:rawFeature,
                    analysisPhase:trace?Phase:null);
                if(monitoredImage==null||source?.HasText!=true)return source;
            }
            else if (monitoredImage != null) source = WithoutPanelRulesCore(source,region,monitoredImage,monitoredFrame,rawFeature);
            if(trace)Phase("text.select.source_rules.tail",new {local_text=localText});
            var pixels = (byte[])source.Pixels.Clone();
            var viewport=new Rectangle(0,0,source.Width,source.Height);
            var boxes = (region.DetectorSafeAreas??region.DetectorTextAreas??source.SafeAreas??source.TextAreas??new[]{new RectangleF(0,0,1,1)})
                .Where(a=>!a.IsEmpty).Select(r => ProfileGeometry.ToScreen(r,viewport)).ToList();
            var holes=new List<Rectangle>();
            int holeSequence = 0;
            void ReportHole(string producer, Rectangle box, string role, double textSupport, string reason)
            {
                if (trace) DiagnosticLog.Write("region.graphic_role", new { region_id=region.Id, capture_id=diagnosticCaptureId,
                    hole_id=analysisStarted.ToString()+"/"+(++holeSequence), producer, coordinate_space="source_crop_pixels",
                    bounds=box, role, text_support=textSupport, reason }, diagnosticOperation);
            }
            if(trace)Phase("text.select.prepare",new {boxes_count=boxes.Count,pixel_count=pixels.Length});
            Select(source,region,hole=>holes.Add(hole),holesOnly:true); // 只採用已確認的大圖形排除；舊少字規則不決定模型文字。
            foreach (var hole in holes) ReportHole("source_graphics",hole,"Graphic",0,"existing_large_graphic_proof");
            if(trace)Phase("text.select.source_graphics",new {holes_count=holes.Count});
            // 2026-10-26 Steve Peng：NN／亮差補召回曾把頭像剪成低密度文字碎片。
            // 僅監看以完整當前RGB另取圖形證據；保留原NN字高、2.1／1.6／50%及內嵌文字保護。
            // 此副本在來源緊裁前使用並當次釋放，不更改送圖像素、取色或一次性框選分支。
            var capturedHoles=new List<Rectangle>();
            IReadOnlyList<Rectangle> capturedLargeGraphics=Array.Empty<Rectangle>();
            if(monitoredImage!=null)
            {
                var graphicRegion=new TranslationRegion {Kind=region.Kind,TextOnlyDetection=true,
                    PanelColorArgb=Form1.SampleProfilePanelColor(monitoredImage).ToArgb(),
                    BackgroundTolerance=region.BackgroundTolerance,MinimumBackgroundFraction=region.MinimumBackgroundFraction,
                    DetectorTextAreas=new(){new(0,0,1,1)},IgnoreAreas=region.IgnoreAreas,
                    MatchedGraphics=region.MatchedGraphics,CursorWidth=region.CursorWidth};
                var graphicFeature=RegionChangeDetector.Analyze(monitoredImage,graphicRegion,monitored:true);
                if(!graphicFeature.HasText)
                {
                    using var averaged=RegionChangeDetector.CreatePanelSample(monitoredImage,smooth:true,
                        maxWidth:monitoredImage.Width,maxHeight:monitoredImage.Height);
                    graphicRegion.PanelColorArgb=Form1.SampleProfilePanelColor(averaged).ToArgb();
                    graphicFeature=RegionChangeDetector.Analyze(monitoredImage,graphicRegion,monitored:true);
                }
                if(trace)Phase("text.select.graphic_feature",new {graphicFeature.Width,graphicFeature.Height,graphicFeature.HasText});
                var atomHeights=(region.DetectorSafeAreas??region.DetectorTextAreas??(IReadOnlyList<RectangleF>)Array.Empty<RectangleF>())
                    .Where(a=>!a.IsEmpty).Select(a=>ProfileGeometry.ToScreen(a,viewport).Height).Order().ToArray();
                int textHeight=atomHeights.Length==0?0:atomHeights[atomHeights.Length/2];
                if(textHeight==0&&singleDialogue&&region.Kind==RegionKind.Dialogue)
                {
                    var heights=MeasureSourceText(monitoredImage,region,source,0,monitoredAnalysis:true,
                        diagnosticOperation:diagnosticOperation,diagnosticCaptureId:diagnosticCaptureId,
                        diagnosticParentAction:"text.select.reference_height").VisibleGlyphHeights.Where(h=>h>0).Order().ToArray();
                    if(heights.Length>0)textHeight=(int)Math.Round(heights[heights.Length/2]);
                }
                if(trace)Phase("text.select.reference_height",new {atom_count=atomHeights.Length,text_height=textHeight});
                if(!localText||singleDialogue&&region.Kind==RegionKind.Dialogue)Select(graphicFeature,region,hole=>{var box=ProfileGeometry.ToScreen(
                    ProfileGeometry.ToRelative(hole,new Rectangle(0,0,graphicFeature.Width,graphicFeature.Height)),viewport);
                    if(textHeight>0&&box.Height>textHeight*2.1)capturedHoles.Add(box);},
                    holesOnly:true,wholeGraphicComponents:true,
                    // 2026-10-31 Steve Peng：CRT使外層字高量測為0，原本丟掉完整原圖已確認的大圖形。
                    // 只對登錄對話接回同次候選真正採用的同尺度字高；原大小／密度／內嵌文字guard不變。
                    confirmedGraphic:singleDialogue&&region.Kind==RegionKind.Dialogue&&!region.AutomaticallyDetected&&textHeight==0?
                    (hole,height)=>
                    {
                        var box=ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(hole,new Rectangle(0,0,graphicFeature.Width,graphicFeature.Height)),viewport);
                        double referenceHeight=(double)height*viewport.Height/graphicFeature.Height;
                        if(referenceHeight>0&&box.Height>referenceHeight*2.1)capturedHoles.Add(box);
                    }:null);
                if(trace)Phase("text.select.graphic_components",new {captured_holes=capturedHoles.Count});
                var capturedLargeHoles=capturedHoles.ToArray();
                foreach (var hole in capturedLargeHoles) ReportHole("graphic_components",hole,"Graphic",0,"existing_large_graphic_proof");
                var leading=LeadingGraphics(monitoredImage,region.Kind==RegionKind.Menu?MenuCells(region):new[]{new RectangleF(0,0,1,1)},
                    region.Kind==RegionKind.Menu?region.ColumnEdges.Count-1:1,
                    Color.FromArgb(graphicRegion.PanelColorArgb),region.BackgroundTolerance,textAtoms:
                    localText&&region.Kind==RegionKind.Dialogue?SceneRegionDetector.TextRows(source).Select(b=>ProfileGeometry.ToRelative(b,viewport)).ToArray():
                    region.DetectorSafeAreas??region.DetectorTextAreas??source.SafeAreas??source.TextAreas,
                    currentFeature:graphicFeature,coloredOnly:localText&&region.Kind==RegionKind.Dialogue,
                    roleEvidence:trace?(box,role,support,reason)=>ReportHole("leading_graphics",box,role,support,reason):null,
                    allowIsolatedMonochromeLead:region.AutomaticallyDetected&&region.Kind==RegionKind.Dialogue&&!localText);
                foreach(var pointer in leading)
                {
                    var box=ProfileGeometry.ToScreen(pointer,viewport);
                    if(capturedHoles.Any(existing=>existing.Contains(box)))continue;
                    capturedHoles.Add(box);
                    // 形狀與同欄正文已由 LeadingGraphics 驗證。只把這一類傳給內容比較，不借用所有繪製孔。
                    confirmedPointer?.Invoke(pointer);
                }
                if(trace)Phase("text.select.leading_graphics",new {captured_holes=capturedHoles.Count});
                holes.AddRange(capturedHoles);
                // 大圖形原子可排除；小箭頭旁的NN框可能還含首字弱邊，必須保留孔外片段。
                capturedLargeGraphics=capturedLargeHoles;
            }
            foreach(var hole in holes)
            {
                var kept=new List<Rectangle>();
                foreach(var box in boxes)
                {
                    var intersection=Rectangle.Intersect(box,hole);
                    if(intersection.IsEmpty){kept.Add(box);continue;}
                    bool graphicAtom=capturedLargeGraphics.Contains(hole)&&hole.Contains(new Point(box.Left+box.Width/2,box.Top+box.Height/2));
                    var outsideText=graphicAtom?boxes.Where(other=>other!=box&&
                        !hole.Contains(new Point(other.Left+other.Width/2,other.Top+other.Height/2))).ToArray():Array.Empty<Rectangle>();
                    // 混合頭像／首字的NN框，保留受正文支持的完整側帶（含頂部弱邊）；無其他正文證據時不猜刪。
                    if(graphicAtom&&outsideText.Length>0)
                    {
                        int retained=kept.Count;
                        foreach(var side in new[]{Rectangle.FromLTRB(box.Left,box.Top,Math.Max(box.Left,intersection.Left),box.Bottom),
                            Rectangle.FromLTRB(Math.Min(box.Right,intersection.Right),box.Top,box.Right,box.Bottom),
                            Rectangle.FromLTRB(box.Left,box.Top,box.Right,Math.Max(box.Top,intersection.Top)),
                            Rectangle.FromLTRB(box.Left,Math.Min(box.Bottom,intersection.Bottom),box.Right,box.Bottom)})
                            if(side.Width>0&&side.Height>0&&outsideText.Any(other=>Aligned(side,other)))kept.Add(side);
                        if(kept.Count>retained)continue;
                    }
                    foreach(var part in new[]{Rectangle.FromLTRB(box.Left,box.Top,box.Right,intersection.Top),
                        Rectangle.FromLTRB(box.Left,intersection.Bottom,box.Right,box.Bottom),
                        Rectangle.FromLTRB(box.Left,intersection.Top,intersection.Left,intersection.Bottom),
                        Rectangle.FromLTRB(intersection.Right,intersection.Top,box.Right,intersection.Bottom)})
                        if(part.Width>0&&part.Height>0)kept.Add(part);
                }
                boxes=kept;
            }
            if(trace)Phase("text.select.subtract_holes",new {boxes_count=boxes.Count,holes_count=holes.Count});
            var keptBoxes=boxes.ToArray();
            for (int y = 0; y < source.Height; y++) for (int x = 0; x < source.Width; x++)
                if (!ContainsPixel(keptBoxes, x, y)) pixels[y * source.Width + x] = 0;
            if(trace)Phase("text.select.pixel_mask",new {membership_queries=(long)source.Width*source.Height,boxes_count=boxes.Count});
            var selected = new RegionChangeDetector.Feature { Width = source.Width, Height = source.Height,
                Pixels = pixels, Colors = source.Colors, Luminance = source.Luminance, ExcludedRules = source.ExcludedRules,
                GraphicAreas = capturedHoles.Count>0||region.Kind==RegionKind.Dialogue&&(region.AutomaticallyDetected||region.BorderTemplate.Length>0)?
                    (source.GraphicAreas??Array.Empty<RectangleF>()).Concat(holes.Select(box=>ProfileGeometry.ToRelative(box,viewport))).Distinct().ToArray():source.GraphicAreas,
                HasText = pixels.Any(p => p != 0), Hash = Convert.ToHexString(SHA256.HashData(pixels)),
                // 2026-10-08 Steve Peng：箭頭會多出一個模型小框，不能把它當成新的選單 row_ID。
                // 邏輯項目沿用已確認列槽；實際送圖與覆蓋仍受 boxes 的安全文字範圍限制。
                // 已由完整ObserveFrame確認的手動對話保持一段；直接多面板來源仍走原分段guard。
                TextAreas = singleDialogue&&!region.AutomaticallyDetected&&region.Kind==RegionKind.Dialogue?
                    new[]{new RectangleF(0,0,1,1)}:region.Kind==RegionKind.Menu ? MenuCells(region) :
                    localText?source.TextAreas:region.DetectorSafeAreas!=null?region.DetectorTextAreas.ToArray():boxes.Where(b=>Enumerable.Range(b.Top,b.Height).Any(y=>Enumerable.Range(b.Left,b.Width).Any(x=>pixels[y*source.Width+x]!=0)))
                    .OrderBy(b=>b.Top).ThenBy(b=>b.Left).Select(b=>ProfileGeometry.ToRelative(b,viewport)).ToArray(),
                SafeAreas=boxes.Select(b=>ProfileGeometry.ToRelative(b,viewport)).ToArray() };
            // 2026-10-08 Steve Peng：模型框可能是角色、花盆或樹籬；無外框佐證的自動候選仍須通過既有文字排列檢查。
            // 僅決定整群是否送出，不裁掉段落內的短字、濁點或標點；手動及有內框的候選維持原遮罩。
            // 2026-10-09 Steve Peng：地形可能被舊面板搜尋包住，不能因此跳過文字結構檢查。
            // 所有自動候選走相同門檻；手動框選不受影響，模型和分數不變。
            // 2026-10-23 Steve Peng：已逐列驗證的多行 NN 文字群曾再被整塊單句門檻拒絕，DBZ 選單因此沒有送出。
            // 只讓至少三列且每列已通過 SceneRegionDetector 原圖筆畫檢查的自動候選沿用該證據；單行／雙行仍走原門檻。
            bool verifiedMenuRows=region.AutomaticallyDetected&&region.TextOnlyDetection&&region.DetectorSafeAreas?.Count>=3&&
                SceneRegionDetector.TextRows(selected).Count>=3;
            // 同幀標題已由獨立面板及原筆畫驗證。原行仍完整留在當前安全框時，
            // 不再要求它滿足段落形狀；遮擋、框線與無字仍照原檢查。
            bool verifiedHeading = region.AutomaticallyDetected && region.VerifiedPanelRole == PanelFieldRole.Heading &&
                selected.HasText && region.DetectorSafeAreas is [var heading] && boxes.Count == 1 &&
                boxes[0] == ProfileGeometry.ToScreen(heading, viewport);
            if (region.AutomaticallyDetected && !verifiedMenuRows && !verifiedHeading &&
                !SelectAutomatic(selected, diagonal: region.RecoveredDetectorText.HasValue).HasText)
                return new RegionChangeDetector.Feature { Width=selected.Width,Height=selected.Height,Pixels=selected.Pixels,
                    Colors=selected.Colors,Luminance=selected.Luminance,HasText=false,Hash=selected.Hash,
                    TextAreas=selected.TextAreas,SafeAreas=selected.SafeAreas,GraphicAreas=selected.GraphicAreas,ExcludedRules=selected.ExcludedRules };
            if(trace)Phase("text.select.finalize",new {selected.HasText,safe_areas=selected.SafeAreas?.Count});
            return selected;
            }
            catch(Exception ex){analysisOutcome=ex.GetType().Name;throw;}
            finally
            {
                long ended=Stopwatch.GetTimestamp();
                if(trace)
                {
                    long logStarted=Stopwatch.GetTimestamp();
                    int phaseIndex=0;
                    foreach(var phase in phases)
                        DiagnosticLog.Write("analysis.node",new {action=phase.Action,capture_id=diagnosticCaptureId,region_id=region?.Id,
                            invocation_id=analysisStarted,span_id=++phaseIndex,parent_span_id=0,
                            parent_action="text.select_detected",elapsed_ms=Stopwatch.GetElapsedTime(phase.Started,phase.Ended).TotalMilliseconds,
                            started_timestamp=phase.Started,completed_timestamp=phase.Ended,stopwatch_frequency=Stopwatch.Frequency,
                            outcome=analysisOutcome,parameters=phase.Parameters},diagnosticOperation);
                    DiagnosticLog.Write("analysis.node",new {action="text.select_detected",capture_id=diagnosticCaptureId,region_id=region?.Id,
                        invocation_id=analysisStarted,span_id=0,parent_span_id=(int?)null,
                        parent_action="source.select_detected",elapsed_ms=Stopwatch.GetElapsedTime(analysisStarted,ended).TotalMilliseconds,
                        started_timestamp=analysisStarted,completed_timestamp=ended,stopwatch_frequency=Stopwatch.Frequency,outcome=analysisOutcome,
                        parameters=new {input_width=inputWidth,input_height=inputHeight,single_dialogue=singleDialogue,
                            logged_child_count=phases.Count,child_log_write_ms=Stopwatch.GetElapsedTime(logStarted).TotalMilliseconds}},diagnosticOperation);
                }
            }
        }

        // 2026-10-06 Steve Peng：原解析度的共同文字遮罩建立 SHA-256，防止二值特徵忽略字色或細小像素變動。
        // 原圖不修改；頭像與已學到游標先排除，暫存 Bitmap 及 hash buffer 在回傳前釋放。
        internal static RegionChangeDetector.Feature WithExactContent(RegionChangeDetector.Feature source, Bitmap image, TranslationRegion region,
            RegionChangeDetector.Feature rawFeature = null, bool maskTextAreas = true, string observationHash = null,
            IReadOnlyList<(Rectangle Bounds, GraphicSample Sample)> backgrounds = null,IReadOnlyList<Rectangle> verifiedRawGraphics=null)
        {
            if (source == null) return null;
            using var selected = image.Clone(new Rectangle(Point.Empty, image.Size), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            // 2026-10-31 Steve Peng：原本同一 CompleteSourceWork 的完整來源 hash 與來源證據各自重跑 holesOnly。
            // 呼叫端已在同一 rawFeature／region 契約取得清單時僅讀取它；遮罩 hash 維持原空洞集合，不能把觀察孔寫入。
            IReadOnlyList<Rectangle> verifiedGraphics=Array.Empty<Rectangle>();
            if (!maskTextAreas)
            {
                if(verifiedRawGraphics!=null)verifiedGraphics=verifiedRawGraphics;
                else {var discovered=new List<Rectangle>();Select(rawFeature ?? source, region, discovered.Add, holesOnly:true);verifiedGraphics=discovered;}
            }
            using (var g = Graphics.FromImage(selected))
            using (var background = new SolidBrush(Color.FromArgb(region.PanelColorArgb)))
            {
                foreach (var hole in region.IgnoreAreas.Concat(region.MatchedGraphics ?? Array.Empty<RectangleF>())
                    .Concat(source.GraphicAreas??Array.Empty<RectangleF>())
                    .Concat(RegionChangeDetector.CursorAreas(rawFeature ?? source, region)))
                    g.FillRectangle(background, ProfileGeometry.ToScreen(hole, new Rectangle(Point.Empty, selected.Size)));
                foreach (var hole in verifiedGraphics)
                    g.FillRectangle(background, ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(hole,new Rectangle(0,0,source.Width,source.Height)),new Rectangle(Point.Empty,selected.Size)));
                if(region.Kind==RegionKind.Menu&&region.CursorWidth>0)
                    g.FillRectangle(background,0,0,(int)Math.Ceiling(selected.Width*region.CursorWidth),selected.Height);
            }
            GraphicExclusion.Normalize(selected, new Rectangle(Point.Empty, selected.Size), backgrounds);
            if (maskTextAreas) Mask(selected, source.SafeAreas??source.TextAreas, Color.Black);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(selected.Width)); hash.AppendData(BitConverter.GetBytes(selected.Height));
            // 2026-10-07 Steve Peng：自動追蹤另帶未套文字範圍的來源證據，舊遮罩外新增筆畫不得命中舊快取。
            if (observationHash != null) hash.AppendData(System.Text.Encoding.UTF8.GetBytes(observationHash));
            // 幾何一致的已驗證非文字洞才可等價；洞變大不得把新增文字吞掉。
            foreach (var hole in verifiedGraphics.OrderBy(r=>r.Y).ThenBy(r=>r.X))
                foreach (int value in new[]{hole.X,hole.Y,hole.Width,hole.Height}) hash.AppendData(BitConverter.GetBytes(value));
            var data = selected.LockBits(new Rectangle(Point.Empty, selected.Size), System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            byte[] row = new byte[selected.Width * 3];
            try { for (int y = 0; y < selected.Height; y++) {
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length); hash.AppendData(row); } }
            finally { selected.UnlockBits(data); }
            return new RegionChangeDetector.Feature { Width=source.Width,Height=source.Height,Pixels=source.Pixels,
                Colors=source.Colors,Luminance=source.Luminance,HasText=source.HasText,Hash=source.Hash,TextAreas=source.TextAreas,SafeAreas=source.SafeAreas,
                GraphicAreas=source.GraphicAreas,ExcludedRules=source.ExcludedRules,
                ExactContentHash=Convert.ToHexString(hash.GetHashAndReset()) };
        }

        // 2026-10-07 Steve Peng：原尺度完整來源證據，不採不同 detector mask 的交集。
        // 只移除已確認游標／圖形及精確底色；保留所有其他 RGB 像素（包含偵測框外新增字與淡筆畫）。
        // 空白邊界不參與內容尺寸；相對字形排列與 row_ID 分別雜湊，未知紋理仍保守視為變更。
        internal static (string Ink, string Mapping) SourceEvidence(Bitmap image, TranslationRegion region,
            RegionChangeDetector.Feature feature, RegionChangeDetector.Feature rawFeature,
            IReadOnlyList<(Rectangle Bounds, GraphicSample Sample)> backgrounds = null,IReadOnlyList<RectangleF> uploadSourceAreas=null,
            IReadOnlyList<Rectangle> verifiedRawGraphics=null)
        {
            if (feature?.HasText != true) return default;
            using var source = image.Clone(new Rectangle(Point.Empty,image.Size), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            // 2026-10-31 Steve Peng：原本來源證據獨立重跑 holesOnly；同一來源工作已驗證的 raw 座標孔只讀共用。
            // 未提供清單時保留原 Select；不排序、增刪或保存 caller 集合，避免跨影格或跨來源共用。
            IReadOnlyList<Rectangle> graphicsHoles;
            if(verifiedRawGraphics!=null)graphicsHoles=verifiedRawGraphics;
            else {var discovered=new List<Rectangle>();Select(rawFeature ?? feature, region, discovered.Add, holesOnly:true);graphicsHoles=discovered;}
            var domain=new Rectangle(Point.Empty,source.Size);
            // 2026-10-24 Steve Peng：已匹配圖元原只跳過筆畫分析，原 RGB 雜湊仍會受圖元移位影響。
            // 同次已確認孔在來源證據與送圖前共用；不以固定舊座標或未知圖形清除文字。
            var excludedPixels=region.IgnoreAreas.Concat(region.MatchedGraphics??Array.Empty<RectangleF>())
                .Concat(feature.GraphicAreas??Array.Empty<RectangleF>())
                .Concat(RegionChangeDetector.CursorAreas(rawFeature??feature,region))
                .Select(h=>ProfileGeometry.ToScreen(h,domain)).ToList();
            excludedPixels.AddRange(graphicsHoles.Select(h=>ProfileGeometry.ToScreen(ProfileGeometry.ToRelative(h,new Rectangle(0,0,feature.Width,feature.Height)),domain)));
            if(region.Kind==RegionKind.Menu&&region.CursorWidth>0)excludedPixels.Add(new Rectangle(0,0,(int)Math.Ceiling(source.Width*region.CursorWidth),source.Height));
            var data=source.LockBits(domain,System.Drawing.Imaging.ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var rgb=new byte[checked(source.Width*source.Height*3)];
            try {for(int y=0;y<source.Height;y++)System.Runtime.InteropServices.Marshal.Copy(data.Scan0+y*data.Stride,rgb,y*source.Width*3,source.Width*3);}
            finally{source.UnlockBits(data);}
            var bg=Color.FromArgb(region.PanelColorArgb);
            // 2026-10-07 Steve Peng：平滑取樣的底色可能為 RGB(1,1,1)，原圖實際黑底為 RGB(0,0,0)。
            // 只在原圖有過半完全相同且符合既有底色範圍的 RGB 時使用該色；不量化字形、不放寬像素差異。
            int majorityColor=0,votes=0;
            for(int p=0;p<rgb.Length;p+=3)
            {
                int color=rgb[p]|rgb[p+1]<<8|rgb[p+2]<<16;
                if(votes==0)majorityColor=color;
                votes+=color==majorityColor?1:-1;
            }
            int exactCount=0;
            for(int p=0;p<rgb.Length;p+=3)if((rgb[p]|rgb[p+1]<<8|rgb[p+2]<<16)==majorityColor)exactCount++;
            var exactBackground=Color.FromArgb((majorityColor>>16)&255,(majorityColor>>8)&255,majorityColor&255);
            if(exactCount>source.Width*source.Height/2&&Math.Max(Math.Abs(bg.R-exactBackground.R),
                Math.Max(Math.Abs(bg.G-exactBackground.G),Math.Abs(bg.B-exactBackground.B)))<=region.BackgroundTolerance)bg=exactBackground;
            // 已驗證的排除洞使用相同原圖底色；不能讓估計色重新形成假筆畫。
            foreach(var hole in excludedPixels)
            {
                var clipped=Rectangle.Intersect(hole,domain);
                for(int y=clipped.Top;y<clipped.Bottom;y++)for(int x=clipped.Left;x<clipped.Right;x++)
                {int p=(y*source.Width+x)*3;rgb[p]=bg.B;rgb[p+1]=bg.G;rgb[p+2]=bg.R;}
            }
            // 2026-10-09 Steve Peng：單色挖洞會抹去掃描線，造成亮滅時內容不同。
            // 僅在此影格完整匹配時還原實際觀察過的熄滅背景；原圖仍保留，未知筆畫不能套用舊位置。
            if (backgrounds?.Count > 0)
            {
                var write = source.LockBits(domain, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try { for (int y=0;y<source.Height;y++) System.Runtime.InteropServices.Marshal.Copy(rgb,y*source.Width*3,write.Scan0+y*write.Stride,source.Width*3); }
                finally { source.UnlockBits(write); }
                GraphicExclusion.Normalize(source, domain, backgrounds);
                var read = source.LockBits(domain, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try { for (int y=0;y<source.Height;y++) System.Runtime.InteropServices.Marshal.Copy(read.Scan0+y*read.Stride,rgb,y*source.Width*3,source.Width*3); }
                finally { source.UnlockBits(read); }
            }
            bool Ink(int x,int y) {int p=(y*source.Width+x)*3;return rgb[p]!=bg.B||rgb[p+1]!=bg.G||rgb[p+2]!=bg.R;}
            int left=source.Width,top=source.Height,right=0,bottom=0;
            for(int y=0;y<source.Height;y++)for(int x=0;x<source.Width;x++)if(Ink(x,y))
            {left=Math.Min(left,x);top=Math.Min(top,y);right=Math.Max(right,x+1);bottom=Math.Max(bottom,y+1);}
            if(right<=left||bottom<=top)return default;
            using var content=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var mapping=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach(int v in new[]{right-left,bottom-top})content.AppendData(BitConverter.GetBytes(v));
            // 空白列合法且保留原 ID；不能把零矩形交給只接受有面積的映射函式。
            var areas=(feature.TextAreas??new[]{new RectangleF(0,0,1,1)}).Select(a=>a.IsEmpty?Rectangle.Empty:ProfileGeometry.ToScreen(a,domain)).ToArray();
            // 2026-10-29 Steve Peng：paint SafeAreas 不代表實際callback；待確認來源已送出時，映射須記錄真正來源支持。
            var uploadAreas=(uploadSourceAreas??feature.SafeAreas??feature.TextAreas??new[]{new RectangleF(0,0,1,1)})
                .Select(a=>a.IsEmpty?Rectangle.Empty:ProfileGeometry.ToScreen(a,domain)).ToArray();
            mapping.AppendData(BitConverter.GetBytes(areas.Length));
            var row=new byte[(right-left)*4];var ids=new byte[(right-left)*4];
            for(int y=top;y<bottom;y++)
            {
                Array.Clear(row); Array.Clear(ids);
                for(int x=left;x<right;x++)if(Ink(x,y))
                {
                    int p=(y*source.Width+x)*3,q=(x-left)*4;
                    row[q]=1;row[q+1]=rgb[p];row[q+2]=rgb[p+1];row[q+3]=rgb[p+2];
                    int areaIndex=0;
                    while(areaIndex<areas.Length&&!areas[areaIndex].Contains(x,y))areaIndex++;
                    int id=areaIndex==areas.Length?0:areaIndex+1;
                    // 2026-10-09 Steve Peng：完整來源相同，但補回漏行時，不能重用只送過部分文字的舊譯文。
                    // 記錄每個原尺度字形像素的 row_ID 與實際送圖支持；只增加空白邊界不改此證據。
                    BitConverter.TryWriteBytes(ids.AsSpan(q,4),(id<<1)|(ContainsPixel(uploadAreas,x,y)?1:0));
                }
                content.AppendData(row);mapping.AppendData(ids);
            }
            // 圖形洞只能在相同證據下排除；新增或擴大的洞不能吃掉未知文字後認定內容相同。
            foreach(var hole in graphicsHoles.OrderBy(r=>r.Y).ThenBy(r=>r.X))foreach(int v in new[]{hole.X,hole.Y,hole.Width,hole.Height})
                mapping.AppendData(BitConverter.GetBytes(v));
            return(Convert.ToHexString(content.GetHashAndReset()),Convert.ToHexString(mapping.GetHashAndReset()));
        }

        // 2026-10-10 Steve Peng：原本固定使用校準面板色，偏色會把整片背景量成字高並給出可信度。
        // 只在安全文字像素有過半主色或過半符合校準色時採信；其餘回傳低可信資料，讓覆蓋沿用樣式字級。
        // 2026-11-01 Steve Peng：原字高量測缺內部分段證據；monitoredAnalysis只指定監看診斷上下文。
        // 原快捷及其他caller預設false，原圖仍保留必要私有clone；分段資料於回傳前釋放，不跨呼叫共用。
        // 2026-11-11 Steve Peng：原逐像素 Any 建立閉包，放大分組與來源量測成本。
        // 直接走同一組矩形及 Contains 邊界，工作資料只在本次掃描使用。
        private static bool ContainsPixel(ReadOnlySpan<Rectangle> areas, int x, int y)
        {
            foreach (var area in areas)
                if (area.Contains(x, y)) return true;
            return false;
        }

        internal static SourceTextMetrics MeasureSourceText(Bitmap image, TranslationRegion region,
            RegionChangeDetector.Feature feature, long captureId,bool monitoredAnalysis=false,string diagnosticOperation=null,
            long diagnosticCaptureId=0,string diagnosticParentAction="source.observe")
        {
            bool trace=monitoredAnalysis&&DiagnosticLog.Current?.Enabled==true;
            long analysisStarted=Stopwatch.GetTimestamp(),phaseStarted=analysisStarted;
            var phases=trace?new List<(string Action,long Started,long Ended,object Parameters)>():null;
            string analysisOutcome="completed";
            int inputWidth=0,inputHeight=0;
            long rgbProjectionTicks=0,featureProjectionTicks=0,rgbProjectionPixels=0,featureProjectionPixels=0;
            void Phase(string action,object parameters)
            {
                long ended=Stopwatch.GetTimestamp();phases?.Add((action,phaseStarted,ended,parameters));phaseStarted=ended;
            }
            try
            {
            var domain=new Rectangle(Point.Empty,image.Size);
            inputWidth=domain.Width;inputHeight=domain.Height;
            var logical=feature.TextAreas??new[]{new RectangleF(0,0,1,1)};
            var atoms=(feature.SafeAreas??logical).Select(a=>ProfileGeometry.ToScreen(a,domain)).ToArray();
            using var source=image.Clone(domain,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var data=source.LockBits(domain,System.Drawing.Imaging.ImageLockMode.ReadOnly,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            int rowBytes=inputWidth*3;
            var rgb=new byte[rowBytes*inputHeight];
            try {for(int y=0;y<inputHeight;y++)System.Runtime.InteropServices.Marshal.Copy(data.Scan0+y*data.Stride,rgb,y*rowBytes,rowBytes);}
            finally{source.UnlockBits(data);}
            if(trace)Phase("text.metrics.rgb_read",new {input_width=inputWidth,input_height=inputHeight,rgb_bytes=rgb.Length,private_clone=true});
            var holes=region.IgnoreAreas.Concat(RegionChangeDetector.CursorAreas(feature,region)).Select(a=>ProfileGeometry.ToScreen(a,domain)).ToArray();
            var bg=Color.FromArgb(region.PanelColorArgb);int majorityColor=0,votes=0;long total=0;
            bool Included(int x,int y)=>ContainsPixel(atoms,x,y)&&!ContainsPixel(holes,x,y);
            if(trace)Phase("text.metrics.prepare_membership",new {atoms_count=atoms.Length,holes_count=holes.Length,logical_count=logical.Count});
            for(int y=0;y<inputHeight;y++)for(int x=0;x<inputWidth;x++)if(Included(x,y))
            {
                int p=y*rowBytes+x*3,color=rgb[p]|rgb[p+1]<<8|rgb[p+2]<<16;
                if(votes==0)majorityColor=color;
                votes+=color==majorityColor?1:-1;total++;
            }
            if(trace)Phase("text.metrics.majority",new {membership_queries=(long)inputWidth*inputHeight,included_pixels=total});
            long exact=0,profileColor=0;
            if(total>0)for(int y=0;y<inputHeight;y++)for(int x=0;x<inputWidth;x++)if(Included(x,y))
            {
                int p=y*rowBytes+x*3,color=rgb[p]|rgb[p+1]<<8|rgb[p+2]<<16;
                if(color==majorityColor)exact++;
                if(Math.Max(Math.Abs(rgb[p]-bg.B),Math.Max(Math.Abs(rgb[p+1]-bg.G),Math.Abs(rgb[p+2]-bg.R)))<=region.BackgroundTolerance)profileColor++;
            }
            if(trace)Phase("text.metrics.background_count",new {membership_queries=total>0?(long)inputWidth*inputHeight:0,exact,profile_color=profileColor});
            bool backgroundTrusted=exact>total/2||profileColor>total/2;
            if(exact>total/2)bg=Color.FromArgb((majorityColor>>16)&255,(majorityColor>>8)&255,majorityColor&255);
            if(!backgroundTrusted)
            {analysisOutcome="background_untrusted";return new SourceTextMetrics{CaptureId=captureId,SourceWidth=image.Width,SourceHeight=image.Height,
                VisibleGlyphHeights=new float[logical.Count],LinePitches=new float[logical.Count],Confidence=0};}
            // 2026-10-11 Steve Peng：來源原圖的掃描雜點會放大行高，單一筆畫元件又會低估點陣字；改以清理後遮罩按行投影。
            var featureDomain=feature!=null&&feature.Width>0&&feature.Height>0&&feature.Pixels?.Length==feature.Width*feature.Height
                ? new Rectangle(0,0,feature.Width,feature.Height):Rectangle.Empty;
            var featureSafe=featureDomain.IsEmpty?Array.Empty<Rectangle>():
                (feature?.SafeAreas??logical).Select(a=>ProfileGeometry.ToScreen(a,featureDomain)).ToArray();
            var featureHoles=featureDomain.IsEmpty?Array.Empty<Rectangle>():region.IgnoreAreas.Concat(RegionChangeDetector.CursorAreas(feature,region))
                .Select(a=>ProfileGeometry.ToScreen(a,featureDomain)).ToArray();
            var heights=new List<float>();var pitches=new List<float>();int valid=0;
            if(trace)Phase("text.metrics.prepare_projection",new {feature_valid=!featureDomain.IsEmpty,feature_atoms=featureSafe.Length,feature_holes=featureHoles.Length});
            foreach(var area in logical)
            {
                var box=ProfileGeometry.ToScreen(area,domain);var runs=new List<(int Top,int Bottom)>();int start=-1,last=-1;
                long projectionStarted=Stopwatch.GetTimestamp();
                for(int y=box.Top;y<box.Bottom;y++)
                {
                    int ink=0;
                    for(int x=box.Left;x<box.Right;x++)
                    {
                        if(!Included(x,y))continue;
                        int p=y*rowBytes+x*3;
                        if(Math.Max(Math.Abs(rgb[p]-bg.B),Math.Max(Math.Abs(rgb[p+1]-bg.G),Math.Abs(rgb[p+2]-bg.R)))>region.BackgroundTolerance)ink++;
                    }
                    if(ink>=2){if(start<0)start=y;last=y;}
                    else if(start>=0&&y-last>Math.Max(2,(last-start+1)/8)){runs.Add((start,last+1));start=-1;}
                }
                if(trace){rgbProjectionTicks+=Stopwatch.GetTimestamp()-projectionStarted;rgbProjectionPixels+=(long)box.Width*box.Height;}
                if(start>=0)runs.Add((start,last+1));
                var samples=runs.Select(r=>r.Bottom-r.Top).Where(h=>h>=7&&h<box.Height*.72f).Order().ToArray();
                var featureRuns=new List<(int Top,int Bottom)>();
                if(!featureDomain.IsEmpty)
                {
                    var featureBox=ProfileGeometry.ToScreen(area,featureDomain);
                    var inkRows=new int[featureBox.Height];int maxInk=0;
                    projectionStarted=Stopwatch.GetTimestamp();
                    for(int y=featureBox.Top;y<featureBox.Bottom;y++)for(int x=featureBox.Left;x<featureBox.Right;x++)
                        if(feature.Pixels[y*feature.Width+x]!=0&&ContainsPixel(featureSafe,x,y)&&
                            !ContainsPixel(featureHoles,x,y))maxInk=Math.Max(maxInk,++inkRows[y-featureBox.Top]);
                    if(trace){featureProjectionTicks+=Stopwatch.GetTimestamp()-projectionStarted;featureProjectionPixels+=(long)featureBox.Width*featureBox.Height;}
                    int threshold=Math.Max(2,(int)Math.Ceiling(maxInk*.2));start=-1;last=-1;
                    for(int y=featureBox.Top;y<featureBox.Bottom;y++)
                    {
                        if(inkRows[y-featureBox.Top]>=threshold)
                        {
                            if(start>=0&&y-last>Math.Max(2,(last-start+1)/8)){featureRuns.Add((start,last+1));start=-1;}
                            if(start<0)start=y;last=y;
                        }
                    }
                    if(start>=0)featureRuns.Add((start,last+1));
                }
                var scaleY=featureDomain.IsEmpty?1f:(float)image.Height/feature.Height;
                var glyphSamples=featureRuns.Select(r=>(r.Bottom-r.Top)*scaleY).Where(h=>h>=7&&h<box.Height*.72f).Order().ToArray();
                // 清理後遮罩的行投影忽略稀疏雜點；該文字區沒有有效筆畫時沿用原圖投影 fallback。
                float height=glyphSamples.Length>0?glyphSamples[glyphSamples.Length/2]:samples.Length==0?0:samples[samples.Length/2];
                heights.Add(height);if(height>0)valid++;
                var spacing=featureDomain.IsEmpty?runs.Zip(runs.Skip(1)).Select(p=>(float)(p.Second.Top-p.First.Top)).Order().ToArray():
                    featureRuns.Zip(featureRuns.Skip(1)).Select(p=>(p.Second.Top-p.First.Top)*scaleY).Order().ToArray();
                pitches.Add(spacing.Length==0?height:spacing[spacing.Length/2]);
            }
            if(trace)Phase("text.metrics.projection",new {rgb_projection_ms=rgbProjectionTicks*1000d/Stopwatch.Frequency,
                feature_projection_ms=featureProjectionTicks*1000d/Stopwatch.Frequency,rgb_pixel_visits=rgbProjectionPixels,
                feature_pixel_visits=featureProjectionPixels,logical_count=logical.Count,valid_count=valid});
            // 2026-10-11 Steve Peng：選單各列共用原字級；空白或短筆畫列使用其他可見列的中位字高，避免整個選單退回預設字級。
            if(region.Kind==RegionKind.Menu&&valid>0)
            {
                var menuHeights=heights.Where(h=>h>0).Order().ToArray();float common=menuHeights[menuHeights.Length/2];
                for(int i=0;i<heights.Count;i++)
                {
                    if(heights[i]==0||heights[i]<common*.5f)heights[i]=common;
                    // 單列短筆畫的假小行距不得低於實際字高；列／格子的定位仍由固定分隔決定。
                    pitches[i]=Math.Max(pitches[i],heights[i]);
                }
                valid=heights.Count;
            }
            return new SourceTextMetrics {CaptureId=captureId,SourceWidth=image.Width,SourceHeight=image.Height,
                VisibleGlyphHeights=heights.ToArray(),LinePitches=pitches.ToArray(),Confidence=valid==heights.Count&&valid>0?.8f:0};
            }
            catch(Exception ex){analysisOutcome=ex.GetType().Name;throw;}
            finally
            {
                long ended=Stopwatch.GetTimestamp();
                if(trace)
                {
                    long logStarted=Stopwatch.GetTimestamp();
                    foreach(var phase in phases)
                        DiagnosticLog.Write("analysis.node",new {action=phase.Action,capture_id=diagnosticCaptureId>0?diagnosticCaptureId:captureId,
                            region_id=region?.Id,parent_action="text.measure_source",elapsed_ms=Stopwatch.GetElapsedTime(phase.Started,phase.Ended).TotalMilliseconds,
                            started_timestamp=phase.Started,completed_timestamp=phase.Ended,stopwatch_frequency=Stopwatch.Frequency,
                            outcome=analysisOutcome,parameters=phase.Parameters},diagnosticOperation);
                    DiagnosticLog.Write("analysis.node",new {action="text.measure_source",capture_id=diagnosticCaptureId>0?diagnosticCaptureId:captureId,
                        region_id=region?.Id,parent_action=diagnosticParentAction,
                        elapsed_ms=Stopwatch.GetElapsedTime(analysisStarted,ended).TotalMilliseconds,started_timestamp=analysisStarted,
                        completed_timestamp=ended,stopwatch_frequency=Stopwatch.Frequency,outcome=analysisOutcome,
                        parameters=new {input_width=inputWidth,input_height=inputHeight,monitored_analysis=monitoredAnalysis,
                            logged_child_count=phases.Count,child_log_write_ms=Stopwatch.GetElapsedTime(logStarted).TotalMilliseconds}},diagnosticOperation);
                }
            }
        }

        // 同一文字範圍供本機判斷、送圖與覆蓋使用；只填平範圍外，原圖由呼叫端保留。
        internal static void Mask(Bitmap image, IReadOnlyList<RectangleF> areas, Color background)
        {
            if (areas == null || areas.Count == 0) return;
            using var shape = new Region(new Rectangle(Point.Empty, image.Size));
            foreach (var area in areas) shape.Exclude(ProfileGeometry.ToScreen(area, new Rectangle(Point.Empty, image.Size)));
            using var graphics = Graphics.FromImage(image);
            using var brush = new SolidBrush(background);
            graphics.FillRegion(brush, shape);
        }
    }
}
