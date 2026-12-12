using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using Size = System.Drawing.Size;
using Point = System.Drawing.Point;

namespace ScreenOCRTranslator
{
    internal enum GraphicExclusionAction { Keep, Exclude, Split }

    internal sealed class GraphicFootprintRun
    {
        public string TemplateId { get; init; }
        public Rectangle Bounds { get; init; }
    }

    internal sealed class GraphicExclusionMatch
    {
        public string TemplateId { get; init; }
        public Rectangle Bounds { get; init; }
        public double Score { get; init; }
        public GraphicTemplateMetric Metric { get; init; }
        public double Scale { get; init; }
        public int ChangedGrayPixels { get; init; }
        public int ChangedColorPixels { get; init; }
        public int ValidComparisonPixels { get; init; }
        public double MeanAbsoluteGrayDifference { get; init; }
        public int MaximumGrayDifference { get; init; }
        public int? UniformBorderColor { get; init; }
        public int? TemplateThreshold { get; init; }
        public int UnknownComparisonPixels { get; init; }
        public int CandidateThreshold { get; init; }
        public GraphicForegroundPolarity ForegroundPolarity { get; init; }
        public Rectangle ValidComparisonBounds { get; init; }
        public IReadOnlyList<GraphicFootprintRun> FootprintRuns { get; init; } = Array.Empty<GraphicFootprintRun>();
    }

    internal sealed class GraphicExclusionDecision
    {
        public int CandidateIndex { get; init; }
        public Rectangle DetectionBounds { get; init; }
        public GraphicExclusionAction Action { get; init; }
        public string Reason { get; init; }
        public string TemplateId { get; init; }
        public bool Applied { get; init; }
    }

    internal sealed class GraphicExclusionEvaluation
    {
        public IReadOnlyList<DetectedText> Detections { get; init; } = Array.Empty<DetectedText>();
        public IReadOnlyList<GraphicExclusionDecision> Decisions { get; init; } = Array.Empty<GraphicExclusionDecision>();
        public IReadOnlyList<GraphicExclusionMatch> Matches { get; init; } = Array.Empty<GraphicExclusionMatch>();
        // 只有 Apply 的安全 Exclude/Split 會填入；每項是一列像素範圍，絕不以完整外接矩形當孔。
        public IReadOnlyList<GraphicFootprintRun> ExclusionRuns { get; init; } = Array.Empty<GraphicFootprintRun>();
        public bool Incomplete { get; init; }
        public double ElapsedMs { get; init; }
    }

    // 2026-10-27 Steve Peng：在文字候選合併前以已確認的局部圖元證據做保守判斷。
    // 輸入是原始彩色畫面及偵測框；輸出只改候選清單，不塗黑來源畫面、不依外接矩形刪除文字。
    internal sealed class GraphicExclusionFilter : IDisposable
    {
        private readonly IReadOnlyList<GraphicTemplateDefinition> templates;
        private readonly GraphicPipelineOptions options;
        private readonly IReadOnlyList<PreparedTemplate> preparedTemplates;
        public GraphicExclusionFilter(GraphicTemplateSnapshot snapshot, GraphicPipelineOptions options)
            : this(snapshot?.Templates ?? Array.Empty<GraphicTemplateDefinition>(), options) { }
        public GraphicExclusionFilter(IReadOnlyList<GraphicTemplateDefinition> templates, GraphicPipelineOptions options)
        {
            this.templates = templates ?? Array.Empty<GraphicTemplateDefinition>(); this.options = options ?? new GraphicPipelineOptions(); this.options.Validate();
            preparedTemplates = this.templates.Select(PreparedTemplate.TryCreate).Where(x => x != null).ToArray();
        }
        // Filter 與 controller 同生命週期；釋放快照預計算 Mat，不保存或釋放呼叫端的 Bitmap。
        public void Dispose() { foreach (var item in preparedTemplates) item.Dispose(); }

        internal GraphicExclusionEvaluation Evaluate(Bitmap original, IReadOnlyList<DetectedText> candidates, string gameId, Size viewport, GraphicExclusionMode mode)
        {
            try { return EvaluateCore(original, candidates, gameId, viewport, mode); }
            catch (Exception ex) when (ex is OpenCVException || ex is ArgumentException || ex is InvalidDataException || ex is System.Runtime.InteropServices.ExternalException)
            { return KeepAll(candidates ?? Array.Empty<DetectedText>(), "圖元比對例外 " + ex.GetType().Name + "，保留候選。", true, 0); }
        }

