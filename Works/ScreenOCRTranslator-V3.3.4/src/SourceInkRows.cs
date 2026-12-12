using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Rect = System.Drawing.Rectangle;

namespace ScreenOCRTranslator
{
    internal static class SourceInkRows
    {
        // 2026-11-27 Steve Peng：原自動群組直接接收 DB 框，空白與多列會一起合併。
        // 只拆分當幀軸對齊框內已證明分離的筆畫列，保留單列原框供選單判定。
        // 各子框留在父框內，分列若移除任何非底色像素就保留原範圍。回貼資格照既有流程。
        internal static IReadOnlyList<DetectedText> Refine(Bitmap frame, IReadOnlyList<DetectedText> boxes)
        {
            if (!boxes.Any(d => Eligible(d, frame.Size)))
                return boxes;

            using var bgr = TextRegionDetector.CopyBgr(frame);
            byte[][] pixels = null;
            bool captured = false;
            var revised = new List<DetectedText>(boxes.Count);
            foreach (var box in boxes)
            {
                if (!Eligible(box, frame.Size))
                {
                    revised.Add(box);
                    continue;
                }

                var narrow = box.Polygon;
                var pieces = new[] { narrow };
                float top = narrow.Min(p => p.Y), bottom = narrow.Max(p => p.Y);
                float left = narrow.Min(p => p.X), right = narrow.Max(p => p.X);
                if (bottom - top >= 13 && right - left >= 16)
                {
                    if (!captured)
                    {
                        pixels = SnapshotPixels(bgr);
                        captured = true;
                    }
                    if (pixels != null)
                        pieces = SplitCompleteRows(pixels, bgr.Cols, bgr.Rows, narrow);
                }

                if (pieces.Length == 1 && ReferenceEquals(pieces[0], box.Polygon))
                {
                    revised.Add(box);
                    continue;
                }

                foreach (var polygon in pieces)
                    revised.Add(new DetectedText {
                        Bounds = BoundsOf(polygon),
                        Polygon = polygon,
                        Score = box.Score,
                        MinimumScore = box.MinimumScore
                    });
            }
            // 2026-12-01 Steve Peng：濁點的重疊 DB 小框曾被另列送譯。
            // 只在當幀完整元件能證明成對附點屬於唯一主字時回接；不改全域字高門檻。
            if (!revised.Any(mark => revised.Any(body => AccentNeighbour(mark, body, frame.Size))))
                return revised;
            pixels ??= SnapshotPixels(bgr);
            return pixels == null ? revised : RejoinAccents(pixels, frame.Width, frame.Height, revised);
        }

        private static bool AccentNeighbour(DetectedText mark, DetectedText body, System.Drawing.Size frame) =>
            !ReferenceEquals(mark, body) && Eligible(mark, frame) && BodyEnvelopeEligible(body, frame) &&
            Math.Min(mark.Score, body.Score) >= Math.Max(mark.MinimumScore, body.MinimumScore) &&
            mark.Bounds.Height * 1.6 < body.Bounds.Height && body.Bounds.Left <= mark.Bounds.Left &&
            body.Bounds.Right >= mark.Bounds.Right && mark.Bounds.Top < body.Bounds.Top &&
            mark.Bounds.Bottom > body.Bounds.Top &&
            mark.Bounds.Bottom <= body.Bounds.Top + body.Bounds.Height * .5;

        // 2026-12-01 Steve Peng：分組與正式幾何曾分別讀取修整／原始候選，靜態五列仍送成六欄。
        // 在兩個消費端之前共用當幀附點歸屬；不啟用原有分列器或修改判穩／送譯門檻。
        internal static IReadOnlyList<DetectedText> RejoinCurrentAccents(Bitmap frame, IReadOnlyList<DetectedText> boxes)
        {
            if (boxes == null || !boxes.Any(mark => boxes.Any(body => AccentNeighbour(mark, body, frame.Size)) ||
                boxes.Count(body => CrossRowParent(mark, body, frame.Size)) >= 2))
                return boxes;
            using var bgr = TextRegionDetector.CopyBgr(frame);
            var pixels = SnapshotPixels(bgr);
            if (pixels == null) return boxes;
            var joined = RejoinAccents(pixels, frame.Width, frame.Height, boxes.ToList()).ToList();
            return RemoveCoveredCrossRows(pixels, frame.Width, frame.Size, joined);
        }

