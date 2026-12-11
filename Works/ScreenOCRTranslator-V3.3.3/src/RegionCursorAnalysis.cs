using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator
{
    // 2026-11-03 Steve Peng：只對已確認完整項目的同幀遮罩查找單一選擇指標。
    // 輸入座標須與遮罩同尺度；輸出為逐列像素孔和支持分。來源及既有設定不寫入。
    internal static class RegionCursorAnalysis
    {
        internal sealed record Candidate(Rectangle Bounds,int ItemIndex,string Side,
            RegionGeometryDiagnostics.Score Support,string Decision);
        internal sealed record Observation(long SourceFrameId,Candidate[] Candidates,Rectangle[] Footprint,
            bool IndicatorAvailable,string Reason,double CostMs, bool ClippedTip = false);

        internal static Observation Analyze(RegionChangeDetector.Feature source,IReadOnlyList<Rectangle> items,long frameId,
            bool verifiedSlots=false,bool alignPointerSpine=false,IReadOnlyList<(List<Point> Points,Rectangle Bounds)> components=null,
            bool nativeContourSeam=false, Func<Rectangle, bool> verifiedNativeGap = null)
        {
            long started=Stopwatch.GetTimestamp();
            Observation Empty(string reason)=>new(frameId,Array.Empty<Candidate>(),Array.Empty<Rectangle>(),false,
                reason,Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if(source?.Pixels==null||items==null||items.Count<2||frameId<=0||source.Width<=0||source.Height<=0||
                (long)source.Width*source.Height!=source.Pixels.Length) return Empty("complete_items_unavailable");
            var client=new Rectangle(0,0,source.Width,source.Height);
            if(items.Any(item=>item.Width<=0||(!verifiedSlots&&item.Width<item.Height*1.5)||item.Height<4||!client.Contains(item))||
                items.Where((item,i)=>items.Skip(i+1).Any(other=>item.IntersectsWith(other))).Any())
                return Empty("complete_item_bounds_unverified");

            var parts=new List<(Rectangle Bounds,List<Point> Points,int Item,string Side,bool Gap,bool Conflict)>();
            var connected = components?.AsEnumerable() ?? RegionChangeDetector.Components(source)
                .Where(points => points.Count >= 4).Select(points => (Points: points, Bounds: ComponentBounds(points)));
            if (nativeContourSeam && components == null) connected = connected.ToArray();
            foreach(var (points,box) in connected)
            {
                if(points.Count<4)continue;
                var candidates=Enumerable.Range(0,items.Count).Where(i=>
                {
                    var item=items[i];
                    if(box.Height<item.Height*.25||box.Height>item.Height*1.25||box.Width>item.Height*1.25||
                        Math.Abs(box.Top+box.Height*.5-item.Top-item.Height*.5)>item.Height*.35) return false;
                    int leftGap=item.Left-box.Right,rightGap=box.Left-item.Right;
                    return leftGap>=0&&leftGap<=item.Height*.85||rightGap>=0&&rightGap<=item.Height*.85;
                }).ToArray();
                if(verifiedSlots&&candidates.Length>1)
                {
                    int Gap(int i)=>Math.Max(items[i].Left-box.Right,box.Left-items[i].Right);
                    var byDistance=candidates.OrderBy(Gap).Take(2).ToArray();
                    if(Gap(byDistance[1])-Gap(byDistance[0])>=items[byDistance[0]].Height*.2)
                        candidates=new[]{byDistance[0]};
                    // 2026-11-14 Steve Peng：雙欄第一列兩側字距接近時，以已驗證三角形的
                    // 直邊與尖端方向定位。仍須唯一列槽、留白且不能碰到正文。
                    else if(alignPointerSpine&&candidates.Any(i=>items[i].Left>=box.Right)&&
                        candidates.Any(i=>items[i].Right<=box.Left)&&
                        (IsPointer(points,box,out int facing)||PointerWithAlignedSpine(points,box,out facing))&&facing!=0)
                        candidates=candidates.Where(i=>facing>0?items[i].Left>=box.Right:items[i].Right<=box.Left).ToArray();
                }
                if(candidates.Length!=1)continue;
                if(verifiedSlots&&!IsPointer(points,box)&&(!alignPointerSpine||!PointerWithAlignedSpine(points,box)))continue;
                int index=candidates[0];var body=items[index];bool left=box.Right<=body.Left;
                int from=left?box.Right:body.Right,to=left?body.Left:box.Left;
                bool gap=to-from>=Math.Max(2,body.Height*.08);
                for(int y=box.Top;y<box.Bottom&&gap;y++)
                    for(int x=from;x<to;x++)if(source.Pixels[y*source.Width+x]!=0){gap=false;break;}
                // 2026-11-17 Steve Peng：登錄格狀選單有原尺度欄及項目兩側證據。
                // 窄縫允許以該次亮度底色分數驗證，後續完整輪廓及角色分數照原條件。
                if (!gap && to - from >= 2 && verifiedNativeGap?.Invoke(
                    Rectangle.FromLTRB(from, box.Top, to, box.Bottom)) == true) gap = true;
                // 2026-11-16 Steve Peng：合框後的矩形間距可能只剩箭尖到字框的距離。
                // 只在呼叫端已取得原像素底色遮罩時，沿實際輪廓查原重疊複核所需的兩點留白。
                if (!gap && nativeContourSeam)
                    gap = points.GroupBy(point => point.Y).All(row =>
                    {
                        int step = left ? 1 : -1;
                        int edge = left ? row.Max(point => point.X) : row.Min(point => point.X);
                        int far = edge + step * 2;
                        int start = row.Key * source.Width;
                        if (far < 0 || far >= source.Width || source.Pixels[start + edge + step] != 0)
                            return false;
                        if (source.Pixels[start + far] == 0) return true;
                        // 2026-11-16 Steve Peng：邊緣第二點可能是完整保留的筆畫。核對實際連通元件，
                        // 必須與游標分離且落在保留的項目側。第一點仍須為底色。
                        var point = new Point(far, row.Key);
                        return body.Contains(point) && connected.Any(component =>
                            (left ? component.Bounds.Left >= box.Right : component.Bounds.Right <= box.Left) &&
                            component.Bounds.Contains(point) && component.Points.Contains(point));
                    });
                parts.Add((box,points,index,left?"Left":"Right",gap,items.Any(item=>item.IntersectsWith(box))));
            }
            var result=new List<Candidate>();var footprint=new List<Rectangle>();
            foreach(var part in parts)
            {
                var item=items[part.Item];
                bool prefix=parts.Any(other=>other.Item!=part.Item&&other.Side==part.Side&&
                    Math.Abs(other.Bounds.Left-part.Bounds.Left)<=item.Height*.25&&
                    Math.Abs(other.Bounds.Height-part.Bounds.Height)<=item.Height*.3);
                bool unique=parts.Count(other=>other.Gap&&!other.Conflict)==1;
                RegionGeometryDiagnostics.Feature F(string name,double weight,double? value,string reason)
                    =>new(name,weight,value,reason,frameId,0);
                var score=new RegionGeometryDiagnostics.Score("CurrentMenuSelector",new[] {
                    F("item_side",30,1,"outside_complete_item_actual_end"),
                    F("one_item_slot",25,1,"single_vertically_aligned_item"),
                    F("menu_uniqueness",20,unique?1:0,"count_separated_components_in_current_menu"),
                    F("visible_gap",15,part.Gap?1:0,"current_analysis_mask_gap"),
                    F("appearance_or_motion",10,null,"UNKNOWN_no_appearance_or_temporal_confirmation"),
                    F("repeated_prefix",-40,prefix?1:0,"same_side_on_multiple_items"),
                    F("required_text_conflict",-60,part.Conflict?1:0,"component_vs_complete_items") });
                bool confirmed=score.Value>=85&&part.Gap&&unique&&!prefix&&!part.Conflict;
                result.Add(new(part.Bounds,part.Item,part.Side,score,confirmed?"Confirmed":score.Value>=65?"Candidate":"Uncertain"));
                if(!confirmed)continue;
                foreach(var line in part.Points.GroupBy(p=>p.Y))
                {
                    int start=-1,last=-2;
                    foreach(int x in line.Select(p=>p.X).Order())
                    {
                        if(x!=last+1)
                        {
                            if(start>=0)footprint.Add(new Rectangle(start,line.Key,last-start+1,1));
                            start=x;
                        }
                        last=x;
                    }
                    if(start>=0)footprint.Add(new Rectangle(start,line.Key,last-start+1,1));
                }
            }
            return new(frameId,result.ToArray(),footprint.ToArray(),footprint.Count>0,
                footprint.Count>0?"separated_current_selector":"selector_absent_or_unconfirmed",
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        internal static Rectangle ComponentBounds(List<Point> points)
        {
            int left=points[0].X,right=left,top=points[0].Y,bottom=top;
            foreach(var point in points)
            {
                left=Math.Min(left,point.X); right=Math.Max(right,point.X);
                top=Math.Min(top,point.Y); bottom=Math.Max(bottom,point.Y);
            }
            return Rectangle.FromLTRB(left,top,right+1,bottom+1);
        }

        // A weak contour edge can precede the actual straight spine. Align within a
        // small fraction of the component width; classify the core but return the
        // original connected pixels, and keep the complete-item/gap checks.
        internal static bool PointerWithAlignedSpine(List<Point> points,Rectangle box) =>
            PointerWithAlignedSpine(points,box,out _);

        private static bool PointerWithAlignedSpine(List<Point> points,Rectangle box,out int facing)
        {
            facing=0;
            int limit=Math.Max(1,box.Width/12);
            foreach (int direction in new[] { 1, -1 })
            {
                int edge=direction==1 ? box.Left : box.Right-1;
                for (int d=1;d<=limit;d++)
                {
                    if (points.Count(p=>p.X==edge+direction*(d-1))>=box.Height*.7) break;
                    int spine=edge+direction*d;
                    if (points.Count(p=>p.X==spine)<box.Height*.7) continue;
                    var core=points.Where(p=>direction*(p.X-spine)>=0).ToList();
                    if (IsPointer(core,Rectangle.FromLTRB(core.Min(p=>p.X),box.Top,core.Max(p=>p.X)+1,box.Bottom),out facing))
                        return true;
                    break;
                }
            }
            return false;
        }

        // 局部複核需額外證明是成形指標，避免欄邊分離的單字被當成游標。
        internal static bool IsPointer(List<Point> points,Rectangle box) => IsPointer(points,box,out _);

        private static bool IsPointer(List<Point> points,Rectangle box,out int facing)
        {
            facing=0;
            int band=box.Height/4;
            if(band==0||points.Count<(long)box.Width*box.Height*.4)return false;
            int start=0,end=0,left=0,right=0;
            foreach(var point in points)
            {
                if(point.Y<box.Top+band) start++;
                else if(point.Y>=box.Bottom-band) end++;
                if(point.X==box.Left) left++;
                if(point.X==box.Right-1) right++;
            }
            int middle=points.Count-start-end;
            double centerWidth=(double)middle/(box.Height-2*band);
            bool leftSpine=left>=box.Height*.7,rightSpine=right>=box.Height*.7;
            if(centerWidth<=1.4*Math.Max(start,end)/band||!(leftSpine||rightSpine))return false;
            if(leftSpine!=rightSpine)facing=leftSpine?1:-1;
            return true;
        }
    }
}