        private GraphicExclusionEvaluation EvaluateCore(Bitmap original, IReadOnlyList<DetectedText> candidates, string gameId, Size viewport, GraphicExclusionMode mode)
        {
            var input = candidates?.ToArray() ?? Array.Empty<DetectedText>();
            if (original == null || viewport.Width != original.Width || viewport.Height != original.Height || string.IsNullOrWhiteSpace(gameId))
                return KeepAll(input, "輸入或 viewport 無效。", false, 0);
            if (mode == GraphicExclusionMode.Off) return KeepAll(input, "圖元排除模式為 Off。", false, 0);
            var usable = templates.Where(t => IsTemplateUsable(t, gameId)).ToArray();
            if (usable.Length > options.MaxTemplatesPerFrame)
                return KeepAll(input, "啟用模板超過本幀上限，未完成比對並保留候選。", true, 0);
            if (usable.Length == 0) return KeepAll(input, "沒有可用的目前遊戲模板。", false, 0);
            var watch = Stopwatch.StartNew(); bool incomplete = false;
            using var frame = new GrayFrame(original);
            var matches = new List<GraphicExclusionMatch>();
            foreach (var template in usable)
            {
                if (!options.DiagnosticFixedWorkload && watch.ElapsedMilliseconds >= options.LocalBudgetMs) { incomplete = true; break; }
                var prepared = preparedTemplates.FirstOrDefault(x => x.Definition.Id == template.Id);
                if (prepared == null) { incomplete = true; continue; }
                foreach (var roi in CandidateRois(input, template, original.Size).Distinct())
                {
                    if (!options.DiagnosticFixedWorkload && watch.ElapsedMilliseconds >= options.LocalBudgetMs) { incomplete = true; break; }
                    var match = GraphicMatcher.Find(frame, prepared, roi, watch, options.LocalBudgetMs, options);
                    if (match != null && !matches.Any(m => m.TemplateId == match.TemplateId && m.Bounds == match.Bounds)) matches.Add(match);
                }
                if (incomplete) break;
            }
            if (!options.DiagnosticFixedWorkload && watch.ElapsedMilliseconds >= options.LocalBudgetMs) incomplete = true;
            var output = new List<DetectedText>(input.Length); var decisions = new List<GraphicExclusionDecision>(input.Length); var runs = new List<GraphicFootprintRun>();
            for (int index = 0; index < input.Length; index++)
            {
                var candidate = input[index];
                var relevant = matches.Where(m => m.Bounds.IntersectsWith(candidate.Bounds)).OrderByDescending(m => m.Score).ToArray();
                var result = Decide(index, candidate, relevant, usable, frame, mode, incomplete, viewport);
                decisions.Add(result.Decision);
                if (mode != GraphicExclusionMode.Apply || result.Decision.Action == GraphicExclusionAction.Keep || !result.Decision.Applied)
                { output.Add(candidate); continue; }
                if (result.Decision.Action == GraphicExclusionAction.Split) output.Add(result.SplitDetection); // 目前只在有明顯空白分隔時拆分。
                // 已確認的是完整模板輪廓；模型局部命中不能把保護範圍截成幾列，否則後續 padding 會再帶回其餘圖元。
                if (result.Match != null) runs.AddRange(result.Match.FootprintRuns);
            }
            return new GraphicExclusionEvaluation { Detections = output, Decisions = decisions, Matches = matches, ExclusionRuns = runs.DistinctBy(x => (x.TemplateId, x.Bounds)).ToArray(), Incomplete = incomplete, ElapsedMs = watch.Elapsed.TotalMilliseconds };
        }

        private static GraphicExclusionEvaluation KeepAll(IReadOnlyList<DetectedText> input, string reason, bool incomplete, double elapsed)
            => new GraphicExclusionEvaluation { Detections = input.ToArray(), Decisions = input.Select((x, i) => new GraphicExclusionDecision { CandidateIndex = i, DetectionBounds = x.Bounds, Action = GraphicExclusionAction.Keep, Reason = reason }).ToArray(), Incomplete = incomplete, ElapsedMs = elapsed };

        private static bool IsTemplateUsable(GraphicTemplateDefinition template, string gameId)
        {
            try { template.Validate(gameId); return template.Enabled && template.Confirmed; }
            catch (Exception) { return false; }
        }
        private static IEnumerable<Rectangle> CandidateRois(IReadOnlyList<DetectedText> values, GraphicTemplateDefinition template, Size size)
        {
            Rectangle all = new Rectangle(Point.Empty, size); Rectangle scope = template.HasViewportSearchBounds ? Relative(template.ViewportSearchBounds, size) : all;
            foreach (var item in values)
            {
                int pad = Math.Max(template.SourceWidth, template.SourceHeight) + 4;
                var roi = Rectangle.Intersect(scope, Rectangle.Intersect(all, Rectangle.Inflate(item.Bounds, pad, pad)));
                if (roi.Width >= template.SourceWidth && roi.Height >= template.SourceHeight) yield return roi;
            }
        }
        private DecisionResult Decide(int index, DetectedText candidate, GraphicExclusionMatch[] matches, GraphicTemplateDefinition[] usable, GrayFrame frame, GraphicExclusionMode mode, bool incomplete, Size viewport)
        {
            if (incomplete) return DecisionResult.Keep(index, candidate, "超出本機圖元比對預算，保留候選。");
            if (matches.Length == 0) return DecisionResult.Keep(index, candidate, "沒有可靠圖元命中。");
            DecisionResult fallback=null,accepted=null;
            foreach (var match in matches)
            {
                var template = usable.FirstOrDefault(x => x.Id == match.TemplateId); if (template == null) continue;
                string denied=MatchRejection(template,match,viewport);
                if(denied!=null){fallback??=DecisionResult.Keep(index,candidate,denied,template.Id);continue;}
                // ponytail: 第一版 Apply 要求可信比較區的灰階細節一致；壓縮、亮度或動畫變化先 Keep，待真實反例支持容差才放寬。
                // 2026-10-27 Steve Peng：IoU 可忽略圖元內新增的反極性數字或同極性彩色筆畫，不能只計算多出的二值前景。
                int unexplained = CountUnexplainedForeground(frame, candidate.Bounds, match);
                bool inside = match.Bounds.Contains(candidate.Bounds);
                // 未被圖元輪廓解釋的任何可見筆畫都保留；不能以面積比例忽略名字、數字或淡字。
                if (inside && unexplained == 0)
                {
                    bool apply = mode == GraphicExclusionMode.Apply;
                    var result=new DecisionResult { Match = match, Decision = new GraphicExclusionDecision { CandidateIndex = index, DetectionBounds = candidate.Bounds, TemplateId = template.Id, Action = GraphicExclusionAction.Exclude, Applied = apply, Reason = apply ? "已確認圖元完整解釋候選前景。" : "Observe：會排除純圖元候選。" } };
                    if(accepted!=null&&!SameDecision(accepted,result))return DecisionResult.Keep(index,candidate,"多個模板的排除範圍不一致，保留候選。");
                    accepted??=result;continue;
                }
                var split = TrySplit(candidate, match, frame);
                if (split != null)
                {
                    bool apply = mode == GraphicExclusionMode.Apply;
                    var result=new DecisionResult { Match = match, SplitDetection = split, Decision = new GraphicExclusionDecision { CandidateIndex = index, DetectionBounds = candidate.Bounds, TemplateId = template.Id, Action = GraphicExclusionAction.Split, Applied = apply, Reason = apply ? "圖元與文字有明顯空白分隔。" : "Observe：會保留可分離文字子區域。" } };
                    if(accepted!=null&&!SameDecision(accepted,result))return DecisionResult.Keep(index,candidate,"多個模板的文字子範圍不一致，保留候選。");
                    accepted??=result;continue;
                }
                fallback??=DecisionResult.Keep(index, candidate, "候選含有模板未解釋的前景或無法安全拆分。", template.Id);
            }
            return accepted??fallback??DecisionResult.Keep(index, candidate, "沒有可套用的圖元證據。");
        }