        private static bool CrossRowParent(DetectedText fragment, DetectedText body, System.Drawing.Size frame) =>
            !ReferenceEquals(fragment, body) && BodyEnvelopeEligible(fragment, frame) && BodyEnvelopeEligible(body, frame) &&
            body.Bounds.Height > fragment.Bounds.Height * 1.6 && body.Bounds.Left <= fragment.Bounds.Left &&
            body.Bounds.Right >= fragment.Bounds.Right && body.Bounds.IntersectsWith(fragment.Bounds);

        // 功能：移除橫跨兩個已完整文字列、且沒有任何獨有前景的重複候選。
        // 輸入同幀灰階及候選，輸出保留來源；不把跨列框併入某一列、不改回覆ID或畫權。
        // 完整元件碰框、背景不可信、獨有筆畫或父來源也待移除時，保留原候選。
        private static IReadOnlyList<DetectedText> RemoveCoveredCrossRows(byte[][] pixels, int width,
            System.Drawing.Size size, List<DetectedText> boxes)
        {
            var bands = new Dictionary<DetectedText, (Rect Bounds, int Background, int BackgroundRgb)>();
            var removed = new Dictionary<DetectedText, DetectedText[]>();
            foreach (var fragment in boxes)
            {
                var possible = boxes.Where(body => CrossRowParent(fragment, body, size)).ToArray();
                if (possible.Length < 2) continue;
                foreach (var body in possible)
                    if (!bands.ContainsKey(body) && CompleteInkBand(pixels, width, body.Bounds, out var band,
                        out int background, out int backgroundRgb)) bands[body] = (band, background, backgroundRgb);
                var parents = possible.Where(body => bands.TryGetValue(body, out var band) &&
                    band.Bounds.Height > fragment.Bounds.Height * 1.2).ToArray();
                if (parents.Length < 2 || parents.Select(body => bands[body].BackgroundRgb).Distinct().Count() != 1) continue;
                int bg = bands[parents[0]].Background, bgRgb = bands[parents[0]].BackgroundRgb, ink = 0;
                var used = new HashSet<DetectedText>(); bool covered = true;
                for (int y = fragment.Bounds.Top; y < fragment.Bounds.Bottom && covered; y++)
                    for (int x = fragment.Bounds.Left; x < fragment.Bounds.Right; x++)
                    {
                        if (ColorAt(pixels[0], y * width + x) == bgRgb) continue;
                        // 原RGB非底色但灰階證據不足的筆畫屬未知，不可當成沒有獨有前景。
                        if (Math.Abs(pixels[1][y * width + x] - bg) < 40) { covered = false; break; }
                        ink++;
                        var owners = parents.Where(body => bands[body].Bounds.Contains(x, y)).ToArray();
                        if (owners.Length != 1) { covered = false; break; }
                        used.Add(owners[0]);
                    }
                var ordered = used.OrderBy(body => bands[body].Bounds.Top).ToArray();
                if (!covered || ink == 0 || ordered.Length < 2 ||
                    ordered.Zip(ordered.Skip(1), (a, b) => bands[a].Bounds.Bottom > bands[b].Bounds.Top).Any(overlap => overlap))
                    continue;
                removed[fragment] = ordered;
            }
            return boxes.Where(box => !removed.TryGetValue(box, out var parents) || parents.Any(removed.ContainsKey)).ToArray();
        }

        private static bool CompleteInkBand(byte[][] pixels, int width, Rect box, out Rect band,
            out int background, out int backgroundRgb)
        {
            band = Rect.Empty; backgroundRgb = 0;
            var gray = pixels[1]; int leader = 0, votes = 0;
            var histogram = new int[256];
            for (int y = box.Top; y < box.Bottom; y++)
                for (int x = box.Left; x < box.Right; x++)
                {
                    int i = y * width + x; histogram[gray[i]]++;
                    int color = ColorAt(pixels[0], i);
                    if (votes == 0) leader = color;
                    votes += color == leader ? 1 : -1;
                }
            backgroundRgb = leader;
            background = Array.IndexOf(histogram, histogram.Max());
            if (histogram[background] < .56 * box.Width * box.Height) return false;
            var mask = new byte[checked(box.Width * box.Height)]; int top = box.Bottom, bottom = box.Top, backgroundCount = 0;
            for (int y = 0; y < box.Height; y++)
                for (int x = 0; x < box.Width; x++)
                {
                    int pixel = (box.Top + y) * width + box.Left + x;
                    if (ColorAt(pixels[0], pixel) == leader) { backgroundCount++; continue; }
                    if (Math.Abs(gray[pixel] - background) < 40) return false;
                    if (x == 0 || y == 0 || x == box.Width - 1 || y == box.Height - 1) return false;
                    mask[y * box.Width + x] = 255; top = Math.Min(top, box.Top + y); bottom = Math.Max(bottom, box.Top + y + 1);
                }
            if (bottom <= top || backgroundCount < .56 * mask.Length) return false;
            using var binary = new Mat(box.Height, box.Width, MatType.CV_8UC1);
            Marshal.Copy(mask, 0, binary.Data, mask.Length);
            using var labels = new Mat(); using var stats = new Mat(); using var centers = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(binary, labels, stats, centers, PixelConnectivity.Connectivity8);
            int glyphHeight = Enumerable.Range(1, count - 1).Select(id => stats.At<int>(id, 3)).DefaultIfEmpty(0).Max();
            if (glyphHeight == 0 || bottom - top > glyphHeight * 1.8) return false;
            band = Rect.FromLTRB(box.Left, top, box.Right, bottom); return true;
        }

