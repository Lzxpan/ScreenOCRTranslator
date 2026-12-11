using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenCvSharp;
using OpenCvSharp.Dnn;
using CvSize = OpenCvSharp.Size;
using Size = System.Drawing.Size;

namespace ScreenOCRTranslator
{
    internal sealed class DetectedText
    {
        public Rectangle Bounds { get; init; }
        public PointF[] Polygon { get; init; }
        public float Score { get; init; }
        // 各文字框的實際候選分數門檻；舊呼叫端未指定時維持原有 .5 行為。
        public float MinimumScore { get; init; } = .5f;
    }

    // 2026-10-06 Steve Peng：原本僅依矩形色塊找區域；此入口僅輸出文字幾何與分數，不辨字。
    // 模型由 EXE resource 載入記憶體，CPU session 長期重用；呼叫端持有原 Bitmap。
    // 每個監看工作持有一個 detector，Detect／Dispose 不可並行。輸出座標均為輸入原圖像素。
    internal sealed class TextRegionDetector : IDisposable
    {
        internal const string ModelHash = "03F550C6B406FDA8BF54BD8327815F6C7E2EDD98CEA02348C93D879254366587";
        private readonly Net net;
        private readonly TextDetectionModelDB model;
        private readonly CpuPpOcrV5Detector v5;
        public double PreprocessMs { get; private set; }
        public double InferenceAndPostprocessMs { get; private set; }
        internal double? ModelInferenceMs {get;private set;}
        internal double? DbPostprocessMs {get;private set;}
        public double RestoreCoordinatesMs { get; private set; }
        public double LoadMs { get; }
        public Size InputSize { get; private set; }
        public Size ResizedSize { get; private set; }
        public double RatioX { get; private set; }
        public double RatioY { get; private set; }
        internal Rectangle DetectionContentBounds { get; private set; }
        internal DetectorOptions EffectiveOptions { get; private set; }
        internal DetectorDiagnosticSnapshot LastDiagnostic { get; private set; }
        internal DetectorExecutionState LastExecutionState { get; private set; }
        // 相容既有 object initializer 與診斷程式；設定會替換 immutable snapshot，使 cache fingerprint 改變。
        internal int LongEdge
        {
            get => EffectiveOptions.LongEdge;
            set
            {
                var updated = EffectiveOptions with { LongEdge = value };
                updated.Validate();
                EffectiveOptions = updated;
            }
        }
        public double ScreenChangeFraction { get; set; } = 0.1;
        private string previousOptionsFingerprint;
        private Rectangle previousContentBounds;
        private List<DetectedText> previousDetections;
        private Mat previousFrame;
        public bool ReusedFrame { get; private set; }
        // 2026-11-01 Steve Peng：原總耗時誤用會 Restart 的階段碼表；另留同次 Detect 的只讀診斷起點。
        // detector 原契約不可並行；每次清除摘要，只保留 hash 字串，不保留額外影像或改快取資格。
        private long diagnosticStarted;
        private bool diagnosticInvalidated;
        private int? diagnosticAreaCount, diagnosticValidAreaCount;
        private string diagnosticAreaState, diagnosticCacheReason, diagnosticSourceHash, diagnosticInputHash;
        private double diagnosticIdentityMs, cacheCommitMs;
        private long executionSequence;
        private bool disposed, sameFrameShared;

        // 2026-11-01 Steve Peng：僅傳遞同步當幀已完成的新推論身分，不複製或共用 consumer／快取狀態。
        // Bitmap 僅借用參照，本物件不擁有或釋放其原生資源；controller 在下一 capture／main 返回／Dispose 清掉參照。
        internal sealed class FreshFrameResult
        {
            internal readonly TextRegionDetector Producer;
            internal readonly Bitmap Source;
            internal readonly long CaptureId, Execution;
            internal readonly string Options;
            internal FreshFrameResult(TextRegionDetector producer, Bitmap source, long captureId)
            { Producer=producer;Source=source;CaptureId=captureId;Execution=producer.executionSequence;Options=producer.previousOptionsFingerprint; }
        }

        // 功能：原有 manual_paint 強制推論成功後產生只在同一 capture 有效的證明；不是舊框快取。
        // 輸入原始 frame／capture ID；輸出原 Detect 結果及證明。不改 Detect 門檻，不持有額外 Mat。
        internal List<DetectedText> DetectFreshFrame(Bitmap source,long captureId,out FreshFrameResult fresh)
        {
            fresh=null;
            var result=Detect(source,true,null);
            if(EffectiveOptions.Backend==DetectorBackend.OpenCvPpOcrV3&&!ReusedFrame&&
                LastExecutionState is DetectorExecutionState.TextDetected or DetectorExecutionState.NoText)
                fresh=new FreshFrameResult(this,source,captureId);
            return result;
        }