        // 2026-10-28 Steve Peng：舊灰階比對漏掉同亮度異色疊字，且第一個不合格變體會阻止後續合格變體。
        // 僅接受完整可信、灰階與RGB均由已確認變體解釋的證據；不合格者保留理由並繼續檢查有限變體。
        private static string MatchRejection(GraphicTemplateDefinition template,GraphicExclusionMatch match,Size viewport)
        {
            if(template.ProtectedTextArea is RectangleF text)
            {
                var protectedPixels=ProfileGeometry.ToScreen(text,match.Bounds);
                if(match.FootprintRuns.Any(run=>run.Bounds.IntersectsWith(protectedPixels)))
                    return "排除輪廓碰到使用者標示的文字，保留原候選並等待重新框選。";
            }
            if(!ApplyViewportCompatible(template,viewport))return "模板未記錄或不符合目前 viewport 比例，保留候選。";
            if(template.IsAmbiguousTextShape&&!template.HasExplicitUiScope)return "箭頭或符號可能是真文字，缺少明確 UI 範圍。";
            if(!template.ValidatedForApply)return "模板尚未通過 Apply 驗證。";
            if(match.UnknownComparisonPixels!=0)return "模板含透明或未知比較區域，僅供定位；保留候選。";
            if(match.ChangedGrayPixels!=0)return "圖元灰階細節改變，可能含疊字或動畫；保留候選。";
            if(match.ChangedColorPixels!=0)return "圖元色彩細節改變，可能含同亮度異色文字；保留候選。";
            return null;
        }
        private static bool SameDecision(DecisionResult a,DecisionResult b)=>a.Decision.Action==b.Decision.Action&&
            a.SplitDetection?.Bounds==b.SplitDetection?.Bounds&&a.Match.FootprintRuns.Select(r=>r.Bounds).OrderBy(r=>r.Y).ThenBy(r=>r.X)
                .SequenceEqual(b.Match.FootprintRuns.Select(r=>r.Bounds).OrderBy(r=>r.Y).ThenBy(r=>r.X));
        private static bool ApplyViewportCompatible(GraphicTemplateDefinition template, Size viewport) => template.SourceViewportWidth > 0 && template.SourceViewportHeight > 0 && Math.Abs((double)template.SourceViewportWidth / template.SourceViewportHeight - (double)viewport.Width / viewport.Height) <= .01;
        private static int CountUnexplainedForeground(GrayFrame frame, Rectangle candidate, GraphicExclusionMatch match)
        {
            int count = 0; foreach (var point in frame.ForegroundPoints(candidate, match.CandidateThreshold, match.ForegroundPolarity)) if (!match.FootprintRuns.Any(run => run.Bounds.Contains(point))) count++; return count;
        }
        private static DetectedText TrySplit(DetectedText source, GraphicExclusionMatch match, GrayFrame frame)
        {
            // 只接受圖元位於一側且至少有 2px 空白帶；否則維持 Keep，避免切字。
            Rectangle b = source.Bounds, g = Rectangle.Intersect(source.Bounds, match.Bounds); if (g.Width <= 0 || g.Height <= 0) return null;
            Rectangle child = Rectangle.Empty;
            // 分隔帶只作證據，仍保留於文字子框；不把低亮度彩邊跟著兩像素空白一併切掉。
            bool Background(Rectangle area)=>area.Width<=0||area.Height<=0||match.UniformBorderColor is int color&&frame.IsUniformColor(area,color);
            if (Background(Rectangle.FromLTRB(b.Left,b.Top,g.Left,b.Bottom)) && g.Right + 2 < b.Right && frame.IsBlank(new Rectangle(g.Right, b.Top, 2, b.Height), match.CandidateThreshold, match.ForegroundPolarity)) child = Rectangle.FromLTRB(g.Right, b.Top, b.Right, b.Bottom);
            else if (Background(Rectangle.FromLTRB(g.Right,b.Top,b.Right,b.Bottom)) && b.Left + 2 < g.Left && frame.IsBlank(new Rectangle(g.Left - 2, b.Top, 2, b.Height), match.CandidateThreshold, match.ForegroundPolarity)) child = Rectangle.FromLTRB(b.Left, b.Top, g.Left, b.Bottom);
            else if (Background(Rectangle.FromLTRB(b.Left,b.Top,b.Right,g.Top)) && g.Bottom + 2 < b.Bottom && frame.IsBlank(new Rectangle(b.Left, g.Bottom, b.Width, 2), match.CandidateThreshold, match.ForegroundPolarity)) child = Rectangle.FromLTRB(b.Left, g.Bottom, b.Right, b.Bottom);
            else if (Background(Rectangle.FromLTRB(b.Left,g.Bottom,b.Right,b.Bottom)) && b.Top + 2 < g.Top && frame.IsBlank(new Rectangle(b.Left, g.Top - 2, b.Width, 2), match.CandidateThreshold, match.ForegroundPolarity)) child = Rectangle.FromLTRB(b.Left, b.Top, b.Right, g.Top);
            if (child.Width < 4 || child.Height < 4 || !frame.ForegroundPoints(child, match.CandidateThreshold, match.ForegroundPolarity).Any()) return null;
            // 2026-10-27 Steve Peng：Split 不能只確認中間空白；被丟掉側每個可見筆畫都必須有精確 footprint 證據。
            foreach (var point in frame.ForegroundPoints(b, match.CandidateThreshold, match.ForegroundPolarity))
                if (!child.Contains(point) && !match.FootprintRuns.Any(run => run.Bounds.Contains(point))) return null;
            // 2026-10-28 Steve Peng：候選可有少量純背景留邊，但任何未被完整RGB輪廓解釋的淡色筆畫均不能丟掉。
            for(int y=b.Top;y<b.Bottom;y++)for(int x=b.Left;x<b.Right;x++)
                if(!child.Contains(x,y)&&!match.FootprintRuns.Any(run=>run.Bounds.Contains(x,y))&&
                    (match.UniformBorderColor is not int color||frame.ColorAt(x,y)!=color))return null;
            return new DetectedText { Bounds = child, Polygon = RectanglePolygon(child), Score = source.Score, MinimumScore = source.MinimumScore };
        }
        private static PointF[] RectanglePolygon(Rectangle bounds) => new[] { new PointF(bounds.Left, bounds.Top), new PointF(bounds.Right, bounds.Top), new PointF(bounds.Right, bounds.Bottom), new PointF(bounds.Left, bounds.Bottom) };
        private sealed class DecisionResult
        {
            public GraphicExclusionMatch Match; public DetectedText SplitDetection; public GraphicExclusionDecision Decision;
            public static DecisionResult Keep(int index, DetectedText value, string reason, string templateId = null) => new DecisionResult { Decision = new GraphicExclusionDecision { CandidateIndex = index, DetectionBounds = value.Bounds, TemplateId = templateId, Action = GraphicExclusionAction.Keep, Reason = reason } };
        }
        private static Rectangle Relative(RectangleF value, Size size) => Rectangle.FromLTRB((int)Math.Floor(value.Left * size.Width), (int)Math.Floor(value.Top * size.Height), (int)Math.Ceiling(value.Right * size.Width), (int)Math.Ceiling(value.Bottom * size.Height));
    }