        // 原DB主字四邊形可有微斜；此例外只供完整附點歸屬，不放寬原分列器的軸對齊限制。
        private static bool BodyEnvelopeEligible(DetectedText body, System.Drawing.Size frame) =>
            body.Polygon is { Length: 4 } polygon && polygon.Distinct().Count() == 4 &&
            float.IsFinite(body.Score) && float.IsFinite(body.MinimumScore) && body.Score >= body.MinimumScore &&
            body.Bounds.Width > 0 && body.Bounds.Height > 0 && new Rect(System.Drawing.Point.Empty, frame).Contains(body.Bounds) &&
            polygon.All(p => float.IsFinite(p.X) && float.IsFinite(p.Y) && p.X >= body.Bounds.Left &&
                p.X < body.Bounds.Right && p.Y >= body.Bounds.Top && p.Y < body.Bounds.Bottom);

        // 功能：以同幀局部連通元件回接重疊成對附點，保留所有原來源像素。
        // 輸入既有BGR／灰階快照及候選；只更新唯一有筆畫支持的主框，模糊背景／獨立短字原樣保留。
        // 暫存遮罩只涵蓋局部聯集並於本次呼叫釋放，不保存畫權或跨幀資料。
        private static IReadOnlyList<DetectedText> RejoinAccents(byte[][] pixels, int width, int height,
            List<DetectedText> boxes)
        {
            var size = new System.Drawing.Size(width, height);
            var original = boxes.ToArray();
            var attached = new List<(DetectedText Mark, DetectedText Body)>();
            foreach (var mark in original)
            {
                var owners = original.Where(body => AccentNeighbour(mark, body, size) &&
                    PairedAccentInk(pixels, width, height, mark.Bounds, body.Bounds)).ToArray();
                if (owners.Length != 1) continue;
                attached.Add((mark, owners[0]));
            }
            // 先以同一份原始候選驗證，再一次回接，避免首個附點改框後影響第二個附點判定。
            // 若某附點同時是另一群的主體，歸屬尚不獨立，整批保持原候選。
            if (attached.Any(a => attached.Any(b => ReferenceEquals(a.Mark, b.Body)))) return boxes;
            foreach (var group in attached.GroupBy(pair => pair.Body))
            {
                var body = group.Key;
                var marks = group.Select(pair => pair.Mark).ToArray();
                var bounds = marks.Select(mark => mark.Bounds).Aggregate(body.Bounds, Rect.Union);
                boxes[boxes.IndexOf(body)] = new DetectedText { Bounds = bounds,
                    Polygon = new[] { new PointF(bounds.Left, bounds.Top), new PointF(bounds.Right, bounds.Top),
                        new PointF(bounds.Right, bounds.Bottom), new PointF(bounds.Left, bounds.Bottom) },
                    Score = Math.Min(body.Score, marks.Min(mark => mark.Score)),
                    MinimumScore = Math.Max(body.MinimumScore, marks.Max(mark => mark.MinimumScore)) };
                foreach (var mark in marks) boxes.Remove(mark);
            }
            return boxes;
        }

