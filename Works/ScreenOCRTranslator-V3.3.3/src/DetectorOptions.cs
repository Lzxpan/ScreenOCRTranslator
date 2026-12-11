using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Drawing;

namespace ScreenOCRTranslator
{
    // 偵測模型與後處理設定。這是每個監看工作建立時的不可變快照，不與圖元二值化設定共用欄位。
    internal enum DetectorBackend { OpenCvPpOcrV3, CpuPpOcrV5 }
    internal enum DetectorScoreMode { Fast, Slow }
    internal enum DetectorBoxType { Quad, Poly }
    internal enum DetectorExecutionState { NotRun, NoText, TextDetected, EngineFailure }

    internal sealed record DetectorOptions
    {
        public DetectorBackend Backend { get; init; } = DetectorBackend.OpenCvPpOcrV3;
        // DB 文字機率圖像素門檻；不是圖元灰階二值化門檻。
        public float PixelThreshold { get; init; } = .30f;
        public float BoxThreshold { get; init; } = .50f;
        public float UnclipRatio { get; init; } = 2f;
        public int MaxCandidates { get; init; } = 200;
        public int LongEdge { get; init; } = 960;
        public float MinSize { get; init; } = 3f;
        public DetectorScoreMode ScoreMode { get; init; } = DetectorScoreMode.Fast;
        public bool UseDilation { get; init; }
        public DetectorBoxType BoxType { get; init; } = DetectorBoxType.Quad;
        // 僅本機診斷模式啟用；會保留 probability map 與 unclip 前 contours，不作為預設快取資料。
        public bool CaptureDiagnostics { get; init; }