    internal sealed class GrayFrame : IDisposable
    {
        private readonly byte[] gray;
        public int Width { get; }
        public int Height { get; }
        public Mat Mat { get; }
        internal Mat ColorMat { get; }
        public GrayFrame(Bitmap bitmap)
        {
            Width = bitmap.Width; Height = bitmap.Height; gray = new byte[checked(Width * Height)]; Mat = new Mat();
            try{ColorMat = TextRegionDetector.CopyBgr(bitmap);
                Cv2.CvtColor(ColorMat, Mat, ColorConversionCodes.BGR2GRAY);
                Marshal.Copy(Mat.Data, gray, 0, gray.Length);
            }catch{ColorMat?.Dispose();Mat.Dispose();throw;}
        }
        public byte At(int x, int y) => gray[y * Width + x];
        internal int ColorAt(int x,int y){var c=ColorMat.At<Vec3b>(y,x);return c.Item0|(c.Item1<<8)|(c.Item2<<16);}
        internal bool IsUniformColor(Rectangle area,int color)
        {
            if(!new Rectangle(0,0,Width,Height).Contains(area))return false;
            for(int y=area.Top;y<area.Bottom;y++)for(int x=area.Left;x<area.Right;x++)if(ColorAt(x,y)!=color)return false;
            return true;
        }
        public IEnumerable<Point> ForegroundPoints(Rectangle area)
        {
            var safe = Rectangle.Intersect(area, new Rectangle(0, 0, Width, Height));
            for (int y = safe.Top; y < safe.Bottom; y++) for (int x = safe.Left; x < safe.Right; x++) if (At(x, y) < 160) yield return new Point(x, y);
        }
        public IEnumerable<Point> ForegroundPoints(Rectangle area, int threshold, GraphicForegroundPolarity polarity)
        {
            var safe = Rectangle.Intersect(area, new Rectangle(0, 0, Width, Height));
            for (int y = safe.Top; y < safe.Bottom; y++) for (int x = safe.Left; x < safe.Right; x++) if (polarity == GraphicForegroundPolarity.Dark ? At(x, y) <= threshold : At(x, y) > threshold) yield return new Point(x, y);
        }
        public bool IsBlank(Rectangle area) => !ForegroundPoints(area).Any();
        public bool IsBlank(Rectangle area, int threshold, GraphicForegroundPolarity polarity) => !ForegroundPoints(area, threshold, polarity).Any();
        public void Dispose() {ColorMat?.Dispose();Mat.Dispose();}
    }