        private static bool PairedAccentInk(byte[][] pixels, int width, int height, Rect mark, Rect body)
        {
            var box = Rect.Inflate(Rect.Union(mark, body), 1, 1);
            if (!new Rect(0, 0, width, height).Contains(box)) return false;
            var histogram = new int[256];
            for (int y = box.Top; y < box.Bottom; y++)
                for (int x = box.Left; x < box.Right; x++) histogram[pixels[1][y * width + x]]++;
            int background = Array.IndexOf(histogram, histogram.Max());
            if (histogram[background] < .56 * box.Width * box.Height) return false;
            var mask = new byte[checked(box.Width * box.Height)];
            for (int y = 0; y < box.Height; y++)
                for (int x = 0; x < box.Width; x++)
                {
                    bool ink = Math.Abs(pixels[1][(box.Top + y) * width + box.Left + x] - background) >= 40;
                    if (ink && (x == 0 || y == 0 || x == box.Width - 1 || y == box.Height - 1)) return false;
                    if (ink) mask[y * box.Width + x] = 255;
                }
            using var binary = new Mat(box.Height, box.Width, MatType.CV_8UC1);
            Marshal.Copy(mask, 0, binary.Data, mask.Length);
            using var labels = new Mat(); using var stats = new Mat(); using var centers = new Mat();
            int count = Cv2.ConnectedComponentsWithStats(binary, labels, stats, centers, PixelConnectivity.Connectivity8);
            if (count <= 2) return false;
            var components = Enumerable.Range(1, count - 1).ToDictionary(id => id, id => new Rect(
                box.Left + stats.At<int>(id, 0), box.Top + stats.At<int>(id, 1), stats.At<int>(id, 2), stats.At<int>(id, 3)));
            var main = components.Values.Where(component => body.Contains(component)).ToArray();
            int glyphHeight = main.Select(component => component.Height).DefaultIfEmpty(0).Max();
            if (glyphHeight == 0) return false;
            var touched = new HashSet<int>();
            for (int y = mark.Top; y < mark.Bottom; y++)
                for (int x = mark.Left; x < mark.Right; x++)
                { int id = labels.At<int>(y - box.Top, x - box.Left); if (id != 0) touched.Add(id); }
            var detached = touched.Where(id => !body.Contains(components[id])).ToArray();
            if (detached.Length == 0) return false;
            bool Compact(Rect p) => p.Width <= glyphHeight * .5 && p.Height <= glyphHeight * .4;
            foreach (int id in detached)
            {
                var p = components[id];
                if (!Compact(p)) return false;
                bool paired = touched.Where(other => other != id).Any(other => {
                    var q = components[other]; var pair = Rect.Union(p, q);
                    if (!Compact(q) || pair.Width > glyphHeight * .75 || pair.Height > glyphHeight * .5 ||
                        Math.Abs(p.Left + p.Width * .5 - q.Left - q.Width * .5) < Math.Min(p.Width, q.Width) * .5)
                        return false;
                    return main.Any(glyph => glyph.Height >= glyphHeight * .7 &&
                        pair.Top < glyph.Top && pair.Bottom <= glyph.Top + glyphHeight * .2 &&
                        glyph.Top - pair.Bottom <= glyphHeight * .5 &&
                        Math.Abs(pair.Left + pair.Width * .5 - glyph.Left - glyph.Width * .5) <= glyphHeight * .8);
                });
                if (!paired) return false;
            }
            return true;
        }

        private static bool Eligible(DetectedText detection, System.Drawing.Size frame)
        {
            var polygon = detection.Polygon;
            if (polygon is not { Length: 4 } || !float.IsFinite(detection.Score) ||
                detection.Score < detection.MinimumScore ||
                polygon.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y) ||
                    p.X < 0 || p.Y < 0 || p.X > frame.Width || p.Y > frame.Height ||
                    p.X != MathF.Truncate(p.X) || p.Y != MathF.Truncate(p.Y)))
                return false;