        [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
        public bool HandoffExport { get; init; }
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
        public string ImportedModelSha256 { get; init; }

        public string ModelIdentity => Backend == DetectorBackend.OpenCvPpOcrV3
            ? (ImportedModelSha256 == null ? "PP-OCRv3 OpenCV Zoo" : "PP-OCRv3_mobile_det（已匯入）") :
            ImportedModelSha256 != null ? "PP-OCRv5_mobile_det（已匯入）" :
            HandoffExport ? "PP-OCRv5_mobile_det（官方）" : "PP-OCRv5 mobile det ONNX Runtime CPU";
        public string ModelSha256 => ImportedModelSha256 ?? (Backend == DetectorBackend.OpenCvPpOcrV3
            ? TextRegionDetector.ModelHash
            : HandoffExport ? CpuPpOcrV5Detector.HandoffModelHash : CpuPpOcrV5Detector.ModelHash);

        public static DetectorOptions Baseline() => new DetectorOptions();

        public static DetectorOptions V5() => new DetectorOptions
        {
            Backend = DetectorBackend.CpuPpOcrV5,
            PixelThreshold = .30f,
            BoxThreshold = .60f,
            UnclipRatio = 1.5f,
            MaxCandidates = 1000,
            LongEdge = 960,
            MinSize = 3f,
            ScoreMode = DetectorScoreMode.Fast,
            UseDilation = false,
            BoxType = DetectorBoxType.Quad
        };

        public static DetectorOptions Handoff() => V5() with { HandoffExport = true };

        internal string ModelSource(string modelRoot) => ImportedModelSha256 != null
            ? DetectorBundleStore.ModelPath(modelRoot, ImportedModelSha256)
            : Backend == DetectorBackend.OpenCvPpOcrV3 ? "embedded:ScreenOCRTranslator.Detector.onnx"
            : HandoffExport ? "embedded:ScreenOCRTranslator.DetectorV5Handoff.onnx" : "embedded:ScreenOCRTranslator.DetectorV5.onnx";

        // 使用固定欄位順序，避免序列化格式或目前 culture 影響快取契約。
        public string Fingerprint
        {
            get
            {
                Validate();
                string canonical = string.Join("|", new[]
                {
                    ((int)Backend).ToString(CultureInfo.InvariantCulture),
                    PixelThreshold.ToString("R", CultureInfo.InvariantCulture),
                    BoxThreshold.ToString("R", CultureInfo.InvariantCulture),
                    UnclipRatio.ToString("R", CultureInfo.InvariantCulture),
                    MaxCandidates.ToString(CultureInfo.InvariantCulture),
                    LongEdge.ToString(CultureInfo.InvariantCulture),
                    MinSize.ToString("R", CultureInfo.InvariantCulture),
                    ((int)ScoreMode).ToString(CultureInfo.InvariantCulture),
                    UseDilation ? "1" : "0",
                    ((int)BoxType).ToString(CultureInfo.InvariantCulture),
                    CaptureDiagnostics ? "1" : "0"
                });
                if (HandoffExport) canonical += "|handoff-v1:" + ModelSha256;
                else if (ImportedModelSha256 != null) canonical += "|v3-import:" + ImportedModelSha256;
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
            }
        }

        public void Validate()
        {
            if (!Enum.IsDefined(Backend)) throw new ArgumentOutOfRangeException(nameof(Backend));
            if ((HandoffExport && Backend != DetectorBackend.CpuPpOcrV5) ||
                (ImportedModelSha256 != null && ((Backend == DetectorBackend.CpuPpOcrV5 && !HandoffExport) ||
                    !DetectorBundleStore.IsHash(ImportedModelSha256) ||
                    ImportedModelSha256 != ImportedModelSha256.ToUpperInvariant())))
                throw new ArgumentException("匯入模型的偵測後端或 SHA-256 無效。");
            if (!float.IsFinite(PixelThreshold) || PixelThreshold <= 0 || PixelThreshold >= 1)
                throw new ArgumentOutOfRangeException(nameof(PixelThreshold));
            if (!float.IsFinite(BoxThreshold) || BoxThreshold <= 0 || BoxThreshold > 1)
                throw new ArgumentOutOfRangeException(nameof(BoxThreshold));
            if (!float.IsFinite(UnclipRatio) || UnclipRatio <= 0 || UnclipRatio > 10)
                throw new ArgumentOutOfRangeException(nameof(UnclipRatio));
            if (MaxCandidates < 1 || MaxCandidates > 10000) throw new ArgumentOutOfRangeException(nameof(MaxCandidates));
            if (LongEdge < 320 || LongEdge > 2048) throw new ArgumentOutOfRangeException(nameof(LongEdge));
            if (!float.IsFinite(MinSize) || MinSize <= 0 || MinSize > 1024)
                throw new ArgumentOutOfRangeException(nameof(MinSize));
            if (!Enum.IsDefined(ScoreMode)) throw new ArgumentOutOfRangeException(nameof(ScoreMode));
            if (BoxType != DetectorBoxType.Quad)
                throw new NotSupportedException("目前只支援 quad 文字框；poly 後處理尚未接入產品流程。");
            if (Backend == DetectorBackend.OpenCvPpOcrV3)
            {
                if (LongEdge > 1280) throw new ArgumentOutOfRangeException(nameof(LongEdge), "v3 既有輸入上限為 1280。");
                if (ScoreMode != DetectorScoreMode.Fast || UseDilation || MinSize != 3f)
                    throw new NotSupportedException("既有 OpenCV v3 封裝不支援 slow score、dilation 或可調 min_size；請改用 v5 profile。");
            }
        }
    }

    // CaptureDiagnostics=true 時的本機暫態資料；呼叫端不得將其中大圖寫入磁碟，除非使用者已明確啟用診斷保存。
    internal sealed class DetectorDiagnosticSnapshot
    {
        public DetectorBackend Backend { get; init; }
        public System.Drawing.Size ResizedSize { get; init; }
        public System.Drawing.Size InputSize { get; init; }
        public int ProbabilityWidth { get; init; }
        public int ProbabilityHeight { get; init; }
        public PointF[][] PreUnclipContours { get; init; }
        public float[] ProbabilityMap { get; init; }
        public int RawContourCount { get; init; }
    }
}