    internal sealed class PreparedTemplate : IDisposable
    {
        public GraphicTemplateDefinition Definition { get; private set; }
        public GrayFrame Image { get; private set; }
        public bool[] Valid { get; private set; }
        public bool[] Foreground { get; private set; }
        public int? ForegroundThreshold { get; private set; }
        public bool[] Footprint { get; private set; }
        public int? UniformBorderColor { get; private set; }
        public IReadOnlyList<PreparedTemplateScale> Scales { get; private set; } = Array.Empty<PreparedTemplateScale>();
        private PreparedTemplate() { }
        internal static PreparedTemplate TryCreate(GraphicTemplateDefinition definition)
        {
            PreparedTemplate result = null;
            try
            {
                using var stream = new MemoryStream(definition.ImagePng, false); using var bitmap = new Bitmap(stream);
                result = new PreparedTemplate { Definition = definition, Image = new GrayFrame(bitmap) };
                int pixels = checked(result.Image.Width * result.Image.Height);
                result.Valid = LoadMask(definition.ValidComparisonMaskPng, bitmap, true);
                if (definition.ForegroundMaskPng?.Length > 0) result.Foreground = LoadMask(definition.ForegroundMaskPng, bitmap, false);
                else
                {
                    result.Foreground = Binary(bitmap, definition.BinaryMode, definition.GrayThreshold, definition.ForegroundPolarity, out int threshold);
                    result.ForegroundThreshold = threshold;
                }
                result.Footprint = definition.ExclusionFootprintPng?.Length > 0 ? LoadMask(definition.ExclusionFootprintPng, bitmap, false) : result.Foreground.ToArray();
                // 2026-10-27 Steve Peng：透明與半透明像素沒有可信背景，不能由缺省遮罩變成可排除區。
                for (int y = 0; y < bitmap.Height; y++) for (int x = 0; x < bitmap.Width; x++)
                {
                    int i = y * bitmap.Width + x;
                    result.Valid[i] &= bitmap.GetPixel(x, y).A == 255;
                    result.Foreground[i] &= result.Valid[i];
                    result.Footprint[i] &= result.Valid[i];
                }
                // 2026-10-28 Steve Peng：二值前景會漏掉圖元彩色細邊；可信單色外緣才可用原RGB建立完整輪廓。
                // 明確匯入的footprint維持原義；非單色／透明外緣不推定背景，更不填滿模板矩形。
                int border=result.Image.ColorAt(0,0);bool uniform=true;
                for(int y=0;y<bitmap.Height;y++)for(int x=0;x<bitmap.Width;x++)
                    if((x==0||y==0||x==bitmap.Width-1||y==bitmap.Height-1)&&
                        (!result.Valid[y*bitmap.Width+x]||result.Image.ColorAt(x,y)!=border))uniform=false;
                if(uniform){
                    result.UniformBorderColor=border;
                    if(definition.ExclusionFootprintPng==null||definition.ExclusionFootprintPng.Length==0)
                        for(int y=0;y<bitmap.Height;y++)for(int x=0;x<bitmap.Width;x++)
                            result.Footprint[y*bitmap.Width+x]=result.Valid[y*bitmap.Width+x]&&result.Image.ColorAt(x,y)!=border;
                }
                int foregroundPixels = result.Foreground.Count(x => x), validPixels = result.Valid.Count(x => x);
                if (foregroundPixels < 4 || foregroundPixels == validPixels) { result.Dispose(); return null; }
                if (result.Valid.Length != pixels || result.Foreground.Length != pixels || result.Footprint.Length != pixels || !result.Valid.Any() || !result.Foreground.Any() || !result.Footprint.Any()) { result.Dispose(); return null; }
                result.Scales = definition.AllowedScales.Select(scale => PreparedTemplateScale.Create(result, scale)).Where(scale => scale != null).ToArray();
                if (result.Scales.Count == 0) { result.Dispose(); return null; }
                return result;
            }
            catch (Exception) { result?.Dispose(); return null; }
        }
        private static bool[] LoadMask(byte[] png, Bitmap expected, bool validDefault)
        {
            if (png == null || png.Length == 0) return Enumerable.Repeat(validDefault, checked(expected.Width * expected.Height)).ToArray();
            using var stream = new MemoryStream(png, false); using var mask = new Bitmap(stream); if (mask.Size != expected.Size) throw new InvalidDataException("遮罩尺寸不符。");
            var values = new bool[expected.Width * expected.Height];
            for (int y = 0; y < expected.Height; y++) for (int x = 0; x < expected.Width; x++) { var c = mask.GetPixel(x, y); values[y * expected.Width + x] = c.A != 0 && (c.R + c.G + c.B >= 384); }
            return values;
        }
        private static bool[] Binary(Bitmap image, GraphicBinaryMode mode, int fixedThreshold, GraphicForegroundPolarity polarity, out int threshold)
        {
            int count = checked(image.Width * image.Height); byte[] values = new byte[count]; int[] histogram = new int[256]; int n = 0;
            for (int y = 0; y < image.Height; y++) for (int x = 0; x < image.Width; x++) { var c = image.GetPixel(x, y); byte gray = (byte)((c.R * 299 + c.G * 587 + c.B * 114 + 500) / 1000); values[n++] = gray; histogram[gray]++; }
            threshold = mode == GraphicBinaryMode.Otsu ? Otsu(histogram, count) : fixedThreshold;
            var result = new bool[count]; for (int i = 0; i < count; i++) result[i] = polarity == GraphicForegroundPolarity.Dark ? values[i] <= threshold : values[i] > threshold;
            return result;
        }
        private static int Otsu(int[] h, int total)
        {
            long sum = 0; for (int i = 0; i < 256; i++) sum += i * h[i]; long background = 0, weightB = 0; double best = -1; int selected = 128;
            for (int i = 0; i < 256; i++) { weightB += h[i]; if (weightB == 0) continue; int weightF = total - (int)weightB; if (weightF == 0) break; background += (long)i * h[i]; double b = (double)background / weightB, f = (double)(sum - background) / weightF, variance = weightB * (double)weightF * (b - f) * (b - f); if (variance > best) { best = variance; selected = i; } }
            return Math.Clamp(selected, 1, 254);
        }
        public void Dispose() { foreach (var scale in Scales) scale.Dispose(); Image?.Dispose(); }
    }

