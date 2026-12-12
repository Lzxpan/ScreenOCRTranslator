using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator
{
    internal static class ShopPanelLayout
    {
        internal sealed record Layout(Rectangle Frame, Rectangle Names, Rectangle Prices, int Count)
        {
            internal TranslationRegion Border { get; init; }
        }

        internal static bool IsAdaptive(TranslationRegion region) => region.ShopItemNames && !region.TextOnlyDetection;
        internal static List<float> RowEdges(int count) => Enumerable.Range(0, count + 1).Select(row => (float)row / count).ToList();

        internal static Layout Register(Bitmap selection, TranslationRegion region)
        {
            if (selection == null || region.BorderTemplate.Length == 0) return null;
            var canvas = new Rectangle(Point.Empty, selection.Size);
            var layout = Find(selection, canvas, SceneRegionDetector.Detect(selection, geometryOnly: true),
                region.BackgroundTolerance, separatePrice: null);
            if (layout == null) return null;
            region.TextBounds = ProfileGeometry.ToRelative(layout.Names, canvas);
            region.RowEdges = RowEdges(layout.Count);
            region.ShopPriceSeparate = layout.Prices.IsEmpty;
            region.CursorFeatures.Clear();
            return layout;
        }

        // 2026-11-15 Steve Peng：固定高度登錄無法跟隨品項增減。沿用幾何候選的四邊證據，
        // 用上緣與左右邊對齊登錄位置，面板高度與列數一律取當幀。
        internal static Layout Find(Bitmap image, TranslationRegion region, IReadOnlyList<TranslationRegion> candidates)
            => Find(image, ProfileGeometry.ToScreen(region.Bounds, new Rectangle(Point.Empty, image.Size)), candidates,
                region.BackgroundTolerance, region.ShopPriceSeparate);

        internal static Layout Track(Bitmap image, TranslationRegion region, Layout last)
            => last?.Border != null && RegionBorderDetector.TryValidateTrackedLocation(image, last.Border, last.Frame, out var inner)
                ? Read(image, last.Frame, inner, region.BackgroundTolerance, region.ShopPriceSeparate) is { } layout ? layout with { Border = last.Border } : null
                : null;

        private static Layout Find(Bitmap image, Rectangle expected, IReadOnlyList<TranslationRegion> candidates,
            int tolerance, bool? separatePrice)
        {
            var canvas = new Rectangle(Point.Empty, image.Size);
            int margin = expected.Width / 6;
            var matches = candidates.Select(candidate =>
            {
                var frame = ProfileGeometry.ToScreen(candidate.Bounds, canvas);
                return (Border: candidate, Frame: frame, Inner: RegionBorderDetector.TextRectangle(candidate, frame),
                    Left: Math.Abs(frame.Left - expected.Left), Right: Math.Abs(frame.Right - expected.Right),
                    Top: Math.Abs(frame.Top - expected.Top));
            }).Where(match => match.Left <= margin && match.Right <= margin && match.Top <= margin / 2 &&
                canvas.Contains(match.Frame) && match.Frame.Contains(match.Inner) && match.Frame != match.Inner)
                .OrderBy(match => match.Left + match.Right + 2 * match.Top);
            foreach (var match in matches)
            {
                var layout = separatePrice == true ? null : Read(image, match.Frame, match.Inner, tolerance, false);
                if (layout == null && separatePrice != false) layout = Read(image, match.Frame, match.Inner, tolerance, true);
                if (layout != null) return layout with { Border = match.Border };
            }
            return null;
        }

        private static Layout Read(Bitmap image, Rectangle frame, Rectangle inner, int tolerance, bool separatePrice)
        {
            var source = MonitoredRowEvidence.Read(image, inner, Point.Empty, null, null, tolerance);
            if (source == null) return null;
            int width = inner.Width, height = inner.Height;
            bool Stroke(int x, int y) => Math.Abs((int)source.Ink[y * width + x]) >= source.Contrast * 2;
            var columns = new int[width];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if (Stroke(x, y)) columns[x]++;
            var occupied = Runs(columns, Math.Max(2, height / 28), 0);
            if (occupied.Count == 0 || !separatePrice && occupied.Count < 2) return null;
            var separation = occupied.Zip(occupied.Skip(1), (left, right) => (Left: left.End, Right: right.Start))
                .OrderByDescending(gap => gap.Right - gap.Left).FirstOrDefault();
            int split = separatePrice ? width : (separation.Left + separation.Right) / 2;

            var rowInk = new int[height];
            for (int y = 0; y < height; y++)
                for (int x = separatePrice ? 0 : split; x < width; x++)
                    if (Stroke(x, y)) rowInk[y]++;
            var rows = Runs(rowInk, Math.Max(3, rowInk.Max() / 10), Math.Max(2, width / 120))
                .Where(row => row.End - row.Start >= Math.Max(4, width / 40)).ToArray();
            if (rows.Length is < 1 or > 10) return null;
            var heights = rows.Select(row => row.End - row.Start).Order().ToArray();
            int letter = heights[heights.Length / 2];
            int gutter = separation.Right - separation.Left;
            // 2026-11-17 Steve Peng：分框購物沒有同框價碼可當列錨點。沿用品名筆畫的實體列與原列距容差，
            // 只接受一個名稱欄。初次登錄記住價格在框外，既有同框價碼設定不跳到其他解讀方式。
            if ((separatePrice ? gutter >= letter : gutter < letter) ||
                heights[0] < letter * .65 || heights[^1] > letter * 1.35) return null;

            var centers = rows.Select(row => (row.Start + row.End) / 2).ToArray();
            var spacing = centers.Zip(centers.Skip(1), (above, below) => below - above).Order().ToArray();
            int pitch = spacing.Length == 0 ? height : spacing[spacing.Length / 2];
            if (pitch < letter || spacing.Any(gap => Math.Abs(gap - pitch) > letter * .25)) return null;

            int top = Math.Max(0, centers[0] - pitch / 2), bottom = Math.Min(height, centers[^1] + (pitch + 1) / 2);
            int nameLeft = split, inkTop = height, inkBottom = 0, inkRight = 0, pointerEnd = 0;
            for (int row = 0; row < rows.Length; row++)
            {
                int from = row == 0 ? 0 : (centers[row - 1] + centers[row]) / 2;
                int to = row + 1 == rows.Length ? height : (centers[row] + centers[row + 1]) / 2;
                var counts = new int[split];
                for (int y = from; y < to; y++)
                    for (int x = 0; x < split; x++)
                        if (Stroke(x, y)) counts[x]++;
                var labels = Runs(counts, 2, 1);
                if (labels.Count == 0) return null;
                int start = labels[0].Start;
                if (labels.Count > 1 && labels[0].End - start <= (separatePrice ? pitch : letter) &&
                    labels[1].Start - labels[0].End >= Math.Max(2, letter / 12))
                {
                    var points = new List<Point>();
                    for (int y = from; y < to; y++)
                        for (int x = start; x < labels[0].End; x++)
                            if (Stroke(x, y)) points.Add(new Point(x, y));
                    var tip = RegionCursorAnalysis.ComponentBounds(points);
                    if (tip.Height >= letter / 2 && (RegionCursorAnalysis.IsPointer(points, tip) ||
                        RegionCursorAnalysis.PointerWithAlignedSpine(points, tip)))
                    {
                        pointerEnd = Math.Max(pointerEnd, tip.Right);
                        start = labels[1].Start;
                    }
                }
                // Keep the light fringe and marks over/under the line in the original name crop.
                start = Math.Max(pointerEnd, start - Math.Max(1, letter / 16));
                nameLeft = Math.Min(nameLeft, start);
                for (int y = from; y < to; y++)
                    for (int x = start; x < split; x++)
                        if (source.Ink[y * width + x] != 0)
                        {
                            inkTop = Math.Min(inkTop, y);
                            inkBottom = Math.Max(inkBottom, y + 1);
                            inkRight = Math.Max(inkRight, x + 1);
                        }
            }

            if (pointerEnd > nameLeft || inkBottom <= inkTop) return null;
            int right = separatePrice ? Math.Min(width, inkRight + 2) :
                Math.Min(Math.Max(separation.Left, inkRight) + 2, separation.Right - 1);
            var names = Rectangle.FromLTRB(inner.X + nameLeft, inner.Y + Math.Min(top, Math.Max(0, inkTop - 1)),
                inner.X + right, inner.Y + Math.Max(bottom, Math.Min(height, inkBottom + 1)));
            var prices = separatePrice ? Rectangle.Empty :
                Rectangle.FromLTRB(inner.X + separation.Right, inner.Y, inner.Right, inner.Bottom);
            return new Layout(frame, names, prices, rows.Length);
        }

        private static List<(int Start, int End)> Runs(int[] counts, int threshold, int bridge)
        {
            var runs = new List<(int Start, int End)>();
            for (int i = 0; i < counts.Length; i++)
            {
                if (counts[i] < threshold) continue;
                if (runs.Count != 0 && i - runs[^1].End <= bridge) runs[^1] = (runs[^1].Start, i + 1);
                else runs.Add((i, i + 1));
            }
            return runs;
        }
    }
}