        public TextRegionDetector() : this(DetectorOptions.Baseline()) { }

        internal TextRegionDetector(DetectorOptions options, string modelRoot = null)
        {
            EffectiveOptions = options ?? throw new ArgumentNullException(nameof(options));
            EffectiveOptions.Validate();
            long loadStarted = Stopwatch.GetTimestamp();
            var timer = Stopwatch.StartNew();
            try
            {
                if (EffectiveOptions.Backend == DetectorBackend.OpenCvPpOcrV3)
                {
                    // 2026-11-18 Steve Peng：原先固定內嵌模型。已匯入 V3 才讀內容定址的 ONNX，沿用原輸入與 DB 設定。
                    bool imported = EffectiveOptions.ImportedModelSha256 != null;
                    using var stream = imported ? File.OpenRead(EffectiveOptions.ModelSource(modelRoot))
                        : typeof(TextRegionDetector).Assembly.GetManifestResourceStream("ScreenOCRTranslator.Detector.onnx")
                          ?? throw new InvalidOperationException("缺少內嵌文字偵測模型。");
                    if (imported && (stream.Length is <= 0 or > 32 * 1024 * 1024))
                        throw new InvalidDataException("匯入的 V3 ONNX 檔大小無效。");
                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    byte[] bytes = memory.ToArray();
                    if (Convert.ToHexString(SHA256.HashData(bytes)) != EffectiveOptions.ModelSha256)
                        throw new InvalidDataException("文字偵測模型校驗失敗。");
                    Cv2.SetNumThreads(2);
                    net = Net.ReadNetFromONNX(bytes, EngineType.New);
                    model = new TextDetectionModelDB(net);
                    model.SetInputMean(new Scalar(123.675, 116.28, 103.53));
                    model.SetInputScale(new Scalar(1 / (255.0 * .229), 1 / (255.0 * .224), 1 / (255.0 * .225)));
                    model.SetInputSwapRB(false);
                    ConfigureV3(EffectiveOptions);
                    using var warm = new Bitmap(320, 320);
                    Detect(warm);
                    ClearWarmCache();
                }
                else v5 = new CpuPpOcrV5Detector(EffectiveOptions, modelRoot);
                LoadMs = timer.Elapsed.TotalMilliseconds;
                LastExecutionState = DetectorExecutionState.NotRun;
                if (DiagnosticLog.Current?.Enabled == true)
                {
                    long loadFinished = Stopwatch.GetTimestamp();
                    DiagnosticLog.Write("analysis.node", new { action="detector.load",
                        detector_instance=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this),
                        started_timestamp=loadStarted,finished_timestamp=loadFinished,stopwatch_frequency=Stopwatch.Frequency,
                        elapsed_ms=Stopwatch.GetElapsedTime(loadStarted,loadFinished).TotalMilliseconds,outcome="loaded",
                        parameters=new {backend=EffectiveOptions.Backend.ToString(),model_sha256=EffectiveOptions.ModelSha256,
                            options_fingerprint=EffectiveOptions.Fingerprint,includes_existing_warmup=EffectiveOptions.Backend==DetectorBackend.OpenCvPpOcrV3}});
                }
            }
            catch
            {
                previousFrame?.Dispose(); model?.Dispose(); net?.Dispose(); v5?.Dispose();
                throw;
            }
        }

        // 2026-11-18 Steve Peng：原本只處理 V5 載入失敗。匯入 V3 失敗也回退內嵌 V3 快照。
        internal static TextRegionDetector StartMonitoring(DetectorOptions selected, string modelRoot, out string fallback)
        {
            fallback = null;
            try { return new TextRegionDetector(selected, modelRoot); }
            catch (Exception ex) when ((selected.Backend == DetectorBackend.CpuPpOcrV5 || selected.ImportedModelSha256 != null) &&
                ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
                    Microsoft.ML.OnnxRuntime.OnnxRuntimeException or TypeInitializationException or
                    DllNotFoundException or BadImageFormatException or OpenCvSharp.OpenCVException)
            {
                fallback = ex.Message;
                return new TextRegionDetector(DetectorOptions.Baseline());
            }
        }

        public List<DetectedText> Detect(Bitmap source) => Detect(source, false);
        public List<DetectedText> Detect(Bitmap source, bool sourceInvalidated) => Detect(source, sourceInvalidated, null);

        // changeAreas 為原圖文字矩形及像素擴距；null 保留既有入口，空集合要求完整偵測。
        public List<DetectedText> Detect(Bitmap source, bool sourceInvalidated, IReadOnlyList<(Rectangle Bounds, int Padding)> changeAreas)
            => Detect(source,sourceInvalidated,changeAreas,null,0);

