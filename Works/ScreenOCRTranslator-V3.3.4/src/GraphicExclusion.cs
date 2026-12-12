using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using OpenCvSharp;
using Size = System.Drawing.Size;
using Point = System.Drawing.Point;

namespace ScreenOCRTranslator
{
    // 2026-10-09 Steve Peng：原排除只記固定座標；現在保存使用者指定圖元的多個實際外觀。
    // 輸入為乾淨原圖及該遊戲樣本，輸出當次命中範圍；不讀字、不猜通用游標、不改原圖。
    internal static class GraphicExclusion
    {
        internal const int MaximumTemplates = 32, MaximumSamples = 8, SampleLongEdge = 64;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GraphicSample,GraphicSample> prepared = new();

        // 2026-10-10 Steve Peng：原流程固定取樣約兩秒，慢速閃動可能只收一個相位，使用者也看不到進度。
        // 功能：即時或重播時學習被選取的圖元；輸入首張原圖、暫用 ROI、後續擷取函式及取消／進度回呼。
        // 輸出只包含重複出現的圖形狀態；最多取樣五秒，取得足夠證據會提前完成，ROI 不會保存為固定位置。
        internal static async Task<List<GraphicSample>> CaptureSamplesAsync(Bitmap first, Rectangle selected,
            Func<Bitmap> capture, CancellationToken token, Action<int> progress = null)
        {
            if (!new Rectangle(Point.Empty, first.Size).Contains(selected)) throw new ArgumentException("圖元框選超出遊戲畫面。");
            if(selected.Width<5 || selected.Height<5 || selected.Width>4096 || selected.Height>4096)
                throw new ArgumentException("請只框住圖元，不要框到文字。圖元至少需要 5 × 5 像素。");
            const int maximumDurationMs = 5000, sampleIntervalMs = 200, minimumEvidenceMs = 1000, slowBlinkEvidenceMs = 3000;
            using var patch = first.Clone(selected, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var observations = new List<(GraphicSample Image,bool ContextSame,GraphicSample Feature)>();
            GraphicSample initial=null;
            try { initial=Sample(patch,first.Size); }
            catch(ArgumentException) { } // 首張可能剛好熄滅；後續仍取樣，背景不直接成為圖元。
            observations.Add((CreateSample(patch,first.Size,false),true,initial));
            var featureStates=new List<List<GraphicSample>>();
            void RecordFeature(GraphicSample sample)
            {
                var state=featureStates.FirstOrDefault(items=>Equivalent(items[0],sample));
                if(state==null)featureStates.Add(new List<GraphicSample>{sample});else state.Add(sample);
            }
            if(initial!=null)RecordFeature(initial);
            bool IsConfirmed(GraphicSample sample)=>featureStates.Any(items=>items.Count>=2&&items.Any(item=>Equivalent(item,sample)));
            bool EnoughEvidence(long elapsedMs)
            {
                int repeatedStates=featureStates.Count(items=>items.Count>=2);
                int mostRepeated=featureStates.Count==0?0:featureStates.Max(items=>items.Count);
                return elapsedMs>=minimumEvidenceMs&&repeatedStates>=2 ||
                    elapsedMs>=slowBlinkEvidenceMs&&mostRepeated>=2;
            }
            var watch=System.Diagnostics.Stopwatch.StartNew();
            int capturedFrames=1;progress?.Invoke(capturedFrames);
            // 固定短間隔檢查不同閃動相位；最多五秒，反覆出現的圖形狀態足夠時提早結束。
            while(watch.ElapsedMilliseconds<maximumDurationMs)
            {
                int delayMs=(int)Math.Min(sampleIntervalMs,maximumDurationMs-watch.ElapsedMilliseconds);
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                using var frame = await Task.Run(capture, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (frame.Size != first.Size) throw new InvalidOperationException("取樣期間遊戲尺寸已變更，樣本未保存。");
                var ring = Rectangle.Intersect(Rectangle.Inflate(selected, 4, 4), new Rectangle(Point.Empty, first.Size));
                bool contextSame = true;
                for (int x = ring.Left; x < ring.Right && contextSame; x += Math.Max(1, ring.Width / 16))
                    contextSame = first.GetPixel(x,ring.Top) == frame.GetPixel(x,ring.Top) && first.GetPixel(x,ring.Bottom-1) == frame.GetPixel(x,ring.Bottom-1);
                for (int y = ring.Top; y < ring.Bottom && contextSame; y += Math.Max(1, ring.Height / 16))
                    contextSame = first.GetPixel(ring.Left,y) == frame.GetPixel(ring.Left,y) && first.GetPixel(ring.Right-1,y) == frame.GetPixel(ring.Right-1,y);
                using var crop=frame.Clone(selected,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                GraphicSample candidate=null;
                try{candidate=Sample(crop,frame.Size);}catch(ArgumentException){ }
                bool featureSupported=candidate!=null&&(contextSame||initial?.ForegroundMask!=null&&candidate.ForegroundMask!=null&&Equivalent(initial,candidate));
                observations.Add((CreateSample(crop,frame.Size,false),contextSame,featureSupported?candidate:null));
                if(featureSupported)RecordFeature(candidate);
                capturedFrames++;progress?.Invoke(capturedFrames);
                if(EnoughEvidence(watch.ElapsedMilliseconds))break;
            }
            token.ThrowIfCancellationRequested();
            var confirmed=featureStates.Where(items=>items.Count>=2).ToArray();
            if(confirmed.Length==0)throw new ArgumentException("五秒內沒有取得重複且可確認的圖元特徵；請確認框內包含游標或圖示，再重新取樣。");
            var repeated=observations.Where(o=>o.ContextSame).GroupBy(o=>o.Image.SourceHash)
                .Where(g=>g.Count()>=2).OrderByDescending(g=>g.Count()).Select(g=>g.First().Image).ToArray();
            var paired=new Dictionary<string,GraphicSample>();
            var backgrounds=observations.Select(o=>o.Image).DistinctBy(s=>s.SourceHash)
                .Where(IsRepeatingBackground).Select(s=>s.SourceHash).ToHashSet();
            foreach(var visible in repeated.Where(s=>!backgrounds.Contains(s.SourceHash)&&
                observations.Any(o=>o.Image.SourceHash==s.SourceHash&&o.Feature!=null&&IsConfirmed(o.Feature))))
            {
                var background=repeated.FirstOrDefault(b=>SupportsBackground(visible,b));
                if(background==null)continue;
                visible.BackgroundPng=background.SourcePng;visible.BackgroundHash=background.SourceHash;
                paired.Add(visible.SourceHash,visible);
            }
            // ponytail: 最多九張局部 PNG，僅保留重複狀態；三種既有對比層次只用來挑可重現特徵。
            List<GraphicSample> best=null;int bestScore=-1;
            foreach(int threshold in new[]{48,24,80})
            {
                var candidates=new List<GraphicSample>();
                foreach(var observation in observations.Where(o=>o.Feature!=null&&IsConfirmed(o.Feature)).DistinctBy(o=>o.Image.SourceHash))
                {
                    if(backgrounds.Contains(observation.Image.SourceHash))continue;
                    if(paired.TryGetValue(observation.Image.SourceHash,out var pair))
                    {candidates.Add(pair);continue;}
                    using var stream=new MemoryStream(observation.Image.SourcePng);using var image=new Bitmap(stream);
                    try
                    {
                        var candidate=Sample(image,first.Size,threshold);
                        if(confirmed.Any(items=>items.Any(item=>Equivalent(item,candidate))))candidates.Add(candidate);
                    }
                    catch(ArgumentException) { }
                }
                int score=candidates.Sum(a=>candidates.Count(b=>Equivalent(a,b)));
                if(score>bestScore){best=candidates;bestScore=score;}
            }
            token.ThrowIfCancellationRequested();
            if(best==null||best.Count==0)best=confirmed.Select(items=>items[0]).ToList();
            return best;
        }

        internal static GraphicSample Sample(Bitmap patch, Size viewport,int foregroundThreshold=48)
        {
            if (patch.Width < 5 || patch.Height < 5 || patch.Width > 4096 || patch.Height > 4096 || patch.Width > viewport.Width || patch.Height > viewport.Height)
                throw new ArgumentException("請只框住圖元，不要框到文字。圖元至少需要 5 × 5 像素。");
            using var original = TextRegionDetector.CopyBgr(patch);
            if(foregroundThreshold<24||foregroundThreshold>80)throw new ArgumentOutOfRangeException(nameof(foregroundThreshold));
            if (TryForeground(original, foregroundThreshold,out var foreground, out var mask))
            {
                using var tight = patch.Clone(foreground, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try
                {
                    var sample = CreateSample(tight, viewport);
                    sample.ForegroundMask = mask; sample.ForegroundThreshold = foregroundThreshold; return sample;
                }
                catch(ArgumentException) { } // 單色實心圖元緊縮後沒有內部特徵，保留原框的邊界證據。
            }
            return CreateSample(patch, viewport);
        }

        private static GraphicSample CreateSample(Bitmap patch, Size viewport,bool requireFeature=true)
        {
            using var original = TextRegionDetector.CopyBgr(patch);
            double ratio = Math.Min(1, (double)SampleLongEdge / Math.Max(patch.Width, patch.Height));
            using var image = new Mat();
            Cv2.Resize(original, image, new OpenCvSharp.Size(Math.Max(1, (int)Math.Round(patch.Width * ratio)),
                Math.Max(1, (int)Math.Round(patch.Height * ratio))), interpolation: InterpolationFlags.Area);
            using var gray = new Mat(); Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.MeanStdDev(gray, out _, out var deviation);
            if (requireFeature && deviation.Val0 < 8) throw new ArgumentException("此範圍沒有足夠圖形特徵；請在圖元可見時重新取樣。");
            var bytes = new byte[image.Rows * image.Cols * 3]; Marshal.Copy(image.Data, bytes, 0, bytes.Length);
            using var png = new MemoryStream(); patch.Save(png,System.Drawing.Imaging.ImageFormat.Png);
            return new GraphicSample { Width = image.Cols, Height = image.Rows, Bgr = bytes,
                SourceWidth = patch.Width, SourceHeight = patch.Height, SourceHash = ExactHash(original),
                SourcePng = png.ToArray(),
                RelativeWidth = (float)patch.Width / viewport.Width, RelativeHeight = (float)patch.Height / viewport.Height };
        }

        internal static bool AddSamples(GameProfile profile, IEnumerable<GraphicSample> samples)
        {
            var batch = samples.ToArray(); if (batch.Length == 0) return false;
            // 再次框選同一圖元可補充狀態；尺寸及至少一份外觀相符才合併，不依位置配對。
            var target = profile.ExcludedGraphics.FirstOrDefault(g => g.Samples.Any(old => batch.Any(next=>SameSource(old,next)||Equivalent(old,next))));
            if (target == null)
            {
                if (profile.ExcludedGraphics.Count >= MaximumTemplates)
                    throw new InvalidOperationException($"每個遊戲最多可保存 {MaximumTemplates} 組圖元特徵。");
                target = new GraphicTemplate(); profile.ExcludedGraphics.Add(target);
            }
            bool changed = false;
            foreach (var sample in batch)
            {
                var old=target.Samples.FirstOrDefault(s=>SameSource(s,sample));
                if(old!=null && sample.BackgroundPng!=null && old.BackgroundHash!=sample.BackgroundHash)
                {
                    target.Samples[target.Samples.IndexOf(old)]=sample;changed=true;
                }
                else if (target.Samples.Count < MaximumSamples && old==null && !target.Samples.Any(s => s.Width == sample.Width && s.Height == sample.Height &&
                    s.RelativeWidth == sample.RelativeWidth && s.RelativeHeight == sample.RelativeHeight && SameForeground(s,sample)))
                { target.Samples.Add(sample); changed = true; }
            }
            return changed;
        }

        private static bool SameSource(GraphicSample a,GraphicSample b)=>a.SourceHash!=null && a.SourceHash==b.SourceHash &&
            a.SourceWidth==b.SourceWidth && a.SourceHeight==b.SourceHeight && a.RelativeWidth==b.RelativeWidth &&
            a.RelativeHeight==b.RelativeHeight && a.Bgr.SequenceEqual(b.Bgr);

        internal static bool Equivalent(GraphicSample a, GraphicSample b)
        {
            a=Prepare(a); b=Prepare(b);
            if(a==null||b==null)return false;
            if (Math.Abs(a.RelativeWidth / b.RelativeWidth - 1) > .08 || Math.Abs(a.RelativeHeight / b.RelativeHeight - 1) > .08) return false;
            if(a.ForegroundMask!=null && b.ForegroundMask!=null && a.SourceWidth==b.SourceWidth && a.SourceHeight==b.SourceHeight)
                return a.ForegroundMask.SequenceEqual(b.ForegroundMask) && ForegroundColorMatches(a,b);
            using var left = Image(a); using var right = Image(b); using var resized = new Mat();
            Cv2.Resize(right, resized, left.Size(), interpolation: InterpolationFlags.Area);
            return AppearanceMatches(left, resized);
        }

        internal static string Policy(GameProfile profile) => profile.ExcludedGraphics.Count == 0 ? null :
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("manual-edge-color-v5:"+JsonConvert.SerializeObject(profile.ExcludedGraphics))));

        // 2026-10-17 Steve Peng：原記錄只有搜尋總耗時；分開量測既有步驟，不改搜尋或准入條件。
        // measured 只接收本輪數值；影像仍由原有 using 持有及釋放，不保存來源畫面。
        internal sealed class SearchMetrics
        {
            public double CopyMs, PrepareMs, SourceResizeMs, SamplePrepareMs, EdgesMs;
            public double ColorMatchMs, EdgeMatchMs, VerifyMs, ScanMs, TotalMs;
            public int RecallSearches, RecallCandidates, MaximumEdgeCandidates;
        }
        private static long Stamp()=>System.Diagnostics.Stopwatch.GetTimestamp();
        private static double Elapsed(long start)=>System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        // 2026-10-17 Steve Peng：原本各樣本依序重做全圖色彩比對，26 份實測約 1.78 秒。
        // 同批只共用相同尺寸的來源圖，獨立呼叫原 MatchTemplate；候選仍在 Find 依原順序處理。
        // ponytail: 最多六份分數圖同時存活；本輪本批 using 釋放，不跨影格保存或限制搜尋位置。
        private sealed class ColorMatches : IDisposable
        {
            internal readonly Dictionary<GraphicSample,(Mat Source,Mat Stored,Mat Template,Mat Scores,double Ratio)> Items=new();
            private readonly Dictionary<OpenCvSharp.Size,Mat> sources=new(),edges=new();
            private readonly List<Mat> owned=new();
            private Mat Own(Mat mat){owned.Add(mat);return mat;}
            // 輸入本輪原圖、此批樣本及計時器；輸出 Items 的原生分數圖。只共用唯讀來源，Dispose 釋放本批暫存。
            internal ColorMatches(Mat original,IEnumerable<GraphicSample> samples,SearchMetrics metrics,Size referenceSize,Rectangle? searchBounds)
            {
                try
                {
                    foreach(var sample in samples)
                    {
                        if(sample.ForegroundMask!=null||sample.SourceHash==null||
                            sample.BackgroundPng!=null&&(Math.Round(sample.RelativeWidth*referenceSize.Width)!=sample.SourceWidth||Math.Round(sample.RelativeHeight*referenceSize.Height)!=sample.SourceHeight)||
                            Math.Round(sample.RelativeWidth*referenceSize.Width)<3||Math.Round(sample.RelativeHeight*referenceSize.Height)<3)continue;
                        double ratio=Math.Min(1,Math.Min(sample.Width/(double)(sample.RelativeWidth*referenceSize.Width),sample.Height/(double)(sample.RelativeHeight*referenceSize.Height)));
                        var size=new OpenCvSharp.Size(Math.Max(1,(int)Math.Round(original.Cols*ratio)),Math.Max(1,(int)Math.Round(original.Rows*ratio)));
                        var step=Stamp();
                        if(!sources.TryGetValue(size,out var source))
                        {
                            if(size==original.Size())source=original;
                            else {source=Own(new Mat());Cv2.Resize(original,source,size,interpolation:InterpolationFlags.Area);}
                            sources.Add(size,source);
                        }
                        metrics.SourceResizeMs+=Elapsed(step);
                        // 完整畫面先縮放再換算樣本的兩次取整維持原順序；裁圖只限制來源像素。
                        var scaledReference=new OpenCvSharp.Size(Math.Max(1,(int)Math.Round(referenceSize.Width*ratio)),Math.Max(1,(int)Math.Round(referenceSize.Height*ratio)));
                        var target=new OpenCvSharp.Size(Math.Max(3,(int)Math.Round(sample.RelativeWidth*scaledReference.Width)),Math.Max(3,(int)Math.Round(sample.RelativeHeight*scaledReference.Height)));
                        if(target.Width>source.Cols||target.Height>source.Rows)continue;
                        step=Stamp();var stored=Own(Image(sample));var template=Own(new Mat());var scores=Own(new Mat());
                        Cv2.Resize(stored,template,target,interpolation:InterpolationFlags.Area);metrics.SamplePrepareMs+=Elapsed(step);
                        Items.Add(sample,(source,stored,template,scores,ratio));
                    }
                    var inputs=Items.Values.ToArray();var matching=Stamp();
                    Parallel.For(0,inputs.Length,new ParallelOptions{MaxDegreeOfParallelism=Math.Min(6,Math.Max(1,Environment.ProcessorCount/2))},i=>
                        MatchWithin(inputs[i].Source,inputs[i].Template,inputs[i].Scores,TemplateMatchModes.SqDiffNormed,
                            searchBounds,inputs[i].Ratio));
                    metrics.ColorMatchMs+=Elapsed(matching);
                }
                catch{Dispose();throw;}
            }
            internal Mat Edges(Mat source)
            {
                if(!edges.TryGetValue(source.Size(),out var value)){value=Own(FeatureEdges(source));edges.Add(source.Size(),value);}
                return value;
            }
            public void Dispose(){foreach(var mat in owned)mat.Dispose();owned.Clear();}
        }

        // 2026-10-19 Steve Peng：原模板分數掃描完整來源；有效文字域改限制分數位置，原圖縮放、邊緣及精查不變。
        // 輸入完整已縮放來源與原圖文字域；輸出仍用完整來源座標的分數圖，保留原候選排序及抑制範圍。
        // ROI 含模板完整足跡及既有 Refine 半徑；Mat 僅於此呼叫存活，未縮放裁圖、不修改來源。
        private static void MatchWithin(Mat source,Mat template,Mat scores,TemplateMatchModes mode,Rectangle? searchBounds,double ratio,Mat mask=null)
        {
            if(!searchBounds.HasValue)
            {if(mask==null)Cv2.MatchTemplate(source,template,scores,mode);else Cv2.MatchTemplate(source,template,scores,mode,mask);return;}
            int columns=source.Cols-template.Cols+1,rows=source.Rows-template.Rows+1;
            scores.Create(rows,columns,MatType.CV_32FC1);
            scores.SetTo(mode==TemplateMatchModes.SqDiffNormed?1:0);
            var area=searchBounds.Value;
            int radius=ratio>=.999?0:(int)Math.Ceiling(1/ratio);
            // 完整模板可跨文字框邊緣；先保留所有可能接觸文字域的起點，精查後再核對原圖命中框。
            int left=Math.Clamp((int)Math.Floor(area.Left*ratio-template.Cols-radius*ratio-1),0,columns);
            int top=Math.Clamp((int)Math.Floor(area.Top*ratio-template.Rows-radius*ratio-1),0,rows);
            int right=Math.Clamp((int)Math.Ceiling((area.Right+radius)*ratio+1),0,columns);
            int bottom=Math.Clamp((int)Math.Ceiling((area.Bottom+radius)*ratio+1),0,rows);
            if(right<=left||bottom<=top)return;
            using var crop=new Mat(source,new Rect(left,top,right-left+template.Cols-1,bottom-top+template.Rows-1));
            using var local=new Mat();
            if(mask==null)Cv2.MatchTemplate(crop,template,local,mode);else Cv2.MatchTemplate(crop,template,local,mode,mask);
            using var target=new Mat(scores,new Rect(left,top,right-left,bottom-top));local.CopyTo(target);
        }

        // 功能：在完整 frame 搜尋 profile 的圖元，依原順序傳回命中框；matched 保留原背景回填資格。
        // measured 回傳本輪步驟耗時。原圖不修改；平行運算只產生分數，准入、精查與去重仍依序執行。
        // 2026-10-29 Steve Peng：來源比對可明確選擇已匹配圖元的前景 footprint；預設仍回原整框。
        internal static List<Rectangle> Find(Bitmap frame, GameProfile profile,Action<Rectangle,GraphicSample> matched=null,long? captureId=null,
            Action<SearchMetrics> measured=null,Rectangle? searchBounds=null,bool foregroundOnly=false)
        {
            long started = Stamp();
            try
            {
                var result = FindInCrop(frame, profile, frame?.Size ?? Size.Empty, matched, captureId, measured, searchBounds, foregroundOnly);
                WriteGraphicAnalysis("graphic.find", profile, frame, frame?.Size ?? Size.Empty, captureId, searchBounds, foregroundOnly,
                    started, result.Count, "completed", result.Count == 0 ? "no_matches" : null, null);
                return result;
            }
            catch (Exception ex)
            {
                WriteGraphicAnalysis("graphic.find", profile, frame, frame?.Size ?? Size.Empty, captureId, searchBounds, foregroundOnly,
                    started, null, "failed", "exception", ex.GetType().Name);
                throw;
            }
        }

        // 2026-10-18 Steve Peng：原先直接以小裁圖搜尋會把樣本按裁圖尺寸縮小，造成手動框內圖元漏配。
        // 功能：只搜尋借用的 crop；referenceSize 傳完整 viewport 尺寸，保留原比例與兩次取整。
        // 回傳框及 matched 回呼均為 crop 內座標；原圖不修改、不讀框外，Mat 仍由本輪 using 釋放。
        internal static List<Rectangle> FindInCrop(Bitmap frame, GameProfile profile,Size referenceSize,
            Action<Rectangle,GraphicSample> matched=null,long? captureId=null,Action<SearchMetrics> measured=null,Rectangle? searchBounds=null,
            bool foregroundOnly=false)
        {
            long analysisStarted = Stamp();
            bool diagnosticsEnabled = DiagnosticLog.Current?.Enabled == true;
            var found = new List<Rectangle>();var metrics=new SearchMetrics();
            var foregroundRuns=foregroundOnly?new List<Rectangle>():null;
            if (profile.ExcludedGraphics.Count == 0)
            {
                measured?.Invoke(metrics);
                WriteGraphicAnalysis("graphic.find_in_crop", profile, frame, referenceSize, captureId, searchBounds, foregroundOnly,
                    analysisStarted, 0, "no_templates", "no_excluded_graphics", null);
                return found;
            }
            if(referenceSize.Width<frame.Width||referenceSize.Height<frame.Height)
            {
                WriteGraphicAnalysis("graphic.find_in_crop", profile, frame, referenceSize, captureId, searchBounds, foregroundOnly,
                    analysisStarted, null, "failed", "reference_smaller_than_crop", nameof(ArgumentException));
                throw new ArgumentException("完整監看尺寸不得小於搜尋裁圖。",nameof(referenceSize));
            }
            if(searchBounds.HasValue&&(searchBounds.Value.Width<=0||searchBounds.Value.Height<=0||!new Rectangle(Point.Empty,frame.Size).Contains(searchBounds.Value)))
            {
                WriteGraphicAnalysis("graphic.find_in_crop", profile, frame, referenceSize, captureId, searchBounds, foregroundOnly,
                    analysisStarted, null, "failed", "search_roi_out_of_crop", nameof(ArgumentException));
                throw new ArgumentException("圖元搜尋範圍必須位於目前原圖內。",nameof(searchBounds));
            }
            try
            {
            // 2026-10-10 Steve Peng：原日誌只有命中數，無法分辨箭頭漏抓或其他位置誤抓。
            // 每次搜尋最多記八筆候選的 hash、像素框、路徑與分數；不保存圖片或文字，也不改匹配／背景還原門檻。
            var watch=System.Diagnostics.Stopwatch.StartNew();var details=diagnosticsEnabled?new List<object>(8):null;int detailCount=0;
            int samplesConsidered=0,samplesSearched=0,backgroundSizeMismatch=0,legacySamples=0,tooSmall=0;
            void Trace(GraphicSample sample,string path,double score,Rectangle bounds,bool accepted,bool exact)
            {
                if(!diagnosticsEnabled)return;
                detailCount++;if(details.Count>=8)return;
                details.Add(new{source_hash=sample.SourceHash,path,score=double.IsFinite(score)?Math.Clamp(score,0,1):0,
                    bounds=new{x=bounds.X,y=bounds.Y,width=bounds.Width,height=bounds.Height},accepted,exact_hash=exact,
                    background_eligible=accepted&&exact&&sample.BackgroundPng!=null});
            }
            var step=Stamp();using var original = TextRegionDetector.CopyBgr(frame);metrics.CopyMs+=Elapsed(step);
            // ponytail: 每遊戲最多 32 組、每組 8 個樣本；只有使用者指定的圖元才搜尋，不載入另一個模型。
            var samples=profile.ExcludedGraphics.SelectMany(g=>g.Samples).Select(s=>
                {var start=Stamp();var value=Prepare(s);metrics.PrepareMs+=Elapsed(start);return value;})
                .Where(s=>s!=null).DistinctBy(s=>(s.SourceHash,s.RelativeWidth,s.RelativeHeight)).ToArray();
            foreach(var batch in samples.Chunk(Math.Min(6,Math.Max(1,Environment.ProcessorCount/2))))
            {
            using var colors=new ColorMatches(original,batch,metrics,referenceSize,searchBounds);
            foreach (var sample in batch)
            {
                samplesConsidered++;
                step=Stamp();var effective=Prepare(sample);metrics.PrepareMs+=Elapsed(step);
                if(sample.BackgroundPng!=null && (Math.Round(sample.RelativeWidth*referenceSize.Width)!=sample.SourceWidth ||
                    Math.Round(sample.RelativeHeight*referenceSize.Height)!=sample.SourceHeight)){backgroundSizeMismatch++;continue;}
                if(effective.ForegroundMask!=null)
                { samplesSearched++;FindForeground(original,effective,found,(path,score,bounds,accepted,exact)=>Trace(effective,path,score,bounds,accepted,exact),
                    metrics,referenceSize,searchBounds,foregroundOnly?(bounds,mask)=>AddForegroundRuns(foregroundRuns,bounds,mask):null); continue; }
                if(sample.SourceHash==null){legacySamples++;continue;} // 舊不完整樣本保留可讀，但重新取樣前不能安全排除。
                if(Math.Round(sample.RelativeWidth*referenceSize.Width)<3||Math.Round(sample.RelativeHeight*referenceSize.Height)<3){tooSmall++;continue;}
                samplesSearched++;
                if(!colors.Items.TryGetValue(sample,out var color))continue;
                var source=color.Source;var stored=color.Stored;var template=color.Template;var scores=color.Scores;double ratio=color.Ratio;
                var size = template.Size();
                bool colorMatched=false;
                for(int pass=0;pass<2&&!colorMatched;pass++)
                {
                    if(pass!=0)
                    {
                        step=Stamp();var sourceEdges=colors.Edges(source);using var templateEdges=FeatureEdges(template);metrics.EdgesMs+=Elapsed(step);
                        if(Cv2.CountNonZero(templateEdges)<8)break;
                        step=Stamp();MatchWithin(sourceEdges,templateEdges,scores,TemplateMatchModes.CCorrNormed,searchBounds,ratio);metrics.EdgeMatchMs+=Elapsed(step);
                    }
                    var scan=Stamp();double verificationBefore=metrics.VerifyMs;
                    Cv2.PatchNaNs(scores,pass==0?1:0);
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        Cv2.MinMaxLoc(scores,out double minimum,out double maximum,out var low,out var high);
                        double error=pass==0?minimum:1-maximum;var point=pass==0?low:high;
                        string path=pass==0?"full-color":"full-edge";
                        if (error > .25)
                        {
                            if(attempt==0)Trace(sample,path,1-error,new Rectangle((int)Math.Round(point.X/ratio),(int)Math.Round(point.Y/ratio),
                                (int)Math.Round(sample.RelativeWidth*referenceSize.Width),(int)Math.Round(sample.RelativeHeight*referenceSize.Height)),false,false);
                            break;
                        }
                        step=Stamp();bool accepted=Refine(original, stored, sample, point, ratio, referenceSize, out var box,out bool exact);metrics.VerifyMs+=Elapsed(step);
                        accepted&=!searchBounds.HasValue||searchBounds.Value.IntersectsWith(box);
                        if(attempt==0||accepted)Trace(sample,path,1-error,box,accepted,exact);
                        if (accepted)
                        {
                            if(pass==0)colorMatched=true;
                            if (!found.Any(b => Rectangle.Intersect(b, box).Width * Rectangle.Intersect(b, box).Height >= Math.Min(b.Width * b.Height, box.Width * box.Height) * .8))
                            {
                                found.Add(box);
                                if (foregroundRuns != null)
                                {
                                    // 2026-11-07 Steve Peng：舊圖元框含 CRT 底色，曾碰到文字裁圖而拒送。
                                    // 原尺寸確切命中且可證底紋才收窄保護範圍。背景回填仍沿用原框。
                                    var footprint = box;
                                    if (exact && pass == 0 && sample.BackgroundPng == null)
                                    {
                                        step = Stamp();
                                        footprint = PatternedForegroundBounds(frame, box);
                                        double elapsed = Elapsed(step);
                                        metrics.VerifyMs += elapsed;
                                        if (diagnosticsEnabled && footprint != box)
                                            DiagnosticLog.Write("region.graphic_footprint", new { capture_id = captureId,
                                                source_hash = sample.SourceHash, sample_bounds = box, footprint,
                                                reason = "confirmed_native_pattern_padding", elapsed_ms = elapsed });
                                    }
                                    foregroundRuns.Add(footprint);
                                }
                            }
                            // 近似特徵只允許排除，不能據此回填另一張影格的舊背景。
                            if(exact&&sample.BackgroundPng!=null)matched?.Invoke(box,sample);
                        }
                        var suppress = new Rect(Math.Max(0, point.X - size.Width / 2), Math.Max(0, point.Y - size.Height / 2),
                            Math.Min(size.Width, scores.Cols - Math.Max(0, point.X - size.Width / 2)), Math.Min(size.Height, scores.Rows - Math.Max(0, point.Y - size.Height / 2)));
                        using var used = new Mat(scores, suppress); used.SetTo(pass==0?1:0);
                    }
                    metrics.ScanMs+=Math.Max(0,Elapsed(scan)-(metrics.VerifyMs-verificationBefore));
                }
            }
            }
            metrics.TotalMs=watch.Elapsed.TotalMilliseconds;measured?.Invoke(metrics);
            if(diagnosticsEnabled) DiagnosticLog.Write("region.graphic_search",new{game_id=profile.Id,capture_id=captureId,frame_width=frame.Width,frame_height=frame.Height,
                templates=profile.ExcludedGraphics.Count,samples=profile.ExcludedGraphics.Sum(g=>g.Samples.Count),
                samples_considered=samplesConsidered,samples_searched=samplesSearched,
                skipped_background_size_mismatch=backgroundSizeMismatch,skipped_legacy_without_hash=legacySamples,skipped_too_small=tooSmall,
                template_error_limit=.25,detail_candidate_count=detailCount,matches=found.Count,
                elapsed_ms=watch.Elapsed.TotalMilliseconds,steps=metrics,details,detail_count=detailCount,details_truncated=detailCount>details.Count});
            var output=foregroundOnly?foregroundRuns.Distinct().ToList():found;
            WriteGraphicAnalysis("graphic.find_in_crop", profile, frame, referenceSize, captureId, searchBounds, foregroundOnly,
                analysisStarted, output.Count, "completed", output.Count==0?"no_matches":null, null);
            return output;
            }
            catch(Exception ex)
            {
                WriteGraphicAnalysis("graphic.find_in_crop", profile, frame, referenceSize, captureId, searchBounds, foregroundOnly,
                    analysisStarted, null, "failed", "exception", ex.GetType().Name);
                throw;
            }
        }

        // 2026-10-31 Steve Peng：圖元搜尋只寫可量測摘要；不保存影像、逐像素或逐位置候選資料。
        private static void WriteGraphicAnalysis(string action,GameProfile profile,Bitmap frame,Size referenceSize,long? captureId,
            Rectangle? searchBounds,bool foregroundOnly,long started,int? matches,string outcome,string reason,string exceptionType)
        {
            if(DiagnosticLog.Current?.Enabled!=true)return;
            var roi=searchBounds??new Rectangle(Point.Empty,frame?.Size??Size.Empty);
            DiagnosticLog.Write("analysis.node",new { action, game_id=profile?.Id, capture_id=captureId,
                frame_width=frame?.Width,frame_height=frame?.Height,reference_width=referenceSize.Width,reference_height=referenceSize.Height,
                roi_x=roi.X,roi_y=roi.Y,roi_width=roi.Width,roi_height=roi.Height,foreground_only=foregroundOnly,
                template_count=profile?.ExcludedGraphics?.Count,sample_count=profile?.ExcludedGraphics?.Sum(g=>g.Samples.Count),
                parameters=new {template_error_limit=.25,foreground_thresholds=profile?.ExcludedGraphics?
                    .SelectMany(g=>g.Samples).Select(s=>s.ForegroundThreshold).Distinct().ToArray()},
                elapsed_ms=Elapsed(started),matches,outcome,reason,exception_type=exceptionType });
        }

        // 2026-10-09 Steve Peng：只從當次完整原尺度命中還原已保存的熄滅背景，不沿用舊位置或猜底色。
        // target 為呼叫端持有的副本；sourceBounds 與 matches 使用同一原圖座標。輸出為實際還原數量。
        internal static int Normalize(Bitmap target,Rectangle sourceBounds,IReadOnlyList<(Rectangle Bounds,GraphicSample Sample)> matches)
        {
            if(target.Size!=sourceBounds.Size)throw new ArgumentException("圖元背景還原範圍與圖片尺寸不符。");
            int restored=0;
            if(matches==null)return restored;
            using var graphics=Graphics.FromImage(target);
            foreach(var match in matches)
            {
                var sample=Prepare(match.Sample);
                if(sample?.BackgroundPng==null || match.Bounds.Width!=sample.SourceWidth || match.Bounds.Height!=sample.SourceHeight ||
                    !match.Bounds.IntersectsWith(sourceBounds))continue;
                using var decoded=Cv2.ImDecode(sample.BackgroundPng,ImreadModes.Color);
                if(decoded.Cols!=sample.SourceWidth || decoded.Rows!=sample.SourceHeight || ExactHash(decoded)!=sample.BackgroundHash)continue;
                using var stream=new MemoryStream(sample.BackgroundPng);using var background=new Bitmap(stream);
                graphics.DrawImageUnscaled(background,match.Bounds.X-sourceBounds.X,match.Bounds.Y-sourceBounds.Y);restored++;
            }
            return restored;
        }

        // 背景須在完整原框重複，且圖元亮滅不改動四邊；未知文字或場景切換不提供配對證據。
        private static bool SupportsBackground(GraphicSample visible,GraphicSample background)
        {
            int w=visible.SourceWidth,h=visible.SourceHeight;
            if(visible.SourceHash==background.SourceHash || w!=background.SourceWidth || h!=background.SourceHeight ||
                (long)w*h>65536 || !IsRepeatingBackground(background))return false;
            using var on=Cv2.ImDecode(visible.SourcePng,ImreadModes.Color);using var off=Cv2.ImDecode(background.SourcePng,ImreadModes.Color);
            var a=new byte[w*h*3];var b=new byte[a.Length];Marshal.Copy(on.Data,a,0,a.Length);Marshal.Copy(off.Data,b,0,b.Length);
            int count=0;
            for(int y=0;y<h;y++)for(int x=0;x<w;x++)
            {
                int index=(y*w+x)*3;
                if(a[index]==b[index]&&a[index+1]==b[index+1]&&a[index+2]==b[index+2])continue;
                if(x==0||y==0||x==w-1||y==h-1)return false;
                count++;
            }
            // 2026-10-09 Steve Peng：原單一連通區限制拒絕雙箭頭；允許同框內多個部分共同閃動。
            // 背景及四邊證據仍須成立；只有完整原圖命中才能回填此背景，近似圖元命中只供排除。
            return count>=12 && count<w*h*.75;
        }

        private static bool IsRepeatingBackground(GraphicSample sample)
        {
            int w=sample.SourceWidth,h=sample.SourceHeight;
            if((long)w*h>65536)return false;
            using var image=Cv2.ImDecode(sample.SourcePng,ImreadModes.Color);
            var b=new byte[w*h*3];Marshal.Copy(image.Data,b,0,b.Length);
            bool Same(int first,int second)=>b[first*3]==b[second*3] && b[first*3+1]==b[second*3+1] && b[first*3+2]==b[second*3+2];
            // ponytail: 只接受最多 16 像素且至少重複三次的背景週期；複雜背景不提供回填內容。
            bool Repeats(bool horizontal)
            {
                int length=horizontal?w:h;
                for(int period=1;period<=Math.Min(16,length/3);period++)
                {
                    bool same=true;
                    for(int y=0;y<h&&same;y++)for(int x=0;x<w&&same;x++)
                        same=Same(y*w+x,(horizontal?y:y%period)*w+(horizontal?x%period:x));
                    if(same)return true;
                }
                return false;
            }
            return Repeats(true)&&Repeats(false);
        }

        private static Rectangle PatternedForegroundBounds(Bitmap frame, Rectangle bounds)
        {
            if (bounds.Width < 5 || bounds.Height < 5 || (long)bounds.Width * bounds.Height > 65536)
                return bounds;
            using var patch = frame.Clone(bounds, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var local = new Rectangle(Point.Empty, patch.Size);
            // 兩像素寬的外沿會涵蓋奇偶尺寸裁圖的四個相位。
            var palette = new TextPanelMap(patch).BackgroundPattern(local, new[] { Rectangle.Inflate(local, -2, -2) });
            if (palette == null) return bounds;
            var colors = palette.Select(color => new[] { color.B, color.G, color.R }).ToArray();
            using var original = TextRegionDetector.CopyBgr(patch);
            if (!TryForeground(original, 48, out var tight, out _, colors)) return bounds;
            tight.Offset(bounds.Location);
            return tight;
        }

        // 2026-10-09 Steve Peng：只在原圖可證實平底背景時緊縮圖元；洞與所有新筆畫仍參與最後核對。
            // 三邊須有背景支持；照片、滿框線條及複雜底色保留完整樣本作特徵比較，不猜前景。
        private static bool TryForeground(Mat source,int threshold,out Rectangle bounds,out byte[] mask,byte[][] pattern=null)
        {
            bounds=Rectangle.Empty;mask=null;
            if((long)source.Rows*source.Cols>65536)return false;
            var bytes=new byte[source.Rows*source.Cols*3];Marshal.Copy(source.Data,bytes,0,bytes.Length);
            var background=pattern==null?Background(bytes,null):null;int w=source.Cols,h=source.Rows;
            int Difference(int x,int y)=>Distance(bytes,(y*w+x)*3,pattern==null?background:pattern[(x&1)|((y&1)<<1)]);
            bool Near(int x,int y)=>Difference(x,y)<=24;
            int sides=0;
            if(Enumerable.Range(0,w).Count(x=>Near(x,0))>=w*.6)sides++;
            if(Enumerable.Range(0,w).Count(x=>Near(x,h-1))>=w*.6)sides++;
            if(Enumerable.Range(0,h).Count(y=>Near(0,y))>=h*.6)sides++;
            if(Enumerable.Range(0,h).Count(y=>Near(w-1,y))>=h*.6)sides++;
            if(sides<3)return false;
            var full=pattern==null?Binary(bytes,background,threshold):new byte[w*h];
            if(pattern!=null)
                for(int y=0;y<h;y++)for(int x=0;x<w;x++)
                    if(Difference(x,y)>threshold)full[y*w+x]=1;
            int count=full.Count(b=>b!=0);
            if(count<12||count>=w*h*.75)return false;
            int left=w,top=h,right=0,bottom=0;
            for(int y=0;y<h;y++)for(int x=0;x<w;x++)if(full[y*w+x]!=0)
            {left=Math.Min(left,x);top=Math.Min(top,y);right=Math.Max(right,x+1);bottom=Math.Max(bottom,y+1);}
            bounds=Rectangle.FromLTRB(left,top,right,bottom);
            if(bounds.Width<5||bounds.Height<5||bounds.Width==w&&bounds.Height==h)return false;
            mask=new byte[bounds.Width*bounds.Height];
            for(int y=0;y<bounds.Height;y++)Array.Copy(full,(top+y)*w+left,mask,y*bounds.Width,bounds.Width);
            return true;
        }

        private static GraphicSample Prepare(GraphicSample sample)=>prepared.GetValue(sample,s=>
        {
            if(s.SourcePng==null)return s;
            using var image=Cv2.ImDecode(s.SourcePng,ImreadModes.Color);
            if(image.Cols!=s.SourceWidth||image.Rows!=s.SourceHeight||ExactHash(image)!=s.SourceHash)return null;
            if(s.BackgroundPng!=null)
            {
                using var background=Cv2.ImDecode(s.BackgroundPng,ImreadModes.Color);
                return background.Cols==s.SourceWidth && background.Rows==s.SourceHeight && ExactHash(background)==s.BackgroundHash ? s : null;
            }
            if(s.ForegroundMask!=null)return s;
            using var stream=new MemoryStream(s.SourcePng);using var patch=new Bitmap(stream);
            return Sample(patch,new Size((int)Math.Round(s.SourceWidth/s.RelativeWidth),(int)Math.Round(s.SourceHeight/s.RelativeHeight)));
        });

        private static byte[] Background(byte[] bgr,byte[] mask)
        {
            var bins=new int[4096];
            for(int i=0;i<bgr.Length;i+=3)if(mask==null||mask[i/3]==0)
                bins[(bgr[i]/16)*256+(bgr[i+1]/16)*16+bgr[i+2]/16]++;
            int selected=Array.IndexOf(bins,bins.Max());var sum=new long[3];int count=0;
            for(int i=0;i<bgr.Length;i+=3)if((mask==null||mask[i/3]==0)&&
                (bgr[i]/16)*256+(bgr[i+1]/16)*16+bgr[i+2]/16==selected)
            {for(int c=0;c<3;c++)sum[c]+=bgr[i+c];count++;}
            return sum.Select(n=>(byte)(count==0?0:n/count)).ToArray();
        }

        private static int Distance(byte[] bytes,int index,byte[] color)=>Math.Max(Math.Abs(bytes[index]-color[0]),
            Math.Max(Math.Abs(bytes[index+1]-color[1]),Math.Abs(bytes[index+2]-color[2])));
        private static byte[] Binary(byte[] bgr,byte[] background,int threshold)
        {var mask=new byte[bgr.Length/3];for(int i=0;i<mask.Length;i++)if(Distance(bgr,i*3,background)>threshold)mask[i]=1;return mask;}

        private static bool ForegroundColorMatches(GraphicSample a,GraphicSample b)
        {
            using var ia=Cv2.ImDecode(a.SourcePng,ImreadModes.Color);using var ib=Cv2.ImDecode(b.SourcePng,ImreadModes.Color);
            using var mask=new Mat(a.SourceHeight,a.SourceWidth,MatType.CV_8UC1);
            Marshal.Copy(a.ForegroundMask,0,mask.Data,a.ForegroundMask.Length);
            var left=Cv2.Mean(ia,mask);var right=Cv2.Mean(ib,mask);
            return Math.Abs(left.Val0-right.Val0)<=32&&Math.Abs(left.Val1-right.Val1)<=32&&Math.Abs(left.Val2-right.Val2)<=32;
        }

        private static bool SameForeground(GraphicSample a,GraphicSample b)
        {
            if(a.ForegroundMask==null||b.ForegroundMask==null||a.SourceWidth!=b.SourceWidth||a.SourceHeight!=b.SourceHeight||
                !a.ForegroundMask.SequenceEqual(b.ForegroundMask))return false;
            using var left=Cv2.ImDecode(a.SourcePng,ImreadModes.Color);using var right=Cv2.ImDecode(b.SourcePng,ImreadModes.Color);
            using var mask=new Mat(a.SourceHeight,a.SourceWidth,MatType.CV_8UC1);
            Marshal.Copy(a.ForegroundMask,0,mask.Data,a.ForegroundMask.Length);
            return Cv2.Norm(left,right,NormTypes.L2SQR,mask)==0;
        }

        // 候選先用色彩；失敗才找邊緣。手選圖元沿用雙向特徵比例，不另以新增連續筆畫否決。
        private static void FindForeground(Mat source,GraphicSample sample,List<Rectangle> found,
            Action<string,double,Rectangle,bool,bool> trace,SearchMetrics metrics,Size referenceSize,Rectangle? searchBounds,
            Action<Rectangle,Mat> foregroundMatched=null)
        {
            int w=(int)Math.Round(sample.RelativeWidth*referenceSize.Width),h=(int)Math.Round(sample.RelativeHeight*referenceSize.Height);
            if(w<5||h<5||w>source.Cols||h>source.Rows)return;
            var step=Stamp();using var stored=Cv2.ImDecode(sample.SourcePng,ImreadModes.Color);using var template=new Mat();using var scores=new Mat();
            Cv2.Resize(stored,template,new OpenCvSharp.Size(w,h),interpolation:InterpolationFlags.Nearest);
            using var nativeMask=new Mat(sample.SourceHeight,sample.SourceWidth,MatType.CV_8UC1);
            Marshal.Copy(sample.ForegroundMask,0,nativeMask.Data,sample.ForegroundMask.Length);
            using var scaledMask=new Mat();Cv2.Resize(nativeMask,scaledMask,new OpenCvSharp.Size(w,h),interpolation:InterpolationFlags.Nearest);metrics.SamplePrepareMs+=Elapsed(step);
            bool colorMatched=false,edgeMatched=false;int edgeCandidates=0;
            for(int pass=0;pass<3&&!colorMatched;pass++)
            {
                // 2026-10-25 Steve Peng：變色圖元的原邊緣粗分可能不足；只在兩舊通道未命中時補找已學前景輪廓。
                // 原 .75 候選門檻、AppearanceMatches 雙向比例及 exact 背景資格不變；與邊緣通道共用八次精查上限。
                if(pass==2&&(edgeMatched||edgeCandidates>=8||sample.ForegroundThreshold is <24 or >80))break;
                if(pass==0){step=Stamp();MatchWithin(source,template,scores,TemplateMatchModes.SqDiffNormed,searchBounds,1,scaledMask);metrics.ColorMatchMs+=Elapsed(step);}
                else if(pass==1)
                {
                    step=Stamp();using var sourceEdges=FeatureEdges(source);using var templateEdges=FeatureEdges(template);metrics.EdgesMs+=Elapsed(step);
                    if(Cv2.CountNonZero(templateEdges)<8)break;
                    step=Stamp();MatchWithin(sourceEdges,templateEdges,scores,TemplateMatchModes.CCorrNormed,searchBounds,1);metrics.EdgeMatchMs+=Elapsed(step);
                }
                else
                {
                    step=Stamp();using var backgroundMask=new Mat();using var foreground=new Mat();
                    Cv2.InRange(nativeMask,Scalar.All(0),Scalar.All(0),backgroundMask);
                    if(Cv2.CountNonZero(backgroundMask)==0)break;
                    var bg=Cv2.Mean(stored,backgroundMask);int threshold=sample.ForegroundThreshold;
                    Cv2.InRange(source,new Scalar(Math.Max(0,bg.Val0-threshold),Math.Max(0,bg.Val1-threshold),Math.Max(0,bg.Val2-threshold)),
                        new Scalar(Math.Min(255,bg.Val0+threshold),Math.Min(255,bg.Val1+threshold),Math.Min(255,bg.Val2+threshold)),foreground);
                    Cv2.BitwiseNot(foreground,foreground);foreground.ConvertTo(foreground,MatType.CV_8UC1,1.0/255);metrics.PrepareMs+=Elapsed(step);metrics.RecallSearches++;
                    // 前景與背景都比對，避免只算交集而把相似正文或框角當圖元；沿原 .25 差異門檻。
                    step=Stamp();MatchWithin(foreground,scaledMask,scores,TemplateMatchModes.SqDiffNormed,searchBounds,1);metrics.EdgeMatchMs+=Elapsed(step);
                }
                var scan=Stamp();double verificationBefore=metrics.VerifyMs;
                bool difference=pass!=1;
                Cv2.PatchNaNs(scores,difference?1:0);
                for(int i=0;i<8&&(pass==0||edgeCandidates<8);i++)
                {
                    Cv2.MinMaxLoc(scores,out double minimum,out double maximum,out var low,out var high);
                    double error=difference?minimum:1-maximum;var point=difference?low:high;
                    string path=pass==0?"foreground-color":pass==1?"foreground-edge":"foreground-mask";
                    var box=new Rectangle(point.X,point.Y,w,h);
                    if(error>.25){if(i==0)trace(path,1-error,box,false,false);break;}
                    if(pass>0){edgeCandidates++;metrics.MaximumEdgeCandidates=Math.Max(metrics.MaximumEdgeCandidates,edgeCandidates);}
                    if(pass==2)metrics.RecallCandidates++;
                    using var crop=new Mat(source,new Rect(point.X,point.Y,w,h));
                    step=Stamp();bool exact=w==sample.SourceWidth&&h==sample.SourceHeight&&ExactHash(crop)==sample.SourceHash;
                    bool accepted=exact||AppearanceMatches(template,crop);metrics.VerifyMs+=Elapsed(step);
                    accepted&=!searchBounds.HasValue||searchBounds.Value.IntersectsWith(box);
                    if(i==0||accepted)trace(path,1-error,box,accepted,exact);
                    if(accepted)
                    {
                        if(pass==0)colorMatched=true;
                        else edgeMatched=true;
                        if(!found.Any(b=>b.Contains(box)||box.Contains(b)))
                        {found.Add(box);foregroundMatched?.Invoke(box,scaledMask);}
                    }
                    int x=Math.Max(0,point.X-w/2),y=Math.Max(0,point.Y-h/2);
                    using var used=new Mat(scores,new Rect(x,y,Math.Min(w,scores.Cols-x),Math.Min(h,scores.Rows-y)));used.SetTo(difference?1:0);
                }
                metrics.ScanMs+=Math.Max(0,Elapsed(scan)-(metrics.VerifyMs-verificationBefore));
            }
        }

        // 2026-10-29 Steve Peng：原整框包含背景空隙，來源比對可能忽略空隙中新出現的文字。
        // 功能：把已接受匹配共用的 Nearest 遮罩轉為原圖座標的逐列前景；不重做搜尋或放大孔。
        // Mat 只在本次回呼借用；只保存管理記憶體 Rectangle，不保存原圖、遮罩或原生資源。
        private static void AddForegroundRuns(List<Rectangle> result,Rectangle bounds,Mat mask)
        {
            var row=new byte[mask.Cols];
            int rows=mask.Rows;
            for(int y=0;y<rows;y++)
            {
                Marshal.Copy(mask.Ptr(y),row,0,row.Length);int start=-1;
                for(int x=0;x<=row.Length;x++)
                    if(x<row.Length&&row[x]!=0){if(start<0)start=x;}
                    else if(start>=0){result.Add(new Rectangle(bounds.Left+start,bounds.Top+y,x-start,1));start=-1;}
            }
        }

        private static bool Refine(Mat original, Mat stored, GraphicSample sample, OpenCvSharp.Point point, double ratio, Size referenceSize, out Rectangle box,out bool exact)
        {
            box = Rectangle.Empty;exact=false;
            int width = (int)Math.Round(sample.RelativeWidth * referenceSize.Width), height = (int)Math.Round(sample.RelativeHeight * referenceSize.Height);
            if (width < 3 || height < 3 || width > original.Cols || height > original.Rows) return false;
            int left = (int)Math.Round(point.X/ratio), top = (int)Math.Round(point.Y/ratio);
            // 一個縮圖像素可能對應超過六個原圖像素；搜尋半徑須涵蓋該座標量化誤差。
            int radius = ratio >= .999 ? 0 : (int)Math.Ceiling(1/ratio);
            double best = double.MaxValue;
            int rows=original.Rows,cols=original.Cols;
            using var resized = new Mat();
            // 縮圖只能找候選，最後回原圖裁切再取樣；修正全圖縮放與局部縮放的取樣相位差。
            for (int y = Math.Max(0,top-radius); y <= Math.Min(rows-height,top+radius); y++)
                for (int x = Math.Max(0,left-radius); x <= Math.Min(cols-width,left+radius); x++)
                {
                    using var crop = new Mat(original,new Rect(x,y,width,height));
                    Cv2.Resize(crop,resized,stored.Size(),interpolation:InterpolationFlags.Area);
                    double difference = Cv2.Norm(stored,resized,NormTypes.L2SQR);
                    if (difference < best) { best = difference; box = new Rectangle(x,y,width,height); }
                }
            if (box.IsEmpty) return false;
            using var selected = new Mat(original,new Rect(box.X,box.Y,box.Width,box.Height));
            // 原圖 hash 保留快速命中與舊背景回填證據；手選圖元的最終准入另核對局部邊緣。
            if (sample.SourceHash != null && width == sample.SourceWidth && height == sample.SourceHeight)
            {exact=ExactHash(selected)==sample.SourceHash;if(exact)return true;}
            if (sample.SourcePng != null)
            {
                using var native = Cv2.ImDecode(sample.SourcePng,ImreadModes.Color);
                if(native.Cols!=sample.SourceWidth||native.Rows!=sample.SourceHeight||ExactHash(native)!=sample.SourceHash)return false;
                foreach(var interpolation in new[]{InterpolationFlags.Nearest,InterpolationFlags.Linear,InterpolationFlags.Area})
                {
                    Cv2.Resize(native,resized,selected.Size(),interpolation:interpolation);
                    if(Cv2.Norm(selected,resized,NormTypes.L2SQR)==0||AppearanceMatches(resized,selected))return true;
                }
                return false;
            }
            return false; // 無完整來源證據的縮放候選保守不排除，可重新即時取樣。
        }

        private static string ExactHash(Mat image)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var row = new byte[image.Cols * 3];
            int rows=image.Rows;
            for (int y = 0; y < rows; y++)
            { Marshal.Copy(image.Ptr(y), row, 0, row.Length); hash.AppendData(row); }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static Mat Image(GraphicSample sample)
        {
            var image = new Mat(sample.Height, sample.Width, MatType.CV_8UC3);
            Marshal.Copy(sample.Bgr, 0, image.Data, sample.Bgr.Length); return image;
        }

        private static Mat FeatureEdges(Mat image)
        {
            using var gray=new Mat();Cv2.CvtColor(image,gray,ColorConversionCodes.BGR2GRAY);
            var edges=new Mat();
            try{Cv2.Canny(gray,edges,50,120);return edges;}
            catch{edges.Dispose();throw;}
        }

        // 2026-10-18 Steve Peng：原雙向比例通過後仍以連續邊緣超過 3 像素否決，會拒收實際游標像素差異。
        // 依已確認的比例准入，保留 Canny、3×3 近邊及雙向 80% 支持，移除額外連通邊緣否決。
        // 只用於手選圖元匹配，不能當文字快取相等；Mat 由本次比較持有並釋放。
        private static bool AppearanceMatches(Mat a, Mat b)
        {
            if(a.Size()!=b.Size())return false;
            // 2026-10-30 Steve Peng：CRT 共用底紋的邊緣曾讓紅游標誤配黑色正文，進而挖掉文字。
            // 先重用原圖取色及既有前景 32 階色差契約，再驗原雙向邊緣；不調粗分門檻、不改樣本或來源。
            Color Foreground(Mat image)
            {
                Cv2.ImEncode(".bmp",image,out byte[] bytes);
                using var stream=new MemoryStream(bytes);using var bitmap=new Bitmap(stream);
                return new TextPanelMap(bitmap).Colors(new Rectangle(Point.Empty,bitmap.Size)).Foreground;
            }
            var first=Foreground(a);var second=Foreground(b);
            if(first.IsEmpty||second.IsEmpty||Math.Abs(first.R-second.R)>32||Math.Abs(first.G-second.G)>32||Math.Abs(first.B-second.B)>32)return false;
            // ponytail: 比較長邊最多 256 像素；極細、低對比細節仍可能漏檢，不承諾語意辨識。
            double scale=Math.Min(1,256.0/Math.Max(a.Cols,a.Rows));
            var size=new OpenCvSharp.Size(Math.Max(1,(int)Math.Round(a.Cols*scale)),Math.Max(1,(int)Math.Round(a.Rows*scale)));
            using var left=new Mat();using var right=new Mat();Cv2.Resize(a,left,size,interpolation:InterpolationFlags.Area);Cv2.Resize(b,right,size,interpolation:InterpolationFlags.Area);
            using var ea=FeatureEdges(left);using var eb=FeatureEdges(right);
            int ca=Cv2.CountNonZero(ea),cb=Cv2.CountNonZero(eb);if(ca<8||cb<8)return false;
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(3,3));
            bool Supported(Mat expected,Mat actual,int count)
            {
                using var near=new Mat();using var unmatched=new Mat();Cv2.Dilate(expected,near,kernel);
                Cv2.BitwiseNot(near,near);Cv2.BitwiseAnd(actual,near,unmatched);
                return Cv2.CountNonZero(unmatched)<=count*.20;
            }
            return Supported(ea,eb,cb)&&Supported(eb,ea,ca);
        }
    }
}