    internal sealed class PreparedTemplateScale : IDisposable
    {
        public double Scale { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public Mat Image { get; private set; }
        public Mat ValidMask { get; private set; }
        public byte[] Gray { get; private set; }
        public int[] Colors { get; private set; }
        public int? UniformBorderColor { get; private set; }
        public bool[] Valid { get; private set; }
        public bool[] Foreground { get; private set; }
        public bool[] Footprint { get; private set; }
        internal static PreparedTemplateScale Create(PreparedTemplate template, double scale)
        {
            int width = Math.Max(1, (int)Math.Round(template.Image.Width * scale)), height = Math.Max(1, (int)Math.Round(template.Image.Height * scale));
            var image = new Mat(); Cv2.Resize(template.Image.Mat, image, new OpenCvSharp.Size(width, height), 0, 0, InterpolationFlags.Nearest);
            var valid = Resize(template.Valid, template.Image.Width, template.Image.Height, width, height); var mask = new Mat(height, width, MatType.CV_8UC1); Marshal.Copy(valid.Select(x => x ? (byte)255 : (byte)0).ToArray(), 0, mask.Data, valid.Length);
            var gray = new byte[width * height]; Marshal.Copy(image.Data, gray, 0, gray.Length);
            using var color=new Mat();Cv2.Resize(template.Image.ColorMat,color,new OpenCvSharp.Size(width,height),0,0,InterpolationFlags.Nearest);
            var colorBytes=new byte[width*height*3];Marshal.Copy(color.Data,colorBytes,0,colorBytes.Length);
            var colors=new int[width*height];for(int i=0;i<colors.Length;i++)colors[i]=colorBytes[i*3]|(colorBytes[i*3+1]<<8)|(colorBytes[i*3+2]<<16);
            return new PreparedTemplateScale { Scale = scale, Width = width, Height = height, Image = image, ValidMask = mask, Gray = gray,
                Colors=colors,UniformBorderColor=template.UniformBorderColor,Valid = valid, Foreground = Resize(template.Foreground, template.Image.Width, template.Image.Height, width, height), Footprint = Resize(template.Footprint, template.Image.Width, template.Image.Height, width, height) };
        }
        private static bool[] Resize(bool[] source, int sourceWidth, int sourceHeight, int width, int height)
        {
            var result = new bool[width * height]; for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) result[y * width + x] = source[Math.Min(sourceHeight - 1, y * sourceHeight / height) * sourceWidth + Math.Min(sourceWidth - 1, x * sourceWidth / width)]; return result;
        }
        public void Dispose() { ValidMask?.Dispose(); Image?.Dispose(); }
    }