            var box = BoundsOf(polygon);
            return box.Width > 0 && box.Height > 0 && detection.Bounds.Contains(box) &&
                polygon.Distinct().Count() == 4 &&
                polygon.All(p => (p.X == box.Left || p.X == box.Right) && (p.Y == box.Top || p.Y == box.Bottom));
        }

        private static Rect BoundsOf(PointF[] points) =>
            Rect.FromLTRB((int)points.Min(p => p.X), (int)points.Min(p => p.Y),
                          (int)points.Max(p => p.X), (int)points.Max(p => p.Y));

        static byte[][] SnapshotPixels(Mat bgr)
        {
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            if (!bgr.IsContinuous() || !gray.IsContinuous()) return null;
            var rgb = new byte[checked(bgr.Rows * bgr.Cols * 3)];
            var luminance = new byte[checked(gray.Rows * gray.Cols)];
            Marshal.Copy(bgr.Data, rgb, 0, rgb.Length);
            Marshal.Copy(gray.Data, luminance, 0, luminance.Length);
            return new[] { rgb, luminance };
        }

        static PointF[][] SplitCompleteRows(byte[][] pixels, int width, int height, PointF[] polygon)
        {
            if (polygon.Length != 4)
                return new[] { polygon };
            int left = Math.Clamp((int)Math.Floor(polygon.Min(p => p.X)), 0, width);
            int top = Math.Clamp((int)Math.Floor(polygon.Min(p => p.Y)), 0, height);
            int right = Math.Clamp((int)Math.Ceiling(polygon.Max(p => p.X)), 0, width);
            int bottom = Math.Clamp((int)Math.Ceiling(polygon.Max(p => p.Y)), 0, height);
            int w = right - left, h = bottom - top;
            if (w < 16 || h < 13)
                return new[] { polygon };

            var bgr = pixels[0];
            var gray = pixels[1];
            Span<int> histogram = stackalloc int[256];
            histogram.Clear();
            int pixelCount = checked(w * h);
            int leader = 0, votes = 0;
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    int i = y * width + x;
                    histogram[gray[i]]++;
                    int color = ColorAt(bgr, i);
                    if (votes == 0)
                        leader = color;
                    votes += color == leader ? 1 : -1;
                }
            int background = 0;
            for (int i = 1; i < histogram.Length; i++)
                if (histogram[i] > histogram[background])
                    background = i;
            if (histogram[background] < .56 * pixelCount)
                return new[] { polygon };

            var bands = new List<Rect>(4);
            int start = -1, bandLeft = right, bandRight = left, rgbCount = 0;
            int rowMinimum = Math.Max(3, (int)Math.Round(.07 * w));
            int spanMinimum = Math.Min(11, (int)Math.Ceiling(.55 * w));
            int lastEnd = top;
            bool blank = false;
            for (int y = top; y <= bottom; y++)
            {
                int count = 0, inkLeft = right, inkRight = left;
                if (y != bottom)
                    for (int x = left; x < right; x++)
                    {
                        int i = y * width + x;
                        if (ColorAt(bgr, i) == leader)
                            rgbCount++;
                        if (Math.Abs(gray[i] - background) < 40)
                            continue;
                        count++;
                        inkLeft = Math.Min(inkLeft, x);
                        inkRight = x + 1;
                    }
                if (count >= rowMinimum)
                {
                    if (start < 0)
                    {
                        if (bands.Count > 0 && (!blank || y <= lastEnd))
                            return new[] { polygon };
                        start = y;
                        bandLeft = right;
                        bandRight = left;
                        blank = false;
                    }
                    bandLeft = Math.Min(bandLeft, inkLeft);
                    bandRight = Math.Max(bandRight, inkRight);
                    continue;
                }
                if (start >= 0)
                {
                    if (y - start < 4 || y - start > 20 || bandRight - bandLeft < spanMinimum || bands.Count == 4)
                        return new[] { polygon };
                    bands.Add(Rect.FromLTRB(bandLeft, start, bandRight, y));
                    lastEnd = y;
                    start = -1;
                }
                blank |= count == 0;
            }
            if (bands.Count < 2 || rgbCount < .56 * pixelCount)
                return new[] { polygon };

            // 2026-12-01 Steve Peng：僅靠上下帶高度曾把相鄰列的殘筆一起保留，破壞既有狀態頁。
            // 原偵測框四邊均為當幀底色時，內部短帶才有完整元件證據；碰到框邊仍沿用原分列。
            if (bands.Count == 2 && bands[0].Height * 2 < bands[1].Height)
            {
                bool closed = true;
                bool Ink(int x, int y) => Math.Abs(gray[y * width + x] - background) >= 40;
                for (int x = left; x < right && closed; x++)
                    closed = !Ink(x, top) && !Ink(x, bottom - 1);
                for (int y = top; y < bottom && closed; y++)
                    closed = !Ink(left, y) && !Ink(right - 1, y);
                if (closed) return new[] { polygon };
            }

            int kept = 0;
            foreach (var band in bands)
                for (int y = band.Top; y < band.Bottom; y++)
                    for (int x = band.Left; x < band.Right; x++)
                        if (ColorAt(bgr, y * width + x) != leader)
                            kept++;
            if (kept != pixelCount - rgbCount)
                return new[] { polygon };
            return bands.Select(b => new[] { new PointF(b.Left, b.Top), new PointF(b.Right, b.Top),
                new PointF(b.Right, b.Bottom), new PointF(b.Left, b.Bottom) }).ToArray();
        }

        static int ColorAt(byte[] bgr, int pixel)
        {
            int i = pixel * 3;
            return bgr[i] | bgr[i + 1] << 8 | bgr[i + 2] << 16;
        }
    }
}
