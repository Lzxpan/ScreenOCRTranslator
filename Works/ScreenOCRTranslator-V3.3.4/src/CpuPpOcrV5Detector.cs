using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Clipper2Lib;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using CvSize = OpenCvSharp.Size;
using DrawingSize = System.Drawing.Size;

namespace ScreenOCRTranslator
{
    // CPU-only PP-OCRv5 mobile detector。權重由內嵌資源載入，session 在監看週期內常駐。
    internal sealed class CpuPpOcrV5Detector : IDisposable
    {
        internal const string ModelHash = "A431985659DC921974177A95ADCFBB90FD9E51989A5E04D70D0B75F597B6E61D";
        internal const string HandoffModelHash = "4590F63625695756D8A457F2FC53F73A0344CB7FA07862A5A7D2BBDBAE120D5E";
        private readonly InferenceSession session;
        private readonly string inputName;

        internal CpuPpOcrV5Detector(DetectorOptions detector, string modelRoot)
        {
            string source = detector.ModelSource(modelRoot);
            byte[] bytes;
            if (detector.ImportedModelSha256 != null)
            {
                using var file = File.OpenRead(source);
                if (file.Length is <= 0 or > 32 * 1024 * 1024)
                    throw new InvalidDataException("匯入的 ONNX 檔大小無效。");
                bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
            }
            else
            {
                using var stream = typeof(CpuPpOcrV5Detector).Assembly.GetManifestResourceStream(source["embedded:".Length..])
                    ?? throw new InvalidOperationException("缺少內嵌 PP-OCRv5 文字偵測模型。");
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                bytes = memory.ToArray();
            }
            if (Convert.ToHexString(SHA256.HashData(bytes)) != detector.ModelSha256)
                throw new InvalidDataException("PP-OCRv5 文字偵測模型 SHA-256 不符。");

            using var options = new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
            try
            {
                session = new InferenceSession(bytes, options);
                if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                    throw new InvalidDataException("PP-OCRv5 tensor 輸入輸出數量不符合契約。");
                inputName = session.InputMetadata.Keys.Single();
                if (detector.HandoffExport)
                {
                    var input = session.InputMetadata[inputName];
                    if (inputName != "x" || !session.OutputMetadata.TryGetValue("fetch_name_0", out var output) ||
                        input.ElementType != typeof(float) || input.Dimensions.Length != 4 || input.Dimensions[1] != 3 ||
                        output.ElementType != typeof(float) || output.Dimensions.Length != 4 || output.Dimensions[1] != 1)
                        throw new InvalidDataException("PP-OCRv5 匯出模型未符合 BGR NCHW／單通道 DB 介面。");
                    _ = Infer(new float[3 * 64 * 96], 96, 64, detector, out _, out _);
                    _ = Infer(new float[3 * 96 * 160], 160, 96, detector, out _, out _);
                }
                else
                {
                    using var warm = new Bitmap(320, 320);
                    using var warmBgr = TextRegionDetector.CopyBgr(warm);
                    _ = Detect(warmBgr, warm.Size, detector);
                }
            }
            catch
            {
                session?.Dispose();
                throw;
            }
        }