    internal static class GraphicMatcher
    {
        // 功能：在局部 ROI 對齊同尺度模板；回傳原始 IoU/相關係數，不對每張結果作 min-max 正規化。
        internal static GraphicExclusionMatch Find(GrayFrame source, PreparedTemplate template, Rectangle roi, Stopwatch watch, int budgetMs, GraphicPipelineOptions options)
        {
            foreach (var scale in template.Scales)
            {
                if (scale.Width > roi.Width || scale.Height > roi.Height || !options.DiagnosticFixedWorkload && watch.ElapsedMilliseconds >= budgetMs) continue;
                using var crop = new Mat(source.Mat, new OpenCvSharp.Rect(roi.X, roi.Y, roi.Width, roi.Height)); using var scores = new Mat();
                if (template.Definition.Metric == GraphicTemplateMetric.GrayCorrelation) Cv2.MatchTemplate(crop, scale.Image, scores, TemplateMatchModes.CCorrNormed, scale.ValidMask);
                else if (template.Definition.Metric == GraphicTemplateMetric.GrayAppearanceNcc)
                {
                    Cv2.MatchTemplate(crop, scale.Image, scores, TemplateMatchModes.CCoeffNormed, scale.ValidMask);
                    // 2026-11-03 Steve Peng：常數來源的 masked NCC 可產生 NaN/Inf；先移除無效粗定位，不能遮住有效候選。
                    var values = new float[checked(scores.Rows * scores.Cols)]; Marshal.Copy(scores.Data, values, 0, values.Length);
                    bool invalid = false;
                    for (int i = 0; i < values.Length; i++) if (!float.IsFinite(values[i])) { values[i] = -2; invalid = true; }
                    if (invalid) Marshal.Copy(values, 0, scores.Data, values.Length);
                }
                else Cv2.MatchTemplate(crop, scale.Image, scores, TemplateMatchModes.CCoeffNormed);
                // native normalized correlation 僅做有限粗定位；IoU 與灰階門檻都使用原始分數。
                for (int attempt = 0; attempt < 4 && (options.DiagnosticFixedWorkload || watch.ElapsedMilliseconds < budgetMs); attempt++)
                {
                    Cv2.MinMaxLoc(scores, out _, out double rawCorrelation, out _, out var location);
                    if (!double.IsFinite(rawCorrelation)) break;
                    scores.Set(location.Y, location.X, -2f);
                    int left = roi.X + location.X, top = roi.Y + location.Y, candidateThreshold = CandidateThreshold(source, left, top, scale.Width, scale.Height, template.Definition);
                    if (template.Definition.Metric == GraphicTemplateMetric.GrayCorrelation && !HasGrayVariation(source, scale, left, top)) continue;
                    double score = template.Definition.Metric == GraphicTemplateMetric.BinaryForegroundIoU ? IoU(source, template, scale, left, top, candidateThreshold) :
                        template.Definition.Metric == GraphicTemplateMetric.GrayAppearanceNcc ? MaskedZeroMeanNcc(source, scale, left, top) : rawCorrelation;
                    // 門檻以模板的已驗證值為準；Pipeline 預設值只用於新建模板的起點，不能覆蓋個別驗收結果。
                    double threshold = template.Definition.MetricThreshold;
                    if (!double.IsFinite(score) || score < threshold) continue;
                    var runs = Runs(template, scale, left, top);
                    if (runs.Count == 0) continue;
                    int changed = 0, unknown = 0,colorChanged=0,maxDifference=0;long totalDifference=0;
                    for (int y = 0; y < scale.Height; y++) for (int x = 0; x < scale.Width; x++)
                    { int i = y * scale.Width + x; if (!scale.Valid[i]) unknown++; else {
                        int difference=Math.Abs(source.At(left+x,top+y)-scale.Gray[i]);if(difference!=0)changed++;
                        totalDifference+=difference;maxDifference=Math.Max(maxDifference,difference);
                        if(source.ColorAt(left+x,top+y)!=scale.Colors[i])colorChanged++;
                    } }
                    return new GraphicExclusionMatch { TemplateId = template.Definition.Id, Bounds = new Rectangle(left, top, scale.Width, scale.Height), Scale = scale.Scale, ChangedGrayPixels = changed,ChangedColorPixels=colorChanged,ValidComparisonPixels=scale.Width*scale.Height-unknown,
                        MeanAbsoluteGrayDifference=(double)totalDifference/Math.Max(1,scale.Width*scale.Height-unknown),MaximumGrayDifference=maxDifference,UniformBorderColor=scale.UniformBorderColor,
                        TemplateThreshold = template.ForegroundThreshold, UnknownComparisonPixels = unknown, Metric = template.Definition.Metric, Score = score, CandidateThreshold = candidateThreshold, ForegroundPolarity = template.Definition.ForegroundPolarity, ValidComparisonBounds = new Rectangle(left, top, scale.Width, scale.Height), FootprintRuns = runs };
                }
            }
            return null;
        }
        private static int CandidateThreshold(GrayFrame source, int left, int top, int width, int height, GraphicTemplateDefinition definition)
        {
            if (definition.BinaryMode == GraphicBinaryMode.Fixed) return definition.GrayThreshold;
            int[] histogram = new int[256]; int total = 0, sum = 0;
            for (int y = top; y < top + height; y++) for (int x = left; x < left + width; x++) { int value = source.At(x, y); histogram[value]++; sum += value; total++; }
            if (definition.BinaryMode == GraphicBinaryMode.Adaptive) return definition.GrayThreshold; // Validate 已拒絕；保留此分支只防止損壞快照例外。
            long all = 0; for (int i = 0; i < 256; i++) all += i * histogram[i]; long running = 0, weight = 0; double best = -1; int answer = definition.GrayThreshold;
            for (int i = 0; i < 256; i++) { weight += histogram[i]; if (weight == 0) continue; int rest = total - (int)weight; if (rest == 0) break; running += (long)i * histogram[i]; double a = (double)running / weight, b = (double)(all - running) / rest, variance = weight * (double)rest * (a - b) * (a - b); if (variance > best) { best = variance; answer = i; } }
            return Math.Clamp(answer, 1, 254);
        }
        private static bool HasGrayVariation(GrayFrame source, PreparedTemplateScale scale, int left, int top)
        {
            int count = 0; double templateSum = 0, sourceSum = 0;
            for (int y = 0; y < scale.Height; y++) for (int x = 0; x < scale.Width; x++) { int i = y * scale.Width + x; if (!scale.Valid[i]) continue; count++; templateSum += scale.Gray[i]; sourceSum += source.At(left + x, top + y); }
            if (count < 2) return false; double tm = templateSum / count, sm = sourceSum / count, tv = 0, sv = 0;
            for (int y = 0; y < scale.Height; y++) for (int x = 0; x < scale.Width; x++) { int i = y * scale.Width + x; if (!scale.Valid[i]) continue; double a = scale.Gray[i] - tm, b = source.At(left + x, top + y) - sm; tv += a * a; sv += b * b; }
            return tv > 0 && sv > 0;
        }
        // 功能：依可信比較 mask 計算原始零均值 NCC；不重新縮放分數，也不把比較 mask 當排除權限。
        // 輸入為同尺度原灰階與候選左上角；輸出 [-1,1]，零變異／無有效像素回 NaN，供呼叫者保留候選。
        // 2026-11-03 Steve Peng：新增明確 CCOEFF 路線；歷史 CCORR 原義保持。只借用本輪像素，不保存影像。
        internal static double MaskedZeroMeanNcc(GrayFrame source, PreparedTemplateScale scale, int left, int top)
        {
            if (left < 0 || top < 0 || (long)left + scale.Width > source.Width || (long)top + scale.Height > source.Height) return double.NaN;
            int count = 0; double sumTemplate = 0, sumSource = 0;
            for (int y = 0; y < scale.Height; y++) for (int x = 0; x < scale.Width; x++)
            { int i = y * scale.Width + x; if (!scale.Valid[i]) continue; count++; sumTemplate += scale.Gray[i]; sumSource += source.At(left + x, top + y); }
            if (count < 2) return double.NaN;
            double templateMean = sumTemplate / count, sourceMean = sumSource / count, product = 0, templateVariance = 0, sourceVariance = 0;
            for (int y = 0; y < scale.Height; y++) for (int x = 0; x < scale.Width; x++)
            {
                int i = y * scale.Width + x; if (!scale.Valid[i]) continue;
                double a = scale.Gray[i] - templateMean, b = source.At(left + x, top + y) - sourceMean;
                product += a * b; templateVariance += a * a; sourceVariance += b * b;
            }
            if (templateVariance <= 0 || sourceVariance <= 0) return double.NaN;
            double score = product / Math.Sqrt(templateVariance * sourceVariance);
            return double.IsFinite(score) ? Math.Clamp(score, -1, 1) : double.NaN;
        }
        // 額外候選前景必定納入 union；絕不先以模板遮罩把它抹掉。
        private static double IoU(GrayFrame source, PreparedTemplate t, PreparedTemplateScale scale, int left, int top, int threshold)
        {
            int intersection = 0, union = 0, valid = 0;
            for (int y = 0; y < scale.Height; y++) for (int x = 0; x < scale.Width; x++) { int index = y * scale.Width + x; if (!scale.Valid[index]) continue; valid++; bool a = scale.Foreground[index], b = t.Definition.ForegroundPolarity == GraphicForegroundPolarity.Dark ? source.At(left + x, top + y) <= threshold : source.At(left + x, top + y) > threshold; if (a && b) intersection++; if (a || b) union++; }
            return valid == 0 || union == 0 ? double.NaN : (double)intersection / union;
        }
        private static IReadOnlyList<GraphicFootprintRun> Runs(PreparedTemplate t, PreparedTemplateScale scale, int left, int top)
        {
            var runs = new List<GraphicFootprintRun>();
            for (int y = 0; y < scale.Height; y++) { int start = -1; for (int x = 0; x <= scale.Width; x++) { bool on = x < scale.Width && scale.Footprint[y * scale.Width + x]; if (on && start < 0) start = x; if (!on && start >= 0) { runs.Add(new GraphicFootprintRun { TemplateId = t.Definition.Id, Bounds = new Rectangle(left + start, top + y, x - start, 1) }); start = -1; } } }
            return runs;
        }
    }

