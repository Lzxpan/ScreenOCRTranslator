using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    // 2026-10-27 Steve Peng：明確本機重播才保存來源／候選／實際callback／原生貼回。
    // 輸入是有版本的本機計畫；不載入正式profile、金鑰或Provider，不從螢幕自動錄圖。
    internal static class LocalVisionReplay
    {
        internal sealed class Plan
        {
            public int Version { get; set; } = 1;
            public string TemplateRoot { get; set; }
            public List<Scene> Scenes { get; set; } = new List<Scene>();
            public List<Variant> Variants { get; set; } = new List<Variant>();
            public int Repetitions { get; set; } = 1;
            public bool SaveImages { get; set; } = true;
            public int ObservationsPerFrame { get; set; } = 3;
            public int FrameIntervalMs { get; set; }
            public string ExperimentId { get; set; }
            public string RunId { get; set; }
            public string SourceSnapshotSha256 { get; set; }
            public bool InterleaveScenes { get; set; }
            public bool FixedGraphicWorkload { get; set; }
            public bool DrainReadyRequests { get; set; }
            public bool UseMonitoringGrayscale { get; set; }
            public bool EnableDiagnosticLog { get; set; } = true;
            public string CacheRoot { get; set; }
        }
        internal sealed class Scene
        {
            public string Id { get; set; }
            public string Split { get; set; } = "unlabelled";
            public GameProfile Profile { get; set; }
            public List<string> Frames { get; set; } = new List<string>();
            public List<string> MockLines { get; set; }
            public List<string> MockSourceLines { get; set; }
            public Dictionary<string, string[]> MockDialogueByCrop { get; set; }
            public List<List<string>> SourceLinesByFrame { get; set; }
            public List<List<string>> LinesByFrame { get; set; }
            public int? ReleaseFirstReplyAtFrame { get; set; }
        }
        internal sealed class Variant
        {
            public string Name { get; set; }
            public DetectorOptions Detector { get; set; } = DetectorOptions.Baseline();
            public GraphicExclusionMode GraphicMode { get; set; } = GraphicExclusionMode.Off;
            public int? RegionPolicyVersion { get; set; }
        }
        internal static void Run(string planPath, string output)
        {
            // 2026-11-29 Steve Peng：本機診斷的真實截止時間獨立於重播使用的虛擬時鐘。
            // 自動工作以有時區的授權值啟動。一般手動診斷未設定時仍沿用原入口。
            DateTimeOffset? authorizedStop = null;
            var value = Environment.GetEnvironmentVariable("SCREENOCR_OFFSCREEN_UNTIL");
            if (value != null)
            {
                bool explicitOffset = value.EndsWith("Z", StringComparison.Ordinal) ||
                    (value.Length >= 6 && (value[^6] is '+' or '-') && value[^3]==':');
                if (!explicitOffset || !DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var cutoff))
                    throw new InvalidDataException("本機重播截止必須包含有效的 UTC 時差。");
                authorizedStop = cutoff;
            }
            void CheckDeadline()
            {
                if (authorizedStop is { } stop && DateTimeOffset.UtcNow >= stop)
                    throw new OperationCanceledException("本機重播已到授權截止時間。");
            }
            CheckDeadline();

            var settings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None,
                MissingMemberHandling = MissingMemberHandling.Error, ObjectCreationHandling = ObjectCreationHandling.Replace, MaxDepth = 32 };
            var info = new FileInfo(planPath);
            if (!info.Exists || info.Length > 2 * 1024 * 1024) throw new InvalidDataException("本機重播計畫不存在或過大。");
            var plan = JsonConvert.DeserializeObject<Plan>(File.ReadAllText(planPath), settings);
            if (plan?.Version != 1 || plan.Scenes == null || plan.Variants == null || plan.Scenes.Count is < 1 or > 256 ||
                plan.Variants.Count is < 1 or > 12 || plan.Repetitions is < 1 or > 20 || plan.ObservationsPerFrame is < 1 or > 3 ||
                plan.FrameIntervalMs is < 0 or > 60000) throw new InvalidDataException("本機重播計畫無效。");
            foreach (var variant in plan.Variants) { SafeName(variant.Name); variant.Detector.Validate(); if (!Enum.IsDefined(variant.GraphicMode) || variant.RegionPolicyVersion is < 0 or > 2) throw new InvalidDataException("排除模式或文字策略版本無效。"); }
            foreach (var scene in plan.Scenes)
            {
                SafeName(scene.Id);
                if (scene.Frames == null || scene.Frames.Count is < 1 or > 4096) throw new InvalidDataException("重播影格數無效。");
                if(scene.MockLines!=null&&(scene.MockLines.Count is <1 or >24||scene.MockLines.Any(s=>s==null)))throw new InvalidDataException("離線mock列數或文字無效。");
                ProfileStore.Validate(new ProfileDocument { Profiles = new List<GameProfile> { scene.Profile } });
                if (scene.Frames.Any(p => !File.Exists(p))) throw new FileNotFoundException("找不到本機重播影格。");
            }
            output = Path.GetFullPath(output);
            if (Directory.Exists(output)) throw new IOException("重播必須使用新的輸出目錄。");
            Directory.CreateDirectory(output);
            plan.ExperimentId??="experiment-"+Guid.NewGuid().ToString("N");plan.RunId??="run-"+Guid.NewGuid().ToString("N");
            SafeName(plan.ExperimentId);SafeName(plan.RunId);
            Save(Path.Combine(output, "plan.json"), plan);
            DiagnosticLog.Current = new DiagnosticLog(Path.Combine(output, "logs")) { Enabled = plan.EnableDiagnosticLog };
            var records = new List<object>();
            var loads = new List<object>();
            var sessions=new Dictionary<string,TextRegionDetector>();
            try
            {
                foreach(var variant in plan.Variants){
                    CheckDeadline();
                    var detector=new TextRegionDetector(variant.Detector with{CaptureDiagnostics=plan.SaveImages});
                    if(!sessions.TryAdd(variant.Name,detector)){detector.Dispose();throw new InvalidDataException("重播組別名稱重複。");}
                    loads.Add(new{variant.Name,variant.Detector.Backend,detector.LoadMs,variant.Detector.ModelSha256});
                }
                IEnumerable<(Variant Variant,Scene Scene,int Repeat)> jobs=plan.Variants.SelectMany(v=>Enumerable.Range(0,plan.Repetitions)
                    .SelectMany(n=>plan.Scenes.Select(s=>(v,s,n))));
                // 2026-10-28 Steve Peng：常駐session按同一原圖場景交錯AB／BA，不把先後負載差當成參數收益。
                if(plan.InterleaveScenes)jobs=Enumerable.Range(0,plan.Repetitions).SelectMany(n=>plan.Scenes.SelectMany((s,i)=>
                    (i%2==0?plan.Variants.AsEnumerable():plan.Variants.AsEnumerable().Reverse()).Select(v=>(v,s,n))));
                foreach(var job in jobs)
                {
                    CheckDeadline();
                    var variant=job.Variant;var scene=job.Scene;int repeat=job.Repeat;var detector=sessions[variant.Name];
                    var profile = ProfileStore.Copy(new ProfileDocument { Profiles = new List<GameProfile> { scene.Profile } }).Profiles.Single();
                    profile.Detector = variant.Detector; profile.GraphicProcessing.Mode = variant.GraphicMode;
                    profile.AutomaticRegionPolicyVersion = variant.RegionPolicyVersion ?? profile.AutomaticRegionPolicyVersion;
                    profile.GraphicProcessing.DiagnosticFixedWorkload=plan.FixedGraphicWorkload;
                    // 觀察間隔使用虛擬時間，不把文字穩定等待混成本機CPU耗時。
                    var published = new List<AutoTranslationController.Update>();
                    var requests = new List<object>();
                    var raw = new List<DetectedText>();
                    var current = new Stopwatch();
                    string folder = null; int callback = 0; int frameIndex = 0; int detectorCalls = 0; double? encodedEndMs = null;
                    double frameEncodeMs=0,frameCropCopyMs=0,frameCallbackDiskMs=0;
                    TaskCompletionSource<GeminiResult> heldReply = null;
                    GeminiResult heldResult = null;
                    var cache = plan.CacheRoot == null ? null : new TranslationCache(profile.Id, new string('A', 64),
                        root: plan.CacheRoot, perRegion: true);
                    AutoTranslationController controller = null;
                    using (controller = new AutoTranslationController(profile, (crop, region, _) =>
                    {
                        long encodingStarted=Stopwatch.GetTimestamp();var encoded = ImageTranslationService.EncodeForUpload(crop, true,
                            preserveOriginalRgb:!plan.UseMonitoringGrayscale);
                        frameEncodeMs+=Stopwatch.GetElapsedTime(encodingStarted).TotalMilliseconds;frameCropCopyMs=controller.ActiveRequestCropCopyMs;
                        double localMs = current.Elapsed.TotalMilliseconds;
                        encodedEndMs = localMs;
                        callback++;
                        var request = new { callback, region.Id, crop.Width, crop.Height, upload_bytes = encoded.Bytes.Length,
                            crop_bounds = controller.ActiveRequestBounds,
                            encoded_sha256 = Convert.ToHexString(SHA256.HashData(encoded.Bytes)), local_ms = localMs,
                            region.RequestAreas, region.GraphicPolicy, region.AutomaticCachePolicy };
                        requests.Add(request);
                        if (plan.SaveImages)
                        {
                            long diskStarted=Stopwatch.GetTimestamp();
                            crop.Save(Path.Combine(folder, $"request-{callback:000}-rgb.png"), System.Drawing.Imaging.ImageFormat.Png);
                            File.WriteAllBytes(Path.Combine(folder, $"request-{callback:000}-upload.png"), encoded.Bytes);
                            frameCallbackDiskMs+=Stopwatch.GetElapsedTime(diskStarted).TotalMilliseconds;
                        }
                        int count = region.RequestAreas?.Count ?? 1;
                        // 已確認的對話使用正式整段回覆契約；舊自動 rows 物件在這個入口會被當成文字。
                        bool automatic = region.AutomaticallyDetected && region.Kind == RegionKind.Unclassified;
                        string reply = automatic ? JsonConvert.SerializeObject(new { rows = (scene.MockLines??new List<string>{"離線測試"}).Select(text=>new[]{
                            new { source_text = string.IsNullOrWhiteSpace(text)?"":"offline mock", text, has_text = !string.IsNullOrWhiteSpace(text), bbox = new[] { 0d, 0d, 1d, 1d } } }) }) :
                            // 2026-11-07 Steve Peng：原重播替未送出的另一欄生成假文字，現按實際區域回空，保留固定 ID。
                            JsonConvert.SerializeObject(Enumerable.Range(0, count).Select(i =>
                            {
                                bool active = region.RequestAreas == null || !region.RequestAreas[i].IsEmpty;
                                var textLines = scene.LinesByFrame?.ElementAtOrDefault(frameIndex) ?? scene.MockLines;
                                var sourceLines = scene.SourceLinesByFrame?.ElementAtOrDefault(frameIndex) ?? scene.MockSourceLines;
                                var bounds = controller.ActiveRequestBounds;
                                if (count == 1 && region.Kind == RegionKind.Dialogue &&
                                    scene.MockDialogueByCrop?.TryGetValue($"{bounds.X}, {bounds.Y}, {bounds.Width}, {bounds.Height}", out var pair) == true &&
                                    pair is { Length: 2 })
                                {
                                    sourceLines = new List<string> { pair[0] };
                                    textLines = new List<string> { pair[1] };
                                }
                                string text = region.Kind==RegionKind.Dialogue&&count==1&&textLines!=null
                                    ? string.Join("\n",textLines) : textLines?.ElementAtOrDefault(i) ?? "離線測試";
                                return new { id = MenuTranslation.RowId(i), text = active ? text : "", has_text = active,
                                    source_text = active ? sourceLines?.ElementAtOrDefault(i) : null };

                            }));
                        var result = new GeminiResult { HttpStatus = 200, Text = reply, ProviderName = "local-mock", ModelName = "no-cloud" };
                        if (callback == 1 && scene.ReleaseFirstReplyAtFrame is int release && frameIndex < release)
                        {
                            heldReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            heldResult = result;
                            return heldReply.Task;
                        }
                        return Task.FromResult(result);
                    }, published.Add, CancellationToken.None, diskCache: cache, detectText: image =>
                    {
                        detectorCalls++;
                        raw = detector.Detect(image,true,null,null,0,normalizeBlankPadding:profile.AutoDetectRegions);
                        controller.SourceFrameUnchanged = false; return raw;
                    }, templateStore: new GraphicTemplateStore(plan.TemplateRoot)))
                    {
                        foreach (string path in scene.Frames)
                        {
                            CheckDeadline();
                            folder = Path.Combine(output, variant.Name, scene.Id, $"{repeat:00}-{frameIndex:0000}");
                            Directory.CreateDirectory(folder);
                            long decodeStarted=Stopwatch.GetTimestamp();
                            using var image = new Bitmap(path);
                            double inputDecodeMs=Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds;
                            var domain = new Rectangle(Point.Empty, image.Size);
                            int requestStart = requests.Count, updateStart = published.Count;
                            var passes = new List<object>();
                            for (int observation = 0; observation < plan.ObservationsPerFrame; observation++)
                            {
                                CheckDeadline();
                                int step = plan.FrameIntervalMs > 0 ? plan.FrameIntervalMs : Math.Max(1000, profile.StableMs + profile.FrameConfirmMs + 10);
                                var now = DateTimeOffset.UnixEpoch.AddMilliseconds((frameIndex * (long)plan.ObservationsPerFrame + observation) * step);
                                detectorCalls = 0; encodedEndMs = null;frameEncodeMs=frameCropCopyMs=frameCallbackDiskMs=0; current.Restart();
                                controller.ObserveFrame(image, domain, now, frameIndex * (long)plan.ObservationsPerFrame + observation + 1);
                                controller.Pump(now, image, domain, frameIndex * (long)plan.ObservationsPerFrame + observation + 1);
                                if (heldReply != null && frameIndex >= scene.ReleaseFirstReplyAtFrame)
                                    heldReply.TrySetResult(heldResult);
                                if (heldReply?.Task.IsCompleted != false)
                                {
                                    controller.PendingTask.GetAwaiter().GetResult();
                                    controller.Pump(now.AddMilliseconds(1));
                                }
                                // 2026-10-28 Steve Peng：第二次Pump仍可能裁圖／編碼；原Stop過早會少計同幀後續工作。
                                // 明確效能重播才排空已就緒mock請求，不增加觀察、放寬穩定等待或更動產品排程。
                                // ponytail: 最多64次Pump即標未完成；僅供本機mock重播，不承諾native呼叫硬截止。
                                int drained=0;
                                if(plan.DrainReadyRequests && heldReply?.Task.IsCompleted != false)while(controller.RequestInProgress&&drained<64){
                                    CheckDeadline();
                                    controller.PendingTask.GetAwaiter().GetResult();controller.Pump(now.AddMilliseconds(1));drained++;
                                }
                                bool drainIncomplete=plan.DrainReadyRequests&&controller.RequestInProgress;
                                current.Stop();
                                passes.Add(new { observation, local_total_ms = current.Elapsed.TotalMilliseconds,
                                    submit_encoded_ms = encodedEndMs, drained_pumps=drained, drain_incomplete=drainIncomplete,
                                    detector_calls = detectorCalls,
                                    detector.PreprocessMs, detector.InferenceAndPostprocessMs, detector.RestoreCoordinatesMs,
                                    detector.ModelInferenceMs,detector.DbPostprocessMs,graphic_ms=controller.FrameGraphicMs,group_build_ms=controller.LastGroupBuildMs,
                                    classification_ms=controller.FrameClassificationMs,png_encode_ms=frameEncodeMs,crop_copy_ms=frameCropCopyMs,
                                    callback_disk_ms=frameCallbackDiskMs,input_decode_ms=observation==0?inputDecodeMs:0,
                                    detector.DetectionContentBounds,detector.InputSize, detector.ResizedSize, detector.RatioX, detector.RatioY, detector.ReusedFrame });
                            }
                            var updates = published.Skip(updateStart).Where(u => u.Intent == AutoTranslationController.DisplayIntent.SetTranslation && u.SourcePng != null && u.Lines != null).ToArray();
                            var geometryUpdates = published.Skip(updateStart).Where(u =>
                                u.Intent == AutoTranslationController.DisplayIntent.GeometryOnly &&
                                u.DisplayState == AutoTranslationController.DisplayIntent.SetTranslation &&
                                u.SourcePng != null && u.Lines != null).ToArray();
                            if (plan.SaveImages)
                            {
                                // 2026-10-29 Steve Peng：來源為 BMP 時預設 Save 沿用 BMP 格式，即使副檔名是 png。
                                // 診斷原圖及回貼圖明確編碼為 PNG；不改模型輸入、原始像素或翻譯流程。
                                image.Save(Path.Combine(folder, "original.png"), System.Drawing.Imaging.ImageFormat.Png);
                                var diagnostic = detector.LastDiagnostic;
                                if (diagnostic?.ProbabilityMap != null)
                                {
                                    var bytes = new byte[diagnostic.ProbabilityMap.Length * sizeof(float)];
                                    Buffer.BlockCopy(diagnostic.ProbabilityMap, 0, bytes, 0, bytes.Length);
                                    File.WriteAllBytes(Path.Combine(folder, "probability-float32-le.bin"), bytes);
                                }
                                Save(Path.Combine(folder, "detector-intermediates.json"), new {
                                    availability = variant.Detector.Backend == DetectorBackend.CpuPpOcrV5 ? "probability_and_pre_unclip_contours" : "OpenCV_DB_wrapper_does_not_expose_pre_unclip_contours",
                                    diagnostic?.ProbabilityWidth, diagnostic?.ProbabilityHeight, diagnostic?.InputSize, diagnostic?.ResizedSize,
                                    diagnostic?.PreUnclipContours, diagnostic?.RawContourCount, coordinate_space = "model_probability_map_pixels" });
                                using (var gray = new GrayFrame(image)) Save(Path.Combine(folder, "line-diagnostics.json"), new {
                                    segments = BorderAnalyzer.FindLineSegments(gray, domain), automatic_exclusion = false,
                                    reason = "連續水平／垂直暗線僅供診斷；合併沿用 TextPanelMap 的面板與延伸線檢查，不填滿面板。" });
                                foreach (var update in updates) Render(image, update, folder);
                                if (geometryUpdates.Length > 0)
                                {
                                    string geometry = Path.Combine(folder, "geometry");
                                    Directory.CreateDirectory(geometry);
                                    foreach (var update in geometryUpdates) Render(image, update, geometry);
                                }
                            }
                            records.Add(new { plan.ExperimentId,plan.RunId,plan.SourceSnapshotSha256,plan.FixedGraphicWorkload,profile.AutomaticRegionPolicyVersion,
                                variant = variant.Name, scene = scene.Id, scene.Split, repeat, frameIndex,
                                input = Path.GetFullPath(path), input_sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
                                effective = detector.EffectiveOptions, raw, graphic = controller.LastGraphicEvaluation,
                                application_expanded = raw.Select(d => Rectangle.Intersect(Rectangle.Inflate(d.Bounds, 3, 3), domain)),
                                merged = controller.LastMergedRegions.Select(r => new { r.Id, r.Bounds, r.TextBounds, r.DetectorSafeAreas, r.DetectorTextAreas }),
                                requests = requests.Skip(requestStart).ToArray(), passes,
                                overlays = updates.Select(u => new { u.Region.Id, u.Bounds, u.CaptureBounds, u.FrameBounds, u.TextAreas, u.SafeAreas, u.CursorAreas, u.Revision, u.GeometryVersion, u.SourceCaptureId }),
                                geometry_updates = geometryUpdates.Select(u => new { u.Region.Id, u.Bounds, u.SafeAreas,
                                    u.Revision, u.GeometryVersion, u.SourceCaptureId,
                                    png_sha256 = Convert.ToHexString(SHA256.HashData(u.SourcePng)) }) });
                            Save(Path.Combine(output, "results.json"), records); frameIndex++;
                        }
                        heldReply?.TrySetResult(heldResult);
                        controller.CompletePendingAsync(DateTimeOffset.UnixEpoch.AddMinutes(100)).GetAwaiter().GetResult();
                    }
                }
            }
            finally{foreach(var detector in sessions.Values)detector.Dispose();DiagnosticLog.Current=null;}
            using (var process = Process.GetCurrentProcess()) Save(Path.Combine(output, "runtime.json"), new {
                plan.ExperimentId,plan.RunId,plan.SourceSnapshotSha256,plan.InterleaveScenes,plan.FixedGraphicWorkload,plan.DrainReadyRequests,
                executable_sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Environment.ProcessPath))),
                version = typeof(Program).Assembly.GetName().Version.ToString(), os = Environment.OSVersion.ToString(), runtime = Environment.Version.ToString(),
                Environment.ProcessorCount, is_64bit = Environment.Is64BitProcess, loads,
                loaded_modules = process.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).Order().ToArray(),
                plan.SaveImages, plan.ObservationsPerFrame, authorized_stop = authorizedStop, capture = "offline decode; live capture NOT RUN", queue = "offline sequential; live queue NOT RUN",
                provider = "local-mock; no API or key loaded", stable_wait = "virtual replay time; excluded from local CPU" });
            DiagnosticLog.Current = null;
        }
        internal static void Render(Bitmap original, AutoTranslationController.Update update, string folder)
        {
            using var data = new MemoryStream(update.SourcePng, false); using var source = new Bitmap(data);
            using var overlay = new RegionOverlayForm(update.Bounds, Color.FromArgb(update.Region.PanelColorArgb));
            bool accepted = overlay.UpdateTranslation(update.Region, update.Bounds, update.Lines, update.CursorAreas,
                update.TextAreas, update.SafeAreas, update.SourceMetrics, sourceImage: source, automaticRowCount: update.AutomaticRowCount,panelParts:update.PanelParts);
            using var painted = (Bitmap)original.Clone();
            if (accepted)
            {
                using var graphics = Graphics.FromImage(painted); graphics.TranslateTransform(update.Bounds.X, update.Bounds.Y);
                graphics.SetClip(overlay.Region, CombineMode.Intersect);
                typeof(RegionOverlayForm).GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(overlay,
                    new object[] { new PaintEventArgs(graphics, overlay.ClientRectangle) });
            }
            painted.Save(Path.Combine(folder, "overlay-" + update.Region.Id + ".png"), System.Drawing.Imaging.ImageFormat.Png);
            using var identity=new Matrix();
            Save(Path.Combine(folder, "overlay-" + update.Region.Id + ".json"), new { accepted, overlay.HasOverflow,
                overlay.RenderedFontSize, overlay.PaintingDegraded, update.Bounds, update.TextAreas, update.CursorAreas,
                update.Region.ConfirmedPaintAreas,update.Region.CorroboratedPaintBounds,update.Region.UnconfirmedSourceAreas,
                native_paint_region=overlay.Region?.GetRegionScans(identity) });
        }
        private static void SafeName(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 80 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
                throw new InvalidDataException("重播名稱只能使用英文、數字、連字號與底線。");
        }
        private static void Save(string path, object value) => File.WriteAllText(path, JsonConvert.SerializeObject(value, Formatting.Indented), new System.Text.UTF8Encoding(false));
    }
}