        // 2026-11-01 Steve Peng：先執行原 frame-cache 判斷；仍需 fresh 時才接受同 capture 的原 RGB 新推論。
        // 不將同幀共用冒充 reused_frame，不跳過 force／empty changeAreas，也不轉移另一 consumer 的狀態。
        internal List<DetectedText> Detect(Bitmap source,bool sourceInvalidated,IReadOnlyList<(Rectangle Bounds,int Padding)> changeAreas,
            FreshFrameResult fresh,long captureId,bool normalizeBlankPadding=false) =>
            DetectCore(source,sourceInvalidated,changeAreas,fresh,captureId,normalizeBlankPadding,false);

        // 2026-11-29 Steve Peng：回貼輔助偵測只允許原始 BGR 輸入完全相同時重用模型框。
        // 內容容差、當前前景、畫權及座標由呼叫端依原流程核對。
        internal List<DetectedText> DetectExactPaintFrame(Bitmap source,long captureId,bool normalizeBlankPadding) =>
            DetectCore(source,false,null,null,captureId,normalizeBlankPadding,true);

        private List<DetectedText> DetectCore(Bitmap source,bool sourceInvalidated,IReadOnlyList<(Rectangle Bounds,int Padding)> changeAreas,
            FreshFrameResult fresh,long captureId,bool normalizeBlankPadding,bool exactPaintFrame)
        {
            executionSequence++;sameFrameShared=false;cacheCommitMs=0;
            diagnosticStarted = Stopwatch.GetTimestamp();
            diagnosticInvalidated = sourceInvalidated;
            diagnosticAreaCount = diagnosticValidAreaCount = null;
            diagnosticAreaState = changeAreas == null ? "null" : "uninspected";
            diagnosticCacheReason = "not_evaluated";
            diagnosticSourceHash = diagnosticInputHash = null;
            diagnosticIdentityMs = 0;
            var timer = Stopwatch.StartNew();
            string optionFingerprint = null;
            if (source == null || source.Width < 1 || source.Height < 1 || (long)source.Width * source.Height > 16_000_000)
            {
                WriteAnalysisNode(timer, source == null ? Size.Empty : source.Size, optionFingerprint, null, null, "failed", "invalid_input", nameof(ArgumentException));
                throw new ArgumentException("文字偵測輸入尺寸無效。", nameof(source));
            }
            if (!double.IsFinite(ScreenChangeFraction) || ScreenChangeFraction < 0 || ScreenChangeFraction > 0.2)
            {
                WriteAnalysisNode(timer, source.Size, optionFingerprint, null, null, "failed", "invalid_screen_change_fraction", nameof(ArgumentOutOfRangeException));
                throw new ArgumentOutOfRangeException(nameof(ScreenChangeFraction));
            }
            try { EffectiveOptions.Validate(); }
            catch (Exception ex)
            {
                WriteAnalysisNode(timer, source.Size, optionFingerprint, null, null, "failed", "invalid_effective_options", ex.GetType().Name);
                throw;
            }
            optionFingerprint = EffectiveOptions.Fingerprint;
            try
            {
                using var original = CopyBgr(source, previousFrame, out double changedFraction);
                diagnosticSourceHash = TraceBgrIdentity(original);
                var domain = new Rectangle(System.Drawing.Point.Empty, source.Size);
                DetectionContentBounds = normalizeBlankPadding && EffectiveOptions.Backend == DetectorBackend.OpenCvPpOcrV3
                    ? DetectorContentBounds(original, domain) : domain;
                var areas = changeAreas?.Where(area => area.Padding >= 0 && area.Bounds.Width > 0 && area.Bounds.Height > 0 && domain.Contains(area.Bounds)).ToArray();
                if (DiagnosticLog.Current?.Enabled == true)
                {
                    diagnosticAreaCount = changeAreas?.Count;
                    diagnosticValidAreaCount = areas?.Length;
                    diagnosticAreaState = changeAreas == null ? "null" : changeAreas.Count == 0 ? "empty" : "present";
                }
                using var scopedDifference = new Mat();
                if (areas?.Length > 0 && previousFrame != null && previousFrame.Size() == original.Size() && changedFraction > 0)
                {
                    Cv2.Absdiff(original, previousFrame, scopedDifference);
                    using var ignored = new Mat(original.Rows, original.Cols, MatType.CV_8UC1, Scalar.White);
                    foreach (var area in areas)
                    {
                        var nearby = Rectangle.FromLTRB((int)Math.Max(0L, (long)area.Bounds.Left - area.Padding), (int)Math.Max(0L, (long)area.Bounds.Top - area.Padding),
                            (int)Math.Min(source.Width, (long)area.Bounds.Right + area.Padding), (int)Math.Min(source.Height, (long)area.Bounds.Bottom + area.Padding));
                        using var watched = new Mat(ignored, new OpenCvSharp.Rect(nearby.X, nearby.Y, nearby.Width, nearby.Height));
                        watched.SetTo(Scalar.Black);
                    }
                    scopedDifference.SetTo(Scalar.Black, ignored);
                    using var unchanged = new Mat();
                    Cv2.InRange(scopedDifference, Scalar.All(0), Scalar.All(0), unchanged);
                    long pixels = (long)source.Width * source.Height;
                    changedFraction = (double)(pixels - Cv2.CountNonZero(unchanged)) / pixels;
                }
                // 參數快照是快取契約的一部分；LongEdge 或任一後處理值改變時不得重用舊框。
                ReusedFrame = !sourceInvalidated && (areas == null || areas.Length > 0) && previousDetections != null &&
                    previousOptionsFingerprint == optionFingerprint && previousContentBounds == DetectionContentBounds &&
                    (exactPaintFrame ? changedFraction == 0 &&
                        LastExecutionState is DetectorExecutionState.TextDetected or DetectorExecutionState.NoText
                        : changedFraction <= ScreenChangeFraction);
                if (ReusedFrame && changedFraction > 0)
                {
                    using var difference = new Mat();
                    if (areas == null) Cv2.Absdiff(original, previousFrame, difference); else scopedDifference.CopyTo(difference);
                    foreach (var box in areas == null ? previousDetections.Select(detection => detection.Bounds) : areas.Select(area => area.Bounds))
                    {
                        using var knownText = new Mat(difference, new OpenCvSharp.Rect(box.X, box.Y, box.Width, box.Height));
                        knownText.SetTo(Scalar.Black);
                    }
                    using var channels = difference.Reshape(1);
                    ReusedFrame = Cv2.CountNonZero(channels) == 0;
                }
                if (ReusedFrame)
                {
                    diagnosticCacheReason = "existing_frame_cache";
                    PreprocessMs = timer.Elapsed.TotalMilliseconds; InferenceAndPostprocessMs = RestoreCoordinatesMs = 0;
                    // 2026-10-31 Steve Peng：相同影格重用沒有獨立 NN／DB 執行；診斷以 null 區分未執行與 0 ms。
                    ModelInferenceMs=DbPostprocessMs=null;
                    LastDiagnostic = null;
                    LastExecutionState = previousDetections.Count == 0 ? DetectorExecutionState.NoText : DetectorExecutionState.TextDetected;
                    var reused = CloneDetections(previousDetections);
                    if(captureId!=0) LogSameFrameShare(fresh,captureId,false,"recipient_frame_cache",0);
                    WriteAnalysisNode(timer, source.Size, optionFingerprint, changedFraction, reused.Count, "reused", "unchanged_frame", null);
                    return reused;
                }

                diagnosticCacheReason = sourceInvalidated ? "source_invalidated" : areas?.Length == 0 ? "empty_change_areas" :
                    previousDetections == null ? "no_previous_detections" : previousOptionsFingerprint != optionFingerprint ? "options_changed" : "pixel_change_requires_detection";

                List<DetectedText> result;
                if(DetectionContentBounds == domain && TrySameFrameResult(source,original,fresh,captureId,optionFingerprint,out result))
                {
                    sameFrameShared=true;
                    PreprocessMs=timer.Elapsed.TotalMilliseconds;InferenceAndPostprocessMs=RestoreCoordinatesMs=0;
                    ModelInferenceMs=DbPostprocessMs=null;
                }
                else if (EffectiveOptions.Backend == DetectorBackend.CpuPpOcrV5)
                {
                    double detectorCopyMs = timer.Elapsed.TotalMilliseconds;
                    var v5Result = v5.Detect(original, source.Size, EffectiveOptions);
                    result = v5Result.Boxes;
                    ResizedSize = v5Result.ResizedSize; InputSize = v5Result.InputSize; RatioX = v5Result.RatioX; RatioY = v5Result.RatioY;
                    PreprocessMs = detectorCopyMs + v5Result.PreprocessMs; InferenceAndPostprocessMs = v5Result.InferenceMs + v5Result.PostprocessMs; RestoreCoordinatesMs = v5Result.RestoreMs;
                    ModelInferenceMs=v5Result.InferenceMs;DbPostprocessMs=v5Result.PostprocessMs;
                    LastDiagnostic = v5Result.Diagnostic;
                }
                else {ModelInferenceMs=DbPostprocessMs=null;result = DetectV3(original, DetectionContentBounds, timer);}
                long cacheStarted=Stopwatch.GetTimestamp();
                previousFrame?.Dispose(); previousFrame = original.Clone(); previousOptionsFingerprint = optionFingerprint; previousDetections = CloneDetections(result);
                previousContentBounds = DetectionContentBounds;
                cacheCommitMs=Stopwatch.GetElapsedTime(cacheStarted).TotalMilliseconds;
                LastExecutionState = result.Count == 0 ? DetectorExecutionState.NoText : DetectorExecutionState.TextDetected;
                WriteAnalysisNode(timer, source.Size, optionFingerprint, changedFraction, result.Count,
                    result.Count == 0 ? "no_text" : "text_detected", result.Count == 0 ? "no_boxes" : null, null);
                return result;
            }
            catch (Exception ex)
            {
                ReusedFrame = false; LastDiagnostic = null; LastExecutionState = DetectorExecutionState.EngineFailure;
                WriteAnalysisNode(timer, source.Size, optionFingerprint, null, null, "failed", "exception", ex.GetType().Name);
                throw;
            }
        }