    // 框線只提供診斷：長水平/垂直線不可單獨觸發排除，避免刪除「一」、負號、底線或長音符。
    internal static class BorderAnalyzer
    {
        internal static IReadOnlyList<Rectangle> FindLineSegments(GrayFrame frame, Rectangle bounds, int minimumLength = 24)
        {
            bounds = Rectangle.Intersect(bounds, new Rectangle(0, 0, frame.Width, frame.Height));
            var found = new List<Rectangle>();
            foreach (bool horizontal in new[] { true, false })
            {
                for (int line = horizontal ? bounds.Top : bounds.Left; line < (horizontal ? bounds.Bottom : bounds.Right); line++)
                {
                    int start = -1, end = horizontal ? bounds.Right : bounds.Bottom;
                    for (int p = horizontal ? bounds.Left : bounds.Top; p <= end; p++)
                    {
                        bool on = p < end && frame.At(horizontal ? p : line, horizontal ? line : p) < 96;
                        if (on && start < 0) start = p;
                        if (!on && start >= 0)
                        {
                            if (p - start >= minimumLength) found.Add(horizontal ? new Rectangle(start, line, p - start, 1) : new Rectangle(line, start, 1, p - start));
                            start = -1;
                        }
                    }
                }
            }
            return found;
        }
    }
}