        internal CpuPpOcrV5Result Detect(Mat bgr, DrawingSize original, DetectorOptions options)
        {
            options.Validate();
            if (options.Backend != DetectorBackend.CpuPpOcrV5) throw new ArgumentException("v5 detector 只接受 v5 options。", nameof(options));
            var timer = Stopwatch.StartNew();
            // 2026-11-17 Steve Peng：既有 V5 保留 Type2Resize；交付匯出採限長邊、偶數取整的 32 倍數，兩軸獨立還原。
            double ratio = options.LongEdge / (double)Math.Max(original.Width, original.Height);
            int width, height;
            if (options.HandoffExport)
            {
                ratio = Math.Min(1, ratio);
                width = Math.Max(32, (int)Math.Round(original.Width * ratio / 32) * 32);
                height = Math.Max(32, (int)Math.Round(original.Height * ratio / 32) * 32);
            }
            else
            {
                width = Math.Max(128, ((int)(original.Width * ratio) + 127) / 128 * 128);
                height = Math.Max(128, ((int)(original.Height * ratio) + 127) / 128 * 128);
            }
            using var resized = new Mat();
            Cv2.Resize(bgr, resized, new CvSize(width, height), 0, 0, InterpolationFlags.Linear);
            byte[] pixels = new byte[checked(width * height * 3)];
            Marshal.Copy(resized.Data, pixels, 0, pixels.Length);
            float[] input = new float[pixels.Length];
            float[] mean = [.485f, .456f, .406f], std = [.229f, .224f, .225f];
            int plane = width * height;
            for (int channel = 0; channel < 3; channel++)
                for (int pixel = 0; pixel < plane; pixel++)
                    input[channel * plane + pixel] = (pixels[pixel * 3 + channel] / 255f - mean[channel]) / std[channel];
            double preprocessMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            float[] probability = Infer(input, width, height, options, out int probabilityWidth, out int probabilityHeight);
            double inferenceMs = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            var boxes = Postprocess(probability, probabilityWidth, probabilityHeight, original, options,
                out var rawContours, out double restoreMs);
            double postprocessMs = timer.Elapsed.TotalMilliseconds - restoreMs;
            return new CpuPpOcrV5Result
            {
                Boxes = boxes,
                ResizedSize = new DrawingSize(width, height),
                InputSize = new DrawingSize(width, height),
                RatioX = original.Width / (double)width,
                RatioY = original.Height / (double)height,
                RestoreMs = restoreMs,
                PreprocessMs = preprocessMs,
                InferenceMs = inferenceMs,
                PostprocessMs = postprocessMs,
                Diagnostic = options.CaptureDiagnostics ? new DetectorDiagnosticSnapshot
                {
                    Backend = DetectorBackend.CpuPpOcrV5,
                    ResizedSize = new DrawingSize(width, height),
                    InputSize = new DrawingSize(width, height),
                    ProbabilityWidth = probabilityWidth,
                    ProbabilityHeight = probabilityHeight,
                    ProbabilityMap = probability,
                    PreUnclipContours = rawContours,
                    RawContourCount = rawContours.Length
                } : null
            };
        }

        private float[] Infer(float[] input, int width, int height, DetectorOptions options, out int probabilityWidth, out int probabilityHeight)
        {
            using var output = session.Run([NamedOnnxValue.CreateFromTensor(inputName, new DenseTensor<float>(input, [1, 3, height, width]))]);
            var tensor = output.Single().AsTensor<float>();
            if (tensor.Dimensions.Length != 4 || tensor.Dimensions[0] != 1 || tensor.Dimensions[1] != 1 ||
                tensor.Dimensions[2] < 1 || tensor.Dimensions[3] < 1 ||
                options.HandoffExport && (tensor.Dimensions[2] != height || tensor.Dimensions[3] != width))
                throw new InvalidDataException("PP-OCRv5 probability map tensor shape 不符合 [1,1,H,W] 契約。");
            probabilityWidth = tensor.Dimensions[3];
            probabilityHeight = tensor.Dimensions[2];
            float[] probability = tensor.ToArray();
            if (probability.Length != probabilityWidth * probabilityHeight || probability.Any(value => !float.IsFinite(value)))
                throw new InvalidDataException("PP-OCRv5 probability map 含有非有限數值或長度不符。");
            return probability;
        }

        // DB quad 後處理；輸入為模型已輸出的機率圖，故不再套 sigmoid。
        internal static List<DetectedText> Postprocess(float[] probability, int width, int height, DrawingSize original,
            DetectorOptions options, out PointF[][] rawContours) =>
            Postprocess(probability, width, height, original, options, out rawContours, out _);

