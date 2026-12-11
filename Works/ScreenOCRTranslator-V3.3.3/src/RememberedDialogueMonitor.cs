using System;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator
{
    // 2026-12-07 Steve Peng：外部完整面板原本只有精確PNG身分，未共用舊監看的灰階／筆畫與文字列。
    // 此類只判穩與阻止同文重送；不取得畫權、不改圖片、不保有Bitmap。來源不明時交回人工。
    internal sealed class RememberedDialogueMonitor
    {
        // ponytail: 保守逐列99.9%筆畫支持；非跨遊戲語意快取，動畫漏命中可人工補救。
        internal const double DifferenceLimit = .001;
        internal const int MaxGeometryTolerancePx = 5;
        private int geometryTolerancePx;
        internal Point CaptureOrigin { get; set; }
        // 2026-12-08 Steve Peng：舊反射入口需要真正的無參數建構式，C# optional參數不能代替。
        internal RememberedDialogueMonitor() : this(MaxGeometryTolerancePx) { }
        internal RememberedDialogueMonitor(int geometryTolerancePx = MaxGeometryTolerancePx)
            => GeometryTolerancePx = geometryTolerancePx;
        internal int GeometryTolerancePx
        {
            get => geometryTolerancePx;
            set
            {
                ValidateGeometryTolerance(value);
                if (geometryTolerancePx == value) return;
                geometryTolerancePx = value;
                Reset();
            }
        }
        private string context;
        private MonitoredRowEvidence.Source pending, admitted;
        private DateTimeOffset pendingAt;
        internal double LastDifference { get; private set; }
        internal string LastComparisonReason { get; private set; }

        internal void Reset() { context=null; pending=admitted=null; LastDifference=double.NaN; LastComparisonReason="context_reset"; }
        internal void Unconfirmed() { pending=null; }

        // 輸入同來源當幀完整面板及時間；輸出waiting/send/same/no_text。
        // 穩定基準與最後已派送內容獨立；失敗不自動無限重試，玩家仍可立即手動翻譯。
        internal string Observe(Bitmap image,string sourceContext,DateTimeOffset now,int stableMs)
        {
            if(context!=sourceContext) { Reset(); context=sourceContext; }
            var current=ReadAt(image, CaptureOrigin);
            if(current==null) { pending=admitted=null; return "no_text"; }
            if(admitted!=null && Same(admitted,current)) { pending=null; return "same"; }
            if(pending==null || !Same(pending,current)) { pending=current;pendingAt=now;return "waiting"; }
            if((now-pendingAt).TotalMilliseconds<Math.Max(250,stableMs))return "waiting";
            admitted=current;pending=null;return "send";
        }

        internal bool Matches(Bitmap image,string sourceContext) => context==sourceContext && admitted!=null &&
            ReadAt(image, CaptureOrigin) is { } current && Same(admitted,current);

        private bool Same(MonitoredRowEvidence.Source before,MonitoredRowEvidence.Source current)
        {
            var comparison = CompareBody(before, current, geometryTolerancePx);
            LastDifference = comparison.Difference;
            LastComparisonReason = comparison.Reason;
            return comparison.Content == MonitoredRowEvidence.Content.Same;
        }

        // 2026-12-08 Steve Peng：原CompareForReuse平移後的RowScore未包含外層位移，Y+2完整正文被拒絕。
        // 輸入為同來源、同區域、同語境的完整原尺寸特徵；來源身分由呼叫端先核對。
        // 僅沿完整Ink外框取得一個整體位移，不縮放或讓各字另選位移；四邊與全部新舊Ink均須有證據。
        // 輸出沿原current座標的Alignment、差異及原因；不改送圖、精確快取key、畫權或共用原位Align。
        internal static MonitoredRowEvidence.Result CompareBody(MonitoredRowEvidence.Source before,
            MonitoredRowEvidence.Source current, int geometryTolerancePx)
        {
            ValidateGeometryTolerance(geometryTolerancePx);
            MonitoredRowEvidence.Result Unknown(string reason) => new(MonitoredRowEvidence.Content.Unknown,
                false, false, double.NaN, Array.Empty<MonitoredRowEvidence.RowScore>(), reason);
            if (!CompleteSource(before) || !CompleteSource(current)) return Unknown("complete_source_unavailable");
            if (SameOutsideBlinkingPointer(before, current))
                return new(MonitoredRowEvidence.Content.Same, false, false, Difference(before, current),
                    Array.Empty<MonitoredRowEvidence.RowScore>(), "same_outside_blinking_pointer");
            var oldInk = InkBounds(before); var newInk = InkBounds(current);
            if (oldInk.IsEmpty || newInk.IsEmpty) return Unknown("complete_ink_unavailable");
            int dx = newInk.Left - oldInk.Left, dy = newInk.Top - oldInk.Top;
            long left = (long)current.Domain.Left - dx - before.Domain.Left;
            long top = (long)current.Domain.Top - dy - before.Domain.Top;
            long right = (long)current.Domain.Right - dx - before.Domain.Right;
            long bottom = (long)current.Domain.Bottom - dy - before.Domain.Bottom;
            if (Math.Abs((long)dx) > geometryTolerancePx || Math.Abs((long)dy) > geometryTolerancePx ||
                Math.Abs(left) > geometryTolerancePx || Math.Abs(top) > geometryTolerancePx ||
                Math.Abs(right) > geometryTolerancePx || Math.Abs(bottom) > geometryTolerancePx)
                return Unknown("captured_geometry_outside_tolerance");
            if (oldInk.Size != newInk.Size || before.Rows.Length != current.Rows.Length)
                return Unknown("complete_ink_extent_or_rows_uncomparable");
            Rectangle Offset(Rectangle box) { box.Offset(-dx, -dy); return box; }
            var aligned = current with { Domain = Offset(current.Domain),
                Rows = current.Rows.Select(Offset).ToArray(), Items = current.Items.Select(Offset).ToArray() };
            var proof = MonitoredRowEvidence.Compare(before, aligned, .1);
            var scores = proof.Rows.Select(row => row with { Alignment = new Point(dx + row.Alignment.X, dy + row.Alignment.Y) }).ToArray();
            double difference = AlignedDifference(before, current, scores);
            if (!double.IsFinite(difference)) return Unknown("complete_ink_coverage_unavailable");
            if (proof.Content != MonitoredRowEvidence.Content.Same || proof.Rows.Any(row => row.Alignment != Point.Empty))
                return proof with { Content = proof.Content == MonitoredRowEvidence.Content.Same ? MonitoredRowEvidence.Content.Unknown : proof.Content,
                    Rows = scores, Difference = difference,
                    Reason = "complete_body_crosscheck_rejected:" + proof.Reason };
            // 新幾何路徑以完整二值特徵核對；不讓長列分母稀釋新增的一筆或濁點。
            if (difference > DifferenceLimit || difference != 0)
                return new(MonitoredRowEvidence.Content.Changed, false, false, difference, scores, "complete_body_ink_changed");
            return proof with { Rows = scores, Difference = difference, Reason = "captured_geometry_complete_ink_same" };
        }

        private static void ValidateGeometryTolerance(int value)
        {
            if (value < 0 || value > MaxGeometryTolerancePx)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Geometry tolerance must be between 0 and 5 captured pixels.");
        }

        private static bool CompleteSource(MonitoredRowEvidence.Source source)
        {
            if (source == null || source.Domain.Width < 2 || source.Domain.Height < 2 ||
                (long)source.Domain.Width * source.Domain.Height > 2_000_000) return false;
            int length = source.Domain.Width * source.Domain.Height;
            if (source.Ink?.Length != length || source.Gray?.Length != length || source.Excluded?.Length != length ||
                source.OriginalInk != null && source.OriginalInk.Length != length ||
                source.Items == null || source.Rows == null || source.Rows.Length == 0 || source.Excluded.Any(value => value)) return false;
            int next = source.Domain.Top;
            foreach (var row in source.Rows.OrderBy(row => row.Top))
            {
                if (row.Left != source.Domain.Left || row.Width != source.Domain.Width || row.Top != next ||
                    row.Height <= 0 || row.Bottom > source.Domain.Bottom) return false;
                next = row.Bottom;
            }
            return next == source.Domain.Bottom;
        }

        private static Rectangle InkBounds(MonitoredRowEvidence.Source source)
        {
            int left = source.Domain.Right, top = source.Domain.Bottom, right = source.Domain.Left, bottom = source.Domain.Top;
            for (int y = source.Domain.Top; y < source.Domain.Bottom; y++)
                for (int x = source.Domain.Left; x < source.Domain.Right; x++)
                    if (source.Ink[(y - source.Domain.Top) * source.Domain.Width + x - source.Domain.Left] != 0)
                    { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x + 1); bottom = Math.Max(bottom, y + 1); }
            return right > left && bottom > top ? Rectangle.FromLTRB(left, top, right, bottom) : Rectangle.Empty;
        }

        // 功能：沿 RowScore.Alignment 核對原尺寸完整字帶；裁缺或額外墨跡拒絕，不改送圖與精確快取。
        private static double AlignedDifference(MonitoredRowEvidence.Source before,MonitoredRowEvidence.Source current,MonitoredRowEvidence.RowScore[] scores)
        {
            double maximum=0;var covered=new bool[current.Ink.Length];
            for(int rowIndex=0;rowIndex<before.Rows.Length;rowIndex++)
            {
                var row=before.Rows[rowIndex];var shift=scores[rowIndex].Alignment;int union=0,changed=0;
                for(int y=row.Top;y<row.Bottom;y++)for(int x=row.Left;x<row.Right;x++)
                {
                    int oldIndex=(y-before.Domain.Top)*before.Domain.Width+x-before.Domain.Left;bool oldInk=before.Ink[oldIndex]!=0;
                    int nx=x+shift.X,ny=y+shift.Y;
                    if(!current.Domain.Contains(nx,ny)){if(oldInk)return double.NaN;continue;}
                    int index=(ny-current.Domain.Top)*current.Domain.Width+nx-current.Domain.Left;covered[index]=true;bool newInk=current.Ink[index]!=0;
                    if(oldInk||newInk)union++;if(oldInk!=newInk)changed++;
                }
                maximum=Math.Max(maximum,union>0?(double)changed/union:0);
            }
            for(int i=0;i<current.Ink.Length;i++)if(current.Ink[i]!=0&&!covered[i])return double.NaN;
            return maximum;
        }

        // 2026-12-07 Steve Peng：逐列嚴格筆畫差把獨立續頁箭頭亮滅當新文，導致重送及合法回覆只入歷史。
        // 只沿既有連通元件／IsPointer確認一個完整實心箭頭；可旋轉核對上下箭頭，不改原圖或原位畫權。
        // 輸入須同來源同尺寸，箭頭外的二值正文必須逐點一致；任何其他字／數值變動均拒用。
        private static bool SameOutsideBlinkingPointer(MonitoredRowEvidence.Source before,MonitoredRowEvidence.Source after)
        {
            if(before==null || after==null || before.Domain!=after.Domain)return false;
            int first=-1;
            for(int i=0;i<before.Ink.Length;i++)if((before.Ink[i]!=0)!=(after.Ink[i]!=0)){first=i;break;}
            if(first<0)return false;
            var visible=before.Ink[first]!=0?before:after;
            var hidden=ReferenceEquals(visible,before)?after:before;
            var feature=new RegionChangeDetector.Feature{Width=visible.Domain.Width,Height=visible.Domain.Height,
                Pixels=visible.Ink.Select(v=>(byte)(v==0?0:1)).ToArray()};
            var seed=new Point(first%feature.Width,first/feature.Width);
            var points=RegionChangeDetector.Components(feature).FirstOrDefault(part=>part.Contains(seed));
            if(points==null)return false;
            var bounds=RegionCursorAnalysis.ComponentBounds(points);
            if(bounds.Left<=0 || bounds.Top<=0 || bounds.Right>=feature.Width || bounds.Bottom>=feature.Height ||
                bounds.Width>feature.Height*.25 || bounds.Height>feature.Height*.25)return false;
            var rotated=points.Select(p=>new Point(p.Y,p.X)).ToList();
            if(!RegionCursorAnalysis.IsPointer(points,bounds) &&
                !RegionCursorAnalysis.IsPointer(rotated,RegionCursorAnalysis.ComponentBounds(rotated)))return false;
            // 實心箭頭的每一橫／直截面均連續；有孔的數字或文字不能只因外形分數相近就被排除。
            if(!points.GroupBy(p=>p.Y).All(row=>row.Max(p=>p.X)-row.Min(p=>p.X)+1==row.Count()) ||
                !points.GroupBy(p=>p.X).All(column=>column.Max(p=>p.Y)-column.Min(p=>p.Y)+1==column.Count()))return false;
            var arrow=points.Select(p=>p.Y*feature.Width+p.X).ToHashSet();
            if(arrow.Any(i=>hidden.Ink[i]!=0))return false;
            for(int i=0;i<before.Ink.Length;i++)
                if((before.Ink[i]!=0)!=(after.Ink[i]!=0) && !arrow.Contains(i))return false;
            return true;
        }

        // 比較同尺寸同面板座標；取兩幀各列的最大前景差，避免大面積留白稀釋小數字／附點。
        // 舊列級評分及局部字形作交叉核對，分母不是整張彩圖面積。
        internal static double Difference(MonitoredRowEvidence.Source before,MonitoredRowEvidence.Source current)
        {
            if(before==null || current==null || before.Domain!=current.Domain)return 1;
            double maximum=0;
            foreach(var row in before.Rows.Concat(current.Rows))
            {
                int union=0,changed=0;
                for(int y=row.Top;y<row.Bottom;y++)for(int x=row.Left;x<row.Right;x++)
                {
                    int index=(y-before.Domain.Top)*before.Domain.Width+x-before.Domain.Left;
                    bool oldInk=before.Ink[index]!=0,newInk=current.Ink[index]!=0;
                    if(oldInk||newInk)union++;if(oldInk!=newInk)changed++;
                }
                maximum=Math.Max(maximum,union>0?(double)changed/union:0);
            }
            return maximum;
        }

        internal static MonitoredRowEvidence.Source Read(Bitmap image) => ReadAt(image, Point.Empty);

        // 2026-12-08 Steve Peng：裁圖內Point.Empty無法區分遠處的相同面板。
        // 捕獲時的client原點一併保存於Domain、Items及Rows；桌面移窗不改client座標。
        internal static MonitoredRowEvidence.Source ReadAt(Bitmap image, Point capturedClientOrigin)
        {
            if(image==null || (long)image.Width*image.Height>2_000_000)return null;
            var box=new Rectangle(Point.Empty,image.Size);
            var domain = new Rectangle(capturedClientOrigin, image.Size);
            var raw=MonitoredRowEvidence.Read(image,box,capturedClientOrigin,new[]{domain},null,48);
            if(raw==null)return null;
            var feature=new RegionChangeDetector.Feature {Width=image.Width,Height=image.Height,HasText=true,
                Pixels=raw.Ink.Select(value=>(byte)(value==0?0:1)).ToArray()};
            var rows=SceneRegionDetector.TextRows(feature);
            var mapped = rows.Select(row => { row.Offset(capturedClientOrigin); return row; }).ToArray();
            return rows.Count==0?null:MonitoredRowEvidence.Read(image,box,capturedClientOrigin,mapped,null,48);
        }
    }
}
