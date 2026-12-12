using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenOCRTranslator
{
    // 2026-11-03 Steve Peng：二值遮罩可能漏掉淡字；補充原尺寸灰階小格／行帶差分。
    // 只回傳分析證據，不修改來源或決定撤字、送出與快取。所有 buffer 僅存活於本次 Compare。
    internal static class RegionGrayChange
    {
        private const int NoiseFloor = 2, FullDifference = 24;

        internal sealed record Evidence(bool Available, double Score, double MaxCellFraction,
            double MaxLineFraction, bool NewRow, string Reason, double CostMs, int MaxPixelDelta);

        // TextCrop、Graphics 均相對各自 Bitmap；只允許同尺寸裁片平移，不縮放或補像素。
        // NoiseLow／High 是本候選的差分試驗值，並非套用到遊戲設定或正式 70／30 決策門檻。
        // 本 API 沒有可靠行項目身分，NewRow 固定 false，並在 Reason 保留 UNKNOWN，不填補其十分。
        internal static Evidence Compare(Bitmap previous, Bitmap current, Rectangle previousTextCrop,
            Rectangle currentTextCrop, IReadOnlyList<Rectangle> previousGraphics,
            IReadOnlyList<Rectangle> currentGraphics, double rowHeight, double noiseLow = NoiseFloor, double noiseHigh = FullDifference,
            IReadOnlyList<Rectangle> cursorFringe = null)
        {
            long started = Stopwatch.GetTimestamp();
            int maxPixelDelta = 0;
            Evidence Result(bool available, double cell, double line, string reason) => new(available,
                70 * cell + 20 * line, cell, line, false,
                reason + ";new_row_evidence=UNKNOWN", Stopwatch.GetElapsedTime(started).TotalMilliseconds, maxPixelDelta);
            if (previous == null || current == null) return Result(false, 0, 0, "source_missing");
            if (!Contains(previous, previousTextCrop) || !Contains(current, currentTextCrop) ||
                previousTextCrop.Size != currentTextCrop.Size)
                return Result(false, 0, 0, "geometry_not_aligned");
            if (!double.IsFinite(rowHeight) || rowHeight <= 0 || !double.IsFinite(noiseLow) ||
                !double.IsFinite(noiseHigh) || noiseLow < 0 || noiseHigh <= noiseLow || noiseHigh > 255)
                return Result(false, 0, 0, "difference_parameters_invalid");

            int width = previousTextCrop.Width, height = previousTextCrop.Height;
            var left = Gray(previous, previousTextCrop); var right = Gray(current, currentTextCrop);
            var oldHoles = Holes(previousGraphics, previousTextCrop);
            var newHoles = Holes(currentGraphics, currentTextCrop);
            var fringe = cursorFringe?.Count > 0 ? Holes(cursorFringe, currentTextCrop) : null;
            bool holesChanged = false;
            var differences = new double[left.Length];
            var valid = new bool[left.Length];
            for (int i = 0; i < left.Length; i++)
            {
                holesChanged |= oldHoles[i] != newHoles[i];
                // 只排除新舊皆確認的孔；不能用兩位置的聯集掩蓋同幀文字變化。
                valid[i] = !(oldHoles[i] && newHoles[i]);
                if (valid[i])
                {
                    int delta = Math.Abs(right[i] - left[i]);
                    // 已知游標尖端仍參與小格及行帶評分，只略過它的單像素最大值。
                    if (fringe == null || !fringe[i]) maxPixelDelta = Math.Max(maxPixelDelta, delta);
                    differences[i] = Math.Clamp((delta - noiseLow) / (noiseHigh - noiseLow), 0, 1);
                }
            }
            int cellSize = (int)Math.Clamp(Math.Round(rowHeight / 8), 2, 32);
            int bandHeight = (int)Math.Clamp(Math.Round(rowHeight), 1, height);
            double maxCell = 0, maxLine = 0; int validCells = 0;
            double Difference(int x0, int y0, int w, int h, out int area)
            {
                double sum = 0; area = 0;
                for (int y = y0; y < Math.Min(height, y0 + h); y++)
                    for (int x = x0; x < Math.Min(width, x0 + w); x++)
                    {
                        int i = y * width + x;
                        if (valid[i]) { sum += differences[i]; area++; }
                    }
                return area == 0 ? 0 : sum / area;
            }
            for (int y = 0; y < height; y += cellSize)
                for (int x = 0; x < width; x += cellSize)
                {
                    double fraction = Difference(x, y, cellSize, cellSize, out int area);
                    if (area < 4) continue; // 至少四個有效來源像素；不以一個未遮住像素充當完整小格。
                    validCells++; maxCell = Math.Max(maxCell, fraction);
                }
            for (int y = 0; y < height; y += bandHeight)
            {
                double fraction = Difference(0, y, width, bandHeight, out int area);
                if (area >= 4) maxLine = Math.Max(maxLine, fraction);
            }
            return Result(validCells > 0 && !holesChanged, maxCell, maxLine,
                holesChanged ? "graphic_footprint_changed_recheck_required" :
                validCells == 0 ? "insufficient_unoccluded_area" : "gray_local_evidence");
        }

        private static bool Contains(Bitmap image, Rectangle crop) => crop.Width > 0 && crop.Height > 0 &&
            crop.Left >= 0 && crop.Top >= 0 && (long)crop.X + crop.Width <= image.Width && (long)crop.Y + crop.Height <= image.Height;

        internal static byte[] RetirementSample(Bitmap image, Rectangle crop)
        {
            if (!Contains(image, crop)) return null;
            var gray = Gray(image, crop);
            // Average all bands at a bounded sample size. This can miss retirement, but a single changed glyph
            // or pointer cannot produce a wholesale change across every band.
            int width = Math.Min(RegionBorderDetector.SampleWidth, crop.Width);
            int height = Math.Min(RegionBorderDetector.SampleHeight, crop.Height);
            var result = new byte[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int top = y * crop.Height / height, bottom = (y + 1) * crop.Height / height;
                    int left = x * crop.Width / width, right = (x + 1) * crop.Width / width, sum = 0;
                    for (int row = top; row < bottom; row++)
                        for (int col = left; col < right; col++) sum += gray[row * crop.Width + col];
                    result[y * width + x] = (byte)(sum / ((right - left) * (bottom - top)));
                }
            return result;
        }

        internal static double RetirementDifference(byte[] reference, Bitmap current, Rectangle crop)
        {
            var next = RetirementSample(current, crop);
            if (reference == null || next == null || next.Length != reference.Length) return 0;
            double sum = 0;
            for (int i = 0; i < next.Length; i++)
                sum += Math.Clamp((Math.Abs(next[i] - reference[i]) - NoiseFloor) / (double)(FullDifference - NoiseFloor), 0, 1);
            return sum / next.Length;
        }

        private static bool[] Holes(IReadOnlyList<Rectangle> holes, Rectangle crop)
        {
            var result = new bool[checked(crop.Width * crop.Height)];
            if (holes == null) return result;
            foreach (var hole in holes)
            {
                var overlap = Rectangle.Intersect(hole, crop);
                for (int y = overlap.Top; y < overlap.Bottom; y++)
                    for (int x = overlap.Left; x < overlap.Right; x++) result[(y - crop.Y) * crop.Width + x - crop.X] = true;
            }
            return result;
        }

        private static byte[] Gray(Bitmap source, Rectangle crop)
        {
            // 與正式 EncodeForUpload 相同的 32bpp SourceCopy 及整數灰階，不使用分析二值遮罩。
            using var copy = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(copy))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.DrawImageUnscaled(source, -crop.X, -crop.Y);
            }
            var result = new byte[checked(crop.Width * crop.Height)]; var row = new byte[checked(crop.Width * 4)];
            var pixels = copy.LockBits(new Rectangle(Point.Empty, copy.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < copy.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(pixels.Scan0, y * pixels.Stride), row, 0, row.Length);
                    for (int x = 0; x < copy.Width; x++)
                        result[y * copy.Width + x] = (byte)((77 * row[x * 4 + 2] + 150 * row[x * 4 + 1] + 29 * row[x * 4] + 128) >> 8);
                }
            }
            finally { copy.UnlockBits(pixels); }
            return result;
        }
    }
}