        private static List<DetectedText> Postprocess(float[] probability, int width, int height, DrawingSize original,
            DetectorOptions options, out PointF[][] rawContours, out double restoreMs)
        {
            restoreMs = 0;
            options.Validate();
            if (options.BoxType != DetectorBoxType.Quad) throw new NotSupportedException("PP-OCRv5 poly 後處理未支援。");
            if (width < 1 || height < 1 || probability == null || probability.Length != width * height)
                throw new ArgumentException("PP-OCRv5 probability map 無效。", nameof(probability));
            if (probability.Any(value => !float.IsFinite(value)))
                throw new InvalidDataException("PP-OCRv5 probability map 含有非有限數值。");
            using var map = new Mat(height, width, MatType.CV_32FC1);
            Marshal.Copy(probability, 0, map.Data, probability.Length);
            using var binaryFloat = new Mat();
            using var binary = new Mat();
            Cv2.Threshold(map, binaryFloat, options.PixelThreshold, 255, ThresholdTypes.Binary);
            binaryFloat.ConvertTo(binary, MatType.CV_8UC1);
            using var dilated = new Mat();
            Mat contourInput = binary;
            if (options.UseDilation)
            {
                using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new CvSize(2, 2));
                Cv2.Dilate(binary, dilated, kernel, iterations: 1);
                contourInput = dilated;
            }
            Cv2.FindContours(contourInput, out OpenCvSharp.Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            rawContours = options.CaptureDiagnostics
                ? contours.Select(contour => contour.Select(point => new PointF(point.X, point.Y)).ToArray()).ToArray()
                : Array.Empty<PointF[]>();
            var result = new List<DetectedText>();
            foreach (var contour in contours.Take(options.MaxCandidates))
            {
                if (contour.Length < 3) continue;
                var rect = Cv2.MinAreaRect(contour);
                if (Math.Min(rect.Size.Width, rect.Size.Height) < options.MinSize) continue;
                var scoreShape = options.ScoreMode == DetectorScoreMode.Fast ? rect.Points() : contour.Select(point => new Point2f(point.X, point.Y)).ToArray();
                using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
                Cv2.FillPoly(mask, [scoreShape.Select(point => new OpenCvSharp.Point((int)point.X, (int)point.Y)).ToArray()], Scalar.All(1));
                float score = (float)Cv2.Mean(map, mask).Val0;
                if (!float.IsFinite(score) || score < options.BoxThreshold) continue;
                var quad = rect.Points();
                var path = new Path64(quad.Select(point => new Point64((long)point.X, (long)point.Y)));
                double area = options.HandoffExport ? (double)rect.Size.Width * rect.Size.Height : Math.Abs(Clipper.Area(path));
                double perimeter = 0;
                for (int point = 0; point < quad.Length; point++)
                {
                    var next = quad[(point + 1) % quad.Length];
                    perimeter += Math.Sqrt(Math.Pow(quad[point].X - next.X, 2) + Math.Pow(quad[point].Y - next.Y, 2));
                }
                if (area <= 0 || perimeter <= 0 || !double.IsFinite(perimeter)) continue;
                var offset = new ClipperOffset(2, .25);
                offset.AddPath(path, JoinType.Round, EndType.Polygon);
                var expanded = new Paths64();
                offset.Execute(area * options.UnclipRatio / perimeter, expanded);
                if (expanded.Count != 1 || expanded[0].Count < 3) continue;
                rect = Cv2.MinAreaRect(expanded[0].Select(point => new Point2f(point.X, point.Y)).ToArray());
                // DBPostProcess 在 unclip 後以 min_size + 2 作短邊保護，與前一輪 contour 篩選不同。
                if (Math.Min(rect.Size.Width, rect.Size.Height) < options.MinSize + 2) continue;
                long restoreStart = Stopwatch.GetTimestamp();
                var polygon = rect.Points().Select(point => options.HandoffExport
                    ? new PointF(Restore(point.X, width, original.Width), Restore(point.Y, height, original.Height))
                    : new PointF((float)Math.Clamp(Math.Round(point.X / width * original.Width), 0, original.Width),
                        (float)Math.Clamp(Math.Round(point.Y / height * original.Height), 0, original.Height))).ToArray();
                var bounds = Rectangle.Intersect(new Rectangle(System.Drawing.Point.Empty, original), Rectangle.FromLTRB(
                    (int)Math.Floor(polygon.Min(point => point.X)), (int)Math.Floor(polygon.Min(point => point.Y)),
                    (int)Math.Ceiling(polygon.Max(point => point.X)), (int)Math.Ceiling(polygon.Max(point => point.Y))));
                if (bounds.Width > 0 && bounds.Height > 0)
                    result.Add(new DetectedText { Bounds = bounds, Polygon = polygon, Score = score, MinimumScore = options.BoxThreshold });
                restoreMs += Stopwatch.GetElapsedTime(restoreStart).TotalMilliseconds;
            }
            return result;
        }

        private static float Restore(float coordinate, int input, int original) =>
            Math.Clamp(MathF.Round(Math.Clamp(MathF.Round(coordinate), 0, input) * (original / (float)input)), 0, original - 1);

        public void Dispose() => session.Dispose();
    }

    internal sealed class CpuPpOcrV5Result
    {
        public List<DetectedText> Boxes { get; init; }
        public DrawingSize ResizedSize { get; init; }
        public DrawingSize InputSize { get; init; }
        public double RatioX { get; init; }
        public double RatioY { get; init; }
        public double PreprocessMs { get; init; }
        public double InferenceMs { get; init; }
        public double PostprocessMs { get; init; }
        public double RestoreMs { get; init; }
        public DetectorDiagnosticSnapshot Diagnostic { get; init; }
    }
}