        // 2026-10-31 Steve Peng：分析節點只在診斷啟用時記錄摘要，供效能追蹤；不保存影像、文字、框集合或機密。
        private void WriteAnalysisNode(Stopwatch timer, Size sourceSize, string optionFingerprint, double? changedFraction,
            int? boxes, string outcome, string reason, string exceptionType)
        {
            if (DiagnosticLog.Current?.Enabled != true) return;
            double finalPhaseMs = timer.Elapsed.TotalMilliseconds;
            string outputHash = null;
            if (EffectiveOptions.CaptureDiagnostics && (outcome == "reused" || outcome == "text_detected" || outcome == "no_text"))
            {
                long identityStarted = Stopwatch.GetTimestamp();
                try { outputHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    Newtonsoft.Json.JsonConvert.SerializeObject(previousDetections?.Select(d => new { d.Bounds, d.Score, d.MinimumScore, d.Polygon }))))); }
                catch (Exception ex) { DiagnosticLog.Write("detector.identity_unavailable", new { phase="boxes",exception_type=ex.GetType().Name }); }
                finally { diagnosticIdentityMs += Stopwatch.GetElapsedTime(identityStarted).TotalMilliseconds; }
            }
            long finished = Stopwatch.GetTimestamp();
            DiagnosticLog.Write("analysis.node", new
            {
                action = "detector.detect",
                identity = "detector",
                detector_instance = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this),
                started_timestamp = diagnosticStarted, finished_timestamp = finished, stopwatch_frequency = Stopwatch.Frequency,
                source_invalidated = diagnosticInvalidated, change_areas_state = diagnosticAreaState,
                change_area_count = diagnosticAreaCount, valid_change_area_count = diagnosticValidAreaCount,
                cache_reason = diagnosticCacheReason, source_bgr_sha256 = diagnosticSourceHash, input_bgr_sha256 = diagnosticInputHash,
                output_boxes_sha256 = outputHash, diagnostic_identity_ms = diagnosticIdentityMs,
                cache_commit_ms=cacheCommitMs,
                backend = EffectiveOptions.Backend.ToString(),
                model = EffectiveOptions.ModelIdentity,
                model_sha256 = EffectiveOptions.ModelSha256,
                options_fingerprint = optionFingerprint,
                parameters = new { EffectiveOptions.PixelThreshold, EffectiveOptions.BoxThreshold, EffectiveOptions.UnclipRatio,
                    EffectiveOptions.MaxCandidates, EffectiveOptions.LongEdge, EffectiveOptions.MinSize,
                    score_mode=EffectiveOptions.ScoreMode.ToString(), EffectiveOptions.UseDilation,
                    box_type=EffectiveOptions.BoxType.ToString(), screen_change_fraction=ScreenChangeFraction },
                source_width = sourceSize.Width,
                source_height = sourceSize.Height,
                resized_width = ResizedSize.Width,
                resized_height = ResizedSize.Height,
                input_width = InputSize.Width,
                input_height = InputSize.Height,
                ratio_x = RatioX,
                ratio_y = RatioY,
                reused_frame = ReusedFrame,
                inference_source=ReusedFrame?"existing_frame_cache":sameFrameShared?"same_frame_fresh":"local_model",
                inference_executed=!ReusedFrame&&!sameFrameShared&&outcome!="failed",
                changed_fraction = changedFraction,
                preprocess_ms = PreprocessMs,
                inference_and_postprocess_ms = InferenceAndPostprocessMs,
                model_inference_ms = ModelInferenceMs,
                db_postprocess_ms = DbPostprocessMs,
                coordinate_restore_ms = RestoreCoordinatesMs,
                elapsed_ms = Stopwatch.GetElapsedTime(diagnosticStarted, finished).TotalMilliseconds,
                legacy_final_phase_ms = finalPhaseMs,
                boxes,
                no_text = LastExecutionState == DetectorExecutionState.NoText,
                outcome,
                reason,
                exception_type = exceptionType
            });
        }

        // 功能：驗證當幀證明與目前原 RGB；任何失配只拒絕共用，交回原模型路徑。
        // 私有 previousDetections 是 donor 在回傳 consumer 前已複製的原始結果；接收端再複製，互不共用可變陣列。
        private bool TrySameFrameResult(Bitmap source,Mat original,FreshFrameResult fresh,long captureId,string options,out List<DetectedText> result)
        {
            result=null;long started=Stopwatch.GetTimestamp();string reason="no_fresh_result";
            try
            {
                if(fresh==null)return false;
                var donor=fresh.Producer;
                if(captureId<=0||fresh.CaptureId!=captureId){reason="capture_mismatch";return false;}
                if(!ReferenceEquals(source,fresh.Source)){reason="source_reference_mismatch";return false;}
                if(EffectiveOptions.Backend!=DetectorBackend.OpenCvPpOcrV3||donor.EffectiveOptions.Backend!=DetectorBackend.OpenCvPpOcrV3)
                {reason="unsupported_backend";return false;}
                if(ReferenceEquals(this,donor)||donor.disposed||donor.executionSequence!=fresh.Execution||donor.ReusedFrame||
                    donor.LastExecutionState is not (DetectorExecutionState.TextDetected or DetectorExecutionState.NoText)||donor.sameFrameShared)
                {reason="producer_changed";return false;}
                if(options!=fresh.Options||options!=donor.EffectiveOptions.Fingerprint||options!=donor.previousOptionsFingerprint)
                {reason="options_mismatch";return false;}
                if(donor.previousFrame==null||donor.previousDetections==null||original.Size()!=donor.previousFrame.Size()||original.Type()!=donor.previousFrame.Type())
                {reason="input_size_mismatch";return false;}
                using(var difference=new Mat())
                {
                    Cv2.Absdiff(original,donor.previousFrame,difference);
                    using var channels=difference.Reshape(1);
                    if(Cv2.CountNonZero(channels)!=0){reason="pixels_changed";return false;}
                }
                result=CloneDetections(donor.previousDetections);
                ResizedSize=donor.ResizedSize;InputSize=donor.InputSize;RatioX=donor.RatioX;RatioY=donor.RatioY;
                diagnosticInputHash=donor.diagnosticInputHash;
                LastDiagnostic=EffectiveOptions.CaptureDiagnostics?new DetectorDiagnosticSnapshot {Backend=DetectorBackend.OpenCvPpOcrV3,
                    ResizedSize=ResizedSize,InputSize=InputSize,ProbabilityWidth=0,ProbabilityHeight=0,
                    PreUnclipContours=Array.Empty<PointF[]>(),ProbabilityMap=null,RawContourCount=0}:null;
                reason="shared";return true;
            }
            catch(Exception ex)
            {
                result=null;reason="evidence_unavailable";
                DiagnosticLog.Write("detector.share_unavailable",new{capture_id=captureId,exception_type=ex.GetType().Name});
                return false;
            }
            finally
            {
                if(captureId!=0||fresh!=null)LogSameFrameShare(fresh,captureId,reason=="shared",reason,started);
            }
        }

        private void LogSameFrameShare(FreshFrameResult fresh,long captureId,bool accepted,string reason,long started)
        {
            if(DiagnosticLog.Current?.Enabled!=true)return;
            long finished=Stopwatch.GetTimestamp();if(started==0)started=finished;
            DiagnosticLog.Write("analysis.node",new{action="detector.same_frame_share",capture_id=captureId,
                started_timestamp=started,finished_timestamp=finished,stopwatch_frequency=Stopwatch.Frequency,
                elapsed_ms=Stopwatch.GetElapsedTime(started,finished).TotalMilliseconds,accepted,reason,
                donor_instance=fresh==null?(int?)null:System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(fresh.Producer),
                recipient_instance=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this),
                parameters=new{donor_capture_id=fresh?.CaptureId,donor_execution=fresh?.Execution,
                    recipient_execution=executionSequence,options_fingerprint=EffectiveOptions.Fingerprint,
                    source_bgr_sha256=diagnosticSourceHash,input_bgr_sha256=accepted?diagnosticInputHash:null,
                    input_width=accepted?InputSize.Width:(int?)null,input_height=accepted?InputSize.Height:(int?)null,
                    source_invalidated=diagnosticInvalidated,change_areas_state=diagnosticAreaState,
                    force_fresh_contract_preserved=true,consumer_state_transferred=false}});
        }

        // 2026-11-07 Steve Peng：整張畫布的零值補邊會改變 V3 縮圖比例及框。只對自動監看偵測輸入去掉
        // 四側確定無內容的像素。內容的四邊也要有連續畫面支持，避免把黑底選單與孤立亮邊當作遊戲 viewport。
        private static Rectangle DetectorContentBounds(Mat original, Rectangle domain)
        {
            using var nonBlack = new Mat();
            Cv2.InRange(original, Scalar.All(0), Scalar.All(0), nonBlack);
            Cv2.BitwiseNot(nonBlack, nonBlack);
            var box = Cv2.BoundingRect(nonBlack);
            if ((long)box.Width*5 < (long)domain.Width*3 || (long)box.Height*5 < (long)domain.Height*3 ||
                Math.Max(domain.Width-box.Width, domain.Height-box.Height) < 8)
                return domain;
            int x=box.X,y=box.Y,w=box.Width,h=box.Height;
            int vertical=Math.Min(2,w),horizontal=Math.Min(2,h);
            if (!HasEdgeSupport(new(x,y,vertical,h)) || !HasEdgeSupport(new(x+w-vertical,y,vertical,h)) ||
                !HasEdgeSupport(new(x,y,w,horizontal)) || !HasEdgeSupport(new(x,y+h-horizontal,w,horizontal)))
                return domain;
            return new Rectangle(box.X, box.Y, box.Width, box.Height);

            bool HasEdgeSupport(OpenCvSharp.Rect edge)
            {
                using var pixels=new Mat(nonBlack,edge);
                return (long)Cv2.CountNonZero(pixels)*10 >= (long)edge.Width*edge.Height;
            }
        }

        private List<DetectedText> DetectV3(Mat original, Rectangle domain, Stopwatch timer)
        {
            ConfigureV3(EffectiveOptions);
            double scale = Math.Min(1, EffectiveOptions.LongEdge / (double)Math.Max(domain.Width, domain.Height));
            int width = Math.Max(1, (int)Math.Round(domain.Width * scale)), height = Math.Max(1, (int)Math.Round(domain.Height * scale));
            int paddedWidth = (width + 31) / 32 * 32, paddedHeight = (height + 31) / 32 * 32;
            using var content = new Mat(original, new OpenCvSharp.Rect(domain.X, domain.Y, domain.Width, domain.Height));
            using var resized = new Mat(); Cv2.Resize(content, resized, new CvSize(width, height), 0, 0, InterpolationFlags.Linear);
            using var input = new Mat(); Cv2.CopyMakeBorder(resized, input, 0, paddedHeight - height, 0, paddedWidth - width, BorderTypes.Constant, Scalar.Black);
            diagnosticInputHash = TraceBgrIdentity(input);
            ResizedSize = new Size(width, height); InputSize = new Size(paddedWidth, paddedHeight); RatioX = domain.Width / (double)width; RatioY = domain.Height / (double)height;
            PreprocessMs = timer.Elapsed.TotalMilliseconds; timer.Restart();
            model.SetInputSize(paddedWidth, paddedHeight); model.Detect(input, out OpenCvSharp.Point[][] polygons, out float[] scores);
            InferenceAndPostprocessMs = timer.Elapsed.TotalMilliseconds; timer.Restart();
            var result = new List<DetectedText>();
            for (int index = 0; index < polygons.Length; index++)
            {
                var points = Array.ConvertAll(polygons[index], point => new PointF(
                    domain.X+(float)Math.Clamp(point.X * RatioX, 0, domain.Width), domain.Y+(float)Math.Clamp(point.Y * RatioY, 0, domain.Height)));
                // 2026-10-29 Steve Peng：閉合整數輪廓的max座標原被當成半開Right/Bottom，截掉端點像素。
                // 先用既有OpenCV BoundingRect取得含端點的像素範圍，再映回原圖；不是另加crop padding。
                var rawBounds=Cv2.BoundingRect(polygons[index]);
                var bounds = Rectangle.Intersect(domain, Rectangle.FromLTRB(
                    domain.X+(int)Math.Floor(rawBounds.Left*RatioX),domain.Y+(int)Math.Floor(rawBounds.Top*RatioY),
                    domain.X+(int)Math.Ceiling(rawBounds.Right*RatioX),domain.Y+(int)Math.Ceiling(rawBounds.Bottom*RatioY)));
                if (bounds.Width > 0 && bounds.Height > 0)
                    result.Add(new DetectedText { Bounds = bounds, Polygon = points, Score = scores[index], MinimumScore = EffectiveOptions.BoxThreshold });
            }
            RestoreCoordinatesMs = timer.Elapsed.TotalMilliseconds;
            LastDiagnostic = EffectiveOptions.CaptureDiagnostics ? new DetectorDiagnosticSnapshot { Backend = DetectorBackend.OpenCvPpOcrV3, ResizedSize = ResizedSize, InputSize = InputSize, ProbabilityWidth = 0, ProbabilityHeight = 0, PreUnclipContours = Array.Empty<PointF[]>(), ProbabilityMap = null, RawContourCount = 0 } : null;
            return result;
        }

        private void ConfigureV3(DetectorOptions options)
        {
            model.SetBinaryThreshold(options.PixelThreshold); model.SetPolygonThreshold(options.BoxThreshold); model.SetUnclipRatio(options.UnclipRatio); model.SetMaxCandidates(options.MaxCandidates);
        }

        // 功能：明確啟用本機 CaptureDiagnostics 時逐列核對實際 BGR 影像，非浮點 tensor。
        // 輸入為同步存活的 8UC3 Mat；輸出 SHA-256，失敗回 null 並記錄。只讀，不保存／釋放呼叫端影像。
        private string TraceBgrIdentity(Mat image)
        {
            if (!EffectiveOptions.CaptureDiagnostics || DiagnosticLog.Current?.Enabled != true) return null;
            long started = Stopwatch.GetTimestamp(); byte[] row = null;
            try
            {
                int rowBytes = checked(image.Cols * 3); row = ArrayPool<byte>.Shared.Rent(rowBytes);
                int rows = image.Rows, step = checked((int)image.Step()); IntPtr pixels = image.Data;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (int y = 0; y < rows; y++)
                {
                    Marshal.Copy(pixels + checked(y * step), row, 0, rowBytes);
                    hash.AppendData(row, 0, rowBytes);
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            catch (Exception ex) { DiagnosticLog.Write("detector.identity_unavailable", new { phase="pixels",exception_type=ex.GetType().Name }); return null; }
            finally { if (row != null) ArrayPool<byte>.Shared.Return(row); diagnosticIdentityMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
        }

        private void ClearWarmCache()
        {
            previousFrame?.Dispose(); previousFrame = null; previousDetections = null; previousOptionsFingerprint = null; LastDiagnostic = null; ReusedFrame = false;
        }

        private static List<DetectedText> CloneDetections(IEnumerable<DetectedText> source) => source.Select(detection => new DetectedText { Bounds = detection.Bounds, Score = detection.Score, MinimumScore = detection.MinimumScore, Polygon = detection.Polygon == null ? Array.Empty<PointF>() : (PointF[])detection.Polygon.Clone() }).ToList();
        internal static Mat CopyBgr(Bitmap source) => CopyBgr(source, null, out _);

        private static Mat CopyBgr(Bitmap source, Mat previousFrame, out double changedFraction)
        {
            using var converted = source.PixelFormat == PixelFormat.Format24bppRgb ? null : source.Clone(new Rectangle(0, 0, source.Width, source.Height), PixelFormat.Format24bppRgb);
            var image = converted ?? source;
            var pixels = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            var mat = new Mat(image.Height, image.Width, MatType.CV_8UC3); int rowBytes = image.Width * 3;
            bool comparable = previousFrame != null && previousFrame.Rows == image.Height && previousFrame.Cols == image.Width && previousFrame.Type() == MatType.CV_8UC3;
            int previousStep = comparable ? (int)previousFrame.Step() : 0, currentStep = (int)mat.Step();
            byte[] row = ArrayPool<byte>.Shared.Rent(rowBytes), previous = comparable ? ArrayPool<byte>.Shared.Rent(rowBytes) : null; long changed = 0;
            try
            {
                for (int y = 0; y < image.Height; y++)
                {
                    Marshal.Copy(pixels.Scan0 + y * pixels.Stride, row, 0, rowBytes); Marshal.Copy(row, 0, mat.Data + y * currentStep, rowBytes);
                    if (comparable)
                    {
                        Marshal.Copy(previousFrame.Data + y * previousStep, previous, 0, rowBytes);
                        for (int offset = 0; offset < rowBytes; offset += 3) if (row[offset] != previous[offset] || row[offset + 1] != previous[offset + 1] || row[offset + 2] != previous[offset + 2]) changed++;
                    }
                }
                changedFraction = comparable ? (double)changed / ((long)image.Width * image.Height) : 1; return mat;
            }
            catch { mat.Dispose(); throw; }
            finally { image.UnlockBits(pixels); ArrayPool<byte>.Shared.Return(row); if (previous != null) ArrayPool<byte>.Shared.Return(previous); }
        }

        public void Dispose() { if (disposed) return; disposed=true;executionSequence++;previousFrame?.Dispose(); model?.Dispose(); net?.Dispose(); v5?.Dispose(); }
    }
}
