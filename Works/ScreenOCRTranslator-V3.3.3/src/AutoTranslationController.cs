using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static GeminiClient;
using ScreenOCRTranslator.NumericPrototype;

namespace ScreenOCRTranslator
{
    // 2026-10-03 Steve Peng：單一監看迴圈擁有狀態；每區只保存最新畫面與版本。
    // 雲端 Task 未真正結束前不啟動另一個請求，取消後的晚回覆不更新顯示。
    internal sealed class AutoTranslationController : IDisposable
    {
        // 2026-12-01 Steve Peng：外部對照沿完整來源，不借用原位置已裁減的畫區。
        internal volatile bool CaptureReaderSources;
        internal volatile bool ReaderOnlyPresentation;
        private readonly Lazy<LocalDigitReader> wrappedDamageDigits = new(BattleDamage.LoadWrappedDigits);
        private readonly MixedLiteralProjection mixedLiteral = new();
        // 2026-11-29 Steve Peng：只截去已由原畫保留的同額尾端貨幣，譯文快取保留原回覆。
        private static readonly Regex TrailingWrittenCurrency = new(
            @"(?<![零〇一二兩三四五六七八九十百千萬億])([零〇一二兩三四五六七八九])\s*([兩圓元])[\p{P}\s]*$",
            RegexOptions.CultureInvariant);

        // 2026-11-30 Steve Peng：原數值核對只約束清底，全文視窗仍可能顯示4兩被譯成五兩的回覆。
        // 只否決原文與譯文中可明確比較的數值矛盾；不改原字串，也不把無法比較當成語意正確。
        private static bool HasContradictoryNumericReply(IReadOnlyList<string> originals, IReadOnlyList<string> translations)
        {
            if (originals == null || translations == null) return false;
            string source = string.Join("\n", originals).Normalize(NormalizationForm.FormKC);
            string translated = string.Join("\n", translations).Normalize(NormalizationForm.FormKC);
            var before = Regex.Matches(source, @"[0-9]+").Select(match => match.Value).ToArray();
            var after = Regex.Matches(translated, @"[0-9]+").Select(match => match.Value).ToArray();
            // 2026-12-01 Steve Peng：數字集合相同仍可能把複合代碼內的順序交換。
            // 僅核對兩側皆明示、同字母／分隔骨架的代碼；不把一般標籤或譯文省略當成矛盾。
            if (source.IndexOfAny(new[] { '-', '_' }) >= 0 && translated.IndexOfAny(new[] { '-', '_' }) >= 0)
            {
                static IEnumerable<string> Codes(string value) => DialogueTokens.Matches(value).Select(match => match.Value)
                    .Where(token => token.Any(char.IsDigit) && token.IndexOfAny(new[] { '-', '_' }) >= 0);
                static string Skeleton(string value) => Regex.Replace(value, @"[0-9]+", "#");
                var sourceCodes = Codes(source).ToLookup(Skeleton, StringComparer.Ordinal);
                var resultCodes = Codes(translated).ToLookup(Skeleton, StringComparer.Ordinal);
                foreach (var group in sourceCodes)
                {
                    var compared = resultCodes[group.Key].ToArray();
                    if (compared.Length == group.Count() && !group.OrderBy(value => value, StringComparer.Ordinal)
                        .SequenceEqual(compared.OrderBy(value => value, StringComparer.Ordinal))) return true;
                }
            }
            if (before.Length > 0 && after.Length > 0)
                return before.Length == after.Length &&
                    !before.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(
                        after.OrderBy(value => value, StringComparer.Ordinal));
            var written = TrailingWrittenCurrency.Match(translated);
            var money = Regex.Matches(source, @"([0-9]+)([両円])");
            if (before.Length != 1 || after.Length != 0 || money.Count != 1 || !written.Success) return false;
            char numeral = written.Groups[1].Value[0];
            int value = numeral is '〇' ? 0 : numeral is '兩' ? 2 : "零一二三四五六七八九".IndexOf(numeral);
            bool sameUnit = money[0].Groups[2].Value == "両" ? written.Groups[2].Value == "兩" :
                written.Groups[2].Value is "圓" or "元";
            return !sameUnit || value < 0 || before[0] != value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string[] ValidReaderReply(IReadOnlyList<string> sources, IReadOnlyList<string> lines)
        {
            var valid = lines?.ToArray();
            if (valid == null) return null;
            if (sources?.Count == valid.Length)
            {
                for (int row = 0; row < valid.Length; row++)
                    if (HasContradictoryNumericReply(new[] { sources[row] }, new[] { valid[row] })) valid[row] = "";
            }
            else if (HasContradictoryNumericReply(sources, valid)) return null;
            return valid.Any(line => !string.IsNullOrWhiteSpace(line)) ? valid : null;
        }

        private static readonly Regex DialogueTokens = new(
            @"[A-Za-z][A-Za-z0-9_-]*|(?<value>[0-9]+)", RegexOptions.CultureInvariant);

        internal enum DisplayIntent { Legacy, StatusOnly, GeometryOnly, SetTranslation, ClearTranslation, SuspendTranslation }
        internal sealed class Update
        {
            public DisplayIntent Intent { get; init; }
            public DisplayIntent DisplayState { get; init; }
            public long Sequence { get; init; }
            public long GeometryVersion { get; init; }
            public TranslationRegion Region { get; init; }
            public Rectangle Bounds { get; init; }
            public Rectangle CaptureBounds { get; init; }
            internal Rectangle SourceViewport { get; init; }
            public Rectangle FrameBounds { get; init; }
            public IReadOnlyList<RectangleF> CursorAreas { get; init; }
            public IReadOnlyList<RectangleF> TextAreas { get; init; }
            public IReadOnlyList<RectangleF> SafeAreas { get; init; }
            public SourceTextMetrics SourceMetrics { get; init; }
            // 2026-10-11 Steve Peng：UI 排隊不能借用會被下一影格釋放的 Bitmap；只傳遞獨立、不可變的內框 PNG 快照。
            public byte[] SourcePng { get; init; }
            public long SourceCaptureId { get; init; }
            internal long VisibilityEpoch { get; init; }
            internal RetirementProbe Retirement { get; init; }
            public bool CursorOnly { get; init; }
            // 2026-11-30 Steve Peng：完整已驗證譯文與原位置繪製投影分開；不以畫權授予內容身分。
            internal IReadOnlyList<string> TranslationLines { get; init; }
            internal IReadOnlyList<string> TranslationSourceLines { get; init; }
            internal bool TranslationCurrent { get; init; }
            internal long? TranslationRevision { get; init; }
            internal long? TranslationEpoch { get; init; }
            internal long? TranslationCaptureId { get; init; }
            internal byte[] ReaderSourcePng { get; init; }
            internal IReadOnlyList<RectangleF> ReaderAreas { get; init; }
            internal long ReaderSourceCaptureId { get; init; }
            internal long ReaderSnapshotCaptureId { get; init; }
            internal int? ReaderSelectedIndex { get; init; }
            internal bool ReaderHasSelectionEvidence { get; init; }
            internal bool ReaderPendingConfirmation { get; init; }
            internal bool ReaderHistoryOnly { get; init; }
            internal string ReaderRequestId { get; init; }
            internal DateTimeOffset ReaderCapturedAt { get; init; }
            internal DateTimeOffset ReaderReceivedAt { get; init; }
            public IReadOnlyList<string> Lines { get; init; }
            public IReadOnlyList<string> SourceLines { get; init; }
            public IReadOnlyList<TranslationPanel> PanelParts { get; init; }
            public int AutomaticRowCount { get; init; }
            public string Status { get; init; }
            public long Revision { get; init; }
            public string ProviderName { get; init; }
            public string ModelName { get; init; }
            public bool HasText { get; init; }
            public bool WaitingForTranslation { get; init; }
            internal string DiagnosticOperation { get; init; }
            internal long ResultReadyTimestamp { get; init; }
            internal string ResultOrigin { get; init; }
            internal long GraphicVersion { get; init; }
            internal bool ForegroundOccluded { get; init; }
            internal string PaintLimitNotice { get; init; }
            internal Rectangle VisibleAssociatedLabel { get; init; }
            internal long PublishedTimestamp { get; init; } = Stopwatch.GetTimestamp();
        }
        private enum ContentEvidence { SameContent, DecorationOnly, ContentChanged, EvidenceUnavailable }

        private sealed class State
        {
            public long ReaderCapture = -1, ReaderRevision = -1;
            public Rectangle ReaderBounds, ReaderCrop;
            public byte[] ReaderPng;
            public bool ReaderCandidatePublished;
            public ShopPanelLayout.Layout ShopLayout;
            public Rectangle? ManualScope;
            public string InkEvidence, MappingEvidence;
            public bool RetryPaintEvidence;
            public (Rectangle RelativeBounds, bool Background)[] PaintFringes = Array.Empty<(Rectangle, bool)>();
            public SourceTextMetrics SourceMetrics;
            public SourceTextMetrics LlmMetrics;
            public IReadOnlyList<RectangleF> TranslationAreas;
            public int AutomaticRowCount;
            public DateTimeOffset AwaitingSince;
            public string LastStatus;
            // 2026-11-30 Steve Peng：已驗證回覆原先只有等原位置畫權通過才交給 UI。
            // 只保存文字及原來源版本；Bitmap、原位遮罩及快取仍由原流程管理。
            public (IReadOnlyList<string> Lines, IReadOnlyList<string> Sources,
                long Revision, long Epoch, long Capture)? AcceptedTranslation;
            public TranslationRegion Region;
            public RegionChangeDetector.Feature Feature;
            public RegionChangeDetector.Feature RawFeature;
            // 2026-10-11 Steve Peng：最新 Image 會逐幀換圖；另保留完整 RGB 基準，每區一份，改版／撤字／停止時釋放。
            public Bitmap ObservationImage;
            // 2026-10-16 Steve Peng：穩定比例保留一份起始筆畫參照，避免每輪少量新增文字無限累積而不重計。
            // Feature 為既有不可變遮罩，僅持有參照；替換基準或清除時一併釋放參照。
            public RegionChangeDetector.Feature ObservationFeature;
            public Rectangle ObservationBounds; // 實體螢幕座標；手動的擷取內座標另用 ObservationCrop。
            public Rectangle ObservationViewport, Viewport;
            public Rectangle ObservationCrop;
            public long ObservationAnchorId, LastObservedCaptureId;
            public Rectangle[] ObservationMenuTextAreas;
            public MonitoredRowEvidence.Source ObservationRows, CurrentRows;
            public (long Revision, long Epoch, Rectangle Inner, MonitoredRowEvidence.Source Original)? VerifiedRemovedMenuEdge;
            public long CurrentRowsCaptureId;
            public int ManualMenuConflictRows;
            public IReadOnlyList<Rectangle> ObservationGraphics = Array.Empty<Rectangle>();
            public IReadOnlyList<Rectangle> ObservationConfirmedGraphics = Array.Empty<Rectangle>();
            public IReadOnlyList<Rectangle> ObservationCursorProof = Array.Empty<Rectangle>();
            public RectangleF[] ObservationMenuItems;
            public IReadOnlyList<Rectangle> CursorProof = Array.Empty<Rectangle>();
            public Rectangle[] DialogueGraphicProof = Array.Empty<Rectangle>();
            public double ChangedSourceFraction;
            public Bitmap Image;
            public long ImageCaptureId;
            public byte[] SourcePng;
            public IReadOnlyList<(Rectangle Bounds, GraphicSample Sample)> Backgrounds;
            public Rectangle Bounds;
            public Rectangle FrameBounds;
            public Rectangle CaptureBounds;
            public Rectangle TextCrop;
            public RectangleF? ExpansionGuard;
            public RegionGeometryDiagnostics.Region CurrentGeometry;
            public Rectangle ShortDialoguePanel;
            public TranslationRegion ShortDialogueFrame;
            public RegionDecision Decision;
            public long GeometryCaptureId;
            public bool SelectorMenu;
            public IReadOnlyList<RectangleF> CursorAreas = Array.Empty<RectangleF>();
            public RectangleF[] MenuWireFringe = Array.Empty<RectangleF>();
            // 當幀已核對的選單附點。只保存不可變座標與 Capture ID，不保留 Bitmap。
            public RectangleF[] CurrentVerifiedTextPaint = Array.Empty<RectangleF>();
            public long VerifiedTextPaintCaptureId;
            public IReadOnlyList<string> Lines;
            public IReadOnlyList<string> SourceLines;
            public BattleDamage.Template DamageTemplate;
            public (IReadOnlyList<string> Lines, string Provider, string Model, Rectangle Bounds, Rectangle Crop,
                Rectangle Viewport, long Revision, long Epoch, string Contract, long CaptureId)? DeferredReply;
            public IReadOnlyList<TranslationPanel> PanelParts;
            public long Revision;
            public long GeometryVersion, LastCaptureId, MatchingObservationCount, VisibilityEpoch;
            public DateTimeOffset FirstMatchingCapturedAt, LastMatchingCapturedAt;
            public string ObservationHash, Contract;
            public long Submitted = -1;
            public (long Revision, long Geometry)? BlockedMenuGeometry;
            public bool Suspended;
            public bool ForegroundOccluded;
            public bool AssociatedLabelOnly;
            public (Rectangle Name, Rectangle Value, MonitoredRowEvidence.Source Rows) IndependentFields;
            public (AssociatedPaintEdge Edge, long CaptureId) AssociatedEdge;
            public DateTimeOffset? EvidencePendingSince;
            public (long Capture,Rectangle Bounds,MonitoredRowEvidence.Source Ink,bool Read) PendingDialogueAddition;
            public long EvidenceCapture = -1, GraphicVersion, EquivalentGeometryRevision = -1;
            public long SameDialogueBodyCapture = -1;
            public int EvidenceObservations, EvidenceComparableAttempts;
            public bool EvidenceDegraded;
            public ContentEvidence SourceEvidence;
            public long CacheRevision = -1, CacheGeometryVersion = -1, PreviewRevision = -1;
            public int CacheCursorCount = -1;
            public CacheItem CacheHit;
            public (Flight Work, long Revision, long Geometry, bool Matches) InflightMatch;
            public string CacheSource;
            public long ResultReadyTimestamp;
            public string ResultOrigin;
            public DateTimeOffset RetryAt;
            public int Failures;
            public byte[] PersistentChanges;
            public DateTimeOffset SmallChangeSince;
            public DateTimeOffset FirstSeen, LastSeen;
            public bool FrameStored;
            public RegionChangeDetector.Feature BlinkFeature;
            public string Operation = Guid.NewGuid().ToString("N");
            public string ObserveReason, PumpReason;
            public DateTimeOffset ObserveLoggedAt, PumpLoggedAt, CompleteSourceLoggedAt;
        }
        // 2026-10-19 Steve Peng：正式排程只建立單一來源請求；移除未建立的 members 支線，取消與圖片釋放仍由本請求持有。
        private sealed class Flight
        {
            public State State;
            public long Revision;
            public Rectangle Bounds;
            public Rectangle Viewport, CaptureBounds;
            public RegionChangeDetector.Feature Feature, RawFeature;
            public MonitoredRowEvidence.Source SourceRows;
            public SourceTextMetrics SourceMetrics;
            public bool ReplaceCache;
            public readonly CancellationTokenSource Cancellation = new();
            public CancellationTokenRegistration StopBeforeSend;
            private int sendState; // 0: waiting, 1: admitted to HTTP, 2: revoked while waiting
            private int paintRevoked;
            public bool SendStarted => Volatile.Read(ref sendState)==1;

            public void BeginSend()
            {
                int previous = Interlocked.CompareExchange(ref sendState, 1, 0);
                if (previous == 2) throw new OperationCanceledException(Cancellation.Token);
                if (previous == 0)
                    DiagnosticLog.Write("translation.send_started", new { region_id=RegionAtDispatch.Id,
                        revision=Revision, capture_id=RequestCaptureId }, Operation);
            }

            public void Revoke(string reason)
            {
                int previous = Interlocked.CompareExchange(ref sendState, 2, 0);
                if (previous == 0)
                {
                    DiagnosticLog.Write("translation.cancel_before_send", new { reason, revision=Revision }, Operation);
                    Cancellation.Cancel();
                }
                else if (previous == 1 && Interlocked.Exchange(ref paintRevoked, 1) == 0)
                    DiagnosticLog.Write("translation.paint_revoked", new { reason, revision=Revision, continue_http=true }, Operation);
            }
            public Task<GeminiResult> Task;
            public Bitmap RecordedImage;
            public string RowContract;
            public string WrappedValue;
            public Rectangle SourceCrop;
            public string SourceInk, SourceMapping;
            public string Operation;
            public TranslationRegion RequestRegion;
            public TranslationRegion RegionAtDispatch;
            public Rectangle RequestBounds;
            public Rectangle CallbackBounds;
            public int HeadingWireHeight;
            public double CropCopyMs;
            public IReadOnlyList<RectangleF> RequestAreas;
            public IReadOnlyList<RectangleF> SourceAreas;
            public MenuAtlasPart[] MenuAtlasParts;
            public readonly List<TranslationPanel> PanelParts = new();
            public readonly Dictionary<string, TranslationCache.EffectiveReply> EffectiveReplies = new(StringComparer.Ordinal);
            public string PendingProgress;
            public long ReadyTimestamp, RequestCaptureId, RequestGeometryVersion, VisibilityEpoch;
            public bool BlockedMenuGeometry;
            public bool OnlyPunctuation;
            public byte[] ReaderPng;
            public long ReaderCaptureId;
            public DateTimeOffset CapturedAt;
        }
        private IReadOnlyList<TranslationRegion> previousSceneRegions;
        // 只記錄本次監看中成功完成的完整偵測，不跨工作階段保存。
        private DateTimeOffset? lastFullDiscoveryAt;
        private Size lastManualViewportSize;
        private readonly Dictionary<string, Rectangle> locatedManualFrames = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> nextManualSearch = new(StringComparer.Ordinal);
        private IReadOnlyList<Rectangle> previousManualClaims = Array.Empty<Rectangle>();
        private IReadOnlyList<Rectangle> matchedGraphics = Array.Empty<Rectangle>();
        private IReadOnlyList<(Rectangle Bounds, GraphicSample Sample)> matchedBackgrounds = Array.Empty<(Rectangle, GraphicSample)>();
        private string graphicPolicy;
        private readonly GraphicExclusionFilter localGraphicFilter;
        private readonly GraphicPipelineOptions localGraphicOptions;
        private string localVisionDiagnostic;
        private string lastLocalVisionCrop = "尚無實際請求。";
        private string geometryDiagnostic = "第二階段幾何：尚無本輪觀察。";
        internal string LocalVisionDiagnostic => Volatile.Read(ref localVisionDiagnostic) + "\r\n" +
            Volatile.Read(ref geometryDiagnostic) + "\r\n最近請求：" + Volatile.Read(ref lastLocalVisionCrop);
        internal RegionGeometryDiagnostics.Observation LastGeometryObservation { get; private set; }
        internal double LastGeometryMs { get; private set; }
        internal GraphicExclusionEvaluation LastGraphicEvaluation { get; private set; }
        internal IReadOnlyList<TranslationRegion> LastMergedRegions { get; private set; } = Array.Empty<TranslationRegion>();
        private Rectangle observedViewport;
        internal bool SourceFrameUnchanged { get; set; }
        internal bool DetectionRefreshRequired { get; private set; }
        internal IReadOnlyList<(Rectangle Bounds, int Padding)> AutomaticDetectionAreas { get; private set; }
        internal sealed class CacheItem
        {
            public int Version = 1;
            public string Context;
            public DateTimeOffset SavedAt;
            public string RegionName;
            [JsonIgnore] public string ImagePath;
            [JsonIgnore] public string RecordPath;
            public string RegionId;
            public RegionKind? Kind;
            public IReadOnlyList<float> RowEdges;
            public IReadOnlyList<float> ColumnEdges;
            public IReadOnlyList<RectangleF> TranslationAreas;
            public SourceTextMetrics LlmMetrics;
            public RegionChangeDetector.Feature Feature;
            public IReadOnlyList<string> Lines;
            [JsonIgnore] public IReadOnlyList<string> SourceLines;
            public IReadOnlyList<TranslationPanel> PanelParts;
            public string ProviderName;
            // 2026-11-03 Steve Peng：人工修改原先覆蓋雲端結果；保留原始回覆及獨立人工修訂身分。
            public IReadOnlyList<string> OriginalLlmLines;
            public IReadOnlyList<TranslationPanel> OriginalLlmPanelParts;
            public string TranslationOrigin;
            public int HumanRevision;
            public DateTimeOffset? HumanUpdatedAt;
            public int AutomaticRowCount;
            internal bool MatchesReplyCount(TranslationRegion region, IReadOnlyList<RectangleF> areas)
                => Lines?.Count == TextRegionMap.ReplyCount(region, areas);
            public string ModelName;
            public IReadOnlyList<RectangleF> TextAreas;
            public Rectangle SourceCrop;
            public string SourceInk, SourceMapping;
            public string SourcePolicy;
            [JsonIgnore] public MonitoredRowEvidence.Source SourceRows;
            [JsonIgnore] public Size SourceViewportSize;
            [JsonIgnore] public RectangleF? BattlePanel;
            internal CacheItem CopyForSave() => (CacheItem)MemberwiseClone();
            [JsonIgnore] public IReadOnlyDictionary<string, TranslationCache.EffectiveReply> EffectiveReplies;
            public override string ToString() => SavedAt.ToString("yyyy-MM-dd HH:mm:ss") + "　" + RegionName + "　" + string.Join(" ", Lines).Replace('\n', ' ').Replace('\r', ' ');
        }
        private readonly GameProfile profile;
        private readonly List<State> states;
        private readonly Func<Bitmap, TranslationRegion, CancellationToken, Task<GeminiResult>> translate;
        private readonly Action<Update> publish;
        private readonly CancellationToken lifetime;
        private readonly Queue<CacheItem> cache;
        private readonly TranslationCache diskCache;
        private readonly string detectorModelsRoot;
        private readonly Action<TranslationRegion> cursorLearned;
        private readonly Action<TranslationRegion> previewSaved;
        private readonly Func<Bitmap, IReadOnlyList<DetectedText>> detectText;
        private TextRegionDetector manualPaintDetector;
        private (long Epoch, Rectangle Viewport, bool GraphicsRemoved)? automaticPaintScope;
        private IReadOnlyList<DetectedText> manualPaintDetections;
        private TextRegionDetector.FreshFrameResult manualFreshDetection;
        private long mainDetectionCaptureId;
        private IReadOnlyList<DetectedText> mainFreshFullFrame;
        // 2026-11-01 Steve Peng：僅隔離候選試驗使用；不新增正式設定。未過採納門即撤回本輪共用行為。
        internal bool ShareSameFrameFreshDetections {get;set;}=false;

        // 功能：主委派仍使用自己的 cache／refresh／areas；同幀證明只替代已確定需要的新推論。
        // bitmap／token 均只在同步 ObserveFrame 使用，返回就撤銷；不改主或手動畫權 consumer 的版本。
        internal List<DetectedText> DetectMainFrame(TextRegionDetector detector,Bitmap image)
        {
            try
            {
                long started=Stopwatch.GetTimestamp();
                var fresh=ShareSameFrameFreshDetections&&!lifetime.IsCancellationRequested?manualFreshDetection:null;
                if(DiagnosticLog.Current?.Enabled==true)
                {
                    long finished=Stopwatch.GetTimestamp();
                    DiagnosticLog.Write("analysis.node",new{action="detector.share_offer",capture_id=mainDetectionCaptureId,
                        started_timestamp=started,finished_timestamp=finished,stopwatch_frequency=Stopwatch.Frequency,
                        elapsed_ms=Stopwatch.GetElapsedTime(started,finished).TotalMilliseconds,
                        outcome=fresh==null?"not_offered":"offered",reason=!ShareSameFrameFreshDetections?"sharing_disabled":
                            lifetime.IsCancellationRequested?"lifetime_cancelled":fresh==null?"no_fresh_result":null,
                        parameters=new{enabled=ShareSameFrameFreshDetections,manual_fresh_available=manualFreshDetection!=null,
                            donor_capture_id=manualFreshDetection?.CaptureId,source_reference_matches=manualFreshDetection!=null&&ReferenceEquals(image,manualFreshDetection.Source),
                            source_invalidated=DetectionRefreshRequired,change_area_count=AutomaticDetectionAreas?.Count,
                            source_width=image.Width,source_height=image.Height,options_fingerprint=detector.EffectiveOptions.Fingerprint}});
                }
                var result = detector.Detect(image,DetectionRefreshRequired,AutomaticDetectionAreas,fresh,mainDetectionCaptureId,
                    normalizeBlankPadding:profile.AutoDetectRegions);
                mainFreshFullFrame = !detector.ReusedFrame && detector.EffectiveOptions == profile.Detector &&
                    detector.DetectionContentBounds == new Rectangle(Point.Empty, image.Size) ? result : null;
                return result;
            }
            finally{manualFreshDetection=null;}
        }
        private Flight flight;
        private bool captureUnavailable;
        private int next;
        private long captureSequence, updateSequence;
        private DateTimeOffset sceneLoggedAt;
        public int PendingCount => states.Count(s => CanTranslate(s) && s.Image != null && s.Submitted != s.Revision);
        public bool RequestInProgress => flight != null;
        private int presentationRefreshRequested;

        // 2026-11-30 Steve Peng：切換呈現模式不再等待文字／游標變動。
        // UI 只提出一次需求；由下一份當幀來源重新提供原圖與畫權，不取消內容或重送翻譯。
        internal void RequestPresentationRefresh() => Interlocked.Exchange(ref presentationRefreshRequested, 1);
        internal bool HasMonitorProgress => states.Any(s=>s.Feature?.HasText==true&&(s.Region.Kind!=RegionKind.Unclassified||s.Decision?.TextSourceQualified==true)&&
            CanTranslate(s)&&!s.Suspended&&
            (s.Submitted!=s.Revision&&s.Failures<2&&s.RetryAt<DateTimeOffset.MaxValue||s.DeferredReply.HasValue))
            || flight!=null;
        public Task PendingTask => flight?.Task ?? Task.CompletedTask;
        internal string ActiveDiagnosticOperation => flight?.Operation;
        internal GeminiResult ReadCompletedRequest(string key)
        {
            var active = flight;
            if (active == null || active.Cancellation.IsCancellationRequested || active.SourceInk == null || active.SourceMapping == null)
                return null;
            var proof = RegionChangeDetector.WithoutKnownCursors(active.Feature, active.RegionAtDispatch);
            return diskCache?.ReadEffective(key, proof, active.RegionAtDispatch, active.Operation);
        }
        internal Rectangle ActiveTranslationBounds => Volatile.Read(ref flight)?.Bounds ?? Rectangle.Empty;
        internal long ActiveTranslationVisibilityEpoch => Volatile.Read(ref flight)?.VisibilityEpoch ?? 0;
        internal long ActiveTranslationRevision => Volatile.Read(ref flight)?.Revision ?? 0;
        internal Rectangle ActiveRequestBounds {get{var active=Volatile.Read(ref flight);return active==null?Rectangle.Empty:active.CallbackBounds.IsEmpty?active.RequestBounds:active.CallbackBounds;}}
        internal double ActiveRequestCropCopyMs => Volatile.Read(ref flight)?.CropCopyMs??0;
        internal double FrameGraphicMs {get;private set;}
        internal double FrameClassificationMs {get;private set;}
        internal double LastGroupBuildMs {get;private set;}
        internal double FramePreparationMs {get;private set;}
        internal double FrameAccentMs {get;private set;}
        internal double FrameSourceRefineMs {get;private set;}
        internal bool BatchReadyRegions { get; set; }
        internal bool TrackHttpSendStart { get; init; }
        internal Action ActiveHttpAdmission => Volatile.Read(ref flight).BeginSend;
        private readonly Queue<Task> cacheWrites = new();
        private const int MaxPendingCacheWrites = 2;
        internal bool BypassInitialCache { get; set; }
        internal bool UseTaiwanMenuPrompt { get; init; }
        private readonly HashSet<State> initialCacheBypass = new();
        // 2026-10-13 Steve Peng：單一監看擁有者更新資格；UI 只讀取至多 K 個 ID 的不可變陣列，不跨執行緒枚舉狀態。
        private readonly HashSet<State> allowedAutomaticStates = new();
        private string[] allowedAutomaticIds = Array.Empty<string>();
        private bool CanTranslate(State state) => !state.Region.AutomaticallyDetected ||
            allowedAutomaticStates.Contains(state) &&
            state.Region.AutomaticTextScore is double score && double.IsFinite(score) &&
            (score > profile.AutoTextExcludeScore || state.Region.VerifiedPanelRole!=PanelFieldRole.None);
        internal bool IsAutomaticRegionAllowed(string id) => Volatile.Read(ref allowedAutomaticIds).Contains(id);
        private void RefreshAutomaticIds() => Volatile.Write(ref allowedAutomaticIds,
            allowedAutomaticStates.Where(CanTranslate).Select(s => s.Region.Id).ToArray());
        private string AutomaticPolicy => "region-decision-v030|score=" + profile.AutoTextExcludeScore.ToString("R", System.Globalization.CultureInfo.InvariantCulture) +
            "|merge=" + profile.TextMergeDistanceCharacters.ToString("R", System.Globalization.CultureInfo.InvariantCulture) +
            "|max=" + profile.MaxAutoTextRegions.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            (profile.AutomaticRegionPolicyVersion==0?"":"|region-policy="+profile.AutomaticRegionPolicyVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        private string AutomaticPolicyFor(State state)
        {
            var region = state.Region;
            return AutomaticPolicy +
                (region.VerifiedPanelRole==PanelFieldRole.None?"":"|current-panel-fields-v1="+region.VerifiedPanelRole) +
                (region.VerifiedPanelRole == PanelFieldRole.HorizontalOptions ? "|same-panel-wire-v1" : "") +
                (region.VerifiedPanelRole == PanelFieldRole.Heading && region.HeadingMargin != default ? "|heading-panel-wire-v1" : "") +
                (state.Decision?.WrappedValue != null ? "|wrapped-value-v1" : "") +
                (UseTaiwanMenuPrompt && region.Kind == RegionKind.Menu && profile.MenuTransport == MenuTransportMode.PerColumn
                    ? "|" + MenuTranslation.TaiwanMenuPromptVersion : "");
        }

        public AutoTranslationController(GameProfile profile,
            Func<Bitmap, TranslationRegion, CancellationToken, Task<GeminiResult>> translate,
            Action<Update> publish, CancellationToken lifetime, Queue<CacheItem> sharedCache = null, TranslationCache diskCache = null,
            Action<TranslationRegion> cursorLearned = null, Action<TranslationRegion> previewSaved = null,
            Func<Bitmap, IReadOnlyList<DetectedText>> detectText = null, GraphicTemplateStore templateStore = null,
            string detectorModelsRoot = null, TextRegionDetector initialPaintDetector = null)
        {
            this.profile = profile;
            this.translate = translate;
            this.publish = publish;
            this.lifetime = lifetime;
            cache = sharedCache ?? new Queue<CacheItem>();
            this.diskCache = diskCache;
            this.detectorModelsRoot = detectorModelsRoot;
            manualPaintDetector = initialPaintDetector;
            this.cursorLearned = cursorLearned;
            this.previewSaved = previewSaved;
            this.detectText = detectText;
            graphicPolicy = GraphicExclusion.Policy(profile);
            // 2026-10-27 Steve Peng：新版模板及參數只在起動時載入整份快照，不每幀讀檔或半途混用。
            // 空模板／Off 加原 v3 仍沿用原快取政策；有效模板或模型參數改變時隔離舊決策。
            localGraphicOptions = JsonConvert.DeserializeObject<GraphicPipelineOptions>(JsonConvert.SerializeObject(profile.GraphicProcessing));
            localGraphicOptions.DiagnosticFixedWorkload=profile.GraphicProcessing.DiagnosticFixedWorkload;
            var templates = (templateStore ?? new GraphicTemplateStore()).Load(profile.Id);
            if (!string.IsNullOrEmpty(localGraphicOptions.TemplateGroupRevision) && localGraphicOptions.TemplateGroupRevision != templates.Revision)
                templates = new GraphicTemplateSnapshot { GameId = profile.Id, Revision = templates.Revision,
                    Warnings = new[] { "模板版本與設定指定的快照不符，本輪保留候選；請重新載入完整設定。" } };
            localGraphicFilter = new GraphicExclusionFilter(templates, localGraphicOptions);
            // 2026-11-19 Steve Peng：權重身分用於偵測診斷，譯文仍按當前來源、圖元設定與版面契約確認。
            var detectorPolicy = (profile.Detector with { ImportedModelSha256 = null }).Fingerprint;
            if (detectorPolicy != DetectorOptions.Baseline().Fingerprint ||
                localGraphicOptions.Mode == GraphicExclusionMode.Apply && templates.Templates.Count > 0)
                graphicPolicy = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                    (graphicPolicy ?? "") + "|local-v3:" + detectorPolicy + ":" + templates.Revision + ":" +
                    JsonConvert.SerializeObject(localGraphicOptions))));
            localVisionDiagnostic = $"{profile.Detector.Backend}; pixel={profile.Detector.PixelThreshold}; box={profile.Detector.BoxThreshold}; unclip={profile.Detector.UnclipRatio}; long={profile.Detector.LongEdge}\r\n" +
                $"圖元 {localGraphicOptions.Mode}；模板 {templates.Templates.Count}；" + string.Join("；", templates.Warnings);
            if (templates.Warnings.Count > 0) DiagnosticLog.Write("graphic.local_degraded", new { game_id = profile.Id, warnings = templates.Warnings });
            // 2026-10-19 Steve Peng：舊手動設定可能保存上一頁的正向偵測框，新增行因而在比較前被裁掉。
            // 監看快照的手動域只沿用使用者框選；清除衍生偵測框，不改列欄、排除、穩定比例或正式設定檔。
            foreach (var region in profile.Regions.Where(r => !r.AutomaticallyDetected))
            {
                region.RegisteredPanelColorArgb ??= region.PanelColorArgb;
                region.DetectorTextAreas = null;
                region.DetectorSafeAreas = null;
            }
            states = profile.Regions.Where(r => r.Enabled)
                .Select(r => new State { Region = r, FrameStored = true }).ToList();
        }

        private GraphicExclusionEvaluation EvaluateLocalGraphics(Bitmap frame, IReadOnlyList<DetectedText> candidates)
        {
            var timer = Stopwatch.StartNew();
            var result = localGraphicFilter.Evaluate(frame, candidates, profile.Id, frame.Size, localGraphicOptions.Mode);
            FrameGraphicMs+=result.ElapsedMs;
            LastGraphicEvaluation = result;
            var brief = result.Matches.Take(4).Select(m => $"{m.TemplateId}: {m.Metric}={m.Score:R}; scale={m.Scale}; gray_changed={m.ChangedGrayPixels}; gray_threshold={m.TemplateThreshold}/{m.CandidateThreshold}; {m.ForegroundPolarity}")
                .Concat(result.Decisions.OrderBy(d => d.Action == GraphicExclusionAction.Keep).ThenBy(d => d.TemplateId == null).Take(8)
                    .Select(d => $"{d.Action} {d.DetectionBounds}: {d.Reason}"));
            Volatile.Write(ref localVisionDiagnostic, $"{profile.Detector.Backend}; pixel={profile.Detector.PixelThreshold}; box={profile.Detector.BoxThreshold}; unclip={profile.Detector.UnclipRatio}; long={profile.Detector.LongEdge}\r\n" +
                $"{localGraphicOptions.Mode}; matches={result.Matches.Count}; remaining={result.Detections.Count}; incomplete={result.Incomplete}; {timer.Elapsed.TotalMilliseconds:F1} ms\r\n" + string.Join("\r\n", brief));
            DiagnosticLog.Write("graphic.local_decision", new { game_id = profile.Id, mode = localGraphicOptions.Mode.ToString(),
                elapsed_ms = timer.Elapsed.TotalMilliseconds, result.Incomplete, result.Decisions, result.Matches });
            return result;
        }

        // 2026-10-18 Steve Peng：原先自動變動檢查涵蓋全畫面；改用仍存在的原文字框及既有可設定字元距離。
        // 輸入為本次偵測原圖，輸出文字原子框及像素擴距；null 表示停用自動，空集合表示應完整偵測。
        // 只讀取目前來源，不保存影格、不改穩定基準；字高不足時共用原合併流程的原圖量測。
        internal IReadOnlyList<(Rectangle Bounds, int Padding)> AutomaticDetectionChangeAreas(Bitmap frame)
        {
            if (!profile.AutoDetectRegions) return null;
            var local = new Rectangle(Point.Empty, frame.Size);
            var areas = new List<(Rectangle Bounds, int Padding)>();
            foreach (var state in allowedAutomaticStates.Where(s => CanTranslate(s) && s.Region.Enabled &&
                s.Image != null && s.Feature?.HasText == true))
            {
                var outer = ProfileGeometry.ToScreen(state.Region.Bounds, local);
                if (!local.Contains(outer)) return Array.Empty<(Rectangle, int)>();
                using var source = frame.Clone(outer, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                if (!RegionBorderDetector.TryLocate(source, state.Region, out _, out var inner, out _))
                    return Array.Empty<(Rectangle, int)>();
                using var text = source.Clone(inner, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                if (!RegionChangeDetector.Analyze(text, state.Region, monitored:true).HasText) return Array.Empty<(Rectangle, int)>();
                var textLocal = new Rectangle(outer.X + state.TextCrop.X, outer.Y + state.TextCrop.Y,
                    state.TextCrop.Width, state.TextCrop.Height);
                if (textLocal.Width <= 0 || textLocal.Height <= 0 || !local.Contains(textLocal)) return Array.Empty<(Rectangle, int)>();
                var heights = state.SourceMetrics?.SourceWidth == state.TextCrop.Width && state.SourceMetrics.SourceHeight == state.TextCrop.Height
                    ? state.SourceMetrics.VisibleGlyphHeights.Where(h => float.IsFinite(h) && h > 0).Order().ToArray() : Array.Empty<float>();
                foreach (var area in state.Feature.SafeAreas ?? state.Feature.TextAreas ?? Array.Empty<RectangleF>())
                {
                    var atom = ProfileGeometry.ToScreen(area, textLocal);
                    if (atom.Width <= 0 || atom.Height <= 0 || !local.Contains(atom)) continue;
                    double character = heights.Length > 0 ? heights[heights.Length / 2] : SceneRegionDetector.MeasureCharacterSize(frame, atom);
                    // 矩形右／下界不含端點；加一像素才能包含距離剛好等於設定上限的第一個新像素。
                    areas.Add((atom, (int)Math.Floor(character * profile.TextMergeDistanceCharacters) + 1));
                }
            }
            return areas;
        }

        // 2026-10-07 Steve Peng：以當次文字或備援外框確認來源，自動區塊僅在本次監看內追蹤。
        // frame 由呼叫端持有；只保留各區最新裁切，不保存自動區塊位置或累積整張影格。
        private long observationVisibilityEpoch;
        internal long ObservedVisibilityEpoch => observationVisibilityEpoch;
        internal Func<string, RowCaptureCheck> LatestRowCheck { get; set; }

        private bool CanUseLatestRows(State state) => LatestRowsPermitPaint(state.Region.Id,state.VisibilityEpoch,state.Revision,state.LastCaptureId);

        internal bool LatestForegroundBlocksPaint(string owner, long epoch, long revision, long comparedCapture) =>
            LatestRowCheck?.Invoke(owner) is { } check && check.CaptureId >= comparedCapture &&
            check.Probe.Epoch == epoch && check.Probe.Revision == revision && !check.Foreground.IsEmpty;

        internal bool LatestRowsPermitPaint(string owner,long epoch,long revision,long comparedCapture,
            Rectangle visibleAssociatedLabel = default, AssociatedPaintEdge paintEdge = null)
        {
            var check = LatestRowCheck?.Invoke(owner);
            if (check == null || check.Probe.Epoch != epoch || check.CaptureId < comparedCapture) return true;
            if (check.Probe.Revision == revision && !check.Foreground.IsEmpty) return false;
            if (paintEdge != null && check.CaptureId > comparedCapture &&
                (!ReferenceEquals(check.Probe.AssociatedEdge, paintEdge) || !check.AssociatedEdgePresent)) return false;
            // 2026-11-18 Steve Peng：原生回貼可能晚於下一次擷取。只准較新影格仍證實的同一可見名稱更新通過，
            // 不讓整列舊譯文借遮擋證據，也不把未知短字視為相同內容。
            if (!check.VisibleAssociatedLabel.IsEmpty || !visibleAssociatedLabel.IsEmpty)
                return check.Probe.Revision == revision && check.VisibleAssociatedLabel == visibleAssociatedLabel;
            return check.CaptureId == comparedCapture || check.Probe.Revision == revision &&
                check.Result.Content == MonitoredRowEvidence.Content.Same && !check.Result.Gone;
        }


        internal sealed record RetirementProbe(string Owner, long Revision, long CaptureId, long Epoch, Rectangle Viewport,
            Rectangle Source, TranslationRegion RegisteredFrame, MonitoredRowEvidence.Source Reference, double Tolerance,
            int BackgroundTolerance, bool Menu, string Contract, long Geometry, GameProfile GraphicProfile = null,
            bool ConfirmedMenuColumns = false, (Rectangle Bounds, TranslationRegion Template)[] Foregrounds = null,
            Rectangle[] AssociatedAtoms = null, int AssociatedPanelArgb = 0, AssociatedPaintEdge AssociatedEdge = null,
            IReadOnlyList<RectangleF> StatusRatioAtoms = null);

        internal sealed record RowCaptureCheck(RetirementProbe Probe, long CaptureId, MonitoredRowEvidence.Source Current,
            MonitoredRowEvidence.Result Result, string RetirementReason, Rectangle Foreground = default,
            Rectangle RestoredMenuBody = default, Rectangle VisibleAssociatedLabel = default, bool AssociatedEdgePresent = false);

        private RetirementProbe MakeRetirementProbe(State state)
        {
            bool paired = state.Region.RecoveredDetectorText.HasValue && state.Region.HasAssociatedShortText &&
                state.Region.DetectorSafeAreas?.Count == 2 && state.Lines?.Count == 2 && !state.Suspended;
            if (state.ObservationRows == null || state.VisibilityEpoch == 0 && !paired && !state.Region.AssociatedNameOnly ||
                !observedViewport.Contains(state.CaptureBounds))
                return null;
            var source = state.CaptureBounds;
            source.Offset(-observedViewport.X, -observedViewport.Y);
            var registered = state.ShopLayout?.Border ?? (!state.Region.AutomaticallyDetected && state.Region.BorderTemplate?.Length == RegionBorderDetector.TemplateLength
                ? new TranslationRegion { BorderTemplate = state.Region.BorderTemplate, TextBounds = state.Region.TextBounds } : null);
            if (registered != null && state.Region.Kind == RegionKind.Menu && state.Region.ColumnEdges.Count > 2)
            {
                registered.RowEdges = state.Region.RowEdges.ToList();
                registered.ColumnEdges = state.Region.ColumnEdges.ToList();
                registered.PanelColorArgb = state.Region.PanelColorArgb;
                registered.IgnoreAreas = state.Region.IgnoreAreas.ToList();
            }
            var graphicProfile = state.Region.Kind == RegionKind.Dialogue && profile.ExcludedGraphics.Count > 0
                ? profile : null;
            bool confirmedMenuColumns = state.Region.AutomaticallyDetected && state.Region.Kind == RegionKind.Menu &&
                profile.MenuTransport == MenuTransportMode.PerColumn && state.Region.ColumnEdges.Count > 2 &&
                state.Decision?.MenuItems is { Length: > 0 } && state.Region.UnconfirmedSourceAreas?.Count is not > 0;
            var foregrounds = registered != null && state.Region.Kind == RegionKind.Menu
                ? profile.Regions.Where(region => region.Kind == RegionKind.Dialogue &&
                    region.BorderTemplate?.Length == RegionBorderDetector.TemplateLength)
                    .Select(region => (locatedManualFrames.TryGetValue(region.Id, out var location) ? location :
                        ProfileGeometry.ToScreen(region.Bounds, new Rectangle(Point.Empty, observedViewport.Size)),
                        new TranslationRegion { BorderTemplate = region.BorderTemplate, TextBounds = region.TextBounds })).ToArray()
                : null;
            return new RetirementProbe(state.Region.Id, state.Revision, state.LastCaptureId, state.VisibilityEpoch, observedViewport,
                source, registered, state.ObservationRows, state.Region.SmallChangeFraction, state.Region.BackgroundTolerance,
                state.Region.Kind == RegionKind.Menu, state.Contract, state.GeometryVersion, graphicProfile, confirmedMenuColumns, foregrounds,
                paired ? state.Region.DetectorSafeAreas.Select(area => ProfileGeometry.ToScreen(area, state.ObservationRows.Domain)).ToArray() : null,
                state.Region.PanelColorArgb, state.AssociatedEdge.CaptureId == state.LastCaptureId ? state.AssociatedEdge.Edge : null,
                state.Region.VerifiedPanelRole == PanelFieldRole.StatusColumn ? state.Region.ConfirmedPaintAreas?.ToArray() : null);
        }

        // Only a newer, same-domain image can disqualify the visible source. A missed frame or
        // missing crop does not become evidence of retirement. Keep the result for dispatch/paint.
        internal static RowCaptureCheck CheckCapturedRows(RetirementProbe probe, WindowCaptureSource.FrameSnapshot capture,
            bool recoveringForeground = false)
        {
            if (probe.CaptureId >= capture.CaptureId || probe.Viewport.Size != capture.Viewport.Size ||
                probe.Reference == null || capture.Pixels == null) return null;
            var domain = probe.Reference.Domain;
            var current = probe.Menu && probe.Reference.Graphics.Any(box => box.Left <= domain.Left || box.Right >= domain.Right)
                ? MonitoredRowEvidence.ReadClippedMenuSelector(capture.Pixels,domain,probe.Reference.Items,
                    capture.CaptureId,probe.BackgroundTolerance) : null;
            if (current == null)
            {
                current = MonitoredRowEvidence.Read(capture.Pixels,domain,domain.Location,
                    probe.Reference.Items,null,probe.BackgroundTolerance);
                if (probe.Menu) current=MonitoredRowEvidence.WithCurrentMenuSelector(current,capture.CaptureId);
            }
            bool useRegisteredBody=probe.Reference.RegisteredBody;
            var result = useRegisteredBody
                ? MonitoredRowEvidence.CompareDialogueBodies(probe.Reference,current,probe.Tolerance)
                : MonitoredRowEvidence.Compare(probe.Reference,current,probe.Tolerance);
            // 2026-11-12 Steve Peng：登錄雙欄的來源項目可能已被游標孔分成數片，快速檢查不能用這些片段
            // 判定游標消失。沿用完整分析的同欄三角輪廓與正文支持，從當前原圖定位再以原容差比較。
            if (probe.Menu && probe.RegisteredFrame is { ColumnEdges.Count: > 2 } registered && current != null &&
                result.Content != MonitoredRowEvidence.Content.Same && !result.Gone)
            {
                long started = Stopwatch.GetTimestamp();
                var initial = result;
                using var patch = capture.Pixels.Clone(domain, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var atoms = probe.Reference.Items.Select(box => ProfileGeometry.ToRelative(box, domain)).ToArray();
                var pointers = TextRegionMap.LeadingGraphics(patch, TextRegionMap.MenuCells(registered),
                    registered.ColumnEdges.Count - 1, Color.FromArgb(registered.PanelColorArgb), probe.BackgroundTolerance,
                    textAtoms: atoms);
                if (pointers.Count > 0)
                {
                    var graphics = pointers.Concat(registered.IgnoreAreas).Select(box => ProfileGeometry.ToScreen(box, domain)).ToArray();
                    current = MonitoredRowEvidence.Read(capture.Pixels, domain, domain.Location, probe.Reference.Items,
                        graphics, probe.BackgroundTolerance);
                    result = MonitoredRowEvidence.Compare(probe.Reference, current, probe.Tolerance);
                }
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node", new { action = "source.registered_menu_cursor_recheck",
                        region_id = probe.Owner, capture_id = capture.CaptureId, anchor_capture_id = probe.CaptureId,
                        elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds, domain,
                        columns = registered.ColumnEdges.Count - 1, pointers = pointers.Count, initial = initial.Reason,
                        result.Reason, result.Difference, probe.Tolerance });
            }
            // 文字分數相同但未找到當前游標時，仍需確認移列後的保護範圍。
            if (probe.ConfirmedMenuColumns && (result.Content != MonitoredRowEvidence.Content.Same ||
                    current.SelectorBounds.IsEmpty && probe.Reference.Graphics.Length > 0) &&
                MonitoredRowEvidence.ReadClippedMenuSelector(capture.Pixels, domain, probe.Reference.Items,
                    capture.CaptureId, probe.BackgroundTolerance, probe.Reference.Rows) is { } aligned &&
                MonitoredRowEvidence.Compare(probe.Reference, aligned, probe.Tolerance) is { Content: MonitoredRowEvidence.Content.Same } same)
            {
                current = aligned;
                result = same;
            }
            // 2026-11-12 Steve Peng：逐欄選單快查未重認窄裁圖中的游標尾點時，先核對原圖元形狀，
            // 再用原容差核對完整項目。此證據只用於比對；當前繪製仍使用完整觀察的實際圖元。
            if (probe.ConfirmedMenuColumns && result.Reason == "newly_visible_ink_unverifiable" &&
                result.Rows.All(row => row.Outside == 0) && current.Domain == domain &&
                probe.Reference.Graphics.Length > 0 &&
                probe.Reference.Graphics.All(graphic => !probe.Reference.Items.Any(graphic.IntersectsWith)))
            {
                var fringe = probe.Reference.Graphics.Select(graphic => Rectangle.Intersect(graphic, domain))
                    .Where(graphic => graphic.Width > 0 && graphic.Height > 0).ToArray();
                var unmasked = new bool[current.Ink.Length];
                var graphicProof = MonitoredRowEvidence.Compare(probe.Reference with { Rows = fringe, Excluded = unmasked },
                    current with { Excluded = unmasked }, probe.Tolerance);
                if (graphicProof.Content == MonitoredRowEvidence.Content.Same &&
                    MonitoredRowEvidence.CompareCompleteMenuItems(probe.Reference, current, probe.Tolerance) is { } textProof)
                {
                    if (DiagnosticLog.Current?.Enabled == true)
                        DiagnosticLog.Write("source.menu_fringe_recheck", new { capture_id = capture.CaptureId, region_id = probe.Owner,
                            fringe, graphic_score = graphicProof.Difference, text_score = textProof.Difference, probe.Tolerance });
                    result = textProof;
                }
            }
            if (!probe.Menu && probe.GraphicProfile != null && probe.Reference.Graphics.Length > 0 && result.Reason == "newly_visible_ink_unverifiable")
            {
                // 2026-11-11 Steve Peng：快速比較漏掉當幀圖元時，舊箭頭的範圍會被當成露出的未知筆畫。
                // 只搜尋原圖元附近，依當幀模板特徵重建比較用遮罩；未命中保留原 Unknown。
                long started = Stopwatch.GetTimestamp();
                var previous = probe.Reference.Graphics.Aggregate(Rectangle.Union);
                var search = Rectangle.Intersect(Rectangle.Inflate(previous, previous.Width, previous.Height),
                    Rectangle.Intersect(probe.Source, new Rectangle(Point.Empty, capture.Pixels.Size)));
                var matches = new List<Rectangle>();
                var initial = result;
                if (search.Width > 0 && search.Height > 0)
                {
                    using var patch = capture.Pixels.Clone(search, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    matches = GraphicExclusion.FindInCrop(patch, probe.GraphicProfile, capture.Pixels.Size,
                        captureId: capture.CaptureId, foregroundOnly: true);
                    for (int i = 0; i < matches.Count; i++)
                    {
                        var box = matches[i];
                        box.Offset(search.Location);
                        matches[i] = box;
                    }
                    if (matches.Count > 0)
                    {
                        current = MonitoredRowEvidence.Read(capture.Pixels, domain, domain.Location, probe.Reference.Items,
                            matches, probe.BackgroundTolerance) with { DialogueGraphics = matches.ToArray() };
                        result = useRegisteredBody ? MonitoredRowEvidence.CompareDialogueBodies(probe.Reference,current,probe.Tolerance) :
                            MonitoredRowEvidence.Compare(probe.Reference,current,probe.Tolerance);
                    }
                }
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node", new { action = "source.fast_dialogue_graphics",
                        capture_id = capture.CaptureId, anchor_capture_id = probe.CaptureId, region_id = probe.Owner,
                        revision = probe.Revision, geometry_version = probe.Geometry, visibility_epoch = probe.Epoch,
                        started_timestamp = started, completed_timestamp = Stopwatch.GetTimestamp(),
                        elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        source = domain, search, previous_graphics = probe.Reference.Graphics, current_graphics = matches,
                        raw_result = initial.Reason, raw_difference = initial.Difference, tolerance = probe.Tolerance,
                        outcome = result.Content.ToString(), result.Reason, result.Difference, result.Rows });
            }
            if (!probe.Menu && !useRegisteredBody)
                (current, result) = MonitoredRowEvidence.RecheckDialogueGraphics(probe.Reference, current, result, probe.Tolerance);
            if (probe.StatusRatioAtoms != null)
                result = CompareStatusValueChange(probe.Reference, current, result, probe.StatusRatioAtoms, probe.Tolerance);
            string reason = result.Gone ? result.Reason : null;
            Rectangle foreground = Rectangle.Empty;
            if (probe.RegisteredFrame != null)
            {
                bool recoveredGraphic = probe.Menu && !result.Gone &&
                    result.Content == MonitoredRowEvidence.Content.Changed && result.Rows.Any(row => row.Exposed != 0) &&
                    result.Rows.Where(row => row.InkBefore > 0).All(row => row.TextDifference > probe.Tolerance);
                if ((reason != null || recoveredGraphic) &&
                    RegionBorderDetector.TryValidateTrackedLocation(capture.Pixels, probe.RegisteredFrame, probe.Source, out _))
                    reason = null;
                else if (recoveredGraphic && MonitoredRowEvidence.Compare(probe.Reference, current, probe.Tolerance,
                    retirementWithExposedGraphic: true) is { Gone: true } retired)
                {
                    result = retired;
                    reason = retired.Reason;
                }

                // 2026-11-13 Steve Peng：舊選單各列已在本幀比較，只在變動列與另一個已登錄面板的連續跨界框相交時暫停畫權。
                if (reason == null && result.Content == MonitoredRowEvidence.Content.Changed && probe.Foregrounds != null)
                    foreach (var (outer, template) in probe.Foregrounds)
                    {
                        if (!CrossesMenu(probe.Source, domain, outer) ||
                            !probe.Reference.Rows.Zip(result.Rows).Any(row => row.Second.TextDifference > probe.Tolerance &&
                                row.First.IntersectsWith(outer)) ||
                            !RegionBorderDetector.TryValidateTrackedLocation(capture.Pixels, template, outer, out var frontBody) ||
                            !HasForegroundRule(capture.Pixels, domain, outer, frontBody)) continue;
                        foreground = Rectangle.Intersect(domain, outer);
                        break;
                    }
            }
            // 2026-11-18 Steve Peng：圖元完整遮住短字時，只確認仍可見的名稱。隱藏字不能沿用畫權或當成已比對。
            if (result.Content != MonitoredRowEvidence.Content.Same && probe.AssociatedAtoms is { Length: 2 } &&
                ConfirmAssociatedOcclusion(probe, current, capture.Pixels) is { IsEmpty: false } visible)
                return new(probe, capture.CaptureId, current,
                    result with { Content = MonitoredRowEvidence.Content.Unknown, Gone = false, Occluded = true, Reason = "associated_short_text_occluded" },
                    null, VisibleAssociatedLabel: visible);
            // 2026-11-12 Steve Peng：已比較的正文超過有效比例即撤畫，不必等新框定位。
            // 圖元和未知像素仍不算正文；此處只撤畫權，已送翻譯走原收尾與快取。
            if (reason==null && !probe.Menu && result.Content==MonitoredRowEvidence.Content.Changed &&
                (useRegisteredBody
                    ? result.Rows.Any(row=>row.Outside==0&&row.Hidden==0&&row.InkBefore>0&&row.TextDifference>probe.Tolerance) ? result : null
                    : MonitoredRowEvidence.VisibleBodyReplacement(probe.Reference,current,probe.Tolerance)) is { } body)
            {
                reason="visible_dialogue_body_replaced";
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("source.dialogue_text_changed", new { region_id=probe.Owner,
                        capture_id=capture.CaptureId, reference_capture_id=probe.CaptureId, revision=probe.Revision,
                        source=domain, tolerance=probe.Tolerance, body.Difference, body.Rows,
                        decision_timestamp=Stopwatch.GetTimestamp() });
            }
            if(probe.Menu&&reason==null&&foreground.IsEmpty&&result.Content==MonitoredRowEvidence.Content.Unknown&&
                result.Reason is "masked_ink_unverifiable" or "newly_visible_ink_unverifiable" &&
                result.Rows.All(row=>row.Outside==0))
            {
                var sameBody=MonitoredRowEvidence.CompareOutsideGraphicMask(probe.Reference,current,probe.Tolerance);
                if(DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("source.menu_fast_comparison",new {capture_id=capture.CaptureId,region_id=probe.Owner,
                        initial=result.Reason,result=sameBody?.Reason,difference=sameBody?.Difference,tolerance=probe.Tolerance,
                        items=sameBody==null?probe.Reference.Items:null, graphics=sameBody==null?current?.Graphics:null});
                if(sameBody!=null)result=sameBody;
            }
            if (probe.Menu && reason == null && foreground.IsEmpty && result.Content == MonitoredRowEvidence.Content.Changed &&
                MonitoredRowEvidence.VisibleMenuReplacement(probe.Reference, current, probe.Tolerance) is { } menuReplacement)
            {
                result = menuReplacement;
                reason = "visible_menu_rows_replaced";
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("source.menu_text_changed", new { region_id = probe.Owner, capture_id = capture.CaptureId,
                        reference_capture_id = probe.CaptureId, revision = probe.Revision, tolerance = probe.Tolerance,
                        result.Difference, result.Rows });
            }
            Rectangle restoredMenuBody = Rectangle.Empty;
            if (recoveringForeground && result.Content == MonitoredRowEvidence.Content.Same &&
                probe.RegisteredFrame != null &&
                RegionBorderDetector.TryValidateTrackedLocation(capture.Pixels, probe.RegisteredFrame, probe.Source, out var inner) &&
                inner == domain)
                restoredMenuBody = inner;
            return new(probe,capture.CaptureId,current,result,reason,foreground,restoredMenuBody,
                AssociatedEdgePresent: probe.AssociatedEdge?.StillPresent(capture.Pixels) == true);
        }

        // 先逐區用既有字帶容差比較名稱。再以當幀多階亮度的完整輪廓確認舊短字的筆畫確實被遮住。
        private static Rectangle ConfirmAssociatedOcclusion(RetirementProbe probe, MonitoredRowEvidence.Source current, Bitmap frame)
        {
            var label = probe.AssociatedAtoms[0];
            var shortText = probe.AssociatedAtoms[1];
            var reference = probe.Reference;
            if (current == null || !reference.Domain.Contains(label) || !reference.Domain.Contains(shortText) ||
                label.IntersectsWith(shortText) || label.IsEmpty || shortText.IsEmpty) return Rectangle.Empty;
            var sameLabel = MonitoredRowEvidence.Compare(reference with { Rows = new[] { label } }, current, probe.Tolerance);
            if (sameLabel.Content != MonitoredRowEvidence.Content.Same || sameLabel.Rows.All(r => r.InkBefore == 0))
                return Rectangle.Empty;
            var search = Rectangle.Intersect(Rectangle.Inflate(shortText, shortText.Height, shortText.Height),
                new Rectangle(Point.Empty, frame.Size));
            using var crop = frame.Clone(search, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var view = new TranslationRegion { PanelColorArgb = probe.AssociatedPanelArgb,
                BackgroundTolerance = probe.BackgroundTolerance, DetectorTextAreas = new() { new(0, 0, 1, 1) } };
            var ink = RegionChangeDetector.Analyze(crop, view);
            if (!ink.HasText || ink.Width != crop.Width || ink.Height != crop.Height) return Rectangle.Empty;
            var oldStrokes = new List<Point>();
            for (int y = shortText.Top; y < shortText.Bottom; y++)
                for (int x = shortText.Left; x < shortText.Right; x++)
                {
                    int at = (y - reference.Domain.Top) * reference.Domain.Width + x - reference.Domain.Left;
                    if (!reference.Excluded[at] && reference.Ink[at] != 0)
                        oldStrokes.Add(new Point(x - search.X, y - search.Y));
                }
            if (oldStrokes.Count == 0) return Rectangle.Empty;
            foreach (var component in RegionChangeDetector.Components(ink))
            {
                if (component.Count <= oldStrokes.Count ||
                    component.Max(p => p.Y) - component.Min(p => p.Y) + 1 < shortText.Height * 1.25 ||
                    component.GroupBy(p => ink.Luminance[p.Y * ink.Width + p.X] / 32)
                        .Count(tone => tone.Count() >= component.Count * .08) < 3) continue;
                var footprint = component.ToHashSet();
                if (oldStrokes.Count(footprint.Contains) >= oldStrokes.Count * .95) return label;
            }
            return Rectangle.Empty;
        }

        internal sealed record AssociatedPaintEdge(Rectangle Bounds, Point[] Ink, Color Foreground, int Tolerance)
        {
            public bool StillPresent(Bitmap frame) => new Rectangle(Point.Empty,frame.Size).Contains(Bounds) &&
                Ink.All(point =>
                {
                    var pixel = frame.GetPixel(point.X,point.Y);
                    return Math.Max(Math.Abs(pixel.R-Foreground.R),
                        Math.Max(Math.Abs(pixel.G-Foreground.G),Math.Abs(pixel.B-Foreground.B))) <= Tolerance;
                });
        }

        // 2026-11-18 Steve Peng：分離字緣可能跨過貼回裁圖上沿。從同幀、同欄確認完整的小筆畫，
        // 只提供原字清除座標。搜尋受原字高限制，須有相鄰正文、字色及未被當幀圖元切割的證據。
        private AssociatedPaintEdge ReadAssociatedPaintEdge(State state, Bitmap frame, Rectangle screenBounds,
            IReadOnlyList<RectangleF> cursorAreas)
        {
            var region = state.Region;
            if (frame == null || !region.AutomaticallyDetected || !region.HasAssociatedShortText ||
                region.ConfirmedPaintAreas == null) return null;
            var domain = new Rectangle(screenBounds.X-observedViewport.X,screenBounds.Y-observedViewport.Y,
                screenBounds.Width,screenBounds.Height);
            var fields = region.ConfirmedPaintAreas.Select(area=>ProfileGeometry.ToScreen(area,domain)).OrderBy(area=>area.Left).ToArray();
            if (region.AssociatedNameOnly && fields.Length==1 && !state.IndependentFields.Value.IsEmpty)
                fields=new[] { fields[0],state.IndependentFields.Value };
            if (fields.Length!=2) return null;
            bool Protected(Rectangle box)
            {
                box.Offset(observedViewport.Location);
                return (matchedGraphics?.Any(box.IntersectsWith) ?? false) ||
                    region.IgnoreAreas.Concat(cursorAreas).Any(ignore=>ProfileGeometry.ToScreen(ignore,screenBounds).IntersectsWith(box));
            }
            // 評分補齊上沿後，原有的裁圖外搜尋找不到已落在裁圖內的字緣。沿用原像素清除及當幀覆核。
            if (region.AssociatedScoreEdge is { } scored && domain.Contains(scored.Bounds) &&
                scored.Bounds.Left>=fields[0].Left && scored.Bounds.Right<=fields[0].Right &&
                !Protected(scored.Bounds) && scored.StillPresent(frame))
                return scored;
            return FindAssociatedPaintEdge(frame,domain,fields[0],fields[1],region,Protected);
        }

        // 當幀原圖與兩個已對應來源範圍，回傳可確認的上沿筆畫。所有座標為原圖像素。
        internal static AssociatedPaintEdge FindAssociatedPaintEdge(Bitmap frame, Rectangle domain, Rectangle label,
            Rectangle shortField, TranslationRegion region, Func<Rectangle,bool> isProtected)
        {
            int height = Math.Min(label.Height,shortField.Height), gap = height/4;
            if (gap<1 || label.Right>shortField.Left || label.Width<=shortField.Width || label.Top-domain.Top>gap) return null;
            // 2026-11-20 Steve Peng：掃描範圍還需容納符合條件的正文高度。
            // 下界再保留一段原有最小高度，並限制於同幀已確認的名稱欄。
            int contentBottom = Math.Min(label.Bottom,label.Top+height/2+gap);
            var scope = Rectangle.Intersect(Rectangle.FromLTRB(label.Left,domain.Top-gap,label.Right,contentBottom),
                new Rectangle(Point.Empty,frame.Size));
            if (scope.IsEmpty || scope.Top>=domain.Top) return null;
            using var sample = frame.Clone(scope,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var localLabel = Rectangle.Intersect(label,scope);
            localLabel.Offset(-scope.X,-scope.Y);
            var feature = RegionChangeDetector.Analyze(sample,new TranslationRegion
            {
                PanelColorArgb=region.PanelColorArgb,BackgroundTolerance=region.BackgroundTolerance,
                MinimumBackgroundFraction=region.MinimumBackgroundFraction,DetectorTextAreas=new(){new(0,0,1,1)}
            },monitored:true,preserveResolution:true);
            var colors = new TextPanelMap(sample,region.BackgroundTolerance);
            var foreground = colors.Colors(localLabel,feature).Foreground;
            if (foreground.IsEmpty) return null;
            var components = RegionChangeDetector.Components(feature,diagonal:true)
                .Select(ink=>(Ink:ink,Bounds:RegionCursorAnalysis.ComponentBounds(ink))).ToArray();
            var edges = components.Where(part =>
            {
                var box=part.Bounds;
                var absolute=box;
                absolute.Offset(scope.Location);
                if (box.Top==0 || box.Left==0 || box.Right==scope.Width || box.Top+scope.Y>=domain.Top ||
                    box.Bottom<=localLabel.Top || box.Height>height/2 || box.Width>height/2 ||
                    isProtected(absolute) ||
                    !part.Ink.All(point=>colors.IsBackdrop(point.X,point.Y,foreground,null))) return false;
                return components.Any(body=>body.Bounds.Top>=box.Bottom && body.Bounds.Top-box.Bottom<=gap &&
                    body.Bounds.Height>=gap && Math.Min(box.Right,body.Bounds.Right)-Math.Max(box.Left,body.Bounds.Left)>=box.Width/3f &&
                    body.Ink.Any(point=>localLabel.Contains(point)&&colors.IsBackdrop(point.X,point.Y,foreground,null)));
            }).ToArray();
            if (edges.Length != 1) return null;
            var edge = edges[0].Bounds;
            edge.Offset(scope.Location);
            return new(edge,edges[0].Ink.Select(point=>new Point(point.X+scope.X,point.Y+scope.Y)).ToArray(),
                foreground,region.BackgroundTolerance);
        }

        private sealed record NumericFieldEvidence(string Policy,MonitoredRowEvidence.Source Name,
            MonitoredRowEvidence.Source Value,double ColumnGap);
        private readonly List<NumericFieldEvidence> numericFieldEvidence = new();
        private readonly HashSet<string> loadedNumericPolicies = new(StringComparer.Ordinal);

        // 2026-11-19 Steve Peng：欄位證據取自已接受請求的分欄轉寫。局部字塊及幾何只供定位。
        // 本輪只接受獨立整數；沒有合格字形、欄位移位或變成文字時沿用完整來源。
        internal static bool HasAssociatedFieldTranscription(CacheItem record)
        {
            return record.Kind == RegionKind.Dialogue && record.PanelParts == null &&
                record.TranslationAreas?.Count == 2 && HasIdenticalIndependentNumber(record.Lines, record.SourceLines);
        }

        private static bool HasIdenticalIndependentNumber(IReadOnlyList<string> lines, IReadOnlyList<string> source)
        {
            if (lines is not { Count: 2 } || source is not { Count: 2 } ||
                string.IsNullOrWhiteSpace(source[0]) || string.IsNullOrWhiteSpace(lines[0])) return false;
            string value = source[1]?.Trim();
            return !string.IsNullOrEmpty(value) && value.All(IsDecimalDigit) && source[0].Any(char.IsLetter) &&
                string.Equals(value, lines[1]?.Trim(), StringComparison.Ordinal);
        }

        // 2026-11-29 Steve Peng：選單名稱內的數字曾被當成日文一起清掉。
        // 只用當次原圖圈出可保留的數字。已確認的名稱可在原數字左側繪製；
        // 數字、左右欄歸屬或回覆不明時只保留該列，不影響其他選項。
        private int[] ProtectMenuNumberSuffixes(State state, TranslationRegion updateRegion, RectangleF[] fields,
            string[] sourceLines, string[] lines)
        {
            var rejectedNumericRows = new List<int>();
            var canvas=new Rectangle(Point.Empty,state.Bounds.Size);
            bool current=state.Image!=null && state.LastCaptureId>0 && state.ImageCaptureId==state.LastCaptureId &&
                state.TextCrop.Size==canvas.Size && new Rectangle(Point.Empty,state.Image.Size).Contains(state.TextCrop);
            TextPanelMap original=null;
            for(int i=0;i<lines.Length;i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]) || fields[i].IsEmpty) continue;
                var ja=(sourceLines[i]??"").Normalize(NormalizationForm.FormKC).Trim();
                var zh=lines[i].Normalize(NormalizationForm.FormKC).Trim();
                var sourceNumbers=Regex.Matches(ja,@"[0-9]+");
                var resultNumbers=Regex.Matches(zh,@"[0-9]+");
                bool reported=sourceNumbers.Count>0 || resultNumbers.Count>0;
                var row=Rectangle.Intersect(canvas,ProfileGeometry.ToScreen(fields[i],canvas));
                var search=Rectangle.Intersect(canvas,Rectangle.Inflate(row,2,1));
                var pixels=search;
                pixels.Offset(state.TextCrop.Location);
                var holes=current && row.Width>0 && row.Height>0
                    ? wrappedDamageDigits.Value?.NumericPaintHoles(state.Image,pixels,guardUnreported:!reported,minimumGlyphs:reported?1:2)
                    : null;
                // 無回報時，單一高分字形仍可能是日文。只用原圖多位連續筆畫提示整個數字尾欄。
                if (!reported && holes is not {Length:>0}) continue;

                bool writtenQuantity = Regex.IsMatch(zh,@"[零〇一二兩三四五六七八九十百千萬億壹貳參肆伍陸柒捌玖拾佰仟廿卅卌]+$");
                // 2026-11-30 Steve Peng：OCR漏報或雙方都讀錯時，仍以當幀已核對的單一數值攔下矛盾列。
                if (holes is [{Confirmed: { } sourceValue}] && sourceNumbers.Count <= 1 && resultNumbers.Count <= 1 &&
                    (sourceNumbers.Count == 1 && sourceNumbers[0].Value != sourceValue ||
                     resultNumbers.Count == 1 && resultNumbers[0].Value != sourceValue || writtenQuantity))
                    rejectedNumericRows.Add(i);
                bool verified=false;
                if (holes is [{Confirmed: { } expected} number] && CanRemove(sourceNumbers,ja,expected) &&
                    CanRemove(resultNumbers,zh,expected) &&
                    !Regex.IsMatch(zh,@"[零〇一二兩三四五六七八九十百千萬億壹貳參肆伍陸柒捌玖拾佰仟廿卅卌]+$"))
                {
                    var guard=number.Bounds;
                    guard.Offset(search.Location);
                    original ??= new TextPanelMap(state.Image,state.Region.BackgroundTolerance);
                    var tail=Rectangle.FromLTRB(guard.Right,row.Top,search.Right,row.Bottom);
                    var bg=original.Background(pixels);
                    bool closed=!bg.IsEmpty;
                    for(int y=tail.Top;closed && y<tail.Bottom;y++)
                    for(int x=tail.Left;closed && x<tail.Right;x++)
                        closed=original.IsBackdrop(x+state.TextCrop.X,y+state.TextCrop.Y,bg,null);
                    string name=resultNumbers.Count==1 ? zh[..resultNumbers[0].Index].TrimEnd() : zh;
                    if (closed && name.Any(char.IsLetter) && guard.Left-row.Left>=row.Height && guard.Right<=search.Right)
                    {
                        updateRegion.IgnoreAreas.Add(ProfileGeometry.ToRelative(guard,canvas));
                        fields[i]=ProfileGeometry.ToRelative(Rectangle.FromLTRB(row.Left,row.Top,guard.Left,row.Bottom),canvas);
                        lines[i]=name;
                        verified=true;
                    }
                }
                if (!verified)
                {
                    updateRegion.IgnoreAreas.Add(fields[i]);
                    lines[i]="";
                }
                DiagnosticLog.Write("overlay.menu_inline_number",new {region_id=state.Region.Id,
                    capture_id=state.LastCaptureId,slot=i,reported,current,verified},state.Operation);
            }
            return rejectedNumericRows.ToArray();

            static bool CanRemove(MatchCollection found,string row,string value) => found.Count==0 ||
                found.Count==1 && found[0].Value==value && found[0].Index+found[0].Length==row.Length;
        }

        private static bool IsDecimalDigit(char value) =>
            value is >= '0' and <= '9' or >= '０' and <= '９';

        // 2026-11-22 Steve Peng：可見選單的數量及單位同槽時，原本以譯文抹掉原數值。
        // 完整數值可確認時保留整個來源槽。只回單字單位，但當幀來源寬過單字時也保守保留。
        private static bool KeepOriginalMenuValue(string source, RectangleF area, Size capture)
        {
            if (string.IsNullOrWhiteSpace(source) || area.IsEmpty) return false;
            source = source.Trim();
            int digits = 0;
            while (digits < source.Length && IsDecimalDigit(source[digits])) digits++;
            if (digits == source.Length) return true;
            string unit = source[digits..].Trim();
            return unit is "両" or "円" or "匹" or "ひき" or "枚" or "個" or "ギル" &&
                (digits > 0 || unit.Length == 1 && area.Width * capture.Width > area.Height * capture.Height * 2.05);
        }

        private void RememberAssociatedFields(CacheItem record)
        {
            if (!HasAssociatedFieldTranscription(record) || record.SourceRows is not { Items.Length: 2 } rows ||
                string.IsNullOrEmpty(record.SourcePolicy) || rows.Domain.Size!=record.SourceCrop.Size) return;
            var name=rows.Items[0];
            var value=rows.Items[1];
            if (name.Right>value.Left || !name.Contains(ProfileGeometry.ToScreen(record.TranslationAreas[0],rows.Domain)) ||
                !value.Contains(ProfileGeometry.ToScreen(record.TranslationAreas[1],rows.Domain))) return;
            var nameInk=MonitoredRowEvidence.ReadVisibleField(rows,name);
            var valueInk=MonitoredRowEvidence.ReadVisibleField(rows,value);
            if (nameInk==null || valueInk==null) return;
            numericFieldEvidence.Add(new(record.SourcePolicy,nameInk,valueInk,(double)(value.Left-name.Right)/name.Height));
            // ponytail: 有界原圖證據，找不到當幀相符的字形時沿舊流程，不追蹤所有數值組合。
            if (numericFieldEvidence.Count>32) numericFieldEvidence.RemoveAt(0);
        }

        private static bool SameVisibleField(MonitoredRowEvidence.Source saved, MonitoredRowEvidence.Source current,double tolerance)
        {
            if (saved==null || current==null) return false;
            var proof=MonitoredRowEvidence.CompareForReuse(saved,current,tolerance);
            return proof.Content==MonitoredRowEvidence.Content.Same && proof.Rows.Any(row=>row.InkBefore>0 && row.InkAfter>0);
        }

        private static MonitoredRowEvidence.Source ReadCurrentField(Bitmap frame,Rectangle field,TranslationRegion region,
            IReadOnlyList<Rectangle> graphics) =>
            graphics.Any(field.IntersectsWith) ? null :
                MonitoredRowEvidence.Read(frame,field,Point.Empty,null,null,region.BackgroundTolerance);

        private bool HasCurrentNumericValue(State state,Bitmap frame,IReadOnlyList<Rectangle> graphics)
        {
            var prior=state.IndependentFields;
            if (prior.Rows==null) return false;
            var value=ReadCurrentField(frame,prior.Value,state.Region,graphics);
            if (value==null) return false;
            var saved=MonitoredRowEvidence.ReadVisibleField(prior.Rows,prior.Value);
            return SameVisibleField(saved,value,state.Region.SmallChangeFraction);
        }

        private Rectangle ConfirmNameWithHiddenValue(State state,Bitmap frame,IReadOnlyList<Rectangle> graphics)
        {
            var prior=state.IndependentFields;
            if (prior.Rows==null || graphics.Any(prior.Name.IntersectsWith) ||
                MakeRetirementProbe(state) is not { } probe) return Rectangle.Empty;
            var value=ReadCurrentField(frame,prior.Value,state.Region,graphics);
            var saved=MonitoredRowEvidence.ReadVisibleField(prior.Rows,prior.Value);
            if (SameVisibleField(saved,value,state.Region.SmallChangeFraction)) return Rectangle.Empty;
            var pair=new[] { prior.Name,prior.Value };
            var current=MonitoredRowEvidence.Read(frame,prior.Rows.Domain,prior.Rows.Domain.Location,pair,graphics,
                state.Region.BackgroundTolerance);
            return ConfirmAssociatedOcclusion(probe with { Reference=prior.Rows,AssociatedAtoms=pair },current,frame);
        }

        // 2026-11-19 Steve Peng：保留既有整列選取與擷取；翻譯、穩定、快取及回貼共同使用已證實的名稱內框。
        // 原數值完全位於名稱窗口之外；每幀仍核對其欄位資格，不辨識或回貼當前數字。
        private void ApplyAssociatedNameUnit(State state,Bitmap frame,Rectangle domain,Rectangle outer,
            IReadOnlyList<Rectangle> graphics,long capture)
        {
            var previous=state.IndependentFields;
            state.IndependentFields=default;
            var region=state.Region;
            if (!region.AutomaticallyDetected || !region.TextOnlyDetection || !region.HasAssociatedShortText ||
                region.UnconfirmedSourceAreas?.Count>0 || region.DetectorSafeAreas is not { Count:2 } original ||
                region.ConfirmedPaintAreas is not { Count:2 }) return;
            var fields=original.Select(area=>ProfileGeometry.ToScreen(area,domain)).ToArray();
            var name=fields[0];
            var value=fields[1];
            if (!outer.Contains(name) || !outer.Contains(value) || name.Right>value.Left) return;
            var legacy=CloneRegion(region);
            legacy.Kind=RegionKind.Dialogue;
            var policy=TranslationCache.SourcePolicyFor(legacy);
            if (loadedNumericPolicies.Add(policy))
            {
                foreach (var item in cache.Where(item=>item.SourcePolicy==policy)) RememberAssociatedFields(item);
                if (diskCache!=null)
                    foreach (var item in diskCache.ReadAssociatedFieldRecords(legacy)) RememberAssociatedFields(item);
            }
            if (!numericFieldEvidence.Any(sample=>sample.Policy==policy)) return;
            var currentName=ReadCurrentField(frame,name,region,graphics);
            var currentValue=ReadCurrentField(frame,value,region,graphics);
            // 先用已存同列欄距核對獨立欄位。相鄰字形即使和數量樣本相同，仍可能屬於名稱。
            double columnGap=(double)(value.Left-name.Right)/name.Height;
            var candidates=numericFieldEvidence.Where(sample=>sample.Policy==policy &&
                Math.Abs(sample.ColumnGap-columnGap)<=Math.Max(1,sample.ColumnGap*region.SmallChangeFraction)).ToArray();
            bool knownName=candidates.Any(sample=>SameVisibleField(sample.Name,currentName,region.SmallChangeFraction));
            bool knownValue=candidates.Any(sample=>SameVisibleField(sample.Value,currentValue,region.SmallChangeFraction));
            if (!knownName || !knownValue)
            {
                // 2026-11-19 Steve Peng：名稱框擴到新字時，保留舊幀完整來源供新正文覆核。
                // 欄位歸屬及當前獨立值仍須已確認，窄框外的未知像素不直接算換字。
                if (!knownName && knownValue && previous.Rows!=null && candidates.Length>0 &&
                    name.IntersectsWith(previous.Name) && value.IntersectsWith(previous.Value))
                    state.IndependentFields=previous;
                if (DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("region.associated_name_fallback",new { region_id=region.Id,capture_id=capture,
                        column_gap=columnGap,layout_samples=candidates.Length,known_name=knownName,known_value=knownValue });
                return;
            }
            var confirmed=region.ConfirmedPaintAreas.Select(area=>ProfileGeometry.ToScreen(area,domain)).Where(name.Contains).ToArray();
            if (confirmed.Length!=1) return;
            var sameValue=previous.Name==name && previous.Value==value && SameVisibleField(
                MonitoredRowEvidence.ReadVisibleField(previous.Rows,value),currentValue,region.SmallChangeFraction);
            var rows=sameValue?previous.Rows:MonitoredRowEvidence.Read(frame,domain,domain.Location,fields,graphics,region.BackgroundTolerance);
            if (rows==null) return;
            state.IndependentFields=(name,value,rows);
            region.AssociatedNameOnly=true;
            region.Kind=RegionKind.Dialogue;
            region.TextBounds=ProfileGeometry.ToRelative(name,outer);
            region.DetectorTextAreas=new(){new RectangleF(0,0,1,1)};
            region.DetectorSafeAreas=new(){new RectangleF(0,0,1,1)};
            region.ConfirmedPaintAreas=new[]{ProfileGeometry.ToRelative(confirmed[0],name)};
            region.CorroboratedPaintBounds=Array.Empty<RectangleF>();
            if (DiagnosticLog.Current?.Enabled==true && previous.Rows==null)
                DiagnosticLog.Write("region.associated_name_unit",new {region_id=region.Id,capture_id=capture,name,value});
        }

        private static bool CrossesMenu(Rectangle menuOuter, Rectangle menuBody, Rectangle foreground) =>
            foreground.Top > menuBody.Top && foreground.Top < menuBody.Bottom && foreground.Bottom > menuBody.Bottom &&
            (foreground.Left < menuOuter.Left || foreground.Right > menuOuter.Right);

        private static bool HasForegroundRule(Bitmap frame, Rectangle menuBody, Rectangle outer, Rectangle body)
        {
            if (!outer.Contains(body)) return false;
            int left = Math.Max(menuBody.Left, body.Left) + 1, right = Math.Min(menuBody.Right, body.Right) - 1;
            if (right - left < 4 || body.Top - outer.Top < 4) return false;
            var band = Rectangle.Intersect(new Rectangle(Point.Empty, frame.Size),
                Rectangle.FromLTRB(left - 3, outer.Top - 3, right + 3, body.Top + 3));
            using var pixels = frame.Clone(band, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            return new TextPanelMap(pixels).HasExtendedRuleBetween(new Rectangle(left - band.X, outer.Top - 1 - band.Y, right - left, 1),
                new Rectangle(left - band.X, body.Top - band.Y, right - left, 1));
        }

        private void SuspendForForeground(State state, long capture, Rectangle overlap)
        {
            if (state.ForegroundOccluded) return;
            state.ForegroundOccluded = state.Suspended = true;
            DiagnosticLog.Write("region.foreground_occlusion", new { capture_id = capture, region_id = state.Region.Id,
                overlap, reason = "current_registered_panel_crossing", decision_timestamp = Stopwatch.GetTimestamp() }, state.Operation);
            Publish(state, null, "前景遮住選單，暫停回貼", intent: DisplayIntent.SuspendTranslation);
        }

        internal static string FastRetirement(RetirementProbe probe, WindowCaptureSource.FrameSnapshot capture) =>
            CheckCapturedRows(probe,capture)?.RetirementReason;

        internal void ObserveFastRetirement(RetirementProbe probe, WindowCaptureSource.FrameSnapshot capture)
        {
            var state = states.FirstOrDefault(s => s.Region.Id == probe.Owner);
            if (state == null || state.Revision != probe.Revision || state.VisibilityEpoch != probe.Epoch ||
                state.LastCaptureId > capture.CaptureId || state.Image == null) return;
            if (state.Region.AutomaticallyDetected)
            {
                DetectionRefreshRequired = true;
                allowedAutomaticStates.Remove(state);
                RefreshAutomaticIds();
            }
            ObserveSource(state.Region.Id, null, state.CaptureBounds, capture.CapturedAt, capture.CaptureId, "source_disappeared");
        }

        internal const string ManualAspectChangedStatus = "遊戲比例已改變，請暫停並重新框選校準";

        // 診斷副本只讀取與下一次觀察相關的狀態，忽略各程序產生的隨機區域 ID。
        internal object StateMatchSnapshot() => new
        {
            SourceFrameUnchanged, DetectionRefreshRequired, AutomaticDetectionAreas,
            previousGroups = previousSceneRegions?.Select(g => new {g.Bounds, Kind=g.Kind.ToString(), g.DetectorTextAreas,
                g.DetectorSafeAreas, g.ConfirmedPaintAreas, g.HasAssociatedShortText}).ToArray(),
            pending = flight == null ? null : new { flight.Revision, flight.Bounds, flight.SendStarted, cancelled=flight.Cancellation.IsCancellationRequested },
            cacheCount = cache.Count,
            states = states.OrderBy(x=>x.Bounds.Y).ThenBy(x=>x.Bounds.X).Select(x=>new
            {
                kind=x.Region.Kind.ToString(), x.Bounds, x.CaptureBounds, x.TextCrop, x.FrameBounds,
                x.Revision, x.GeometryVersion, x.GraphicVersion, x.MatchingObservationCount, x.Submitted,
                x.Suspended, x.ForegroundOccluded, x.FrameStored, x.Failures,
                feature_has_text=x.Feature?.HasText, x.Lines, deferred=x.DeferredReply!=null, x.ResultOrigin,
                cache_version=x.CacheRevision, cache_geometry=x.CacheGeometryVersion, x.CacheCursorCount,
                x.CursorAreas, x.CursorProof, safe=x.Feature?.SafeAreas, x.Region.DetectorTextAreas,
                x.Region.DetectorSafeAreas, x.Region.ConfirmedPaintAreas, x.Region.HasAssociatedShortText,
                current_rows=x.CurrentRows?.Items, observation_rows=x.ObservationRows?.Items
            }).ToArray()
        };

        public void ObserveFrame(Bitmap frame, Rectangle viewport, DateTimeOffset now, long? captureId = null, long visibilityEpoch = 0,
            bool adaptiveShopOnly = false)
        {
            if (observationVisibilityEpoch != visibilityEpoch)
                SuspendCapture("遊戲焦點已變，等待新的來源擷取");
            observationVisibilityEpoch = visibilityEpoch;
            if (frame != null) captureUnavailable = false;
            // 2026-10-31 Steve Peng：補分析動作、有效參數與耗時；診斷關閉不建立新增payload，不改來源／排程判定。
            manualPaintDetections=null;
            manualFreshDetection=null;
            FrameGraphicMs=0;FrameClassificationMs=0;LastGroupBuildMs=0;LastGeometryMs=0;
            FramePreparationMs=0;FrameAccentMs=0;FrameSourceRefineMs=0;
            var frameTimer = Stopwatch.StartNew();
            long observationId = captureId ?? ++captureSequence;
            mainDetectionCaptureId=observationId;
            captureSequence = Math.Max(captureSequence, observationId);
            if (frame.Size != viewport.Size) throw new ArgumentException("遊戲原圖尺寸與監看範圍不符。");
            observedViewport = viewport;
            var local = new Rectangle(Point.Empty, frame.Size);
            if (adaptiveShopOnly)
            {
                // 2026-11-15 Steve Peng：同一份設定可同時登錄購物和普通手動框。比例失配時普通框仍撤回舊畫權，不能使用這幀或晚回覆。
                foreach (var state in states.Where(state => !ShopPanelLayout.IsAdaptive(state.Region)))
                    InvalidateSource(state, ManualAspectChangedStatus);
                if (flight is { } active && !ShopPanelLayout.IsAdaptive(active.State.Region)) active.Revoke("source_invalidated");
            }
            // 提前失效會換掉Image；保留既有已接受PNG的參照，後續不能以新圖對新圖自證舊來源仍完整。
            var acceptedSources=states.Where(s=>s.Region.AutomaticallyDetected&&s.SourcePng!=null&&s.Lines!=null&&
                s.Submitted==s.Revision&&!s.Suspended).ToHashSet();
            var coveredMenus = new Dictionary<State, Rectangle>();
            var visibleAssociatedLabels = new Dictionary<State, Rectangle>();
            // Native monitoring has already checked this capture on its existing producer.
            // Direct/replay observation uses the same presence comparison on the supplied image.
            if (LatestRowCheck == null)
            {
                foreach (var active in states.Where(s => s.Region.Enabled && s.Image != null &&
                    (s.Lines != null || s.Submitted == s.Revision) && s.ObservationRows != null).ToArray())
                {
                    var stamp = new WindowCaptureSource.FrameSnapshot(frame,0,IntPtr.Zero,observationId,
                        Stopwatch.GetTimestamp(),now,viewport,viewport,96,"ObserveFrame");
                    var probe = MakeRetirementProbe(active);
                    if (probe == null || CheckCapturedRows(probe, stamp) is not { } checkedRows) continue;
                    if (checkedRows.RetirementReason != null) ObserveFastRetirement(probe, stamp);
                    else if (!checkedRows.Foreground.IsEmpty) coveredMenus[active] = checkedRows.Foreground;
                    else if (!checkedRows.VisibleAssociatedLabel.IsEmpty) visibleAssociatedLabels[active] = checkedRows.VisibleAssociatedLabel;
                }
            }
            var activeCandidates = states.Where(s => s.Region.AutomaticallyDetected && s.Region.Enabled && s.Image != null)
                .Select(s => new DetectedText { Bounds = ProfileGeometry.ToScreen(s.Region.Bounds, local), Score = 1 }).ToArray();
            var earlyLocalRuns = localGraphicOptions.Mode == GraphicExclusionMode.Apply && activeCandidates.Length > 0
                ? EvaluateLocalGraphics(frame, activeCandidates).ExclusionRuns.Select(r => r.Bounds).ToArray() : Array.Empty<Rectangle>();
            foreach (var active in states.Where(s => s.Region.AutomaticallyDetected && s.Region.Enabled && s.Image != null &&
                (s.Lines != null || s.Submitted == s.Revision || HasTrackedDialogueBody(s, s.Decision))).ToArray())
            {
                // 2026-11-20 Steve Peng：尚未送出或顯示的分段正文遇到視窗縮放時，舊裁圖不能提早作尺寸不同的佐證。
                // 本幀照常重找來源。已有畫面或請求的區域保留原優先撤窗及回覆契約。
                if (active.Decision?.Reason == "fragmented_physical_dialogue_rows" && active.Lines == null &&
                    active.Submitted != active.Revision && flight?.State != active && active.ObservationViewport.Size != viewport.Size)
                {
                    allowedAutomaticStates.Remove(active);
                    RefreshAutomaticIds();
                    DiagnosticLog.Write("translation.early_observation", new { region_id=active.Region.Id,capture_id=observationId,
                        participated=false,reason="provisional_fragmented_dialogue_viewport_changed" },active.Operation);
                    continue;
                }
                var already = LatestRowCheck?.Invoke(active.Region.Id);
                if (already?.CaptureId == observationId && already.Probe.Revision == active.Revision &&
                    ReferenceEquals(already.Probe.Reference,active.ObservationRows))
                {
                    if (!already.VisibleAssociatedLabel.IsEmpty) visibleAssociatedLabels[active] = already.VisibleAssociatedLabel;
                    if (already.Result.Content == MonitoredRowEvidence.Content.Same && HasTrackedDialogueBody(active,active.Decision) &&
                        !active.Suspended) active.SameDialogueBodyCapture = observationId;
                    continue;
                }
                // 選擇指標須使用這一幀的完整項目位置，不能拿舊框授予排除權。
                if (active.SelectorMenu || visibleAssociatedLabels.ContainsKey(active)) continue;
                var crop = ProfileGeometry.ToScreen(active.Region.Bounds, local);
                if (!local.Contains(crop)) { ObserveSource(active.Region.Id, null, active.CaptureBounds, now, observationId, "frame_missing"); continue; }
                using var source = frame.Clone(crop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var earlyTimer=Stopwatch.StartNew();long beforeRevision=active.Revision;
                if(SameSourcePixels(source,active.Image))
                {
                    if (HasTrackedDialogueBody(active, active.Decision) && !active.Suspended)
                        active.SameDialogueBodyCapture = observationId;
                    DiagnosticLog.Write("translation.early_observation",new {region_id=active.Region.Id,capture_id=observationId,
                        participated=false,reason="source_pixels_unchanged",template_bytes=active.Region.BorderTemplate.Length,
                        bounds=crop,revision=active.Revision,elapsed_ms=earlyTimer.Elapsed.TotalMilliseconds},active.Operation);
                    continue;
                }
                var previousGraphics=matchedGraphics;var previousBackgrounds=matchedBackgrounds;
                try
                {
                    var backgrounds=new List<(Rectangle Bounds,GraphicSample Sample)>();
                    long searchStarted=Stopwatch.GetTimestamp();
                    var graphics=GraphicExclusion.FindInCrop(source,profile,frame.Size,(bounds,sample)=>backgrounds.Add((bounds,sample)),observationId,foregroundOnly:true);
                    // 2026-10-31 Steve Peng：補實際呼叫來源，避免把不同crop／owner的圖元搜尋誤算為重複。
                    if(DiagnosticLog.Current?.Enabled==true)
                        DiagnosticLog.Write("analysis.node",new {action="graphic.root_search",capture_id=observationId,region_id=active.Region.Id,
                            elapsed_ms=Stopwatch.GetElapsedTime(searchStarted).TotalMilliseconds,outcome="completed",
                            parameters=new {caller="early_auto",method="FindInCrop",crop_bounds=crop,reference_size=frame.Size,
                                foreground_only=true,search_bounds=(Rectangle?)null,policy=graphicPolicy,revision=active.Revision,
                                background_callback=true,backgrounds=backgrounds.Count,matches=graphics.Count,reuse="not_applied"}});
                    graphics.AddRange(earlyLocalRuns.Select(b => Rectangle.Intersect(b, crop)).Where(b => b.Width > 0 && b.Height > 0)
                        .Select(b => new Rectangle(b.X - crop.X, b.Y - crop.Y, b.Width, b.Height)));
                    // 2026-11-29 Steve Peng：完整偵測後才確認續頁箭頭會來不及，提早撤窗已發生。
                    // 同尺寸的已確認正文只提供搜尋位置；保護範圍一律取自這次擷取的輪廓與留白。
                    if (HasTrackedDialogueBody(active,active.Decision) && active.ObservationViewport.Size==viewport.Size)
                    {
                        var marker=InlineDialoguePageTriangle(frame,crop,active.CurrentGeometry,active.Region.BackgroundTolerance);
                        if (!marker.IsEmpty)
                        {
                            marker.Offset(-crop.X,-crop.Y);
                            graphics.Add(marker);
                            DiagnosticLog.Write("region.early_dialogue_page_triangle",new {region_id=active.Region.Id,
                                capture_id=observationId,marker},active.Operation);
                        }
                    }
                    var screen=new Rectangle(viewport.X+crop.X,viewport.Y+crop.Y,crop.Width,crop.Height);
                    matchedGraphics=graphics.Select(b=>new Rectangle(screen.X+b.X,screen.Y+b.Y,b.Width,b.Height)).ToArray();
                    matchedBackgrounds=backgrounds.Select(m=>(new Rectangle(screen.X+m.Bounds.X,screen.Y+m.Bounds.Y,m.Bounds.Width,m.Bounds.Height),m.Sample)).ToArray();
                    ObserveSource(active.Region.Id,(Bitmap)source.Clone(),screen,now,observationId,null,provisionalEarly:true);
                    // 提前安裝當前來源後，不能再以新基準誤判全圖未變；原準則已失效時仍強制原完整重找。
                    if(active.Revision!=beforeRevision||active.Feature?.HasText!=true)
                    {
                        DetectionRefreshRequired=true;
                        // 早觀察已換成新圖，不能拿這份新基準讓舊來源以unchanged fallback自行復權；須再通過當輪NN。
                        allowedAutomaticStates.Remove(active);RefreshAutomaticIds();
                    }
                    DiagnosticLog.Write("translation.early_observation",new {region_id=active.Region.Id,capture_id=observationId,
                        participated=true,reason="current_source_observed",template_bytes=active.Region.BorderTemplate.Length,bounds=screen,
                        previous_revision=beforeRevision,revision=active.Revision,has_text=active.Feature?.HasText==true,active.Suspended,
                        source_capture_id=active.LastCaptureId,source_hash=active.ObservationHash,hash_kind="existing_observation_content_hash",source_ink=active.InkEvidence,
                        source_mapping=active.MappingEvidence,elapsed_ms=earlyTimer.Elapsed.TotalMilliseconds},active.Operation);
                }
                finally{matchedGraphics=previousGraphics;matchedBackgrounds=previousBackgrounds;}
            }
            var present = new HashSet<State>();
            // 2026-10-18 Steve Peng：手動登錄原先等待全圖 NN，選單定位與來源歸屬也引用全圖群組。
            // 改用各自框內原圖、既有文字分析及圖元搜尋；只暫存本輪矩形與樣本參照，不保存額外影格。
            var manuals = states.Where(s => !s.Region.AutomaticallyDetected && s.Region.Enabled &&
                (!adaptiveShopOnly || ShopPanelLayout.IsAdaptive(s.Region))).ToArray();
            // 2026-10-21 Steve Peng：舊流程只在保存座標裁切手動外框；改在完整當前畫面找幾何候選，再用手動樣本驗證特徵。
            var manualProfiles = profile.Regions.Where(r => !r.AutomaticallyDetected &&
                (!adaptiveShopOnly || ShopPanelLayout.IsAdaptive(r))).ToArray();
            double borderCandidatesMs = 0;
            List<TranslationRegion> borderCandidates = null;
            bool manualViewportChanged = lastManualViewportSize != frame.Size;
            if (manualViewportChanged)
            {
                locatedManualFrames.Clear();
                nextManualSearch.Clear();
                lastManualViewportSize = frame.Size;
            }
            var manualViews = new Dictionary<string, TranslationRegion>(StringComparer.Ordinal);
            // 2026-11-01 Steve Peng：多個登錄框只共用本幀共同候選的RGB取樣／邊緣，不共用定位或接受決定。
            // 表不存欄位，返回ObserveFrame即失去參照；單一登錄及其他呼叫者維持原路，不新增跨capture快取。
            var candidateEdges=manualProfiles.Length>1?new Dictionary<(Bitmap Frame,Rectangle Bounds),byte[]>():null;
            var recoveredTextCrops = new Dictionary<string, Rectangle>();
            void FindManualBorders()
            {
                if (borderCandidates != null) return;
                long searchStarted = Stopwatch.GetTimestamp();
                borderCandidates = SceneRegionDetector.Detect(frame, geometryOnly: true);
                borderCandidatesMs = Stopwatch.GetElapsedTime(searchStarted).TotalMilliseconds;
            }
            long manualLocateStarted=candidateEdges==null?0:Stopwatch.GetTimestamp();
            foreach (var region in manualProfiles)
            {
                var box = ProfileGeometry.ToScreen(region.Bounds, local);
                bool hasBorderTemplate = region.BorderTemplate?.Length > 0;
                // 2026-10-22 Steve Peng：原本所有手動區域先檢查舊座標，移動後外框搜尋無法執行。
                // 有外框樣本時改由當前畫面比對；無外框的手動區域仍沿用原座標範圍。
                Rectangle text;
                ShopPanelLayout.Layout shop = null;
                if (ShopPanelLayout.IsAdaptive(region))
                {
                    long started = Stopwatch.GetTimestamp();
                    var state = manuals.FirstOrDefault(manual => manual.Region.Id == region.Id);
                    shop = manualViewportChanged ? null : ShopPanelLayout.Track(frame, region, state?.ShopLayout);
                    bool tracked = shop != null;
                    if (!tracked)
                    {
                        FindManualBorders();
                        shop = ShopPanelLayout.Find(frame, region, borderCandidates);
                    }
                    if (state != null && shop != null) state.ShopLayout = shop;
                    DiagnosticLog.Write("analysis.node", new { action = "manual.shop_layout", capture_id = observationId,
                        region_id = region.Id, elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        outcome = shop == null ? "not_located" : tracked ? "tracked" : "located", parameters = shop });
                    if (shop == null)
                    {
                        locatedManualFrames.Remove(region.Id);
                        continue;
                    }
                    locatedManualFrames[region.Id] = box = shop.Frame;
                    text = shop.Names;
                }
                else if (hasBorderTemplate)
                {
                    // 2026-10-26 Steve Peng：有效登錄視窗提供當前相對尺寸，不能將其他小框縮放成同一手動來源。
                    Size? expectedSize=profile.ClientAspectRatio>0?box.Size:null;
                    long locateStarted=Stopwatch.GetTimestamp();
                    bool previouslyLocated = locatedManualFrames.TryGetValue(region.Id, out var previousBox);
                    text = Rectangle.Empty;
                    var restored = LatestRowCheck?.Invoke(region.Id);
                    var restoring = restored?.CaptureId == observationId && restored.Probe.Epoch == visibilityEpoch &&
                        !restored.RestoredMenuBody.IsEmpty && manuals.Any(state => state.Region.Id == region.Id &&
                            state.Revision == restored.Probe.Revision);
                    bool located = restoring || previouslyLocated && RegionBorderDetector.TryValidateTrackedLocation(frame, region, previousBox, out text);
                    string locatePath = located ? "tracked_native_corners" : "search_deferred";
                    if (restoring)
                    {
                        box = restored.Probe.Source;
                        text = restored.RestoredMenuBody;
                        locatePath = "restored_menu_native_corners";
                    }
                    else if (located && previouslyLocated) box = previousBox;
                    if (!located && (previouslyLocated || manualViewportChanged || !nextManualSearch.TryGetValue(region.Id, out var searchAt) || now >= searchAt))
                    {
                        FindManualBorders();
                        locatePath = "full_search";
                        nextManualSearch[region.Id] = now.AddMilliseconds(Math.Clamp(profile.FullDiscoveryIntervalMs, 1000, 2000));
                        located = RegionBorderDetector.TryLocateAnywhere(frame, region, borderCandidates, out box, out text, out _,
                            expectedSize, observationId, candidateEdges);
                    }
                    if (located) locatedManualFrames[region.Id] = box;
                    else locatedManualFrames.Remove(region.Id);
                    if (DiagnosticLog.Current?.Enabled == true)
                        DiagnosticLog.Write("analysis.node",new {action="manual.locate",capture_id=observationId,region_id=region.Id,
                            elapsed_ms=Stopwatch.GetElapsedTime(locateStarted).TotalMilliseconds,outcome=located?"located":"not_located",
                            parameters=new {expected_size=expectedSize,box,text_bounds=text,path=locatePath,candidate_count=borderCandidates?.Count??0}});
                    if (!located)
                    {
                        var previous = manuals.FirstOrDefault(s => s.Region.Id == region.Id);
                        if (previous?.ObservationMenuTextAreas is not { Length: > 0 }) continue;
                        box = previous.CaptureBounds;
                        box.Offset(-viewport.X, -viewport.Y);
                        if (!local.Contains(box)) continue;
                        using var samePosition = frame.Clone(box, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        var priorText = previous.TextCrop;
                        if (!WatchedMenuTextUnchanged(previous, samePosition, priorText, previous.Bounds, null)) continue;
                        text = priorText;
                        text.Offset(box.Location);
                        recoveredTextCrops.Add(region.Id, priorText);
                        DiagnosticLog.Write("region.menu_text_recovered", new { capture_id = observationId, region_id = region.Id }, previous.Operation);
                    }
                }
                else
                {
                    if (!local.Contains(box)) continue;
                    text = RegionBorderDetector.TextRectangle(region, box);
                }
                var view = CloneRegion(region);
                view.Bounds = ProfileGeometry.ToRelative(box, local);
                view.TextBounds = ProfileGeometry.ToRelative(text, box);
                if (shop != null)
                {
                    view.RowEdges = ShopPanelLayout.RowEdges(shop.Count);
                    view.CursorWidth = 0;
                }
                manualViews[region.Id] = view;
            }
            if (DiagnosticLog.Current?.Enabled == true)
                DiagnosticLog.Write("analysis.node", new { action = "manual.border_candidates", capture_id = observationId,
                    elapsed_ms = borderCandidatesMs,
                    outcome = borderCandidates == null ? "not_needed" : "searched",
                    parameters = new { input_width = frame.Width, input_height = frame.Height, geometry_only = true,
                        manual_profiles = manualProfiles.Length, candidate_count = borderCandidates?.Count ?? 0 } });
            if(candidateEdges!=null&&DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("analysis.node",new {action="manual.locate_all",capture_id=observationId,
                    elapsed_ms=Stopwatch.GetElapsedTime(manualLocateStarted).TotalMilliseconds,outcome="completed",
                    parameters=new {manual_profiles=manualProfiles.Length,candidate_count=borderCandidates?.Count??0,
                        located_views=manualViews.Count,shared_candidate_entries=candidateEdges?.Count??0,
                        cache_scope="current_observe_frame",source_width=frame.Width,source_height=frame.Height}});
            var gridOwners = new Dictionary<string, (Rectangle Frame, Rectangle Crop, RectangleF[] Items)>();
            var manualMatches = new Dictionary<State, (IReadOnlyList<Rectangle> Graphics,
                IReadOnlyList<(Rectangle Bounds, GraphicSample Sample)> Backgrounds)>();
            var manualCandidates = manualViews.Values.Select(v => new DetectedText { Bounds = ProfileGeometry.ToScreen(v.Bounds, local), Score = 1 }).ToArray();
            var manualLocalRuns = localGraphicOptions.Mode != GraphicExclusionMode.Off && manualCandidates.Length > 0
                ? EvaluateLocalGraphics(frame, manualCandidates).ExclusionRuns.Select(r => r.Bounds).ToArray() : Array.Empty<Rectangle>();
            var manualGroups = new List<TranslationRegion>();
            foreach (var manual in manuals)
            {
                present.Add(manual);
                var rowCheck = LatestRowCheck?.Invoke(manual.Region.Id);
                if (rowCheck?.CaptureId >= observationId && rowCheck.Probe.Revision == manual.Revision &&
                    rowCheck.Probe.Epoch == visibilityEpoch && !rowCheck.Foreground.IsEmpty)
                    coveredMenus[manual] = rowCheck.Foreground;
                // 前景幀可能在完整分析前被取代。恢復仍需當幀原框及正文，並經原流程繪製。
                if (rowCheck?.CaptureId == observationId && rowCheck.Probe.Revision == manual.Revision &&
                    rowCheck.Probe.Epoch == visibilityEpoch && !rowCheck.RestoredMenuBody.IsEmpty &&
                    !manual.ForegroundOccluded && manual.Lines != null)
                {
                    manual.Suspended = true;
                }
                if (coveredMenus.TryGetValue(manual, out var foreground))
                {
                    SuspendForForeground(manual, observationId, foreground);
                    continue;
                }
                if (!manualViews.TryGetValue(manual.Region.Id, out var view))
                {
                    var missing = ProfileGeometry.ToScreen(manual.Region.Bounds, local);
                    manual.ForegroundOccluded=false;
                    ObserveSource(manual.Region.Id, null,
                        new Rectangle(viewport.X + missing.X, viewport.Y + missing.Y, missing.Width, missing.Height),
                        now, observationId, "manual_frame_not_found");
                    continue;
                }
                var box = ProfileGeometry.ToScreen(view.Bounds, local);
                using var source = frame.Clone(box, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var backgrounds = new List<(Rectangle Bounds, GraphicSample Sample)>();
                long searchStarted=Stopwatch.GetTimestamp();
                var graphics = GraphicExclusion.FindInCrop(source, profile, frame.Size,
                    (bounds, sample) => backgrounds.Add((bounds, sample)), observationId,foregroundOnly:true);
                if(DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("analysis.node",new {action="graphic.root_search",capture_id=observationId,region_id=manual.Region.Id,
                        elapsed_ms=Stopwatch.GetElapsedTime(searchStarted).TotalMilliseconds,outcome="completed",
                        parameters=new {caller="manual",method="FindInCrop",crop_bounds=box,reference_size=frame.Size,
                            foreground_only=true,search_bounds=(Rectangle?)null,policy=graphicPolicy,revision=manual.Revision,
                            background_callback=true,backgrounds=backgrounds.Count,matches=graphics.Count,reuse="not_applied"}});
                if (localGraphicOptions.Mode != GraphicExclusionMode.Off)
                {
                    // 手動登錄依目前整區原圖分析；安全孔使用逐列 footprint，不能整框清除圖元旁文字。
                    graphics.AddRange(manualLocalRuns.Select(b => Rectangle.Intersect(b, box)).Where(b => b.Width > 0 && b.Height > 0)
                        .Select(b => new Rectangle(b.X - box.X, b.Y - box.Y, b.Width, b.Height)));
                }
                var screen = new Rectangle(viewport.X + box.X, viewport.Y + box.Y, box.Width, box.Height);
                manualMatches[manual] = (graphics.Select(b => new Rectangle(screen.X + b.X, screen.Y + b.Y, b.Width, b.Height)).ToArray(),
                    backgrounds.Select(m => (new Rectangle(screen.X + m.Bounds.X, screen.Y + m.Bounds.Y,
                        m.Bounds.Width, m.Bounds.Height), m.Sample)).ToArray());
                // 2026-10-31 Steve Peng：總登錄數曾使本幀唯一／不相交的對話重跑完整文字歸屬分析。
                // 只有當前有效內框能競爭同一來源時才預分析對話；選單及原owner排序、正式來源分析不變。
                var viewInner=RegionBorderDetector.TextRectangle(view,box);
                bool competingSource=view.Kind!=RegionKind.Dialogue||manualViews.Values.Any(other=>other.Enabled&&other.Id!=view.Id&&
                    viewInner.IntersectsWith(RegionBorderDetector.TextRectangle(other,ProfileGeometry.ToScreen(other.Bounds,local))));
                if (manuals.Length > 1 && competingSource && RegionBorderDetector.TryLocate(source, view, out _, out var inner, out _))
                {
                    view.MatchedGraphics = graphics.Select(b => Rectangle.Intersect(b, inner))
                        .Where(b => b.Width > 0 && b.Height > 0).Select(b => ProfileGeometry.ToRelative(b, inner)).ToArray();
                    using var text = source.Clone(inner, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    RegionChangeDetector.Feature AnalyzeText()
                    {
                        var raw = RegionChangeDetector.Analyze(text, view, monitored: true);
                        return TextRegionMap.SelectDetected(RegionChangeDetector.WithoutKnownCursors(raw, view), view, raw,
                            monitoredImage: text, monitoredFrame: (source, inner), diagnosticCaptureId: observationId);
                    }
                    bool sharesDialogue = view.Kind == RegionKind.Menu && !view.ShopItemNames &&
                        view.ColumnEdges.Count > 3 && view.RowEdges.Count > 2 &&
                        manualViews.Values.Any(other => other.Kind == RegionKind.Dialogue &&
                            SceneRegionDetector.SimilarBounds(box, ProfileGeometry.ToScreen(other.Bounds, local)));
                    float registeredCursor = view.CursorWidth;
                    if (sharesDialogue) view.CursorWidth = 0;
                    var feature = AnalyzeText();
                    // 2026-11-17 Steve Peng：同框道具選單的舊游標帶可蓋過多欄文字。
                    // 先用當幀字形確認分格，再以最左文字邊界限制這次預留；沒有格位證據時照原設定分析。
                    // 只修改當次 view，登錄資料和其他選單／快捷路徑保持原設定。
                    if (sharesDialogue && feature?.HasText == true &&
                        RegisteredGridItems(text, view, feature, observationId, out var gridRows, out var indicator) is { } items)
                    {
                        view.CursorWidth = Math.Min(registeredCursor, items.Where(item => !item.IsEmpty).Min(item => item.Left));
                        view.RegisteredGridRows = gridRows;
                        gridOwners.Add(view.Id, (box, inner, items));
                        if (!indicator.IsEmpty)
                        {
                            indicator.Offset(screen.X + inner.X, screen.Y + inner.Y);
                            var tracked = manualMatches[manual];
                            manualMatches[manual] = (tracked.Graphics.Append(indicator).ToArray(), tracked.Backgrounds);
                        }
                        DiagnosticLog.Write("region.registered_grid_confirmed", new { capture_id = observationId,
                            region_id = view.Id, bounds = box, columns = view.ColumnEdges.Count - 1,
                            registered_cursor_width = registeredCursor, active_cursor_width = view.CursorWidth });
                    }
                    else if (sharesDialogue && registeredCursor > 0)
                    {
                        view.CursorWidth = registeredCursor;
                        feature = AnalyzeText();
                    }
                    if (feature?.HasText == true)
                    {
                        var body = new Rectangle(box.X + inner.X, box.Y + inner.Y, inner.Width, inner.Height);
                        manualGroups.Add(new TranslationRegion { Id = view.Id, Kind = view.Kind,
                            Bounds = ProfileGeometry.ToRelative(body, local),
                            DetectorSafeAreas = (feature.SafeAreas ?? feature.TextAreas ?? Array.Empty<RectangleF>()).ToList() });
                    }
                }
            }
            if (gridOwners.Count > 0)
                manualGroups.RemoveAll(group => group.Kind == RegionKind.Dialogue &&
                    gridOwners.Values.Any(grid => SceneRegionDetector.SimilarBounds(grid.Frame, ProfileGeometry.ToScreen(manualViews[group.Id].Bounds, local))));
            long ownersStarted=Stopwatch.GetTimestamp();
            var manualOwners = SelectManualSourceOwners(manualViews.Values.ToArray(), manualGroups, local, frame);
            if (DiagnosticLog.Current?.Enabled == true)
                DiagnosticLog.Write("analysis.node",new {action="manual.select_owners",capture_id=observationId,
                    elapsed_ms=Stopwatch.GetElapsedTime(ownersStarted).TotalMilliseconds,outcome="completed",
                    parameters=new {views=manualViews.Count,groups=manualGroups.Count,owners=manualOwners.Count,viewport}});
            foreach (var manual in manuals)
            {
                matchedGraphics = manualMatches.TryGetValue(manual, out var matches) ? matches.Graphics : Array.Empty<Rectangle>();
                matchedBackgrounds = manualMatches.ContainsKey(manual) ? matches.Backgrounds : Array.Empty<(Rectangle, GraphicSample)>();
                if (!manualViews.TryGetValue(manual.Region.Id, out var view)) continue;
                var box = ProfileGeometry.ToScreen(view.Bounds, local);
                if (!manualOwners.Contains(manual.Region.Id))
                {
                    manual.ForegroundOccluded=false;
                    ObserveSource(manual.Region.Id, null, new Rectangle(viewport.X + box.X, viewport.Y + box.Y, box.Width, box.Height),
                        now, observationId, "manual_source_owned_elsewhere");
                }
                else
                {
                    // 2026-11-09 Steve Peng：當前另一個登錄面板的獨立文字、外框和跨界線段都成立才限制背景選單。
                    // 現有畫面以整個選單提交；保留原列槽與譯文，暫停這一區的繪製／送圖，不觀察前景像素為選單正文。
                    if (view.Kind == RegionKind.Menu && manualGroups.Count > 1)
                    {
                        var menuBody = RegionBorderDetector.TextRectangle(view, box);
                        bool covered=false;
                        foreach (var candidate in manualGroups)
                        {
                            if (candidate.Id == view.Id || !manualOwners.Contains(candidate.Id) ||
                                recoveredTextCrops.ContainsKey(candidate.Id) ||
                                !manualViews.TryGetValue(candidate.Id, out var frontView) ||
                                frontView.BorderTemplate?.Length is not > 0) continue;
                            var outer = ProfileGeometry.ToScreen(frontView.Bounds, local);
                            var body = ProfileGeometry.ToScreen(candidate.Bounds, local);
                            if (!CrossesMenu(box, menuBody, outer) || !HasForegroundRule(frame, menuBody, outer, body)) continue;
                            covered=true;
                            SuspendForForeground(manual, observationId, Rectangle.Intersect(menuBody, outer));
                            break;
                        }
                        if (covered) continue;
                    }
                    manual.ForegroundOccluded=false;
                    Rectangle? menuCrop = recoveredTextCrops.TryGetValue(manual.Region.Id, out var recovered) ? recovered : null;
                    if (ShopPanelLayout.IsAdaptive(view))
                    {
                        // 2026-11-15 Steve Peng：只更新本次監看的副本。已送請求保有各自的圖片、列槽和快取身分。
                        manual.Region = view;
                        menuCrop = RegionBorderDetector.TextRectangle(view, new Rectangle(Point.Empty, box.Size));
                    }
                    var grid = gridOwners.GetValueOrDefault(view.Id);
                    ObserveCurrentSource(manual, frame, box, viewport, now, observationId, true,
                        verifiedMenuCrop: grid.Items == null ? menuCrop : grid.Crop, manualView: view, verifiedGridItems: grid.Items);
                }
            }
            // 2026-11-01 Steve Peng：先量當幀手動來源確認後仍等待完整自動分析的時間。
            // 只讀既有資格，不再次觀察來源、不算穩定、不派發；未驗證早接收前維持原順序。
            var completedManual = flight;
            if (completedManual != null && !completedManual.State.Region.AutomaticallyDetected &&
                completedManual.State.Region.Kind == RegionKind.Dialogue)
            {
                long checkpoint = Stopwatch.GetTimestamp();
                var current = completedManual.State;
                bool completed = completedManual.Task.IsCompleted;
                bool ownerConfirmed = manualOwners.Contains(current.Region.Id);
                bool currentCapture = current.LastCaptureId == observationId;
                bool cancelled = completedManual.Cancellation.IsCancellationRequested;
                bool paintConfirmed = !current.RetryPaintEvidence && current.Region.ConfirmedPaintAreas?.Count > 0;
                bool eligible = completed && ownerConfirmed && currentCapture && !lifetime.IsCancellationRequested &&
                    !cancelled && current.Region.Enabled && !current.Suspended && current.Feature?.HasText == true &&
                    current.Revision == completedManual.Revision && paintConfirmed &&
                    current.InkEvidence != null && current.MappingEvidence != null;
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node", new { action="manual.reply_checkpoint",capture_id=observationId,
                        region_id=current.Region.Id,elapsed_ms=Stopwatch.GetElapsedTime(checkpoint).TotalMilliseconds,
                        checkpoint_timestamp=checkpoint,outcome=eligible?"eligible":"deferred",
                        parameters=new {completed,eligible,owner_confirmed=ownerConfirmed,current_capture=currentCapture,
                            source_revision=current.Revision,request_revision=completedManual.Revision,
                            geometry_version=current.GeometryVersion,bounds=current.Bounds,frame_bounds=current.FrameBounds,
                            cancelled,lifetime_cancelled=lifetime.IsCancellationRequested,has_text=current.Feature?.HasText==true,
                            suspended=current.Suspended,paint_confirmed=paintConfirmed,observations=current.MatchingObservationCount,
                            ready_timestamp=Volatile.Read(ref completedManual.ReadyTimestamp),finish_before_automatic=false}},
                        completedManual.Operation);
            }
            if (!profile.AutoDetectRegions)
            {
                ObserveGeometryDiagnostics(frame.Size, observationId, manualPaintDetections,
                    manualProfiles.Select(r => manualViews.TryGetValue(r.Id, out var view) ? view : r).ToArray());
                return;
            }
            // 變動範圍與字高以原圖確認；不能使用稍後清除圖元的 NN 專用副本。
            AutomaticDetectionAreas = AutomaticDetectionChangeAreas(frame);
            // 2026-11-02 Steve Peng：舊局部檢查會一直重用舊框，忽略遠處新出現的區域。
            // 依遊戲設定低頻要求完整發現；成功完成前不推進時間，局部逐幀監看及來源像素維持原樣。
            if (!lastFullDiscoveryAt.HasValue || now < lastFullDiscoveryAt.Value ||
                (now - lastFullDiscoveryAt.Value).TotalMilliseconds >= profile.FullDiscoveryIntervalMs)
                AutomaticDetectionAreas = Array.Empty<(Rectangle, int)>();
            var graphicTimer = Stopwatch.StartNew();
            var localBackgrounds = new List<(Rectangle Bounds, GraphicSample Sample)>();
            // 2026-10-19 Steve Peng：已有有效文字時共用既有字元觀察域，原字消失或重找仍維持完整搜尋。
            // 只限制模板掃描位置；完整縮放相位、圖元特徵與手動框內搜尋維持原流程。
            Rectangle? graphicSearchBounds = !DetectionRefreshRequired && AutomaticDetectionAreas?.Count > 0
                ? AutomaticDetectionAreas.Select(a => Rectangle.Intersect(Rectangle.Inflate(a.Bounds, a.Padding, a.Padding), local))
                    .Aggregate(Rectangle.Union) : null;
            var localGraphics = GraphicExclusion.Find(frame, profile, (box, sample) => localBackgrounds.Add((box, sample)), observationId,
                searchBounds: graphicSearchBounds,foregroundOnly:true);
            if(DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("analysis.node",new {action="graphic.root_search",capture_id=observationId,
                    elapsed_ms=graphicTimer.Elapsed.TotalMilliseconds,outcome="completed",
                    parameters=new {caller="automatic_full",method="Find",crop_bounds=local,reference_size=frame.Size,
                        foreground_only=true,search_bounds=graphicSearchBounds,policy=graphicPolicy,
                        background_callback=true,backgrounds=localBackgrounds.Count,matches=localGraphics.Count,reuse="not_applied"}});
            matchedGraphics = localGraphics.Select(b => new Rectangle(viewport.X + b.X, viewport.Y + b.Y, b.Width, b.Height)).ToArray();
            matchedBackgrounds = localBackgrounds.Select(m => (new Rectangle(viewport.X + m.Bounds.X, viewport.Y + m.Bounds.Y,
                m.Bounds.Width, m.Bounds.Height), m.Sample)).ToArray();
            if (localGraphics.Count > 0) DiagnosticLog.Write("region.graphic_matched", new { game_id = profile.Id,
                capture_id = observationId, matches = localGraphics.Count, templates = profile.ExcludedGraphics.Count,
                paired_backgrounds = localBackgrounds.Count, match_ms = graphicTimer.Elapsed.TotalMilliseconds });
            var knownCursorMasks = new List<Rectangle>();
            foreach (var saved in manualProfiles.Where(r=>r.CursorFeatures?.Count>0))
            {
                if(!manualViews.TryGetValue(saved.Id,out var view))continue;
                var currentBounds=ProfileGeometry.ToScreen(view.Bounds,local);
                var currentText=ProfileGeometry.ToScreen(view.TextBounds,currentBounds);
                var savedBounds=ProfileGeometry.ToScreen(saved.Bounds,local);
                var savedText=ProfileGeometry.ToScreen(saved.TextBounds,savedBounds);
                if(!local.Contains(currentText)||!savedBounds.Contains(savedText)||currentText.Width<=0||currentText.Height<=0||
                    savedText.Width<=0||savedText.Height<=0)continue;
                view.CursorFeatures=CursorFeaturesInCrop(saved.CursorFeatures,savedText,currentText);
                if(view.CursorFeatures.Count==0)continue;
                using var text=frame.Clone(currentText,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var raw=RegionChangeDetector.Analyze(text,view,monitored:true);
                var without=RegionChangeDetector.WithoutKnownCursors(raw,view);
                if(raw?.Pixels==null||without?.Pixels==null||raw.Width<=0||raw.Height<=0)continue;
                for(int y=0;y<raw.Height;y++)
                {
                    int start=-1;
                    for(int x=0;x<=raw.Width;x++)
                    {
                        bool removed=x<raw.Width&&raw.Pixels[y*raw.Width+x]!=0&&without.Pixels[y*raw.Width+x]==0;
                        if(removed&&start<0)start=x;
                        if(!removed&&start>=0)
                        {
                            int left=currentText.Left+(int)((long)start*currentText.Width/raw.Width);
                            int right=currentText.Left+(int)Math.Ceiling((double)x*currentText.Width/raw.Width);
                            int top=currentText.Top+(int)((long)y*currentText.Height/raw.Height);
                            int bottom=currentText.Top+(int)Math.Ceiling((double)(y+1)*currentText.Height/raw.Height);
                            var mask=Rectangle.Intersect(Rectangle.FromLTRB(left,top,right,bottom),currentText);
                            if(mask.Width>0&&mask.Height>0)knownCursorMasks.Add(mask);
                            start=-1;
                        }
                    }
                }
            }
            // 2026-10-09 Steve Peng：事後挖洞仍讓圖元干擾 detector 邊界；辨識專用副本先去掉已驗證圖元。
            // 原圖仍供外框、文字像素、快取、送圖及預覽；副本只存活於本次同步 detection。
            IReadOnlyList<DetectedText> detectorBoxes;
            double normalizationMs = 0;
            // 2026-11-01 Steve Peng：只記錄主 NN 當次實際輸入契約，不改刷新／快取或排圖元次序。
            bool requestedRefresh = DetectionRefreshRequired;
            var requestedAreas = AutomaticDetectionAreas;
            long detectorStarted = Stopwatch.GetTimestamp();
            FramePreparationMs=frameTimer.Elapsed.TotalMilliseconds;
            var detectorTimer = Stopwatch.StartNew();
            bool normalizeGraphics=detectText!=null&&(localGraphics.Count>0||knownCursorMasks.Count>0);
            long normalizeStarted=normalizeGraphics?Stopwatch.GetTimestamp():0;
            using var detectorFrame=normalizeGraphics?(Bitmap)frame.Clone():null;
            var detectorInput=detectorFrame??frame;
            if (normalizeGraphics)
            {
                using(var graphics=Graphics.FromImage(detectorFrame))foreach(var box in localGraphics)graphics.FillRectangle(Brushes.Black,box);
                GraphicExclusion.Normalize(detectorFrame, local, localBackgrounds);
                using(var graphics=Graphics.FromImage(detectorFrame))foreach(var box in knownCursorMasks)graphics.FillRectangle(Brushes.Black,box);
                normalizationMs = Stopwatch.GetElapsedTime(normalizeStarted).TotalMilliseconds;
            }
            mainFreshFullFrame = null;
            detectorBoxes=detectText?.Invoke(detectorInput);
            // 2026-11-20 Steve Peng：原本待確認區會再推論同幀同 RGB 全圖。
            // 僅在主偵測真的用當幀原圖且未裁黑邊時留本方法內的結果，保留各區自己的畫權核對。
            IReadOnlyList<DetectedText> freshRawPaint = !normalizeGraphics &&
                localGraphicOptions.Mode != GraphicExclusionMode.Apply && ReferenceEquals(detectorBoxes, mainFreshFullFrame)
                ? mainFreshFullFrame : null;
            mainFreshFullFrame = null;
            // 目前 detector 每次真正推論都處理完整 frame；局部區域只決定能否重用先前結果。
            if (detectText != null && !SourceFrameUnchanged)
                lastFullDiscoveryAt = now;
            if (!SourceFrameUnchanged) DetectionRefreshRequired = false;
            double detectorMs = detectorTimer.Elapsed.TotalMilliseconds;
            if (DiagnosticLog.Current?.Enabled == true)
            {
                long detectorFinished = Stopwatch.GetTimestamp();
                DiagnosticLog.Write("analysis.node", new { action="detector.main_request",capture_id=observationId,
                    started_timestamp=detectorStarted,finished_timestamp=detectorFinished,stopwatch_frequency=Stopwatch.Frequency,
                    elapsed_ms=Stopwatch.GetElapsedTime(detectorStarted,detectorFinished).TotalMilliseconds,
                    boxes=detectorBoxes?.Count,outcome=detectText==null?"not_called":"completed",
                    parameters=new {consumer="automatic_discovery",input_kind=detectText==null?"not_called":
                        normalizeGraphics?"graphics_removed_rgb_full_frame":"raw_rgb_full_frame",
                        source_invalidated=requestedRefresh,change_areas_state=requestedAreas==null?"null":requestedAreas.Count==0?"empty":"present",
                        change_area_count=requestedAreas?.Count,change_areas=requestedAreas?.Select(a=>new{a.Bounds,a.Padding}).ToArray(),
                        source_width=frame.Width,source_height=frame.Height,pixel_format=frame.PixelFormat.ToString(),
                        options_fingerprint=profile.Detector.Fingerprint,graphics=localGraphics.Count,cursor_masks=knownCursorMasks.Count,
                        normalization_ms=normalizationMs,reused_frame=SourceFrameUnchanged}});
            }
            // 只排除完整落在已驗證圖元內的模型框；碰到文字的混合行保留，後續共用遮罩挖洞。
            if (detectorBoxes != null && localGraphics.Count > 0)
                detectorBoxes = detectorBoxes.Where(d => !localGraphics.Any(b => b.Contains(d.Bounds))).ToArray();
            if (detectorBoxes != null && localGraphicOptions.Mode != GraphicExclusionMode.Off)
            {
                var evidence = EvaluateLocalGraphics(frame, detectorBoxes);
                detectorBoxes = evidence.Detections;
                localGraphics.AddRange(evidence.ExclusionRuns.Select(r => r.Bounds));
                matchedGraphics = localGraphics.Select(b => new Rectangle(viewport.X + b.X, viewport.Y + b.Y, b.Width, b.Height)).ToArray();
                // Observe 保留模型原候選；Apply 的 Split 不得沿用排除前的舊分組。
                if (evidence.ExclusionRuns.Count > 0) SourceFrameUnchanged = false;
            }
            // 2026-12-01 Steve Peng：附點回接須同時供區域分組與正式幾何，否則仍會重複送譯欄。
            // 僅採當幀完整成對筆畫的唯一歸屬，不授予畫權、不改原快捷或回覆缺項檢查。
            long accentStarted = Stopwatch.GetTimestamp();
            detectorBoxes = SourceInkRows.RejoinCurrentAccents(frame, detectorBoxes);
            FrameAccentMs = Stopwatch.GetElapsedTime(accentStarted).TotalMilliseconds;
            // 2026-10-15 Steve Peng：舊座標曾在對話外框消失後擋住選單；當前外框成立才排除重疊自動候選。
            // 兩路觀察獨立，停用的已登錄範圍仍按原規則保留優先權；不修改原定義或外框樣本。
            // 2026-10-23 Steve Peng：手動框定位失敗後，全畫面自動搜尋曾接手同一段選單／對話，讓兩種流程混用。
            // 所有已登錄手動框失配時保留已保存範圍作負向 claim；匹配成功仍採目前外觀位置，範圍外自動搜尋照常。
            // ponytail: 失配只排除舊框；移動後須由既有外框特徵匹配成功才排除新位置。
            // 2026-11-15 Steve Peng：購物登錄記的是定位線索。離店後原框沒有占用權，其他文字可照常自動翻譯。
            var missingManualClaims = manualProfiles.Where(r => !ShopPanelLayout.IsAdaptive(r) && !manualViews.ContainsKey(r.Id))
                .Select(r => ProfileGeometry.ToScreen(r.Bounds, local)).ToArray();
            var priorManualClaims = manualViews.Values.Select(r => ProfileGeometry.ToScreen(r.Bounds, local))
                .Concat(missingManualClaims.Where(local.Contains)).ToArray();
            bool manualClaimsUnchanged = priorManualClaims.SequenceEqual(previousManualClaims);
            int candidates = 0;
            // 2026-10-05 Steve Peng：抽樣記錄候選排除原因，保留尺寸／數量而不記錄影像內容。
            bool logFrame = (now - sceneLoggedAt).TotalSeconds >= 5;
            var rejected = new Dictionary<string, int>();
            var rejectedBounds = new List<object>();
            var groupTimer=Stopwatch.StartNew();
            // 2026-12-01 Steve Peng：原group計時同時包含字列修整，無法定位FFIII道具頁尾端耗時。
            // 僅拆出既有步驟的計時；重用條件、輸入、原分組及每次呼叫次數均保持一致。
            bool reuseGroups = detectorBoxes != null && SourceFrameUnchanged && manualClaimsUnchanged && previousSceneRegions != null;
            var groupInputs = detectorBoxes;
            if (!reuseGroups && detectorBoxes != null && !normalizeGraphics && localGraphicOptions.Mode != GraphicExclusionMode.Apply)
            {
                long refineStarted = Stopwatch.GetTimestamp();
                groupInputs = SourceInkRows.Refine(frame, detectorBoxes);
                FrameSourceRefineMs = Stopwatch.GetElapsedTime(refineStarted).TotalMilliseconds;
            }
            var detectedRegions = reuseGroups
                ? previousSceneRegions : detectorBoxes != null ? SceneRegionDetector.FromTrackedDetections(frame,
                    groupInputs,
                    allowedAutomaticStates.Select(s => s.Region).ToArray(), logFrame ? (bounds, reason) =>
                    { rejected.TryGetValue(reason, out int count); rejected[reason] = count + 1; rejectedBounds.Add(new { bounds, reason }); } : null,
                    localGraphics,profile.TextMergeDistanceCharacters,Math.Max(1,profile.AutomaticRegionPolicyVersion),profile.AutoTextExcludeScore)
                : new List<TranslationRegion>();
            if(detectorBoxes!=null)previousSceneRegions=detectedRegions;
            double groupMs = groupTimer.Elapsed.TotalMilliseconds;
            LastGroupBuildMs=groupMs;
            if (DiagnosticLog.Current?.Enabled == true)
                DiagnosticLog.Write("analysis.node",new {action="automatic.group_regions",capture_id=observationId,
                    elapsed_ms=groupMs,outcome="completed",parameters=new {merge_distance_characters=profile.TextMergeDistanceCharacters,
                        policy_version=Math.Max(1,profile.AutomaticRegionPolicyVersion),source_frame_unchanged=SourceFrameUnchanged,
                        manual_claims_unchanged=manualClaimsUnchanged,input_boxes=detectorBoxes?.Count,output_regions=detectedRegions.Count}});
            var manualClaims = priorManualClaims;
            // 2026-10-26 Steve Peng：失配舊選單只碰到前景對話一角，原矩形相交拒收會擋掉整段新正文。
            // 有效手動框仍完整優先；失配負向claim沿既有來源歸屬的全部原子中心判斷，不能接手同一手動來源。
            TextPanelMap claimPanelMap = null;
            bool ClaimedByManual(TranslationRegion candidate)
            {
                if (manualProfiles.Length == 0) return false;
                var bounds=ProfileGeometry.ToScreen(candidate.Bounds,local);
                var atoms=candidate.DetectorSafeAreas?.Where(a=>!a.IsEmpty)
                    .Select(a=>ProfileGeometry.ToScreen(a,RegionBorderDetector.TextRectangle(candidate,bounds))).ToArray();
                return manualViews.Values.Any(view =>
                {
                    // 已判為同框重複登錄的區域沒有來源畫權，也不能阻擋獨立自動候選。
                    if (!manualOwners.Contains(view.Id)) return false;
                    var outer = ProfileGeometry.ToScreen(view.Bounds, local);
                    if (!outer.IntersectsWith(bounds)) return false;
                    if (view.Kind != RegionKind.Menu || outer.Contains(bounds) || atoms?.Length is not > 0) return true;
                    var overlap = Rectangle.Intersect(outer, bounds);
                    var state = manuals.FirstOrDefault(item => item.Region.Id == view.Id);
                    if (state?.LastCaptureId != observationId || state.ObservationMenuTextAreas is not { Length: > 0 } rows)
                        return true;
                    var topRows = rows.Select(row => { row.Offset(outer.Location); return row; })
                        .Where(row => row.Bottom <= overlap.Top && row.Left < overlap.Right && row.Right > overlap.Left)
                        .OrderByDescending(row => row.Bottom);
                    foreach (var row in topRows)
                    {
                        var band = Rectangle.FromLTRB(Math.Max(row.Left, overlap.Left), row.Top,
                            Math.Min(row.Right, overlap.Right), row.Bottom);
                        claimPanelMap ??= new TextPanelMap(frame);
                        if (!claimPanelMap.HasExtendedRuleBetween(band, overlap)) continue;
                        DiagnosticLog.Write("region.foreground_panel_separate", new { capture_id = observationId,
                            menu_id = view.Id, candidate_id = candidate.Id, menu = outer, foreground = bounds, overlap });
                        return false;
                    }
                    return true;
                }) || missingManualClaims
                    .Any(claim=>atoms?.Length>0?atoms.All(a=>claim.Contains(a.Left+a.Width/2,a.Top+a.Height/2)):claim.IntersectsWith(bounds));
            }
            groupTimer.Restart();
            var allDetectedRegions = detectedRegions;
            foreach (var active in allowedAutomaticStates.Where(s=>s.Region.AssociatedNameOnly && s.Image!=null))
            {
                var name=ConfirmNameWithHiddenValue(active,frame,localGraphics);
                if (!name.IsEmpty) visibleAssociatedLabels[active]=name;
            }
            LastMergedRegions = detectedRegions;
            // 2026-11-09 Steve Peng：失配的保存框只供既有負向 claim；未在本幀證實的登錄來源不能把自動列切成兩個 owner。
            ObserveGeometryDiagnostics(frame.Size, observationId, detectorBoxes, detectedRegions.Concat(
                manuals.Where(s => s.LastCaptureId == observationId && s.Image != null && s.Feature?.HasText == true &&
                        manualViews.ContainsKey(s.Region.Id) && manualOwners.Contains(s.Region.Id))
                    .Select(s => manualViews[s.Region.Id])).ToArray());
            // 2026-11-29 Steve Peng：面積太小而被排除的單列數字提示，須先證明真實獨立面板。
            // 原先通過面積門檻的框不做這項額外檢查。與選單保持原有歸屬及數量限制。
            foreach (var candidate in allDetectedRegions.Where(region => region.VerifiedPanelRole == PanelFieldRole.None &&
                region.AutomaticTextScore is double score && score <= profile.AutoTextExcludeScore &&
                score >= profile.AutoTextExcludeScore * .65 && region.DetectorSafeAreas is { Count: 1 }))
                if (CanUseCompactNumberCaption(frame,candidate,local,localGraphics,knownCursorMasks,ref claimPanelMap))
                    candidate.VerifiedPanelRole = PanelFieldRole.CompactNumberCaption;
            Dictionary<State, RegionCursorAnalysis.Observation> retainedMenuSelectors = null;
            long select_geometry = Stopwatch.GetTimestamp();
            var qualifiedSceneRegions = SceneRegionDetector.SelectTranslationRegions(allDetectedRegions, profile.AutoTextExcludeScore,
                SceneRegionDetector.MaximumDetectedRegions);
            if (DiagnosticLog.ObserveBuffer != null)
                DiagnosticLog.Write("analysis.node", new { action = "automatic.select", phase = "geometry",
                    capture_id = observationId, elapsed_ms = Stopwatch.GetElapsedTime(select_geometry).TotalMilliseconds,
                    selected = qualifiedSceneRegions.Count });

            // 2026-10-13 Steve Peng：原先只限當輪候選，舊第三群仍可由 fallback／快取復活。
            // 2026-10-17 Steve Peng：舊單行穩定曾排除本輪新增的第二行；有本輪對應群時優先採用完整新範圍。
            // 只有本輪暫時漏偵測時沿用現有來源，仍計入區塊上限；不改手動區域歸屬。
            var retained = allowedAutomaticStates.Where(s => CanTranslate(s) && s.Image != null && s.Feature?.HasText == true &&
                s.ObservationImage != null && (visibleAssociatedLabels.ContainsKey(s) && !ClaimedByManual(s.Region) ||
                    (!(HasTrackedDialogueBody(s, s.Decision) ? qualifiedSceneRegions : allDetectedRegions)
                    .Any(r=>SameTrackedRegion(s,r,local) ||
                        PendingDialogue(s) && r.Kind == RegionKind.Dialogue &&
                        r.Bounds.Bottom > s.Region.Bounds.Bottom &&
                        r.DetectorSafeAreas?.Count > s.Region.DetectorSafeAreas?.Count &&
                        SameTrackedRegion(s.Region,r,local)) ||
                    RetainsCompleteSource(s)) && RetainsSource(s))).ToArray();
            // 2026-10-29 Steve Peng：原同區新候選少一列時，即使完整來源未變仍會覆寫已顯示的完整區域。
            // 僅沿用同一有效內容的原圖完整 RGB、原安全框與回覆；未確認圖元、範圍外新字或來源改變仍走原處理。
            bool RetainsCompleteSource(State state)
            {
                if (!state.Region.TextOnlyDetection || !state.Region.Enabled || state.Suspended || state.Lines == null ||
                    !state.Lines.Any(line => !string.IsNullOrWhiteSpace(line)) || state.Submitted != state.Revision ||
                    state.ObservationFeature?.HasText != true || state.MatchingObservationCount < 2 ||
                    observationId <= state.LastCaptureId || now < state.LastMatchingCapturedAt ||
                    flight?.State == state || initialCacheBypass.Contains(state) || localGraphicOptions.Mode == GraphicExclusionMode.Apply ||
                    state.Region.AutomaticCachePolicy != AutomaticPolicyFor(state) || state.Region.GraphicPolicy != graphicPolicy ||
                    state.CursorAreas?.Count > 0 || state.Region.IgnoreAreas?.Count > 0 || state.Region.MatchedGraphics?.Count > 0 ||
                    state.Feature?.GraphicAreas?.Count > 0 || state.RawFeature?.GraphicAreas?.Count > 0 || state.Backgrounds?.Count > 0)
                    return false;
                var outer = ProfileGeometry.ToScreen(state.Region.Bounds, local);
                if (!local.Contains(outer) || outer.Width <= 0 || outer.Height <= 0 ||
                    state.ObservationBounds.Size != outer.Size || state.Bounds.Size != outer.Size || ClaimedByManual(state.Region) ||
                    profile.DetectedRegions.Any(r => !r.Enabled && SameTrackedRegion(r, state.Region, local)) ||
                    localGraphics.Any(r => r.IntersectsWith(outer)) || knownCursorMasks.Any(r => r.IntersectsWith(outer)) ||
                    localBackgrounds.Any(b => b.Bounds.IntersectsWith(outer))) return false;
                var related = allDetectedRegions.Where(r => SameTrackedRegion(state, r, local) ||
                    ProfileGeometry.ToScreen(r.Bounds, local).IntersectsWith(outer)).ToArray();
                if (related.Length != 1) return false;
                var partial = related[0];
                var inner = ProfileGeometry.ToScreen(partial.Bounds, local);
                if (!partial.TextOnlyDetection || !partial.Enabled || !SameTrackedRegion(state, partial, local) ||
                    inner == outer || !outer.Contains(inner) || ClaimedByManual(partial) ||
                    partial.AutomaticTextScore is not double score || !double.IsFinite(score) || score <= profile.AutoTextExcludeScore ||
                    profile.DetectedRegions.Any(r => !r.Enabled && SameTrackedRegion(r, partial, local)) ||
                    partial.Kind != state.Region.Kind || !partial.RowEdges.SequenceEqual(state.Region.RowEdges) ||
                    !partial.ColumnEdges.SequenceEqual(state.Region.ColumnEdges) ||
                    partial.DetectorTextAreas == null || partial.DetectorTextAreas.Count == 0 ||
                    state.Region.DetectorTextAreas == null || state.Region.DetectorTextAreas.Count == 0) return false;
                var owners = states.Where(s => s.Region.AutomaticallyDetected && SameTrackedRegion(s, partial, local)).ToArray();
                if (owners.Length != 1 || owners[0] != state) return false;
                var oldDomain = RegionBorderDetector.TextRectangle(state.Region, outer);
                var newDomain = RegionBorderDetector.TextRectangle(partial, inner);
                var oldAtoms = state.Region.DetectorSafeAreas?.Concat(state.Region.UnconfirmedSourceAreas??Array.Empty<RectangleF>())
                    .Select(a => ProfileGeometry.ToScreen(a, oldDomain)).Distinct().ToArray();
                var newAtoms = partial.DetectorSafeAreas?.Select(a => ProfileGeometry.ToScreen(a, newDomain)).ToArray();
                if (oldAtoms == null || newAtoms == null || newAtoms.Length == 0 || newAtoms.Length >= oldAtoms.Length ||
                    oldAtoms.Any(a => a.IsEmpty || !oldDomain.Contains(a)) || newAtoms.Any(a => a.IsEmpty || !newDomain.Contains(a)) ||
                    oldAtoms.Distinct().Count() != oldAtoms.Length || newAtoms.Distinct().Count() != newAtoms.Length) return false;
                var used = new HashSet<int>();
                foreach (var atom in newAtoms)
                {
                    var matches = Enumerable.Range(0, oldAtoms.Length).Where(i => oldAtoms[i].Contains(atom)).ToArray();
                    if (matches.Length != 1 || !used.Add(matches[0])) return false;
                }
                if(!HasSameTrackedRows(state,frame,outer,observationId))return false;
                if (state.CompleteSourceLoggedAt == default || now < state.CompleteSourceLoggedAt ||
                    (now - state.CompleteSourceLoggedAt).TotalSeconds >= 5)
                {
                    state.CompleteSourceLoggedAt = now;
                    DiagnosticLog.Write("region.complete_source_retained", new { region_id = state.Region.Id, capture_id = observationId,
                        revision = state.Revision, geometry_version = state.GeometryVersion, original_bounds = outer,
                        current_bounds = inner, original_atoms = oldAtoms.Length, current_atoms = newAtoms.Length }, state.Operation);
                }
                return true;
            }
            bool RetainsSource(State state)
            {
                var box = ProfileGeometry.ToScreen(state.Region.Bounds, local);
                if (!local.Contains(box) || ClaimedByManual(state.Region)) return false;
                if (state.Region.AssociatedNameOnly && !HasCurrentNumericValue(state,frame,localGraphics)) return false;
                if (HasTrackedDialogueBody(state, state.Decision))
                    return state.SameDialogueBodyCapture == observationId;
                // 本輪模型暫無候選時，僅用同幀的完整原文字與游標證據延續已確認的選單。
                if (detectorBoxes?.Count == 0 && ReviewTrackedMenuSelector(state, frame, null, observationId, out _) is { } selector)
                {
                    (retainedMenuSelectors ??= new())[state] = selector;
                    return true;
                }
                return HasSameTrackedRows(state,frame,box,observationId);
            }
            var freshCandidates = qualifiedSceneRegions.Where(r =>
                !ClaimedByManual(r) &&
                !profile.DetectedRegions.Any(disabled => !disabled.Enabled && SameTrackedRegion(disabled, r, local)) &&
                !retained.Any(s => SameTrackedRegion(s, r, local))).ToArray();
            var fresh = freshCandidates.Where(r => !CoveredByUnchangedParagraph(r,
                ProfileGeometry.ToScreen(r.Bounds, local), frame, retained, freshCandidates,observationId)).ToArray();
            // 2026-11-17 Steve Peng：逐字出現時，半句的外框略超出已補齊的同一行，原矩形包含無法退役半句。
            // 先用本幀的同行與面板分組對齊共同正文，再讓完整來源沿原流程派送。退畫不取消已送工作。
            bool ReplacesRetainedSource(State state, TranslationRegion candidate)
            {
                if (!state.Region.TextOnlyDetection || !candidate.TextOnlyDetection) return false;
                var previous = ProfileGeometry.ToScreen(state.Region.Bounds, local);
                var complete = ProfileGeometry.ToScreen(candidate.Bounds, local);
                bool contained = complete.Contains(previous);
                if (state.Region.Kind != RegionKind.Dialogue || state.ObservationRows is not { Rows.Length: 1 } prior ||
                    candidate.DetectorSafeAreas is not { Count: > 1 })
                    return contained;
                if (complete.Width <= previous.Width || !SameTrackedRegion(state.Region, candidate, local)) return false;
                var geometry = LastGeometryObservation?.Regions.FirstOrDefault(r => r.RegionId == candidate.Id);
                if (geometry is not { AcceptedSourcesCovered: true, Lines.Length: 1 } ||
                    DecideAutomaticRegion(geometry, new[] { geometry.Lines[0].Bounds }, false, null, observationId).Kind != RegionKind.Dialogue ||
                    !local.Contains(prior.Domain)) return false;

                var domain = RegionBorderDetector.TextRectangle(candidate, complete);
                var parts = candidate.DetectorSafeAreas.Select(area => ProfileGeometry.ToScreen(area, domain)).ToArray();
                var graphics = localGraphics.Concat(knownCursorMasks).ToArray();
                if (!parts.Any(part => part.IntersectsWith(prior.Domain)) ||
                    !parts.Any(part => part.Left >= prior.Domain.Right && !graphics.Any(part.IntersectsWith))) return false;
                var current = MonitoredRowEvidence.Read(frame, prior.Domain, prior.Domain.Location, parts, graphics,
                    state.Region.BackgroundTolerance);
                var proof = MonitoredRowEvidence.CompareForReuse(prior, current, state.Region.SmallChangeFraction);
                if (proof.Content != MonitoredRowEvidence.Content.Same) return false;
                DiagnosticLog.Write("region.dialogue_prefix_replaced", new { capture_id = observationId,
                    partial_id = state.Region.Id, complete_id = candidate.Id, previous, complete, parts,
                    proof.Difference, proof.Rows, tolerance = state.Region.SmallChangeFraction }, state.Operation);
                return true;
            }
            retained = retained.Where(s => !fresh.Any(r => ReplacesRetainedSource(s, r))).ToArray();
            // 2026-11-18 Steve Peng：已證實同列的名稱及短字原被版面未定的大框佔走名額。
            // 只有補回圖元旁正文的同列群參與時，已確認的版面先排序。分數門檻與區塊上限沿用原設定。
            bool hasRecoveredRow = fresh.Any(r => r.HasAssociatedEdgeEvidence ||
                r.RecoveredDetectorText.HasValue && r.HasAssociatedShortText) ||
                retained.Any(visibleAssociatedLabels.ContainsKey);
            // retained 已用本幀對齊的來源完成覆核。模型偶發失去框時，已判定的同行仍參與原有排序。
            // 同一來源還在等待原本的穩定或回覆時，也不因排序丟掉先前證據。
            bool RetainedAssociatedSource(State state) => state.Region.HasAssociatedShortText &&
                state.Region.Kind == RegionKind.Dialogue;
            bool HasConfirmedLayout(TranslationRegion candidate)
            {
                var geometry = LastGeometryObservation?.Regions.FirstOrDefault(g => g.RegionId == candidate.Id);
                return candidate.VerifiedPanelRole!=PanelFieldRole.None || candidate.HasAssociatedShortText && geometry is { AcceptedSourcesCovered: true, Lines.Length: 1 } ||
                    geometry?.Decision == "GeometryFast" ||
                    retained.Any(state => ReferenceEquals(state.Region,candidate) && RetainedAssociatedSource(state)) ||
                    allowedAutomaticStates.Any(state => state.Decision?.Kind is RegionKind.Dialogue or RegionKind.Menu &&
                        SameTrackedRegion(state, candidate, local));
            }
            // 2026-11-20 Steve Peng：已顯示的名稱和另一個已確認的同列欄位同時有效。
            // 沿用既有的版面優先順序，避免尚未分類的框占滿區域名額。
            bool hasConfirmedShortField = retained.Any(RetainedAssociatedSource) ||
                retained.Any(state => state.Region.AssociatedNameOnly) &&
                fresh.Any(candidate => candidate.HasAssociatedShortText && HasConfirmedLayout(candidate));
            // 2026-11-28 Steve Peng：同頁新狀態欄不可搶占既有操作選單。
            // 覆蓋完整且符合既有選單分數上界的單欄先保留名額，是否真的送出仍由原游標／來源判定。
            bool statusDetected = fresh.Any(r => r.VerifiedPanelRole == PanelFieldRole.StatusColumn);
            bool primaryList = statusDetected && fresh.Any(r => r.VerifiedPanelRole is PanelFieldRole.VerticalOptions or PanelFieldRole.HorizontalOptions ||
                r.VerifiedPanelRole != PanelFieldRole.StatusColumn &&
                LastGeometryObservation?.Regions.FirstOrDefault(g => g.RegionId == r.Id) is
                    { AcceptedSourcesCovered: true, Lines.Length: >= 4 } area &&
                area.Lines.All(line => line.ColumnId == area.Lines[0].ColumnId) &&
                area.Menu.UpperBound >= 80 && r.AutomaticTextScore > profile.AutoTextExcludeScore);
            long select_final = Stopwatch.GetTimestamp();
            var selectable = retained.Select(s => s.Region).Concat(fresh)
                .Where(r => !primaryList || r.VerifiedPanelRole != PanelFieldRole.StatusColumn).ToArray();
            var selectedDialogueRegions = SceneRegionDetector.SelectTranslationRegions(
                selectable, profile.AutoTextExcludeScore, profile.MaxAutoTextRegions,
                hasRecoveredRow || hasConfirmedShortField || selectable.Any(r=>r.VerifiedPanelRole!=PanelFieldRole.None) ? HasConfirmedLayout : null);
            if (DiagnosticLog.ObserveBuffer != null)
                DiagnosticLog.Write("analysis.node", new { action = "automatic.select", phase = "final",
                    capture_id = observationId, elapsed_ms = Stopwatch.GetElapsedTime(select_final).TotalMilliseconds,
                    selected = selectedDialogueRegions.Count });

            var dialogueContinuations = new Dictionary<TranslationRegion, State>();
            // 2026-10-29 Steve Peng：原文字群外新增一列時，整段比例可能仍低於原容忍值而沿用舊譯。
            // 只在同一已接受群完整保留舊原子，且新原子位於舊範圍之外並與已知圖元分離時撤舊資格。
            foreach (var candidate in selectedDialogueRegions.Where(r => fresh.Contains(r) && r.TextOnlyDetection && r.DetectorSafeAreas?.Count > 0))
            {
                var current = ProfileGeometry.ToScreen(candidate.Bounds, local);
                var owners = states.Where(s => s.Region.AutomaticallyDetected && s.Region.TextOnlyDetection && s.Image != null &&
                    (s.Lines != null || s.Submitted == s.Revision) &&
                    (SameTrackedRegion(s, candidate, local) || candidate.Kind == RegionKind.Dialogue && s.Region.Kind == RegionKind.Dialogue &&
                        ProfileGeometry.ToScreen(s.Region.Bounds, local).IntersectsWith(current))).ToArray();
                if (owners.Length != 1) continue;
                var owner = owners[0]; var previous = ProfileGeometry.ToScreen(owner.Region.Bounds, local);
                if (current == previous || owner.Region.DetectorSafeAreas?.Count is not > 0) continue;
                bool possibleDialogueContinuation = candidate.Kind == RegionKind.Dialogue && owner.Region.Kind == RegionKind.Dialogue &&
                    current.IntersectsWith(previous) && current.Height > previous.Height;
                if (!possibleDialogueContinuation && !current.Contains(previous)) continue;
                var previousDomain = RegionBorderDetector.TextRectangle(owner.Region, previous);
                var currentDomain = RegionBorderDetector.TextRectangle(candidate, current);
                var oldAtoms = owner.Region.DetectorSafeAreas.Select(a => ProfileGeometry.ToScreen(a, previousDomain)).ToArray();
                var newAtoms = candidate.DetectorSafeAreas.Select(a => ProfileGeometry.ToScreen(a, currentDomain)).ToArray();
                var matching = oldAtoms.Select(a => Enumerable.Range(0, newAtoms.Length).Where(i =>
                {
                    if (newAtoms[i].Contains(a)) return true;
                    var common = Rectangle.Intersect(a, newAtoms[i]);
                    return possibleDialogueContinuation && common.Width > 0 && common.Height > 0 &&
                        (long)common.Width * common.Height >= (long)a.Width * a.Height * .9;
                }).ToArray()).ToArray();
                if (newAtoms.Length <= oldAtoms.Length || oldAtoms.Any(a => a.IsEmpty || !previousDomain.Contains(a)) ||
                    newAtoms.Any(a => a.IsEmpty || !currentDomain.Contains(a)) || matching.Any(m => m.Length != 1) ||
                    matching.Select(m => m[0]).Distinct().Count() != oldAtoms.Length) continue;
                var addedAtoms = newAtoms.Where(a => !previous.IntersectsWith(a) &&
                    !localGraphics.Any(g => g.IntersectsWith(a)) && !knownCursorMasks.Any(g => g.IntersectsWith(a)) &&
                    !localBackgrounds.Any(g => g.Bounds.IntersectsWith(a))).ToArray();
                if (addedAtoms.Length == 0) continue;
                // 擴張段落先核對共同列的原圖及新列所在面板，兩個相交的框本身不能成為同一 owner。
                if (possibleDialogueContinuation && owner.ObservationImage != null && owner.ObservationCrop.Size == previousDomain.Size)
                {
                    claimPanelMap ??= new TextPanelMap(frame);
                    var evidence = oldAtoms.Select(a => RegionGrayChange.Compare(owner.ObservationImage, frame,
                        new Rectangle(owner.ObservationCrop.X + a.X - previousDomain.X,
                            owner.ObservationCrop.Y + a.Y - previousDomain.Y, a.Width, a.Height), a,
                        owner.ObservationConfirmedGraphics, knownCursorMasks, a.Height)).ToArray();
                    bool samePanel = addedAtoms.All(a => a.Top >= previous.Bottom &&
                        claimPanelMap.SamePanel(oldAtoms.OrderByDescending(b => b.Bottom).First(), a, currentDomain));
                    if (samePanel && evidence.All(e => e.Available && e.Score < 30) &&
                        !dialogueContinuations.ContainsValue(owner))
                    {
                        dialogueContinuations.Add(candidate, owner);
                        owner.ExpansionGuard = ProfileGeometry.ToRelative(Rectangle.Intersect(
                            Rectangle.Union(current, owner.ExpansionGuard is { } guard ? ProfileGeometry.ToScreen(guard, local) : previous), local), local);
                        DiagnosticLog.Write("region.dialogue_owner_continued", new { capture_id = observationId, region_id = owner.Region.Id,
                            before = previous, after = current, same_panel = samePanel, gray_scores = evidence.Select(e => e.Score),
                            gray_limit = 30, added_atoms = addedAtoms.Length }, owner.Operation);
                        ObserveSource(owner.Region.Id, null, owner.CaptureBounds, now, observationId, "new_detected_text");
                        continue;
                    }
                }
                if (current.Contains(previous) && SameTrackedRegion(owner, candidate, local))
                    ObserveSource(owner.Region.Id, null, owner.CaptureBounds, now, observationId, "new_detected_text");
            }
            // 2026-10-18 Steve Peng：原本逐一加回會暫時撤銷同頁其他區塊的 UI 許可；保留上輪仍被選中的 ID。
            var continuing = allowedAutomaticStates.Where(s => dialogueContinuations.ContainsValue(s) ||
                selectedDialogueRegions.Any(r => SameTrackedRegion(s, r, local))).ToArray();
            allowedAutomaticStates.Clear();
            foreach (var state in continuing) allowedAutomaticStates.Add(state);
            RefreshAutomaticIds();
            foreach (var old in states.Where(s => s.Region.AutomaticallyDetected && !allowedAutomaticStates.Contains(s) &&
                !selectedDialogueRegions.Any(r => SameTrackedRegion(s, r, local))).ToArray())
                if (old.Image != null || old.Lines != null) ObserveSource(old.Region.Id, null, old.CaptureBounds, now, observationId, "secondary_auto_dialogue");
            previousManualClaims = manualClaims;
            groupMs += groupTimer.Elapsed.TotalMilliseconds;
            IReadOnlyList<DetectedText> freshAutomaticPaint=null;
            bool automaticPaintForced = true;
            foreach (var detected in selectedDialogueRegions.OrderByDescending(dialogueContinuations.ContainsKey))
            {
                var currentGeometry = LastGeometryObservation?.Regions.FirstOrDefault(r => r.RegionId == detected.Id);
                candidates++;
                var bounds = ProfileGeometry.ToScreen(detected.Bounds, local);
                if (ClaimedByManual(detected)) continue;
                if(profile.DetectedRegions.Any(r=>!r.Enabled &&
                    SameTrackedRegion(r, detected, local)&&FrameMatches(r)))continue;
                var partial = retained.FirstOrDefault(s => ReferenceEquals(s.Region, detected) && visibleAssociatedLabels.ContainsKey(s));
                if (partial != null)
                {
                    allowedAutomaticStates.Add(partial);
                    RefreshAutomaticIds();
                    present.Add(partial);
                    partial.LastSeen = now;
                    if (partial.Region.AssociatedNameOnly)
                    {
                        var screenBounds=bounds;
                        screenBounds.Offset(viewport.Location);
                        ObserveSource(partial.Region.Id,frame.Clone(bounds,System.Drawing.Imaging.PixelFormat.Format24bppRgb),
                            screenBounds,now,observationId,null,currentFrame:frame);
                        continue;
                    }
                    if (!partial.AssociatedLabelOnly)
                    {
                        partial.AssociatedLabelOnly = true;
                        partial.GeometryVersion++;
                        partial.LastCaptureId = observationId;
                        using var current = frame.Clone(bounds, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        Publish(partial, partial.Lines, "短文字受遮擋，保留可見名稱", intent: DisplayIntent.GeometryOnly,
                            visibleAssociatedLabel: visibleAssociatedLabels[partial], visibleAssociatedFrame: current);
                    }
                    continue;
                }
                // 2026-10-08 Steve Peng：同一原圖暫時漏行時，完整段落仍有效；不讓舊子群由快取復活重疊。
                // 同一正文的安全原子框涵蓋子群才保留父段落，真換頁仍走來源失效檢查。
                var state = dialogueContinuations.GetValueOrDefault(detected) ?? states.FirstOrDefault(s => s.Region.AutomaticallyDetected &&
                    SameTrackedRegion(s, detected, local) &&
                    FrameMatches(s.Region));
                bool FrameMatches(TranslationRegion region)
                {
                    if (detected.TextOnlyDetection && detected.DetectorTextAreas?.Count > 0) return true;
                    if (region.TextOnlyDetection) return detected.TextOnlyDetection;
                    using var prior=frame.Clone(ProfileGeometry.ToScreen(region.Bounds,local),System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    return RegionBorderDetector.Matches(prior,region);
                }
                if (state == null)
                {
                    // 2026-10-04 Steve Peng：原本先登錄候選再驗證，背景假框會累積至上限並拖慢查找。
                    // 候選自己的四邊及角落也必須成立，才建立狀態；不刪除既有區域或翻譯紀錄。
                    using var candidate = frame.Clone(bounds, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    if (!detected.TextOnlyDetection && !RegionBorderDetector.Matches(candidate, detected)) continue;
                    // 2026-10-07 Steve Peng：模型自動區域只存在本次監看；最多 64 個狀態，重用已失效且無請求的槽位。
                    // 保留版本與 UI ID 防晚回覆，區域原圖已由失效路徑釋放；不保存位置或清除翻譯快取。
                    if (states.Count(s => s.Region.AutomaticallyDetected) >= 64)
                    {
                        state = states.FirstOrDefault(s => s.Region.AutomaticallyDetected && s.Image == null &&
                            (now - s.LastSeen).TotalMilliseconds >= profile.DisappearMs &&
                            (flight == null || flight.State != s));
                        if (state == null) continue;
                        detected.Id = state.Region.Id;
                        state.Region = CloneRegion(detected); state.Decision = null; state.SelectorMenu = false;
                        state.FirstSeen = now; state.FrameStored = false; state.CompleteSourceLoggedAt = default;
                    }
                    else state = new State { Region = CloneRegion(detected), FirstSeen = now };
                    state.Region.Kind = RegionKind.Unclassified;
                    // 2026-11-03 Steve Peng：追蹤邊界固定在初次定位，後續小幅成長不能逐幀吞入另一區。
                    var textDomain = RegionBorderDetector.TextRectangle(detected,bounds);
                    var heights = detected.DetectorSafeAreas?.Where(a=>!a.IsEmpty)
                        .Select(a=>ProfileGeometry.ToScreen(a,textDomain).Height).Order().ToArray();
                    int rowHeight = heights?.Length>0 ? heights[heights.Length/2] : textDomain.Height;
                    int padding = Math.Max(4,(int)Math.Ceiling(rowHeight*profile.TextMergeDistanceCharacters));
                    state.ExpansionGuard = ProfileGeometry.ToRelative(Rectangle.Intersect(Rectangle.Inflate(bounds,padding,padding),local),local);
                    DiagnosticLog.Write("region.detected", new { game_id = profile.Id, region_id = detected.Id, capture_id = observationId,
                        kind = detected.Kind.ToString(), source = detected.TextOnlyDetection ? "text_only" : "border_assisted",
                        x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height,
                        row_count = Math.Max(0, detected.RowEdges.Count - 1), detector_text_areas = detected.DetectorTextAreas?.Count ?? 0,
                        detector_safe_areas = detected.DetectorSafeAreas?.Count ?? 0 }, state.Operation);
                    if (!states.Contains(state)) states.Add(state);
                }
                // 2026-10-17 Steve Peng：沿用追蹤身份，但不以舊裁圖內未變動否決本輪文字範圍。
                if (present.Contains(state)) continue;
                RowCaptureCheck trackedMenuRows = null;
                var trackedSelector = detected.TextOnlyDetection
                    ? retainedMenuSelectors?.GetValueOrDefault(state) ?? (currentGeometry == null ? null :
                        ReviewTrackedMenuSelector(state, frame, currentGeometry, observationId, out trackedMenuRows)) : null;
                // 2026-10-29 Steve Peng：本輪漏候選原會把先前完整來源直接縮成子群，四列回覆因而冒充完整五列。
                // 同一單段追蹤只保留先前來源原子，不沿用其文字／繪製資格；所有像素仍取本幀原圖。
                var missingSource=new List<Rectangle>();
                if(state.Image!=null&&state.Region.TextOnlyDetection&&detected.TextOnlyDetection&&
                    state.Region.Kind==RegionKind.Dialogue&&detected.Kind==RegionKind.Dialogue&&
                    state.Region.DetectorTextAreas?.Count==1&&detected.DetectorTextAreas?.Count==1&&
                    state.Region.TextBounds==new RectangleF(0,0,1,1)&&detected.TextBounds==new RectangleF(0,0,1,1))
                {
                    var previous=ProfileGeometry.ToScreen(state.Region.Bounds,local);
                    var currentDomain=RegionBorderDetector.TextRectangle(detected,bounds);
                    var previousDomain=RegionBorderDetector.TextRectangle(state.Region,previous);
                    // 縮成子框時仍以原完整區的正文分數決定是否保留，避免拿剩下一行認定整段相同。
                    if(previousDomain.Contains(currentDomain)&&local.Contains(previousDomain)&&
                        (acceptedSources.Contains(state)||state.Region.UnconfirmedSourceAreas?.Count>0)&&
                        HasSameTrackedRows(state,frame,previous,observationId))
                        missingSource.AddRange((state.Region.DetectorSafeAreas??new List<RectangleF>())
                            .Concat(state.Region.UnconfirmedSourceAreas??Array.Empty<RectangleF>())
                            .Select(area=>ProfileGeometry.ToScreen(area,previousDomain))
                            .Where(atom=>atom.Width>0&&atom.Height>0&&previousDomain.Contains(atom)&&!currentDomain.Contains(atom)).Distinct());
                    if(missingSource.Count>0)bounds=Rectangle.Union(bounds,missingSource.Aggregate(Rectangle.Union));
                }
                state.Region.SmallChangeFraction = profile.ScreenChangeFraction;
                state.Region.AutomaticTextScore = detected.AutomaticTextScore;
                state.Region.VerifiedPanelRole = detected.VerifiedPanelRole;
                state.Region.ClippedDialogueRow = detected.ClippedDialogueRow;
                state.Region.PanelOptionCursor = detected.PanelOptionCursor;
                state.Region.HeadingMargin = detected.HeadingMargin;
                state.Region.AutomaticCachePolicy = AutomaticPolicyFor(state);
                state.Region.CursorFeatures.Clear(); // 自動只採使用者圖元排除，不沿用舊的自動游標猜測。
                allowedAutomaticStates.Add(state);
                RefreshAutomaticIds();
                if (detected.DetectorTextAreas != null && trackedSelector == null &&
                    (!ReferenceEquals(detected,state.Region) || !state.Region.AssociatedNameOnly))
                {
                    // 舊自動外框 profile 可沿用 ID；文字已定位才退為文字模式，手動有框區域不經此分支。
                    if (detected.TextOnlyDetection && !state.Region.TextOnlyDetection)
                    { state.Region.TextOnlyDetection = true; state.Region.BorderTemplate = Array.Empty<byte>(); }
                    if(state.Region.TextOnlyDetection)
                    {
                        state.Region.Bounds=ProfileGeometry.ToRelative(bounds,local);
                        state.Region.TextBounds=detected.TextBounds;
                        state.Region.PanelColorArgb=detected.PanelColorArgb;
                    }
                    // 外框樣本只供有框區域定位；自動文字遮罩映射到本輪完整範圍。
                    var actualOuter = ProfileGeometry.ToScreen(detected.Bounds, local);
                    var actualInner = ProfileGeometry.ToScreen(detected.TextBounds, actualOuter);
                    var savedInner = ProfileGeometry.ToScreen(state.Region.TextBounds, ProfileGeometry.ToScreen(state.Region.Bounds, local));
                    var mapped = detected.DetectorTextAreas.Select(a => Rectangle.Intersect(ProfileGeometry.ToScreen(a, actualInner), savedInner))
                        .Where(b => b.Width > 0 && b.Height > 0).Select(b => ProfileGeometry.ToRelative(b, savedInner)).ToList();
                    state.Region.DetectorTextAreas = mapped;
                    state.Region.AssociatedNameOnly = false;
                    state.Region.RecoveredDetectorText = detected.RecoveredDetectorText;
                    state.Region.HasAssociatedShortText = detected.HasAssociatedShortText;
                    state.Region.AssociatedScoreEdge = detected.AssociatedScoreEdge;
                    state.Region.DetectorSafeAreas=detected.DetectorSafeAreas?.Select(a=>Rectangle.Intersect(ProfileGeometry.ToScreen(a,actualInner),savedInner))
                        .Where(b=>b.Width>0&&b.Height>0).Select(b=>ProfileGeometry.ToRelative(b,savedInner)).ToList();
                    // 原模型原子是畫權上限；CompleteTextAtoms及來源Keep擴出的矩形不自動取得畫權。
                    var confirmedAtoms=state.Region.DetectorSafeAreas?.Select(a=>ProfileGeometry.ToScreen(a,savedInner)).ToArray()??Array.Empty<Rectangle>();
                    IReadOnlyList<DetectedText> paintCandidates=detectorBoxes??Array.Empty<DetectedText>();
                    if(SourceFrameUnchanged)
                    {
                        // 2026-11-14 Steve Peng：回貼覆核曾換成未排圖元、未扣空邊的輸入。框含箭頭後會整行失去畫權。
                        // 在本幀用與主偵測相同的輸入重新偵測；排版仍使用原 RGB，待確認來源仍以原圖另行佐證。
                        try {long useStarted=Stopwatch.GetTimestamp();bool reused=freshAutomaticPaint!=null;
                            manualPaintDetector??=new TextRegionDetector(profile.Detector, detectorModelsRoot);
                            if (freshAutomaticPaint == null)
                            {
                                var scope = (observationVisibilityEpoch, observedViewport, normalizeGraphics);
                                automaticPaintForced = automaticPaintScope != scope;
                                freshAutomaticPaint = automaticPaintForced
                                    ? manualPaintDetector.Detect(detectorInput,true,null,null,observationId,
                                        normalizeBlankPadding:profile.AutoDetectRegions)
                                    : manualPaintDetector.DetectExactPaintFrame(detectorInput,observationId,profile.AutoDetectRegions);
                                automaticPaintScope = scope;
                                if (!normalizeGraphics && !manualPaintDetector.ReusedFrame &&
                                    manualPaintDetector.DetectionContentBounds == local &&
                                    manualPaintDetector.EffectiveOptions == profile.Detector)
                                    freshRawPaint ??= freshAutomaticPaint;
                            }
                            paintCandidates=freshAutomaticPaint;
                            LogPaintDetectorUse("automatic_cached_frame_paint",observationId,useStarted,reused,detectorInput,paintCandidates.Count,
                                regionId:state.Region.Id,inputKind:normalizeGraphics?"graphics_removed_rgb_full_frame":"original_rgb_full_frame",
                                sourceInvalidated:automaticPaintForced);}
                        catch(Exception ex){paintCandidates=Array.Empty<DetectedText>();
                            DiagnosticLog.Write("overlay.paint_evidence_unavailable",new{region_id=state.Region.Id,capture_id=observationId,exception_type=ex.GetType().Name});}
                    }
                    var paintAtoms = paintCandidates.Where(d => float.IsFinite(d.Score) && d.Score >= d.MinimumScore)
                        .Select(d => detected.ClippedDialogueRow is { } row && row.Model == d.Bounds
                            ? row.Text : detected.EffectiveDetectorBounds(d.Bounds))
                        .Where(box => savedInner.Contains(box) && confirmedAtoms.Any(atom => atom.Contains(box))).ToList();
                    state.Region.UnconfirmedSourceAreas=(detected.UnconfirmedSourceAreas??Array.Empty<RectangleF>())
                        .Select(a=>Rectangle.Intersect(ProfileGeometry.ToScreen(a,actualInner),savedInner)).Concat(missingSource)
                        .Where(b=>b.Width>0&&b.Height>0).Select(b=>ProfileGeometry.ToRelative(b,savedInner)).Distinct().ToArray();
                    // 2026-10-29 Steve Peng：來源保留後仍被舊四行畫權截掉；用當幀完整RGB重定位補證。
                    // 局部重縮放曾使字尾定位改變；沿用手動畫權的同幀全圖結果，只消費待確認區內的實際NN原子。
                    // 不由Keep自授畫權、不提高分數或外擴；空白／裝飾沒有實際NN框就繼續局部保留原畫面。
                    var corroboratedBounds=new List<Rectangle>();
                    foreach(var area in state.Region.UnconfirmedSourceAreas.Select(a=>ProfileGeometry.ToScreen(a,savedInner)))
                    {
                        try
                        {
                            long useStarted=Stopwatch.GetTimestamp();
                            bool shared = manualPaintDetections == null && freshRawPaint != null;
                            bool reused = manualPaintDetections != null || shared;
                            manualPaintDetections ??= freshRawPaint;
                            if (manualPaintDetections == null)
                            {
                                manualPaintDetector ??= new TextRegionDetector(profile.Detector, detectorModelsRoot);
                                manualPaintDetections = manualPaintDetector.Detect(frame,true,null);
                            }
                            LogPaintDetectorUse("pending_source_corroboration",observationId,useStarted,reused,frame,manualPaintDetections.Count,
                                area,state.Region.Id,shared ? "same_observation_full_rgb_result" : null);
                            var located=manualPaintDetections.Where(d=>area.Contains(d.Bounds)).ToArray();
                            var atoms=located.Where(d=>float.IsFinite(d.Score)&&d.Score>=d.MinimumScore&&
                                savedInner.Contains(d.Bounds)).Select(d=>d.Bounds).ToArray();
                            paintAtoms.AddRange(atoms);
                            var originals=paintCandidates.Where(d=>float.IsFinite(d.Score)&&
                                d.Score>=d.MinimumScore&&area.Contains(d.Bounds)).Select(d=>d.Bounds).ToArray();
                            corroboratedBounds.AddRange(originals.Where(b=>atoms.Any(b.IntersectsWith)));
                            DiagnosticLog.Write("detector.paint_evidence",new{capture_id=observationId,scope="pending_source_current_rgb_full_frame",query=area,
                                candidates=located.Select(d=>new{d.Bounds,d.Score,d.MinimumScore}).ToArray(),paint_atoms=atoms,
                                original_bounds=originals});
                        }
                        catch(Exception ex)
                        {DiagnosticLog.Write("overlay.paint_evidence_unavailable",new{region_id=state.Region.Id,capture_id=observationId,exception_type=ex.GetType().Name});}
                    }
                    state.Region.ConfirmedPaintAreas=(detected.VerifiedPanelRole==PanelFieldRole.None?paintAtoms:confirmedAtoms.AsEnumerable())
                        .Distinct().Select(a=>ProfileGeometry.ToRelative(Rectangle.Intersect(a,savedInner),savedInner)).ToArray();
                    state.Region.CorroboratedPaintBounds=corroboratedBounds.Distinct().Select(a=>ProfileGeometry.ToRelative(a,savedInner)).ToArray();
                    ApplyAssociatedNameUnit(state,frame,savedInner,ProfileGeometry.ToScreen(state.Region.Bounds,local),localGraphics,observationId);
                }
                if (state.FirstSeen == default) state.FirstSeen = now;
                state.LastSeen = now;
                present.Add(state);
                var selected = ProfileGeometry.ToScreen(state.Region.Bounds, local);
                using var crop = frame.Clone(selected, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var screen = new Rectangle(viewport.X + selected.X, viewport.Y + selected.Y, selected.Width, selected.Height);
                state.CurrentGeometry = detected.VerifiedPanelRole==PanelFieldRole.None?currentGeometry:null;
                state.GeometryCaptureId = observationId;
                bool restoreFullRow = state.AssociatedLabelOnly;
                state.AssociatedLabelOnly = false;
                ObserveSource(state.Region.Id,(Bitmap)crop.Clone(),screen,now,observationId,null,currentFrame:frame,
                    trackedMenuSelector:trackedSelector, trackedMenuRows:trackedMenuRows);
                if (restoreFullRow && state.Lines != null && !state.Suspended && HasSameTrackedRows(state, frame, selected, observationId))
                {
                    state.GeometryVersion++;
                    Publish(state, state.Lines, "同列文字可見，更新回貼", intent: DisplayIntent.GeometryOnly);
                }
                if (!state.FrameStored && (now - state.FirstSeen).TotalMilliseconds >= profile.FrameConfirmMs)
                { state.FrameStored = true; }
            }
            foreach (var state in states.Where(s => !present.Contains(s)))
            {
                var selected = ProfileGeometry.ToScreen(state.Region.Bounds, local);
                // 2026-10-19 Steve Peng：舊 regrouped 分支已被自動來源分支涵蓋；移除未使用比較，手動仍觀察原框。
                // 手動恢復優先後，舊自動區不能靠原圖相同繼續留著；沿用版本失效與晚回覆保護。
                bool manualPriority = state.Region.AutomaticallyDetected && ClaimedByManual(state.Region);
                if (state.Region.AutomaticallyDetected)
                { allowedAutomaticStates.Remove(state); RefreshAutomaticIds(); ObserveSource(state.Region.Id,null,state.CaptureBounds,now,observationId,
                    manualPriority ? "manual_region_priority" : "secondary_auto_dialogue"); }
                else ObserveCurrentSource(state, frame, selected, viewport, now, observationId, false);
                if ((now - state.LastSeen).TotalMilliseconds >= profile.DisappearMs) state.FirstSeen = default;
            }
            if (logFrame)
            {
                sceneLoggedAt = now;
                DiagnosticLog.Write("monitor.frame", new { game_id = profile.Id, capture_id = observationId,
                    width = frame.Width, height = frame.Height, detector_box_count = detectorBoxes?.Count,
                    detector_accepted_box_count = detectorBoxes?.Count(b => float.IsFinite(b.Score) && b.Score >= b.MinimumScore),
                    detector_rejected_box_count = detectorBoxes?.Count(b => !float.IsFinite(b.Score) || b.Score < b.MinimumScore),
                    detector_ms = detectorMs, graphic_normalize_ms = normalizationMs,
                    graphic_matches = localGraphics.Count, graphic_templates = profile.ExcludedGraphics.Count,
                    candidates, present_regions = present.Count, tracked_regions = states.Count,
                    filter_group_ms = groupMs, frame_total_ms = frameTimer.Elapsed.TotalMilliseconds, rejected, rejected_bounds=rejectedBounds });
            }
            // 2026-11-02 Steve Peng：原診斷只記區域數量；補同幀觀察的既有裁圖座標，不改偵測、送出或顯示判斷。
            // WatchBounds 與 ExpansionGuard 尚無等價欄位，明示未知；不持有影像或回寫任何狀態。
            if (DiagnosticLog.Current?.Enabled == true)
            {
                try
                {
                    DiagnosticLog.Write("region.stage1_observation", new
                    {
                        capture_id = observationId, observed_at = now.ToString("O"), viewport,
                        frame_width = frame.Width, frame_height = frame.Height,
                        detector_geometry_source = detectorBoxes == null ? "unavailable" : SourceFrameUnchanged ? "reused_detector_result" : "detector_result",
                        detector_boxes = detectorBoxes?.Select(d => new { d.Bounds, d.Score, d.MinimumScore }).ToArray(),
                        regions = states.Select(s => new
                        {
                            region_id = s.Region.Id, mode = s.Region.AutomaticallyDetected ? "automatic" : "manual_registered",
                            kind = s.Region.Kind.ToString(), source_capture_id = s.LastCaptureId > 0 ? (long?)s.LastCaptureId : null,
                            current_frame_source = s.LastCaptureId == observationId && s.Image != null,
                            text_bounds = s.LastCaptureId == observationId && s.Image != null && !s.Bounds.IsEmpty ? (Rectangle?)s.Bounds : null,
                            text_bounds_source = "existing_state_bounds_screen_crop",
                            capture_bounds = s.LastCaptureId == observationId && s.Image != null && !s.CaptureBounds.IsEmpty ? (Rectangle?)s.CaptureBounds : null,
                            crop_in_capture = s.LastCaptureId == observationId && s.Image != null && !s.TextCrop.IsEmpty ? (Rectangle?)s.TextCrop : null,
                            watch_bounds = s.LastCaptureId == observationId && s.Image != null ? (Rectangle?)s.CaptureBounds : null,
                            watch_bounds_reason = "current_region_capture_used_for_local_observation",
                            expansion_guard = s.ExpansionGuard is RectangleF guard ? (Rectangle?)ProfileGeometry.ToScreen(guard,viewport) : null,
                            expansion_guard_reason = s.ExpansionGuard.HasValue ? "fixed_initial_region_with_row_height_padding" : "manual_registration_bounds_or_unavailable",
                            revision = s.Revision, geometry_version = s.GeometryVersion
                        }).ToArray()
                    });
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("region.stage1_observation_failed", new { capture_id = observationId, exception_type = ex.GetType().Name });
                }
            }
        }

        // 2026-11-03 Steve Peng：同幀幾何供正式分類取用。這裡只列輸入特徵，最終類型由 region.decision 提供。
        private void ObserveGeometryDiagnostics(Size size, long captureId, IReadOnlyList<DetectedText> detections,
            IReadOnlyList<TranslationRegion> regions)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                LastGeometryObservation = RegionGeometryDiagnostics.Analyze(size, captureId, detections, regions,
                    LastGeometryObservation, SourceFrameUnchanged);
                Volatile.Write(ref geometryDiagnostic, $"FrameId={captureId} 幾何證據（支持分不是正確率）\r\n" +
                    string.Join("\r\n", LastGeometryObservation.Regions.Select((r,i) =>
                        $"R{i+1:00} {r.Bounds} 行={r.Lines.Length} 欄={r.Lines.Select(l=>l.ColumnId).Distinct().Count()}；" +
                        $"對話={r.Dialogue.Value:F1}({r.Dialogue.Status}) 選單={r.Menu.Value:F1}({r.Menu.Status})；{r.ElapsedMs:F3} ms")));
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("region.geometry_observation", new { capture_id=captureId, mode="Observe",
                        trial_new_type_threshold=80, trial_maintain_threshold=70, trial_margin=12,
                            supplementary_analysis="conditional_template_and_current_source_checks", observation=LastGeometryObservation });
            }
            catch (Exception ex)
            {
                LastGeometryObservation = null;
                Volatile.Write(ref geometryDiagnostic, "第二階段幾何：NOT VERIFIED " + ex.GetType().Name);
                DiagnosticLog.Write("region.geometry_observation_failed", new { capture_id=captureId, exception_type=ex.GetType().Name });
            }
            finally { LastGeometryMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
        }

        // 2026-10-13 Steve Peng：舊手動去重只比較近乎相同外框，舊 Menu 及大小 Dialogue 可重複套用同一來源。
        // 輸入本輪完整來源群、手動原矩形及 frame 座標；輸出可觀察 ID，不修改設定、來源群或裁圖。
        // 大來源先歸屬；完整候選依種類、較小 ROI 及原順序選取，後續小群不得復活已讓出來源的舊框。
        // 只使用框內筆畫的正向證據；沒有正向文字群時保留既有固定原圖及 10% 存在判斷。
        internal static HashSet<string> SelectManualSourceOwners(IReadOnlyList<TranslationRegion> manualRegions,
            IReadOnlyList<TranslationRegion> currentGroups, Rectangle viewport, Bitmap frame = null)
        {
            var manual = (manualRegions ?? Array.Empty<TranslationRegion>()).Where(r => r != null && r.Enabled && !r.AutomaticallyDetected)
                .Select((region, index) => (Region: region, Index: index, Outer: ProfileGeometry.ToScreen(region.Bounds, viewport),
                    Inner: RegionBorderDetector.TextRectangle(region, ProfileGeometry.ToScreen(region.Bounds, viewport)))).ToArray();
            var allowed = manual.Select(m => m.Region.Id).ToHashSet(StringComparer.Ordinal);
            // 2026-10-15 Steve Peng：沿用的 NN 框曾讓已消失的小選單取得新對話，正文因而一直被排除。
            // 歸屬只由當前原圖外框成立的手動區域競爭；失效區仍走原外框檢查與撤字，不改設定。
            var visible = frame == null ? manual : manual.Where(m =>
            {
                if (!new Rectangle(Point.Empty, frame.Size).Contains(m.Outer)) return false;
                if (m.Region.BorderTemplate.Length == 0) return true;
                using var crop = frame.Clone(m.Outer, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                return RegionBorderDetector.Matches(crop, m.Region);
            }).ToArray();
            var selected = new HashSet<string>(StringComparer.Ordinal);
            var groups = (currentGroups ?? Array.Empty<TranslationRegion>()).Where(r => r?.DetectorSafeAreas?.Count > 0)
                .Select(region =>
                {
                    var inner = RegionBorderDetector.TextRectangle(region, ProfileGeometry.ToScreen(region.Bounds, viewport));
                    var atoms = region.DetectorSafeAreas.Where(a => float.IsFinite(a.X) && float.IsFinite(a.Y) &&
                        float.IsFinite(a.Width) && float.IsFinite(a.Height) && a.Width > 0 && a.Height > 0)
                        .Select(a => ProfileGeometry.ToScreen(a, inner)).Where(a => a.Width > 0 && a.Height > 0).ToArray();
                    return (Region: region, Atoms: atoms, Bounds: atoms.Length == 0 ? Rectangle.Empty : atoms.Aggregate(Rectangle.Union));
                }).Where(g => g.Atoms.Length > 0).OrderByDescending(g => (long)g.Bounds.Width * g.Bounds.Height)
                .ThenBy(g => g.Bounds.Top).ThenBy(g => g.Bounds.Left);
            foreach (var group in groups)
            {
                var centers = group.Atoms.Select(a => new Point(a.Left + a.Width / 2, a.Top + a.Height / 2)).ToArray();
                var touching = visible.Where(m => group.Atoms.Any(m.Inner.IntersectsWith)).ToArray();
                // 已選矩形仍保留完整原圖；其中的小來源不能再讓另一框建立重疊浮窗。
                var prior = touching.FirstOrDefault(m => selected.Contains(m.Region.Id) && centers.All(m.Inner.Contains));
                var owner = prior.Region != null ? prior : touching.Where(m => allowed.Contains(m.Region.Id) && centers.All(m.Inner.Contains))
                    .OrderBy(m => m.Region.Kind == group.Region.Kind ? 0 : 1).ThenBy(m => (long)m.Outer.Width * m.Outer.Height)
                    .ThenBy(m => m.Index).FirstOrDefault();
                if (owner.Region == null) continue;
                selected.Add(owner.Region.Id);
                foreach (var other in touching.Where(m => m.Region.Id != owner.Region.Id &&
                    (centers.All(m.Inner.Contains) || SceneRegionDetector.SimilarBounds(m.Inner, owner.Inner))))
                    allowed.Remove(other.Region.Id);
            }
            return allowed;
        }

        // 2026-10-08 Steve Peng：輸入為本次候選與原始 frame；輸出是否被相同來源的完整段落涵蓋。
        // frame 由呼叫端持有；局部 clone 在比較後釋放。選單漏行與同外框的偵測 metadata 也須核對完整原圖。
        private bool CoveredByUnchangedParagraph(TranslationRegion candidate, Rectangle bounds, Bitmap frame,
            IReadOnlyList<State> retained, IReadOnlyList<TranslationRegion> freshCandidates,long captureId)
        {
            if (candidate.DetectorSafeAreas?.Count > 0 != true) return false;
            var local = new Rectangle(Point.Empty, frame.Size);
            var children = candidate.DetectorSafeAreas.Concat(candidate.UnconfirmedSourceAreas??Array.Empty<RectangleF>()).Select(a => ProfileGeometry.ToScreen(a,
                RegionBorderDetector.TextRectangle(candidate, bounds))).ToArray();
            // ponytail: 最多 64 個自動狀態；先比幾何再比原圖，不持續擴張比較域或保存額外影格。
            foreach (var parent in allowedAutomaticStates.Where(s => s.Region.Enabled &&
                !s.Suspended&&s.Submitted==s.Revision&&s.Lines?.Any(line=>!string.IsNullOrWhiteSpace(line))==true&&
                s.Image != null && s.Feature?.HasText == true && s.Feature.SafeAreas?.Count > 0))
            {
                var outer = ProfileGeometry.ToScreen(parent.Region.Bounds, local);
                // 同一完整域不可用自身涵蓋判斷略過；真正子群仍沿用父段落，未出現的父段落會比較原圖。
                if (!local.Contains(outer) || !outer.Contains(bounds) || SceneRegionDetector.SimilarBounds(outer, bounds)) continue;
                // 2026-11-09 Steve Peng：有可入選的父段落才略過其子候選，避免兩者都被濾掉。
                bool trackedDialogue = HasTrackedDialogueBody(parent, parent.Decision);
                bool keepDialogue = trackedDialogue && retained.Contains(parent);
                if (trackedDialogue && !keepDialogue && !freshCandidates.Any(r => r != candidate &&
                    SameTrackedRegion(parent, r, local) && ProfileGeometry.ToScreen(r.Bounds, local).Contains(outer))) continue;
                // 使用原圖內裁切位置映射當次 local 座標，不能將舊螢幕位置減去移動後的 viewport。
                var inner = new Rectangle(outer.X + parent.TextCrop.X, outer.Y + parent.TextCrop.Y, parent.TextCrop.Width, parent.TextCrop.Height);
                if (!children.All(child => parent.Feature.SafeAreas.Any(area => ProfileGeometry.ToScreen(area, inner).Contains(child)))) continue;
                if (keepDialogue) return true;
                if(HasSameTrackedRows(parent,frame,outer,captureId))return true;
            }
            return false;
        }

        // 2026-10-11 Steve Peng：原先模型漏框時，單一像素不同也會撤字；完整裁圖交由本地存在判斷與固定原圖 10% 比較。
        private void ObserveCurrentSource(State state, Bitmap frame, Rectangle selected, Rectangle viewport,
            DateTimeOffset now, long captureId, bool detected, IReadOnlyList<Rectangle> detectedTextBounds = null,
            Rectangle? verifiedMenuCrop = null, TranslationRegion manualView = null, RectangleF[] verifiedGridItems = null)
        {
            Bitmap crop = null;
            bool restoredPaintEvidence=false,fringeChanged=false;
            bool registeredDialogue = manualView?.Kind == RegionKind.Dialogue;
            bool registeredGrid = manualView is { Kind: RegionKind.Menu, ShopItemNames: false } &&
                manualView.ColumnEdges.Count > 3 && manualView.RowEdges.Count > 2;
            if (verifiedGridItems != null)
            {
                state.Region = manualView;
                state.Region.ConfirmedPaintAreas = verifiedGridItems;
                state.Decision = new(RegionKind.Menu, "RegisteredGrid", "aligned_original_slots", captureId, MenuItems: verifiedGridItems);
                state.ManualScope = null;
            }
            else if (state.Decision?.Source == "RegisteredGrid")
            {
                // 2026-11-17 Steve Peng：畫面已沒有同框格位證據時，撤掉當幀專用的列槽、游標帶及繪圖範圍。
                state.Region = manualView ?? state.Region;
                state.Decision = null;
            }
            bool inferScope = verifiedGridItems == null && (registeredDialogue || registeredGrid) && manualView.ManualSourceBounds == null &&
                manualView.ManualSourceFragments?.Count is not > 0;
            IReadOnlyList<Rectangle> scopedAtoms = null;
            if (new Rectangle(Point.Empty, frame.Size).Contains(selected))
            {
                crop = frame.Clone(selected, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                // 2026-10-29 Steve Peng：手動Keep來源沒有獨立畫權，原renderer以同一來源投影自行擴大覆蓋。
                // 沿用既有CPU偵測器，只提供本幀原子幾何上限；不改來源接受、快取或全畫面偵測session。
                // 同幀多手動區共用一次結果，停止時釋放獨立session。
                // 2026-11-10 Steve Peng：選區不變仍須檢查裁邊原子依賴的選區外底色；只存相對幾何與上次分類，不保存外圍影格。
                bool manualDialogue=!state.Region.AutomaticallyDetected&&state.Region.Kind==RegionKind.Dialogue;
                var panel=Color.FromArgb(state.Region.PanelColorArgb);
                int tolerance=state.Region.BackgroundTolerance;
                fringeChanged=manualDialogue&&state.PaintFringes.Any(proof=>
                {
                    var bounds=proof.RelativeBounds;bounds.Offset(selected.Location);
                    return IsPaintFringeBackground(frame,bounds,panel,tolerance)!=proof.Background;
                });
                if ((manualDialogue || registeredGrid) && (fringeChanged || state.RetryPaintEvidence ||
                    manualDialogue && state.Region.ConfirmedPaintAreas == null || !SameSourcePixels(crop, state.Image)))
                {
                    bool retry=state.RetryPaintEvidence;state.RetryPaintEvidence=true;
                    if (manualDialogue) state.Region.ConfirmedPaintAreas=Array.Empty<RectangleF>();
                    state.PaintFringes=Array.Empty<(Rectangle,bool)>();
                    if(fringeChanged)
                        DiagnosticLog.Write("overlay.paint_fringe_recheck",new {capture_id=captureId,region_id=state.Region.Id,
                            reason="registered_outer_background_changed"},state.Operation);
                    try
                    {
                        state.ManualScope = null;
                        if(RegionBorderDetector.TryLocate(crop,manualView ?? state.Region,out _,out var inner,out _))
                        {
                            long useStarted=Stopwatch.GetTimestamp();bool reused=manualPaintDetections!=null;
                            if(manualPaintDetections==null)
                            {
                                manualPaintDetector??=new TextRegionDetector(profile.Detector, detectorModelsRoot);
                                var timer=Stopwatch.StartNew();
                                if(profile.AutoDetectRegions)
                                    manualPaintDetections=manualPaintDetector.DetectFreshFrame(frame,captureId,out manualFreshDetection);
                                else manualPaintDetections=manualPaintDetector.Detect(frame,true,null);
                                DiagnosticLog.Write("detector.paint_evidence",new {capture_id=captureId,scope="manual_paint_only_full_frame",
                                    elapsed_ms=timer.Elapsed.TotalMilliseconds,model=manualPaintDetector.EffectiveOptions.ModelSha256,
                                    boxes=manualPaintDetections.Select(d=>new{d.Bounds,d.Score,d.MinimumScore}).ToArray()});
                            }
                            LogPaintDetectorUse("manual_paint",captureId,useStarted,reused,frame,manualPaintDetections.Count,selected,state.Region.Id);
                            var domain=new Rectangle(selected.X+inner.X,selected.Y+inner.Y,inner.Width,inner.Height);
                            var fringes=new List<(Rectangle,bool)>();
                            var atoms=manualPaintDetections.Where(d=>float.IsFinite(d.Score)&&d.Score>=d.MinimumScore)
                                .Select(d=>
                                {
                                    var atom=RegisteredDialoguePaintAtom(frame,domain,d.Bounds,panel,tolerance,
                                        state.Region.TextOnlyDetection,out var fringe);
                                    if(!fringe.IsEmpty)
                                    {
                                        fringe.Offset(-selected.X,-selected.Y);
                                        fringes.Add((fringe,!atom.IsEmpty));
                                    }
                                    return atom;
                                }).Where(a=>!a.IsEmpty).ToArray();
                            if (inferScope)
                            {
                                var localAtoms = atoms.Select(atom =>
                                {
                                    atom.Offset(-selected.X, -selected.Y);
                                    return atom;
                                }).ToArray();
                                state.ManualScope = ResolveRegisteredScope(crop, inner, localAtoms, manualView, captureId);
                                if (state.ManualScope is Rectangle confirmed && !confirmed.IsEmpty)
                                    scopedAtoms = localAtoms.Where(confirmed.Contains).ToArray();
                            }
                            if (registeredGrid)
                            {
                                // 遊戲畫面可在同框切成對話。只更新這輪監看的工作區域。
                                var kind = state.ManualScope is { IsEmpty: false } ? RegionKind.Dialogue : RegionKind.Menu;
                                if (state.Region.Kind != kind)
                                {
                                    var effective = CloneRegion(manualView);
                                    effective.Kind = kind;
                                    if (kind == RegionKind.Dialogue)
                                    {
                                        effective.RowEdges = new() { 0, 1 };
                                        effective.ColumnEdges = new() { 0, 1 };
                                    }
                                    state.Region = effective;
                                }
                            }
                            if (state.ManualScope is Rectangle scope && !scope.IsEmpty)
                                domain = new Rectangle(selected.X + scope.X, selected.Y + scope.Y, scope.Width, scope.Height);
                            // 九格仍是選單時，V3 只用來判斷來源類型。未被 V3 框出的字可由
                            // 原登錄選單的欄位、原圖筆畫及圖元保護確認，保留既有回貼路徑。
                            if (state.Region.Kind == RegionKind.Dialogue)
                            {
                                state.PaintFringes=fringes.ToArray();
                                state.Region.ConfirmedPaintAreas=atoms.Where(domain.Contains)
                                    .Select(a=>ProfileGeometry.ToRelative(a,domain)).ToArray();
                            }
                            state.RetryPaintEvidence=false;restoredPaintEvidence=retry;
                        }
                    }
                    catch(Exception ex)
                    { DiagnosticLog.Write("overlay.paint_evidence_unavailable",new{region_id=state.Region.Id,capture_id=captureId,exception_type=ex.GetType().Name}); }
                }
            }
            var sourceBounds = new Rectangle(viewport.X + selected.X, viewport.Y + selected.Y, selected.Width, selected.Height);
            if (inferScope && state.ManualScope is Rectangle scopeResult)
            {
                if (scopeResult.IsEmpty)
                {
                    crop?.Dispose();
                    ObserveSource(state.Region.Id, null, sourceBounds, now, captureId,
                        registeredGrid ? "manual_layout_conflict" : "manual_dialogue_panel_unresolved");
                    return;
                }
                verifiedMenuCrop = scopeResult;
            }
            ObserveSource(state.Region.Id, crop, sourceBounds, now, captureId, crop == null ? "detector_text_absent" : null,
                scopedAtoms ?? detectedTextBounds, verifiedMenuCrop: verifiedMenuCrop);
            // 取證恢復只更新顯示幾何；相同來源與已接受譯文不改內容版本，也不再送Provider。
            if(state.Region.Kind==RegionKind.Dialogue&&(restoredPaintEvidence||fringeChanged)&&state.Lines!=null&&state.Submitted==state.Revision&&!state.Suspended)
            {state.GeometryVersion++;Publish(state,null,"更新可安全回貼範圍",intent:DisplayIntent.GeometryOnly);}
        }

        // 2026-11-17 Steve Peng：先用完整當幀筆畫找實體橫列和欄間留白。逐格輸出仍使用原登錄 ID，
        // 原欄界附近的留白供對齊。偵測到穿過欄界的句子或缺少可比欄位時，讓對話維持既有判斷。
        private static RectangleF[] RegisteredGridItems(Bitmap text, TranslationRegion region,
            RegionChangeDetector.Feature feature, long captureId, out RectangleF rowsDomain, out Rectangle indicator)
        {
            rowsDomain = RectangleF.Empty;
            indicator = Rectangle.Empty;
            var client = new Rectangle(Point.Empty, text.Size);
            var graphics = region.IgnoreAreas.Concat(region.MatchedGraphics ?? Array.Empty<RectangleF>())
                .Select(g => ProfileGeometry.ToScreen(g, client)).ToArray();
            var source = MonitoredRowEvidence.Read(text, client, Point.Empty, null, graphics, region.BackgroundTolerance);
            if (source == null) return null;
            int width = client.Width, height = client.Height;
            var pixels = new byte[source.Ink.Length];
            for (int y = 1; y < height - 1; y++)
                for (int x = 1; x < width - 1; x++)
                {
                    int at = y * width + x;
                    int scaled = y * feature.Height / height * feature.Width + x * feature.Width / width;
                    // 沿用同幀已驗出的框邊，避免把左框延伸的亮帶納入首欄文字裁圖。
                    if ((feature.ExcludedRules?[scaled] ?? 0) == 0 && !source.Excluded[at] &&
                        Math.Abs((int)source.Ink[at]) >= source.Contrast * 2) pixels[at] = 1;
                }
            var bands = SceneRegionDetector.TextRows(new RegionChangeDetector.Feature
                { Width = width, Height = height, HasText = true, Pixels = pixels });
            if (bands.Count < 2 || bands.Count >= region.RowEdges.Count) return null;
            int Median(IEnumerable<int> samples)
            {
                var sorted = samples.Order().ToArray();
                return sorted[sorted.Length / 2];
            }
            int letter = Median(bands.Select(band => band.Height));
            int Center(Rectangle band) => band.Top + band.Height / 2;
            var anchored = bands.Select(band => (Band: band, Slot: region.RowEdges.FindLastIndex(edge => edge <= (float)Center(band) / height))).ToArray();
            int rowCount = region.RowEdges.Count - 1;
            if (anchored.Any(row => row.Slot < 0 || row.Slot >= rowCount) ||
                anchored.Select(row => row.Slot).Distinct().Count() != anchored.Length) return null;
            int pitch = Median(anchored.Zip(anchored.Skip(1), (above, below) =>
                (Center(below.Band) - Center(above.Band)) / (below.Slot - above.Slot)));
            if (pitch < letter) return null;
            int first = Median(anchored.Select(row => Center(row.Band) - row.Slot * pitch));
            int top = Math.Max(1, first - pitch / 2);
            int bottom = Math.Min(height - 1, first - pitch / 2 + rowCount * pitch);
            if (bottom <= top) return null;
            Rectangle RowBand(int index) => Rectangle.FromLTRB(1, top + index * (bottom - top) / rowCount,
                width - 1, top + (index + 1) * (bottom - top) / rowCount);
            if (anchored.Any(row => row.Band.Top < RowBand(row.Slot).Top || row.Band.Bottom > RowBand(row.Slot).Bottom))
                return null;
            int gutter = Math.Max(2, letter / 2);
            var projected = new int[width];
            foreach (var band in bands)
                for (int y = band.Top; y < band.Bottom; y++)
                    for (int x = 0; x < width; x++)
                        projected[x] += pixels[y * width + x];
            var cuts = new List<int> { 1 };
            foreach (float boundary in region.ColumnEdges.Skip(1).SkipLast(1))
            {
                int nominal = (int)Math.Round(boundary * width);
                int from = Math.Max(gutter, nominal - letter), to = Math.Min(width - gutter, nominal + letter);
                if (from > to) return null;
                int cut = Enumerable.Range(from, to - from + 1)
                    .OrderBy(x => projected.Skip(x - gutter / 2).Take(gutter).Sum())
                    .ThenBy(x => Math.Abs(x - nominal)).First();
                double score = (double)projected.Skip(cut - gutter / 2).Take(gutter).Sum() / (gutter * Math.Max(1, projected.Max()));
                if (cut <= cuts[^1] || score > region.SmallChangeFraction) return null;
                cuts.Add(cut);
            }
            cuts.Add(width - 1);
            int columns = cuts.Count - 1;
            var slots = new Rectangle[rowCount * columns];
            var contents = new Rectangle[slots.Length];
            var native = new RegionChangeDetector.Feature { Width = width, Height = height, HasText = true, Pixels = pixels };
            var components = RegionChangeDetector.Components(native)
                .Select(part => (Points: part, Bounds: RegionCursorAnalysis.ComponentBounds(part))).ToArray();
            foreach (var (_, row) in anchored)
            {
                var physicalRow = RowBand(row);
                for (int column = 0; column < columns; column++)
                {
                    // 以完整實體列槽收齊分離的濁點、長音及字尾。只拿字帶核心會漏掉 CRT 畫面的細字緣。
                    var lane = Rectangle.FromLTRB(cuts[column], physicalRow.Top, cuts[column + 1], physicalRow.Bottom);
                    var points = new List<Point>();
                    for (int y = lane.Top; y < lane.Bottom; y++)
                        for (int x = lane.Left; x < lane.Right; x++)
                            if (pixels[y * width + x] != 0) points.Add(new Point(x, y));
                    if (points.Count == 0) continue;
                    int index = row * columns + column;
                    slots[index] = lane;
                    contents[index] = RegionCursorAnalysis.ComponentBounds(points);
                }
            }
            if (!Enumerable.Range(0, columns).All(column => contents.Where((_, i) => i % columns == column).Any(item => !item.IsEmpty)) ||
                !contents.Chunk(columns).Any(row => row.All(item => !item.IsEmpty))) return null;

            // 2026-11-17 Steve Peng：首字「ド」的局部也像箭頭；單靠輪廓把它扣掉會切字。
            // 暫時拿開完整部件後，須由既有游標評分在所有實體項目間確認唯一側邊及正文留白。
            // 只扣當幀證實的部件，所有其餘原筆畫均參加裁圖。
            var occupied = Enumerable.Range(0, contents.Length).Where(i => !contents[i].IsEmpty).ToArray();
            foreach (var component in components)
            {
                var shape = component.Bounds;
                int index = Array.FindIndex(contents, item => item.Left == shape.Left && item.Contains(shape) && item.Right > shape.Right);
                if (index < 0 || !(RegionCursorAnalysis.IsPointer(component.Points, shape) ||
                    RegionCursorAnalysis.PointerWithAlignedSpine(component.Points, shape))) continue;
                var neighbours = components.Where(part => slots[index].Contains(part.Bounds) &&
                    !shape.Contains(part.Bounds)).ToArray();
                // 使用游標評分既有的最小輪廓支持，讓掃描線碎點不會把正文邊界拉回箭頭內。
                // 實際裁圖仍保留所有非游標筆畫，使用原擦除孔的上下兩像素邊緣保護。
                var body = neighbours.Where(part => part.Points.Count >= 4)
                    .Select(part => part.Bounds).DefaultIfEmpty().Aggregate(Rectangle.Union);
                if (body.IsEmpty || body.Left < shape.Right) continue;
                var trial = occupied.Select(i => i == index ? body : contents[i]).ToArray();
                var protection = Rectangle.Intersect(Rectangle.Inflate(shape, 0, 2), slots[index]);
                bool VerifiedGap(Rectangle gap)
                {
                    if (gap.Left != shape.Right || gap.Right != body.Left || gap.Top != shape.Top || gap.Bottom != shape.Bottom)
                        return false;
                    int uncertain = 0;
                    for (int y = gap.Top; y < gap.Bottom; y++)
                        for (int x = gap.Left; x < gap.Right; x++)
                            if (source.Excluded[y * width + x] || pixels[y * width + x] != 0) uncertain++;
                    return uncertain <= (long)gap.Width * gap.Height * region.SmallChangeFraction;
                }
                var selector = RegionCursorAnalysis.Analyze(native, trial, captureId, verifiedSlots: true,
                    alignPointerSpine: true, components: components, verifiedNativeGap: VerifiedGap);
                if (!selector.Candidates.Any(candidate => candidate.Bounds == shape && candidate.Decision == "Confirmed")) continue;
                indicator = protection;
                contents[index] = neighbours.Where(part => !protection.Contains(part.Bounds))
                    .Select(part => part.Bounds).Aggregate(Rectangle.Union);
                break;
            }
            rowsDomain = ProfileGeometry.ToRelative(Rectangle.FromLTRB(0, top, width, bottom), client);
            return contents.Select((item, i) => item.IsEmpty ? RectangleF.Empty :
                ProfileGeometry.ToRelative(Rectangle.Intersect(Rectangle.Inflate(item, 2, 2), slots[i]), client)).ToArray();
        }

        // 2026-11-15 Steve Peng：原登錄框內可能同時出現獨立面板，固定九格也可能接到一整段對話。
        // 用已取得的同幀 V3 行與原圖分隔證據決定來源。null 沿用登錄，Empty 保留原畫面。
        private static Rectangle? ResolveRegisteredScope(Bitmap original, Rectangle inner, Rectangle[] atoms,
            TranslationRegion registration, long captureId)
        {
            if (atoms.Length < 2) return null;
            var panel = new TextPanelMap(original, registration.BackgroundTolerance);
            var groups = panel.Groups(atoms);
            bool IsParagraph(Rectangle body, Rectangle[] members)
            {
                if (members.Length < 2) return false;
                // V3 可能把相鄰句首合成直框。用同一面板的既有灰階行投影核對實體橫列。
                var evidence = MonitoredRowEvidence.Read(original, body, body.Location, members, null, registration.BackgroundTolerance);
                if (evidence == null) return false;
                var ink = evidence.Ink.Select(strength => Math.Abs((int)strength) >= evidence.Contrast * 2 ? (byte)1 : (byte)0).ToArray();
                var bands = SceneRegionDetector.TextRows(new RegionChangeDetector.Feature
                    { Width = body.Width, Height = body.Height, Pixels = ink, HasText = true });
                var lines = bands.Select(band =>
                {
                    int left = body.Width, right = 0;
                    for (int y = band.Top; y < band.Bottom; y++)
                        for (int x = 0; x < body.Width; x++)
                            if (ink[y * body.Width + x] != 0)
                            { left = Math.Min(left, x); right = Math.Max(right, x + 1); }
                    return Rectangle.FromLTRB(body.X + left, body.Y + band.Top, body.X + right, body.Y + band.Bottom);
                }).ToArray();
                bool paragraph = lines.Length >= 2 &&
                    lines.Count(line => line.Width >= line.Height * DialogueParagraphAspect) >= 2 &&
                    lines.Zip(lines.Skip(1), (first, second) => Math.Min(first.Right, second.Right) >
                        Math.Max(first.Left, second.Left)).All(overlaps => overlaps);
                DiagnosticLog.Write("region.registered_paragraph", new { capture_id = captureId, registration.Id, body,
                    members, lines, paragraph });
                return paragraph;
            }
            DiagnosticLog.Write("region.registered_panels", new { capture_id = captureId, registration.Id, inner, atoms, groups });
            if (registration.Kind == RegionKind.Menu)
            {
                bool crossesColumn = registration.ColumnEdges.Skip(1).SkipLast(1).Any(edge =>
                {
                    int columnX = inner.Left + (int)Math.Round(edge * inner.Width);
                    return atoms.Any(atom => atom.Left + atom.Height <= columnX && columnX <= atom.Right - atom.Height);
                });
                if (!crossesColumn) return null;
                return groups.Length == 1 && IsParagraph(groups[0], atoms)
                    ? Rectangle.Intersect(Rectangle.Inflate(groups[0], 2, 2), inner) : Rectangle.Empty;
            }

            if (groups.Length == 1)
            {
                var body = groups[0];
                int margin = atoms.Select(atom => atom.Height).Order().ElementAt(atoms.Length / 2);
                var around = Rectangle.Intersect(Rectangle.Inflate(body, margin, 0), inner);
                var evidence = MonitoredRowEvidence.Read(original, around, around.Location, atoms, null, registration.BackgroundTolerance);
                if (evidence != null && MonitoredRowEvidence.FindCurrentMenuSelector(evidence, captureId).Selector?.IndicatorAvailable == true)
                    return Rectangle.Empty;
                return null;
            }
            var paragraphs = groups.Where(body => IsParagraph(body, atoms.Where(body.Contains).ToArray())).ToArray();
            if (paragraphs.Length != 1) return Rectangle.Empty;
            var allowed = Rectangle.Intersect(Rectangle.Inflate(paragraphs[0], 2, 2), inner);
            return groups.Any(group => group != paragraphs[0] && allowed.IntersectsWith(group))
                ? Rectangle.Empty : allowed;
        }

        // 2026-11-10 Steve Peng：手動只框正文時，V3 外擴跨過一個選取邊會丟掉整個字框。
        // 僅在同幀越界帶都是已校準底色時保留交集；真筆畫、框線及未知內容仍保留原畫面。
        private static Rectangle RegisteredDialoguePaintAtom(Bitmap frame,Rectangle domain,Rectangle candidate,Color panel,int tolerance,
            bool allowBackgroundFringe,out Rectangle fringe)
        {
            fringe=Rectangle.Empty;
            if(domain.Contains(candidate))return candidate;
            if(!allowBackgroundFringe||!domain.Contains(candidate.Left+candidate.Width/2,candidate.Top+candidate.Height/2)||
                !new Rectangle(Point.Empty,frame.Size).Contains(candidate))return Rectangle.Empty;
            var inside=Rectangle.Intersect(domain,candidate);
            if(inside.Width==candidate.Width&&inside.Top==candidate.Top)
                fringe=Rectangle.FromLTRB(candidate.Left,inside.Bottom,candidate.Right,candidate.Bottom);
            else if(inside.Width==candidate.Width&&inside.Bottom==candidate.Bottom)
                fringe=Rectangle.FromLTRB(candidate.Left,candidate.Top,candidate.Right,inside.Top);
            else if(inside.Height==candidate.Height&&inside.Left==candidate.Left)
                fringe=Rectangle.FromLTRB(inside.Right,candidate.Top,candidate.Right,candidate.Bottom);
            else if(inside.Height==candidate.Height&&inside.Right==candidate.Right)
                fringe=Rectangle.FromLTRB(candidate.Left,candidate.Top,inside.Left,candidate.Bottom);
            else return Rectangle.Empty;
            return IsPaintFringeBackground(frame,fringe,panel,tolerance)?inside:Rectangle.Empty;
        }

        private static bool IsPaintFringeBackground(Bitmap frame,Rectangle fringe,Color panel,int tolerance)
        {
            if(!new Rectangle(Point.Empty,frame.Size).Contains(fringe))return false;
            for(int y=fringe.Top;y<fringe.Bottom;y++)
            for(int x=fringe.Left;x<fringe.Right;x++)
            {
                var pixel=frame.GetPixel(x,y);
                if(Math.Abs(pixel.R-panel.R)>tolerance||Math.Abs(pixel.G-panel.G)>tolerance||
                    Math.Abs(pixel.B-panel.B)>tolerance)return false;
            }
            return true;
        }

        // 只提早撤下原文已完全變成一致平色或 2×2 底色的區域。任何筆畫、游標或未知圖案仍走原流程。
        internal static bool IsFlatSource(Bitmap frame, Rectangle source, IReadOnlyList<Rectangle> rows)
        {
            if (rows.Count == 0 || !new Rectangle(Point.Empty, frame.Size).Contains(source) ||
                rows.Any(row => row.Width <= 0 || row.Height <= 0 || !new Rectangle(Point.Empty, source.Size).Contains(row)))
                return false;
            var domain = rows.Aggregate(Rectangle.Union);
            var sample = domain;
            sample.Offset(source.Location);
            using var crop = frame.Clone(sample, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var pixels = new TextPanelMap(crop);
            var palette = new int?[4];
            foreach (var row in rows)
                for (int y = row.Top - domain.Top; y < row.Bottom - domain.Top; y++)
                    for (int x = row.Left - domain.Left; x < row.Right - domain.Left; x++)
                    {
                        int phase = (x & 1) | (y & 1) << 1;
                        int argb = pixels.Pixel(x, y).ToArgb();
                        if (palette[phase] is int expected && argb != expected) return false;
                        palette[phase] = argb;
                    }
            return true;
        }

        // 2026-11-14 Steve Peng：整段只剩子框時，以同座標的完整正文核對追蹤資格。
        // 保留原 owner／列結構／覆蓋要求，沿用已有擷取證據。RGB 全等只供免重算前景等純工作捷徑。
        private bool HasSameTrackedRows(State state,Bitmap frame,Rectangle outer,long captureId)
        {
            var probe=MakeRetirementProbe(state);
            if(probe==null||probe.Source!=outer)return false;
            var existing=LatestRowCheck?.Invoke(state.Region.Id);
            if(existing?.CaptureId==captureId&&existing.Probe.Revision==probe.Revision&&
                existing.Probe.Epoch==probe.Epoch&&ReferenceEquals(existing.Probe.Reference,probe.Reference))
                return existing.RetirementReason==null&&existing.Foreground.IsEmpty&&existing.Result.Content==MonitoredRowEvidence.Content.Same;
            var stamp=new WindowCaptureSource.FrameSnapshot(frame,0,IntPtr.Zero,captureId,
                Stopwatch.GetTimestamp(),default,observedViewport,observedViewport,96,"tracked_source");
            return CheckCapturedRows(probe,stamp) is {RetirementReason:null,Foreground.IsEmpty:true,Result.Content:MonitoredRowEvidence.Content.Same};
        }

        private static bool SameSourcePixels(Bitmap left, Bitmap right) => left != null && right != null && left.Size == right.Size &&
            RegionChangeDetector.SourceChangeFraction(left, right) == 0;

        // 2026-11-01 Steve Peng：原多 consumer 沒有逐一記錄，無法分辨既有 capture memo 與再次 NN。
        // 輸入是本次真用途及存活 Bitmap，只讀尺寸／格式；不保存引用、不重做 Detect、不改 memo 或來源。
        private void LogPaintDetectorUse(string consumer,long captureId,long started,bool reusedCapture,Bitmap input,int boxes,
            Rectangle? query=null,string regionId=null,string inputKind=null,bool sourceInvalidated=true)
        {
            if(DiagnosticLog.Current?.Enabled!=true)return;
            long finished=Stopwatch.GetTimestamp();
            DiagnosticLog.Write("analysis.node",new {action="detector.paint_request",capture_id=captureId,region_id=regionId,
                started_timestamp=started,finished_timestamp=finished,stopwatch_frequency=Stopwatch.Frequency,
                elapsed_ms=Stopwatch.GetElapsedTime(started,finished).TotalMilliseconds,boxes,outcome=reusedCapture?"capture_memo_hit":"detected",
                parameters=new {consumer,input_kind=inputKind??(consumer=="changed_source_recheck"?"current_source_query_rgb":"original_rgb_full_frame"),
                    detector_instance=System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(manualPaintDetector),
                    reused_capture_result=reusedCapture,detect_invoked=!reusedCapture,
                    engine_reused_frame=reusedCapture?(bool?)null:manualPaintDetector.ReusedFrame,
                    source_invalidated=sourceInvalidated,change_areas_state="null",options_fingerprint=(manualPaintDetector?.EffectiveOptions ?? profile.Detector).Fingerprint,
                    source_width=input.Width,source_height=input.Height,pixel_format=input.PixelFormat.ToString(),query_bounds=query}});
        }

        // 2026-10-23 Steve Peng：登錄區原沿用舊樣式，自動字色只猜黑白；監看改取當次 RGB 底色及正向筆畫字色。
        // 僅 controller 使用；保留字級與 padding，不修改輸入圖、保存 profile 或單次快捷翻譯。
        private static void RefreshCapturedPanelColor(TranslationRegion region, Bitmap source, RegionChangeDetector.Feature feature = null)
        {
            var panels = new TextPanelMap(source, region.BackgroundTolerance);
            var box = new Rectangle(Point.Empty, source.Size);
            Color color = panels.Background(box);
            region.PanelColorArgb = region.Style.BackgroundArgb = color.ToArgb();
            if (feature?.HasText == true)
            {
                var foreground = panels.Colors(box, feature).Foreground;
                if (!foreground.IsEmpty) region.Style.ForegroundArgb = foreground.ToArgb();
            }
        }

        // 固定基準取自實際送出／接受的完整原圖；每區只留一份 clone，容差內更新 Image 不前移基準。
        private void SetObservationImage(State state, Bitmap image)
        {
            state.ObservationImage?.Dispose();
            state.ObservationImage = image == null ? null : (Bitmap)image.Clone();
            state.ObservationFeature = image == null ? null : state.Feature;
            state.ObservationBounds = image == null ? Rectangle.Empty : state.Bounds;
            state.ObservationViewport = image == null ? Rectangle.Empty : observedViewport;
            state.ObservationCrop = image == null ? Rectangle.Empty : state.TextCrop;
            state.ObservationAnchorId = image == null ? 0 : state.LastCaptureId;
            var menuItems=state.Decision?.MenuItems;
            if(image!=null&&state.Feature?.HasText==true&&!state.Region.AutomaticallyDetected&&state.Region.Kind==RegionKind.Menu&&
                state.Region.ColumnEdges.Count==3&&state.Region.RowEdges.Count>=5&&profile.MenuTransport==MenuTransportMode.PerColumn)
            {
                var source=SourceAreas(state,image);
                if(TextRegionMap.HasSparseMenuColumns(source.Count,i=>source[i].IsEmpty))menuItems=source.ToArray();
            }
            state.ObservationMenuTextAreas = image != null && state.Region.Kind == RegionKind.Menu
                ? (menuItems ?? state.Feature?.SafeAreas)?.Where(area => !area.IsEmpty)
                    .Select(area => ProfileGeometry.ToScreen(area, state.TextCrop)).ToArray()
                : null;
            state.ObservationGraphics = image == null ? Array.Empty<Rectangle>() : CurrentGraphicPixels(state.Region,
                state.CursorAreas,state.TextCrop);
            state.ObservationCursorProof = image == null ? Array.Empty<Rectangle>() : state.CursorProof;
            state.ObservationConfirmedGraphics = image == null ? Array.Empty<Rectangle>() :
                ConfirmedGraphicPixels(state.Region, state.CursorProof, state.TextCrop);
            state.ObservationMenuItems=image==null?null:menuItems;
            state.ObservationRows = state.CurrentRows = image == null ? null : ReadMonitoredRows(state, image, state.TextCrop,
                state.Bounds, observedViewport, state.Feature, state.ObservationConfirmedGraphics, state.ObservationCursorProof.Count > 0,
                state.DialogueGraphicProof);
            state.CurrentRowsCaptureId = state.CurrentRows == null ? 0 : state.LastCaptureId;
            if (state.VerifiedRemovedMenuEdge is { } edge &&
                (edge.Revision != state.Revision || edge.Inner != state.ObservationRows?.Domain))
                state.VerifiedRemovedMenuEdge = null;
        }

        // 2026-11-03 Steve Peng：同份來源／孔的座標只換算一次；穩定基準與最新圖分開，不借用下一幀的孔。
        private static Rectangle[] CurrentGraphicPixels(TranslationRegion region,IReadOnlyList<RectangleF> cursors,Rectangle crop)
            => region.IgnoreAreas.Concat(region.MatchedGraphics??Array.Empty<RectangleF>()).Concat(cursors??Array.Empty<RectangleF>())
                .Where(a=>!a.IsEmpty).Select(a=>ProfileGeometry.ToScreen(a,crop)).Distinct().ToArray();

        private static Rectangle[] ConfirmedGraphicPixels(TranslationRegion region, IReadOnlyList<Rectangle> cursorProof, Rectangle crop) =>
            region.IgnoreAreas.Concat(region.MatchedGraphics ?? Array.Empty<RectangleF>()).Where(a=>!a.IsEmpty)
                .Select(a => ProfileGeometry.ToScreen(a, crop))
                .Concat(cursorProof).Where(a => !a.IsEmpty).Distinct().ToArray();

        // 2026-11-03 Steve Peng：只在前後兩幀都找到游標且相反位置確為底色時保留譯文。
        // 每個非游標像素須保持原值；兩幀都遮住的位置發生變化也必須重新確認。
        internal static bool IsOnlyCursorMove(Bitmap previous,Bitmap current,Rectangle crop,
            IReadOnlyList<Rectangle> before,IReadOnlyList<Rectangle> after,Color background)
        {
            if(previous==null||current==null||previous.Size!=current.Size||before.Count==0||after.Count==0||
                before.SequenceEqual(after)||!new Rectangle(Point.Empty,current.Size).Contains(crop))return false;
            bool entered=false,left=false;
            for(int y=crop.Top;y<crop.Bottom;y++)
                for(int x=crop.Left;x<crop.Right;x++)
                {
                    var prior=previous.GetPixel(x,y);
                    var next=current.GetPixel(x,y);
                    if(prior.ToArgb()==next.ToArgb())continue;
                    bool oldHole=before.Any(b=>b.Contains(x,y));
                    bool newHole=after.Any(b=>b.Contains(x,y));
                    if(oldHole&&!newHole&&next.ToArgb()==background.ToArgb())left=true;
                    else if(newHole&&!oldHole&&prior.ToArgb()==background.ToArgb())entered=true;
                    else return false;
                }
            return entered&&left;
        }

        // 2026-11-07：同一欄內移動游標時，模型可能把游標與文字合成一框，或另報一塊游標尖端。
        // 舊項目只供對位；當幀必須重新確認游標、完整文字和擴出範圍，才可沿用原裁圖與排版。
        private RegionCursorAnalysis.Observation ReviewTrackedMenuSelector(State state, Bitmap frame,
            RegionGeometryDiagnostics.Region geometry, long frameId, out RowCaptureCheck checkedRows)
        {
            checkedRows = null;
            var region = state.Region;
            if (region.ColumnEdges.Count > 2)
                return ReviewTrackedMenuColumns(state, frame, geometry, frameId, out checkedRows);
            var previous = state.ObservationImage;
            if (!region.TextOnlyDetection || region.TextBounds != new RectangleF(0, 0, 1, 1) ||
                !state.SelectorMenu || state.Suspended || state.Submitted != state.Revision ||
                (state.Lines == null && flight?.State != state) || region.ColumnEdges.Count != 2 ||
                (geometry != null && (!geometry.AcceptedSourcesCovered || geometry.Lines.Length == 0 ||
                    geometry.Lines.Any(line => line.ColumnId != geometry.Lines[0].ColumnId))) ||
                state.ObservationMenuTextAreas is not { Length: >= 2 } rows || rows.Length != region.RowEdges.Count - 1 ||
                state.ObservationCursorProof.Count == 0 || previous == null || state.Bounds != state.ObservationBounds ||
                state.Bounds != ProfileGeometry.ToScreen(region.Bounds, observedViewport) ||
                state.ObservationCrop != new Rectangle(Point.Empty, previous.Size) || state.Bounds.Size != previous.Size)
                return null;

            var previousBounds = state.ObservationBounds;
            previousBounds.Offset(-observedViewport.X, -observedViewport.Y);
            var oldPointer = state.ObservationCursorProof.Aggregate(Rectangle.Union);
            bool left = oldPointer.Right <= rows.Min(row => row.Left);
            if (!left && oldPointer.Left < rows.Max(row => row.Right)) return null;
            var frameRows = rows.Select(row => { row.Offset(previousBounds.Location); return row; }).ToArray();
            var lines = geometry?.Lines.Select(line => line.Bounds).ToArray() ?? Array.Empty<Rectangle>();
            if (geometry != null && !frameRows.All(row => lines.Any(row.IntersectsWith))) return null;

            long started = Stopwatch.GetTimestamp();
            int height = rows.Select(row => row.Height).Order().ElementAt(rows.Length / 2);
            var scope = Rectangle.Intersect(Rectangle.Inflate(Rectangle.Union(previousBounds, geometry?.Bounds ?? previousBounds), height / 4, 0),
                new Rectangle(Point.Empty, frame.Size));
            if (!scope.Contains(previousBounds) || lines.Any(line => !scope.Contains(line))) return null;
            Rectangle Local(Rectangle box) { box.Offset(-scope.X, -scope.Y); return box; }
            var items = frameRows.Select(Local).ToArray();
            using var sample = frame.Clone(scope, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var panel = new TextPanelMap(sample, region.BackgroundTolerance);
            var client = new Rectangle(Point.Empty, scope.Size);
            var pattern = panel.BackgroundPattern(client, items);
            // 2026-11-16 Steve Peng：底色沒有 2×2 相位時，移列後帶到游標的字框不再直接失去覆核資格。
            // 只在偵測框向先前游標側擴出時，依當幀底色和已確認列槽核對游標。正文仍用原對齊與分數。
            // 2026-11-29 Steve Peng：已確認的兩列選單可能在游標移列時仍落在舊框內。
            // 仍須用當幀原圖確認單一分隔游標，再比較兩列完整文字。
            if (pattern == null && (geometry == null ||
                (rows.Length != 2 &&
                 (left ? geometry.Bounds.Left >= previousBounds.Left : geometry.Bounds.Right <= previousBounds.Right))))
                return null;
            var solid = pattern == null ? panel.Background(client) : default;
            var mask = new byte[checked(scope.Width * scope.Height)];
            for (int y = 0; y < scope.Height; y++)
                for (int x = 0; x < scope.Width; x++)
                    if (!panel.IsBackdrop(x, y, solid, pattern)) mask[y * scope.Width + x] = 1;

            var feature = new RegionChangeDetector.Feature { Width = scope.Width, Height = scope.Height, Pixels = mask };
            var pointers = new List<Rectangle>();
            if (pattern == null)
            {
                var selector = RegionCursorAnalysis.Analyze(feature, items, frameId,
                    verifiedSlots: true, alignPointerSpine: true, nativeContourSeam: true);
                if (!selector.IndicatorAvailable) return null;
                var candidate = selector.Candidates.Single(c => c.Decision == "Confirmed");
                if (candidate.Side != (left ? "Left" : "Right") || !Rectangle.Inflate(client, -1, -1).Contains(candidate.Bounds))
                    return null;
                pointers.Add(candidate.Bounds);
            }
            else foreach (var points in RegionChangeDetector.Components(feature))
            {
                var box = Rectangle.FromLTRB(points.Min(p => p.X), points.Min(p => p.Y),
                    points.Max(p => p.X) + 1, points.Max(p => p.Y) + 1);
                if (box.Left == 0 || box.Top == 0 || box.Right == scope.Width || box.Bottom == scope.Height ||
                    (left ? box.Right > items.Min(row => row.Left) : box.Left < items.Max(row => row.Right)) ||
                    !RegionCursorAnalysis.IsPointer(points, box)) continue;
                var matches = items.Where(row => box.Width <= row.Height * 1.25 &&
                    box.Height >= row.Height * .25 && box.Height <= row.Height * 1.25 &&
                    Math.Abs(box.Top + box.Height * .5 - row.Top - row.Height * .5) <= row.Height * .35 &&
                    (left ? row.Left - box.Right : box.Left - row.Right) <= row.Height * .85).ToArray();
                if (matches.Length != 1) continue;
                int seam = left ? box.Right : box.Left - 2;
                if (seam < 0 || seam + 2 > scope.Width || Enumerable.Range(matches[0].Top, matches[0].Height)
                    .Any(y => mask[y * scope.Width + seam] != 0 || mask[y * scope.Width + seam + 1] != 0)) continue;
                pointers.Add(box);
            }
            if (pointers.Count != 1) return null;
            var pointer = pointers[0];
            var framePointer = pointer;
            framePointer.Offset(scope.Location);
            if (lines.Any(line => !frameRows.Any(line.IntersectsWith) && !framePointer.IntersectsWith(line))) return null;

            // 候選框擴出舊區時，只有當幀游標及已證底紋可被捨去。先驗新框外圍，再驗舊區所有未遮擋像素。
            var oldBounds = Local(previousBounds);
            foreach (var line in lines.Select(Local))
                for (int y = line.Top; y < line.Bottom; y++)
                    for (int x = line.Left; x < line.Right; x++)
                        if (!oldBounds.Contains(x, y) && !pointer.Contains(x, y) && mask[y * scope.Width + x] != 0)
                            return null;
            // 既有輪廓及行間留白仍要成立，已定位的游標只作排除。用原容差的正文分數
            // 取代掃到一個超出固定灰階差的點就否決，並依兩次不同擷取的原文字帶比較。
            var reference=state.ObservationRows;
            if(reference==null||reference.Domain!=previousBounds||
                reference.Items.Any(framePointer.IntersectsWith))return null;
            var current=MonitoredRowEvidence.Read(frame,previousBounds,previousBounds.Location,reference.Items,
                new[]{framePointer},region.BackgroundTolerance);
            if(MonitoredRowEvidence.Compare(reference,current,region.SmallChangeFraction).Content!=MonitoredRowEvidence.Content.Same)
                return null;
            var footprint = Rectangle.Intersect(framePointer, previousBounds);
            footprint.Offset(-previousBounds.X, -previousBounds.Y);
            return new(frameId, Array.Empty<RegionCursorAnalysis.Candidate>(),
                footprint.Width > 0 && footprint.Height > 0 ? new[] { footprint } : Array.Empty<Rectangle>(),
                true, "verified_tracked_menu_selector", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        // 2026-11-12 Steve Peng：多欄選單的同一字可被拆成多個 V3 框。先比較完整舊正文
        // 和當幀圖元，再讓既有列槽繼續映射。框數沒有變也可能漏認游標，
        // 因此以正文與圖元證據判定。額外正文或不完整證據仍交原分類。
        private RegionCursorAnalysis.Observation ReviewTrackedMenuColumns(State state, Bitmap frame,
            RegionGeometryDiagnostics.Region geometry, long frameId, out RowCaptureCheck checkedRows)
        {
            checkedRows = null;
            var probe = MakeRetirementProbe(state);
            // 2026-11-14 Steve Peng：移列時 V3 可把相鄰欄併成一行。只有新擷取能證明
            // 已確認的完整列槽仍成立，暫定的欄號不重寫來源或畫權。
            // 2026-11-13 Steve Peng：回焦時先用新擷取確認既有行槽。重新分組的 V3 框可能漏掉濁點，
            // 造成「同一內容」已通過卻縮小回貼範圍。當前游標及回貼資格仍以新擷取核對。
            bool restoringFocus = state.Suspended && state.Lines != null &&
                state.VisibilityEpoch < observationVisibilityEpoch;
            if (probe?.ConfirmedMenuColumns != true || geometry?.AcceptedSourcesCovered != true ||
                !state.Region.TextOnlyDetection || state.Region.TextBounds != new RectangleF(0, 0, 1, 1) ||
                !state.SelectorMenu || (state.Suspended && !restoringFocus) || state.ForegroundOccluded ||
                state.ObservationViewport != observedViewport || state.Submitted != state.Revision)
                return null;

            long started = Stopwatch.GetTimestamp();
            var previousEpoch = probe.Epoch;
            probe = probe with { Epoch = observationVisibilityEpoch };
            var check = LatestRowCheck?.Invoke(state.Region.Id);
            if (check?.CaptureId != frameId || check.Probe.Epoch != probe.Epoch ||
                check.Probe.Revision != probe.Revision || check.Probe.Geometry != probe.Geometry ||
                check.Probe.Contract != probe.Contract || !ReferenceEquals(check.Probe.Reference, probe.Reference))
                check = CheckCapturedRows(probe, new WindowCaptureSource.FrameSnapshot(frame, 0, IntPtr.Zero, frameId,
                    started, default, observedViewport, observedViewport, 96, "menu_layout"));
            if (check?.Result.Content != MonitoredRowEvidence.Content.Same || check.RetirementReason != null ||
                !check.Foreground.IsEmpty || check.Current.SelectorBounds.IsEmpty)
                return null;
            if (restoringFocus && check.Result.Rows.Any(row => row.Alignment != Point.Empty))
                return null;

            var prior = probe.Reference;
            var selector = check.Current.SelectorBounds;
            var candidates = geometry.Candidates.Where(candidate => candidate.LineId.HasValue)
                .Select(candidate => candidate.Bounds).ToArray();
            // 獨立的新候選交原分類。已對應的候選微幅越界時，將界外筆畫納入同一列的原分數，
            // 一個邊緣點不否決整欄，也不可把新文字算成游標。
            if (candidates.Length == 0 || candidates.Any(box => !prior.Items.Any(box.IntersectsWith) && !selector.IntersectsWith(box)))
                return null;
            var outside = candidates.Where(box => !prior.Domain.Contains(box)).ToArray();
            int extraInk = 0;
            if (outside.Length > 0)
            {
                var scope = outside.Aggregate(prior.Domain, Rectangle.Union);
                var expanded = MonitoredRowEvidence.Read(frame, scope, scope.Location, prior.Items, new[] { selector }, probe.BackgroundTolerance);
                if (expanded == null) return null;
                for (int row = 0; row < prior.Rows.Length; row++)
                {
                    int top = row == 0 ? scope.Top : prior.Rows[row].Top;
                    int bottom = row == prior.Rows.Length - 1 ? scope.Bottom : prior.Rows[row].Bottom;
                    int added = 0;
                    for (int y = top; y < bottom; y++)
                        for (int x = scope.Left; x < scope.Right; x++)
                        {
                            if (prior.Domain.Contains(x, y)) continue;
                            int i = (y - scope.Top) * scope.Width + x - scope.Left;
                            if (!expanded.Excluded[i] && expanded.Ink[i] != 0 && outside.Any(box => box.Contains(x, y)))
                                added++;
                        }
                    var score = check.Result.Rows[row];
                    if (added > 0 && (double)(score.Added + score.Lost + added) /
                        (score.InkBefore + score.InkAfter + added) > probe.Tolerance)
                        return null;
                    extraInk += added;
                }
            }

            var crop = state.Bounds;
            crop.Offset(-observedViewport.X, -observedViewport.Y);
            var footprint = Rectangle.Intersect(crop, selector);
            footprint.Offset(-crop.X, -crop.Y);
            checkedRows = check;
            if (DiagnosticLog.Current?.Enabled == true)
                DiagnosticLog.Write("region.menu_rows_retained", new { region_id = state.Region.Id, capture_id = frameId,
                    anchor_capture_id = state.ObservationAnchorId, state.Revision, candidate_items = candidates.Length,
                    proposed_columns = geometry.Lines.Select(line => line.ColumnId).Distinct().Count(), border_ink = extraInk,
                    confirmed_items = prior.Items.Length, selector, check.Result.Difference, check.Result.Rows, probe.Tolerance,
                    elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    restoring_focus = restoringFocus, previous_visibility_epoch = previousEpoch, visibility_epoch = observationVisibilityEpoch,
                    source = prior.Domain }, state.Operation);
            return new(frameId, Array.Empty<RegionCursorAnalysis.Candidate>(),
                footprint.Width > 0 && footprint.Height > 0 ? new[] { footprint } : Array.Empty<Rectangle>(),
                true, "aligned_confirmed_menu_rows", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        // 2026-11-04 Steve Peng：從等待穩定起就用已確認的文字框，與整欄送圖／平均排版的外框分開。登錄區用完整擷取圖內座標，
        // 內框抖動只影響顯示幾何。文字框內不挖游標孔，避免掩蓋游標碰字或同幀換字。
        private bool WatchedMenuTextUnchanged(State state, Bitmap image, Rectangle crop,
            Rectangle bounds, IReadOnlyList<Rectangle> detectedTextBounds, IReadOnlyList<Rectangle> cursorProof = null,
            IReadOnlyList<RectangleF> currentTextAreas = null)
        {
            if (state.ObservationRows == null || image == null || state.ObservationMenuTextAreas is not { Length: > 0 } prior)
                return false;
            var origin = new Point(bounds.X-observedViewport.X,bounds.Y-observedViewport.Y);
            Rectangle Map(Rectangle item) { item.Offset(origin.X-crop.X,origin.Y-crop.Y); return item; }
            var items = prior.Select(item => {
                item.Offset(state.ObservationRows.Domain.X-state.ObservationCrop.X,state.ObservationRows.Domain.Y-state.ObservationCrop.Y);
                return item;
            }).ToArray();
            if (detectedTextBounds?.Any(box => crop.Contains(box) && !items.Any(Map(box).IntersectsWith)) == true)
                return false;
            var current = MonitoredRowEvidence.Read(image,crop,origin,items,
                ConfirmedGraphicPixels(state.Region,cursorProof ?? Array.Empty<Rectangle>(),crop).Select(Map).ToArray(),
                state.Region.BackgroundTolerance);
            if (cursorProof == null) current = MonitoredRowEvidence.WithCurrentMenuSelector(current,Math.Max(1,captureSequence));
            return MonitoredRowEvidence.Compare(state.ObservationRows,current,state.Region.SmallChangeFraction).Content ==
                MonitoredRowEvidence.Content.Same;
        }

        private sealed record RegionDecision(RegionKind Kind,string Source,string Reason,long CaptureId,
            RectangleF[] MenuItems=null)
        {
            internal object Rules { get; init; }
            internal bool PanelCaptionVerified { get; init; }
            internal bool AlignedLongerTail { get; init; }
            internal string WrappedValue { get; init; }
            internal bool TextSourceQualified { get; init; }
        }
        private sealed record MenuAtlasPart(Rectangle Bounds,int[] Slots);
        private sealed record SourcePlan(long CaptureId, long Revision, Rectangle Bounds, IReadOnlyList<RectangleF> Areas,
            MenuAtlasPart[] MenuAtlasParts);

        // 2026-11-03 Steve Peng：正式請求使用同一次來源計畫；越界、缺項或確認文字未覆蓋時停在本區。
        private SourcePlan PlanSource(State state, out string reason)
        {
            bool manualDialogue=!state.Region.AutomaticallyDetected && state.Region.Kind==RegionKind.Dialogue;
            bool explicitFragments=manualDialogue && state.Region.ManualSourceFragments?.Count>0;
            var areas = explicitFragments ? state.Region.ManualSourceFragments.OrderBy(area=>area.Top).ThenBy(area=>area.Left).ToArray() :
                manualDialogue && state.Region.ManualSourceBounds is RectangleF manual ? new[]{manual} :
                manualDialogue && state.ManualScope is { IsEmpty: false } ? new[] { new RectangleF(0, 0, 1, 1) } : SourceAreas(state);
            var positive = areas.Where(a => !a.IsEmpty).Select(a => ProfileGeometry.ToScreen(a, state.Bounds)).ToArray();
            reason = null;
            if (positive.Length == 0) reason = "無法確認原文字形位置";
            else if (positive.Any(r => r.Width <= 0 || r.Height <= 0 || !state.Bounds.Contains(r)))
                reason = "原文來源範圍越界";
            else if(explicitFragments && positive.Where((box,index)=>positive.Take(index).Any(box.IntersectsWith)).Any())
                reason = "指定的文字子區映射到原圖後互相重疊，請調整子區。";
            else if (state.Region.AutomaticallyDetected && state.CurrentGeometry is { } geometry &&
                state.GeometryCaptureId == state.LastCaptureId && geometry.Candidates.Where(c => c.Disposition == "Kept")
                    .Select(c => new Rectangle(c.Bounds.X + observedViewport.X, c.Bounds.Y + observedViewport.Y, c.Bounds.Width, c.Bounds.Height))
                    .Any(c => !positive.Any(r => r.Contains(c)) && (state.Region.Kind != RegionKind.Dialogue || !positive.Aggregate(Rectangle.Union).Contains(c))))
                reason = "已確認的文字超出預定送圖範圍，請手動補正";
            if(reason==null&&explicitFragments&&state.Image!=null)
            {
                var protectedAreas=state.Region.IgnoreAreas.Concat(state.Region.MatchedGraphics??Array.Empty<RectangleF>())
                    .Where(a=>!a.IsEmpty).Select(a=>ProfileGeometry.ToScreen(a,state.Bounds)).ToArray();
                if(positive.Any(part=>protectedAreas.Any(part.IntersectsWith)))
                {
                    using var original=state.Image.Clone(state.TextCrop,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    var map=new TextPanelMap(original,state.Region.BackgroundTolerance);
                    var domain=new Rectangle(Point.Empty,original.Size);
                    var background=Color.FromArgb(state.Region.PanelColorArgb);
                    var localHoles=protectedAreas.Select(hole=>
                    {
                        hole.Offset(-state.Bounds.X,-state.Bounds.Y);
                        return hole;
                    }).ToArray();
                    var pattern=map.BackgroundPattern(domain,localHoles,tolerateQuantization:true);
                    foreach(var part in positive)
                    foreach(var hole in localHoles)
                    {
                        var local=part;
                        local.Offset(-state.Bounds.X,-state.Bounds.Y);
                        var overlap=Rectangle.Intersect(Rectangle.Intersect(local,hole),domain);
                        for(int y=overlap.Top;y<overlap.Bottom&&reason==null;y++)
                        for(int x=overlap.Left;x<overlap.Right&&reason==null;x++)
                            if(!map.IsBackdrop(x,y,background,pattern))
                                reason="指定的文字子區碰到已確認圖元，請調整子區。";
                    }
                }
            }
            if (reason != null) return null;
            var bounds = positive.Aggregate(Rectangle.Union);
            MenuAtlasPart[] atlasParts=null;
            if(state.Region.Kind==RegionKind.Menu&&!state.Region.ShopItemNames&&(profile.MenuTransport==MenuTransportMode.AtlasSingle||state.Region.VerifiedPanelRole==PanelFieldRole.HorizontalOptions))
            {
                int columns=state.Region.ColumnEdges.Count-1;
                var graphics=state.Region.IgnoreAreas.Concat((state.Region.MatchedGraphics??Array.Empty<RectangleF>())
                        .Except(state.MenuWireFringe))
                    .Where(area=>!area.IsEmpty).Select(area=>ProfileGeometry.ToScreen(area,state.Bounds)).ToArray();
                var unconfirmed=(state.Region.UnconfirmedSourceAreas??Array.Empty<RectangleF>()).Where(area=>!area.IsEmpty)
                    .Select(area=>ProfileGeometry.ToScreen(area,state.Bounds)).ToArray();
                var parts=new List<MenuAtlasPart>();
                for(int column=0;column<columns;column++)
                {
                    var slots=Enumerable.Range(0,areas.Count).Where(i=>i%columns==column&&!areas[i].IsEmpty).ToArray();
                    if(slots.Length==0)continue;
                    var members=slots.Select(i=>ProfileGeometry.ToScreen(areas[i],state.Bounds)).ToArray();
                    var whole=members.Aggregate(Rectangle.Union);
                    // 只對已確認逐項來源、可證圖元在項目間的欄分片。遮住任何項目或未知來源仍由原 guard 拒送。
                    if(state.Decision?.MenuItems!=null&&graphics.Any(whole.IntersectsWith)&&
                        members.All(item=>!graphics.Any(item.IntersectsWith))&&
                        !members.Where((item,index)=>members.Skip(index+1).Any(other=>
                            HasAtlasOverlapInk(state.Image,Rectangle.Intersect(item,other),state.Bounds,state.TextCrop,
                                state.Region.PanelColorArgb))).Any()&&
                        !unconfirmed.Any(box=>whole.IntersectsWith(box)&&!members.Any(item=>item.Contains(box))))
                    {
                        for(int i=0;i<members.Length;i++)AddPart(members[i],new[]{slots[i]});
                    }
                    else AddPart(whole,slots);
                }
                atlasParts=parts.ToArray();
                void AddPart(Rectangle part,int[] slots)
                {
                    part.Offset(-bounds.X,-bounds.Y);
                    parts.Add(new(part,slots));
                }
            }
            return new SourcePlan(state.LastCaptureId, state.Revision, bounds, areas.ToArray(),atlasParts);
        }

        // 只檢查分片交集的同幀原像素。可證純底色的 padding 可以重疊，未知或筆畫則保留拒送。
        private static bool HasAtlasOverlapInk(Bitmap original,Rectangle overlap,Rectangle textBounds,Rectangle textCrop,int background)
        {
            if(overlap.Width<=0||overlap.Height<=0)return false;
            overlap.Offset(textCrop.X-textBounds.X,textCrop.Y-textBounds.Y);
            if(original==null||!new Rectangle(Point.Empty,original.Size).Contains(overlap))return true;
            for(int y=overlap.Top;y<overlap.Bottom;y++)
                for(int x=overlap.Left;x<overlap.Right;x++)
                    if(original.GetPixel(x,y).ToArgb()!=background)return true;
            return false;
        }

        private const int DialogueParagraphAspect = 6;

        private static RegionDecision DecideAutomaticRegion(RegionGeometryDiagnostics.Region geometry,
            IReadOnlyList<Rectangle> items,bool indicator,RegionDecision previous,long frameId)
            => DecideAutomaticRegionWithSlots(geometry,items,indicator,previous,frameId,false);

        private static RegionDecision DecideAutomaticRegionWithSlots(RegionGeometryDiagnostics.Region geometry,
            IReadOnlyList<Rectangle> items,bool indicator,RegionDecision previous,long frameId,bool separatedMenuRows)
        {
            if(geometry==null || !geometry.AcceptedSourcesCovered || items.Count==0 || geometry.Lines.Length!=items.Count)
                return new(RegionKind.Unclassified,"NeedsManual","incomplete_source_geometry",frameId);

            long started = Stopwatch.GetTimestamp();
            var features=geometry.Menu.Features.Where(f=>f.Name!="selection_indicator").ToArray();
            var populatedColumns=geometry.Lines.Select((line,index)=>(line.ColumnId,Item:items[index]))
                .GroupBy(line=>line.ColumnId).Select(column=>column.Select(line=>line.Item).OrderBy(item=>item.Top).ToArray()).ToArray();
            bool twoItems=items.Count==2 && populatedColumns.Length==1;
            // 一個欄內間距足以量測間隔是否合理，但無法量測間距規律。空缺的行槽不增加證據。
            double? singleGapSupport=null;
            if(features.Single(f=>f.Name=="regular_item_spacing").Value==null &&
                populatedColumns.Sum(column=>column.Length-1)==1)
            {
                var ordered=populatedColumns.Single(column=>column.Length==2);
                double gap=(double)(ordered[1].Top-ordered[0].Bottom)/Math.Max(1,(ordered[0].Height+ordered[1].Height)/2.0);
                singleGapSupport=gap>=0 && gap<=1.5 ? Math.Min(1,(1.5-gap)/.5) : 0;
            }
            double? Value(RegionGeometryDiagnostics.Feature f) => f.Name=="regular_item_spacing" ? f.Value??singleGapSupport : f.Value;
            double support=features.Sum(f=>f.Weight*(Value(f)??0));
            bool shortItems=items.All(item=>item.Width<item.Height*6);
            double dialogueUpper=geometry.Dialogue.UpperBound-(indicator&&shortItems
                ? geometry.Dialogue.Features.Where(f=>f.Name=="layout_continuity").Sum(f=>f.Weight*(f.Value??1)) : 0);
            bool menuComplete=features.All(f=>Value(f).HasValue);
            bool menuConfirmed=(indicator||separatedMenuRows) && items.Count>=2 && menuComplete && support+20>=80 && support+20-dialogueUpper>=12;
            bool menuRetained=previous?.Kind==RegionKind.Menu && items.Count>=2 && menuComplete && support+20>=70 && !indicator;

            // 長橫排提供獨立段落證據。短而規律的兩項即使對齊良好，仍可同時符合對話或選單。
            bool singleColumn=geometry.Lines.Select(line=>line.ColumnId).Distinct().Count()==1;
            // 2026-11-09 Steve Peng：實體行使用已支持的垂直帶判段落；items 仍是含全部 fragments 的送圖／圖元守門範圍。
            var physicalRows=geometry.Lines.Any(line=>line.AnchorBounds!=line.Bounds)?geometry.Lines.Select((line,index)=>
            {
                var item=items[index];
                var anchor=line.AnchorBounds;
                return anchor==line.Bounds||item.Height!=line.Bounds.Height?item:
                    new Rectangle(item.X,item.Y+anchor.Top-line.Bounds.Top,item.Width,anchor.Height);
            }).ToArray():items;
            var rowHeight=physicalRows.Select(item=>item.Height).Order().ElementAt(physicalRows.Count/2);
            var rows=physicalRows.Where(item=>item.Height>=rowHeight*.6 && item.Height<=rowHeight*1.5).OrderBy(item=>item.Top).ToArray();
            bool paragraph=singleColumn && rows.Length>0 &&
                rows.Count(item=>item.Width>=item.Height*DialogueParagraphAspect)>=Math.Min(2,rows.Length);
            bool multiLineParagraph=paragraph&&rows.Length>=3&&rows.Zip(rows.Skip(1),(a,b)=>
                b.Top>a.Top&&b.Top-a.Top<=rowHeight*2&&Math.Min(a.Right,b.Right)>Math.Max(a.Left,b.Left)).All(x=>x);
            // 2026-11-07 Steve Peng：完整對話的短尾可因縮排而向右越過首行。兩條長橫排須仍重疊，且不能接管已確認的選單。
            bool rightShiftedTail=paragraph&&rows.Length==2&&previous?.Kind!=RegionKind.Menu&&
                rows[1].Right>rows[0].Right&&rows[0].Width-rows[1].Width>=rowHeight&&
                rows[0].Right-rows[1].Left>=rowHeight*2;
            bool indentedContinuation=singleColumn&&items.Count==2&&rows.Length==2&&
                rows.All(row=>row.Width>=row.Height*4)&&rows[1].Left-rows[0].Left>=rowHeight*.25&&
                (rows[0].Right-rows[1].Right>=rowHeight*.25||rightShiftedTail)&&rows[1].Top>=rows[0].Bottom&&
                rows[1].Top-rows[0].Bottom<=rowHeight*.5;
            bool geometryFast=geometry.ProposedKind=="Dialogue" && geometry.Decision=="GeometryFast";
            bool dialogueConfirmed=!indicator && (geometryFast ||
                paragraph && (items.Count==1 || geometry.Dialogue.Value>=80 || multiLineParagraph) || indentedContinuation);
            // 短尾符號不應成為第三行；緊貼同一橫排的框只供段落判斷，原框仍交既有來源與圖元守門。
            var wrap= !indicator && (!dialogueConfirmed || items.Count==2) && previous?.Kind!=RegionKind.Menu && singleColumn
                ? TwoLineContinuation(items, allowShortTail: !separatedMenuRows) : null;
            var decision=menuConfirmed ? new RegionDecision(RegionKind.Menu,"AutoScoreRoute",twoItems?"two_item_selector":indicator?"menu_selector":"menu_separated_text_rows",frameId) :
                menuRetained ? new RegionDecision(RegionKind.Menu,"LastConfirmed","selector_temporarily_unavailable",frameId) :
                dialogueConfirmed || wrap?.Confirmed==true ? new RegionDecision(RegionKind.Dialogue,"AutoScoreRoute",
                    dialogueConfirmed ? indentedContinuation?"indented_continuation":paragraph?"horizontal_paragraph":"dialogue_geometry" :
                    "two_line_continuation",frameId) : new RegionDecision(RegionKind.Unclassified,"NeedsManual","type_evidence_insufficient",frameId);
            if ((decision.Kind is RegionKind.Unclassified or RegionKind.Dialogue) &&
                !separatedMenuRows && wrap?.AlignedLongerTail == true)
                decision = decision with { AlignedLongerTail = true };
            if(DiagnosticLog.Current?.Enabled==true)
                decision=decision with { Rules=new { coordinate_space="capture_text_crop_pixels", geometry.AcceptedSourcesCovered,
                    items, rowHeight, rows, group=geometry.Bounds, candidate_count=geometry.Candidates.Length,
                    alignment=geometry.Dialogue.Features.FirstOrDefault(f=>f.Name=="paragraph_start")?.Value,
                    text_area_ratio=items.Sum(b=>(long)b.Width*b.Height)/Math.Max(1d,(long)geometry.Bounds.Width*geometry.Bounds.Height),
                    row_gaps=rows.Zip(rows.Skip(1),(a,b)=>b.Top-a.Bottom), indicator, singleColumn,
                    menuComplete, separatedMenuRows, menuScore=support+20, dialogueScore=geometry.Dialogue.Value, dialogueUpper,
                    menuThreshold=80, retainedMenuThreshold=70, scoreMargin=12, paragraphAspect=DialogueParagraphAspect, dialogueThreshold=80,
                    rowHeightRatio=new[]{.6,1.5}, paragraph, multiLineParagraph, indentedContinuation, rightShiftedTail, geometryFast,
                    menuConfirmed, menuRetained, dialogueConfirmed, wrap, elapsed_ms=Stopwatch.GetElapsedTime(started).TotalMilliseconds } };
            return decision;
        }

        private sealed record ContinuationEvidence(Rectangle[] Anchors,double RowHeight,int Attached,int Total,
            double LeadOffset,double Pitch,double TailShortening,double Overlap,bool Confirmed,bool AlignedLongerTail = false)
        {
            public object Thresholds => new { minimumAspect=3.75, maximumLead=.85, minimumPitch=.6,
                maximumPitch=1.65, minimumShortening=.5, minimumOverlap=.75, maximumAttachDistance=1.25 };
        }

        // 2026-11-07 Steve Peng：縮排不是所有兩行對話的必要條件。要求兩條長橫排、相近左緣、
        // 連續行距及短尾；附框必須落在其中一行，避免把孤立裝飾或雙欄選單放行。
        private static ContinuationEvidence TwoLineContinuation(IReadOnlyList<Rectangle> items, bool allowShortTail)
        {
            const double minimumAspect=3.75, maximumLead=.85, minimumPitch=.6, maximumPitch=1.65, minimumShortening=.5;
            var anchors=items.Where(r=>r.Width>=r.Height*minimumAspect).OrderBy(r=>r.Top).ToArray();
            // 2026-11-23 Steve Peng：一行長正文加靠左短尾仍是段落。短選項、分列或有游標的選單沿原判定。
            if (allowShortTail && anchors.Length == 1 && items.Count == 2)
            {
                var longRow = anchors[0];
                var tail = items[0] == longRow ? items[1] : items[0];
                if (longRow.Width >= longRow.Height * DialogueParagraphAspect && tail.Width >= tail.Height * 2.5 &&
                    tail.Width <= longRow.Width * .5 && Math.Abs(tail.Left - longRow.Left) <= longRow.Height * .25 &&
                    tail.Top >= longRow.Bottom)
                    anchors = new[] { longRow, tail };
            }
            if(anchors.Length!=2) return new(anchors,0,0,items.Count,0,0,0,0,false);
            var first=anchors[0]; var last=anchors[1];
            double height=(first.Height+last.Height)*.5;
            double lead=Math.Abs(first.Left-last.Left)/height;
            double pitch=(last.Top+last.Height*.5-first.Top-first.Height*.5)/height;
            double shortening=(first.Width-last.Width)/height;
            double sharedWidth = Math.Min(first.Right,last.Right) - Math.Max(first.Left,last.Left);
            double overlap = sharedWidth / last.Width;
            int attached=items.Count(item=>anchors.Any(row=>item.Height<=height*1.45 &&
                Math.Abs(item.Top+item.Height*.5-row.Top-row.Height*.5)<=height*.5 &&
                Math.Max(item.Left-row.Right,row.Left-item.Right)<=height*1.25));
            bool aligned = attached == items.Count && lead <= maximumLead && pitch >= minimumPitch && pitch <= maximumPitch &&
                Math.Min(first.Height,last.Height) >= height * .7;
            bool confirmed = aligned && shortening >= minimumShortening && overlap >= .75;
            bool longerTail = aligned && items.Count == 2 && shortening <= -minimumShortening && sharedWidth / first.Width >= .75;
            return new(anchors,height,attached,items.Count,lead,pitch,shortening,overlap,confirmed,longerTail);
        }


        private RegionChangeDetector.Feature ApplyCurrentSelector(State state,TranslationRegion analysisRegion,
            RegionChangeDetector.Feature raw,Bitmap source,Rectangle bounds,long frameId,Bitmap currentFrame,out RectangleF[] selectorAreas,
            out RectangleF[] menuWireFringe,RegionCursorAnalysis.Observation trackedMenuSelector)
        {
            selectorAreas=Array.Empty<RectangleF>();
            menuWireFringe=Array.Empty<RectangleF>();
            var region=state.Region;
            var client=new Rectangle(Point.Empty,source.Size);
            state.CurrentVerifiedTextPaint=Array.Empty<RectangleF>();
            state.VerifiedTextPaintCaptureId=frameId;
            var geometry=state.GeometryCaptureId==frameId?state.CurrentGeometry:null;
            // 2026-11-21 Steve Peng：同幀已確認的水平選項送分離原圖，名稱只送自己欄位。
            // 證據只影響自動來源角色及其快取契約。穩定、請求與回覆仍沿用原流程。
            if (state.GeometryCaptureId==frameId && region.VerifiedPanelRole!=PanelFieldRole.None &&
                region.DetectorSafeAreas is { Count:>0 } fields && fields.All(a=>!a.IsEmpty))
            {
                bool vertical=region.VerifiedPanelRole is PanelFieldRole.VerticalOptions or PanelFieldRole.StatusLabels;
                bool menu=vertical || region.VerifiedPanelRole==PanelFieldRole.HorizontalOptions;
                var declared=fields.OrderBy(a=>vertical?a.Top:a.Left).ToArray();
                var kind=menu?RegionKind.Menu:RegionKind.Dialogue;
                var edges=new List<float>{0};
                if(menu)
                    for(int n=1;n<declared.Length;n++)
                        edges.Add(vertical?(declared[n-1].Bottom+declared[n].Top)*.5f:(declared[n-1].Right+declared[n].Left)*.5f);
                edges.Add(1);
                region.RowEdges=analysisRegion.RowEdges=vertical?edges:new List<float>{0,1};
                region.ColumnEdges=analysisRegion.ColumnEdges=vertical?new List<float>{0,1}:edges;
                // 2026-11-30 Steve Peng：已核對的選單欄位有獨立入口，不經下面的游標附點覆核。
                // 保留同 GeometryCapture 的原有字形許可；不同於未經字形檢查的一般NN矩形。
                if(menu && region.VerifiedPanelRole is PanelFieldRole.VerticalOptions or PanelFieldRole.HorizontalOptions)
                    state.CurrentVerifiedTextPaint=region.ConfirmedPaintAreas?.ToArray()??Array.Empty<RectangleF>();
                state.Decision=new RegionDecision(kind,"VerifiedPanelFields",region.VerifiedPanelRole.ToString(),frameId)
                    with {MenuItems=menu?declared:null};
                if (menu && !region.PanelOptionCursor.IsEmpty)
                {
                    var cursor = region.PanelOptionCursor;
                    cursor.Offset(observedViewport.Location);
                    cursor = Rectangle.Intersect(cursor, bounds);
                    if (cursor.Width > 0 && cursor.Height > 0)
                        selectorAreas = new[] { ProfileGeometry.ToRelative(cursor, bounds) };
                }
                region.Kind=analysisRegion.Kind=kind;
                region.AutomaticCachePolicy=AutomaticPolicyFor(state);
                state.SelectorMenu=menu;
                DiagnosticLog.Write("region.decision",new {region_id=region.Id,frame_id=frameId,decision=state.Decision,fields=declared},state.Operation);
                return raw;
            }
            var items=geometry?.Lines.Select(line=>
            {
                var item=line.Bounds;
                item.Offset(observedViewport.X-bounds.X,observedViewport.Y-bounds.Y);
                return item;
            }).ToArray();
            if(!region.AutomaticallyDetected && region.Kind==RegionKind.Menu && manualPaintDetections!=null)
                items=manualPaintDetections.Where(d=>float.IsFinite(d.Score)&&d.Score>=d.MinimumScore).Select(d=>
                {
                    var item=d.Bounds;
                    item.Offset(observedViewport.X-bounds.X,observedViewport.Y-bounds.Y);
                    return item;
                }).Where(client.Contains).ToArray();
            if(items==null && !region.AutomaticallyDetected)return raw;
            items ??= Array.Empty<Rectangle>();
            if(!region.AutomaticallyDetected && items.Length!=(region.RowEdges.Count-1)*(region.ColumnEdges.Count-1))return raw;
            var selector=trackedMenuSelector ?? RegionCursorAnalysis.Analyze(raw,items,frameId);
            var verifiedFringe=Array.Empty<Rectangle>();
            var learnedBox=Rectangle.Empty;
            // 2026-11-17 Steve Peng：頂框標題曾占去左欄首槽，使同幀游標和兩欄配對都失效。
            // 明確找到頂框標題才重驗完整選項，仍用原實體行帶、游標及選單分數。
            if (trackedMenuSelector == null && region.AutomaticallyDetected && currentFrame != null &&
                geometry?.AcceptedSourcesCovered == true && profile.MenuTransport == MenuTransportMode.PerColumn &&
                ReviewTwoColumnMenu(currentFrame, bounds, region, geometry, frameId, requireCaption: true) is { } captionMenu)
            {
                geometry = captionMenu.Geometry;
                items = captionMenu.Items;
                selector = captionMenu.Selector;
                verifiedFringe = captionMenu.TextFringe;
            }
            else if(!selector.IndicatorAvailable && currentFrame!=null && geometry?.AcceptedSourcesCovered==true)
            {
                bool plausibleMenu = (items.Length>=3 || geometry.Lines.Select(line=>line.ColumnId).Distinct().Count()>1) &&
                    geometry.Menu.LowerBound>=60;
                if (plausibleMenu && ReviewMenuSelector(currentFrame,bounds,analysisRegion,geometry,items,frameId,
                    out var checkedItems,out verifiedFringe,out learnedBox) is { IndicatorAvailable: true } review)
                {
                    selector=review;
                    items=checkedItems;
                    // 2026-11-14 Steve Peng：辨識出游標不代表暫定的每一列都是完整項目。
                    // 多欄須由同幀行帶確認濁點與金額的歸屬，避免暫定列在稍後擋住送圖。
                    if (region.AutomaticallyDetected && geometry.Lines.Select(line=>line.ColumnId).Distinct().Count()>1 &&
                        ReviewTwoColumnMenu(currentFrame, bounds, region, geometry, frameId) is { } mapped)
                    {
                        geometry=mapped.Geometry;
                        items=mapped.Items;
                        selector=mapped.Selector;
                        verifiedFringe=mapped.TextFringe;
                        learnedBox=Rectangle.Empty;
                    }
                }
                else if (region.AutomaticallyDetected)
                {
                    // 2026-11-13 Steve Peng：外側候選可能正是壓低列分的指標。
                    // 只讓原重疊指標複核試算剩餘列，仍以原分數及同幀像素驗證，雙欄流程不變。
                    bool refineLearned = plausibleMenu && matchedGraphics.Any(box => box.IntersectsWith(bounds)) &&
                        ConfirmSeparatedMenuRows(raw, geometry, items);
                    bool oneColumn = geometry.Lines.All(line => line.ColumnId == geometry.Lines[0].ColumnId);
                    // 2026-11-23 Steve Peng：分離的游標不會改變兩列起點。允許整組交原輪廓複核，
                    // 仍需證明完整正文、獨立游標和原分類分數，不能只按兩個文字框即判選單。
                    bool adjacentTwoItems = items.Length == 2 && oneColumn &&
                        items[0].Bottom - items[1].Top <= Math.Min(items[0].Height, items[1].Height) / 5 &&
                        items[1].Top - items[0].Bottom <= Math.Max(items[0].Height, items[1].Height) &&
                        Math.Abs(items[0].Left - items[1].Left) <= Math.Max(items[0].Height, items[1].Height) * 1.25;
                    bool canReviewOutboard = plausibleMenu || oneColumn && (items.Length >= 4 || adjacentTwoItems);
                    if ((canReviewOutboard || oneColumn && items.Length == 3) &&
                        (selector.Reason == "complete_item_bounds_unverified" || refineLearned) &&
                        ReviewOverlappingSelector(currentFrame, bounds, region, geometry, frameId, refineLearned) is { } verified)
                    {
                        geometry = verified.Geometry;
                        items = verified.Items;
                        selector = verified.Selector;
                        learnedBox = verified.LearnedBox;
                    }
                    else if ((plausibleMenu || profile.MenuTransport==MenuTransportMode.PerColumn && geometry.Candidates.Length>=6) &&
                        selector.Reason == "complete_item_bounds_unverified" &&
                        ReviewTwoColumnMenu(currentFrame, bounds, region, geometry, frameId) is { } columns)
                    {
                        geometry = columns.Geometry;
                        items = columns.Items;
                        selector = columns.Selector;
                        verifiedFringe = columns.TextFringe;
                    }
                    else if (!plausibleMenu && canReviewOutboard &&
                        ReviewMenuSelector(currentFrame, bounds, region, geometry, items, frameId,
                            out var nativeRows, out var nativeFringe, out var nativeLearnedBox) is { IndicatorAvailable: true } nativeSelector)
                    {
                        // 2026-11-15 Steve Peng：外側圖元把當幀列框拉寬時，原始幾何分數可能先阻止游標複核。
                        // 先證實同幀游標輪廓、保留每列文字，再用原分數與門檻驗核已分離的選項。
                        if (ReviewDetachedMenuMark(source, bounds, state, geometry, nativeRows, nativeSelector) is { } joined)
                        {
                            geometry = joined.Geometry;
                            nativeRows = joined.Items;
                            nativeFringe = nativeFringe.Concat(joined.Fringe).ToArray();
                            nativeSelector = nativeSelector with
                            {
                                Candidates = nativeSelector.Candidates.Select(candidate => candidate.ItemIndex > joined.Removed
                                    ? candidate with { ItemIndex = candidate.ItemIndex - 1 } : candidate).ToArray()
                            };
                            DiagnosticLog.Write("region.menu_mark_rejoined", new { capture_id = frameId, state.Region.Id, rows = nativeRows });
                        }
                        var refined = RegionGeometryDiagnostics.WithVerifiedSelectorRows(geometry, nativeRows, frameId);
                        if (DecideAutomaticRegion(refined, nativeRows, true, state.Decision, frameId).Kind == RegionKind.Menu)
                        {
                            DiagnosticLog.Write("region.menu_selector_rows_verified", new { capture_id = frameId, state.Region.Id,
                                previous_score = geometry.Menu.LowerBound, verified_score = refined.Menu.LowerBound, rows = nativeRows });
                            geometry = refined;
                            items = nativeRows;
                            selector = nativeSelector;
                            verifiedFringe = nativeFringe;
                            learnedBox = nativeLearnedBox;
                        }
                    }
                }
            }
            if (trackedMenuSelector == null && region.AutomaticallyDetected && currentFrame != null &&
                geometry?.AcceptedSourcesCovered == true && selector.IndicatorAvailable &&
                selector.Candidates.All(item => item.ItemIndex != 0) &&
                ReviewSingleColumnCaption(currentFrame, bounds, region, geometry, items, frameId) is { } singleCaption)
            {
                geometry = singleCaption;
                items = items[1..];
                selector = selector with
                {
                    Candidates = selector.Candidates.Select(candidate => candidate with { ItemIndex = candidate.ItemIndex - 1 }).ToArray(),
                    Reason = "verified_captioned_menu_rows"
                };
            }
            bool apply=!region.AutomaticallyDetected && region.Kind==RegionKind.Menu && selector.IndicatorAvailable;
            if(region.AutomaticallyDetected && state.GeometryCaptureId==frameId)
            {
                // 2026-11-03 Steve Peng：幾何與當幀游標只決定一次正式類型；無充分證據時不送圖或查翻譯快取。
                long classificationStarted=Stopwatch.GetTimestamp();
                var layout=trackedMenuSelector==null&&geometry?.Lines.Length==items.Length
                    ? BuildMenuSlots(geometry.Lines.Select((line,i)=>(line.ColumnId,items[i])).ToArray(),client) : null;
                bool separatedRows=!selector.IndicatorAvailable&&layout!=null&&
                    ConfirmSeparatedMenuRows(raw, geometry, items);
                var decision = trackedMenuSelector != null
                    ? state.Decision with { Source = "TrackedMenu", Reason = selector.Reason, CaptureId = frameId, Rules = null }
                    : DecideAutomaticRegionWithSlots(geometry, items, selector.IndicatorAvailable, state.Decision, frameId,separatedRows);
                // 2026-11-30 Steve Peng：NN行框可含上下留邊，不能把框高當成實際字高拒絕靜止選單。
                // 僅未分類單欄重用現有實體筆畫帶；逐列對齊後仍通過原分隔、分數及排版守門。
                // 分類使用字帶，原NN來源與當幀畫權各自保留；不要求玩家先移動游標。
                // 同一來源下一幀仍重新量測；LastConfirmed 不得換回含留邊的舊NN行框。
                if((decision.Kind==RegionKind.Unclassified || state.Decision?.Reason=="current_physical_menu_rows") &&
                    !selector.IndicatorAvailable &&
                    geometry is {AcceptedSourcesCovered:true,Lines.Length:>=3} &&
                    geometry.Lines.Select(line=>line.ColumnId).Distinct().Count()==1 &&
                    raw.Width==source.Width && raw.Height==source.Height)
                {
                    var evidence=MonitoredRowEvidence.Read(source,client,Point.Empty,items,
                        Array.Empty<Rectangle>(),analysisRegion.BackgroundTolerance);
                    var physical=MonitoredRowEvidence.FindCurrentMenuSelector(evidence,frameId,findPhysicalBands:true).Items;
                    if(physical.Length==items.Length && items.Zip(physical,(box,band)=>
                        band.Top<=box.Top+box.Height/2 && box.Top+box.Height/2<band.Bottom &&
                        Math.Min(box.Right,band.Right)>Math.Max(box.Left,band.Left)).All(value=>value) &&
                        ConfirmSeparatedMenuRows(raw,geometry,physical))
                    {
                        var input=geometry with {Lines=geometry.Lines.Select(line=>line with {VerticalAnchor=null}).ToArray()};
                        var scored=RegionGeometryDiagnostics.WithVerifiedSelectorRows(input,physical,frameId);
                        var refined=geometry with {Menu=scored.Menu};
                        var checkedDecision=DecideAutomaticRegionWithSlots(refined,physical,false,state.Decision,frameId,true);
                        var checkedLayout=BuildMenuSlots(geometry.Lines.Select((line,i)=>(line.ColumnId,physical[i])).ToArray(),client);
                        if(checkedDecision.Kind==RegionKind.Menu && checkedLayout!=null)
                        {
                            decision=checkedDecision with {Reason="current_physical_menu_rows"};
                            geometry=refined;layout=checkedLayout;
                        }
                    }
                    DiagnosticLog.Write("region.physical_menu_qualification",new {region_id=region.Id,
                        capture_id=frameId,physical,original_items=items,decision.Kind,decision.Reason},state.Operation);
                }
                // 2026-11-28 Steve Peng：同面板已證實的段落末列可含獨立續頁符號。
                // 只重新判定原先不明的自動區；來源仍走當幀比對、實際留白及原圖元保護。
                if (decision.Reason == "type_evidence_insufficient" && state.Decision?.Kind != RegionKind.Menu &&
                    currentFrame != null && selector.SourceFrameId == frameId && selector.IndicatorAvailable &&
                    selector.Reason == "separated_current_selector" &&
                    selector.Candidates is [var tail] && tail.Decision == "Confirmed" && tail.Side == "Right" &&
                    items.Length >= 3 && items[tail.ItemIndex].Top == items.Max(item => item.Top))
                {
                    var last = items[tail.ItemIndex];
                    int margin = Math.Max(1, last.Height / 16);
                    var mark = Rectangle.Inflate(tail.Bounds, margin, margin);
                    var shape = selector.Footprint.SelectMany(run =>
                        Enumerable.Range(run.Left, run.Width).Select(x => new Point(x, run.Y))).ToList();
                    // 2026-11-28 Steve Peng：擷取首幀若續頁符號已亮，不依賴上一頁類型。
                    // 無先前確認段落時，兩列長正文須跨過續頁符號且末列至少短一字高。
                    bool paragraphTail = state.Decision?.Kind == RegionKind.Dialogue ||
                        items.Length == 3 && items.Where(item => item.Top < last.Top)
                            .All(item => item.Right >= tail.Bounds.Right && item.Right - last.Right >= last.Height);
                    if (paragraphTail && client.Contains(mark) && !items.Any(mark.IntersectsWith) &&
                        items.Any(item => item.Top < last.Top && item.Right >= mark.Right) &&
                        RegionCursorAnalysis.IsPointer(shape, tail.Bounds))
                    {
                        var paragraph = DecideAutomaticRegion(geometry, items, false, state.Decision, frameId);
                        var lead = geometry.Lines.OrderBy(line => line.AnchorBounds.Top).Take(2).ToArray();
                        var first = lead[0].AnchorBounds;
                        int gap = lead[1].AnchorBounds.Top - first.Bottom;
                        // 2026-11-28 Steve Peng：面板只須包含所有偵測來源字框。
                        // 額外送圖留邊的幾何不作面板證據，也不因此取得畫權。
                        var sources = geometry.Lines.Select(line => line.Bounds).Aggregate(Rectangle.Union);
                        var extent = Rectangle.Union(last, mark);
                        extent.Offset(bounds.X - observedViewport.X, bounds.Y - observedViewport.Y);
                        if (gap > 0 && paragraph.Reason == "horizontal_paragraph" &&
                            ShortDialoguePanelEvidence(currentFrame, first, ref state.ShortDialoguePanel,
                                ref state.ShortDialogueFrame, sources, lastLine: extent,
                                paragraphGapY: first.Bottom + gap / 2))
                        {
                            var keep = ProfileGeometry.ToRelative(mark, client);
                            region.MatchedGraphics = analysisRegion.MatchedGraphics =
                                (region.MatchedGraphics ?? Array.Empty<RectangleF>()).Append(keep).Distinct().ToArray();
                            raw = RegionChangeDetector.Analyze(source, analysisRegion, monitored:true, preserveResolution:true);
                            selector = selector with { IndicatorAvailable = false, Reason = "verified_dialogue_page_marker" };
                            decision = paragraph with { Reason = "same_panel_dialogue_page_marker" };
                        }
                    }
                }
                if (decision.Reason == "type_evidence_insufficient" && !selector.IndicatorAvailable &&
                    geometry is { AcceptedSourcesCovered: true, Lines.Length: 1 } &&
                    region.VerifiedPanelRole == PanelFieldRole.CompactNumberCaption)
                    decision = decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute", Reason = "compact_number_caption" };
                if (decision.Reason == "type_evidence_insufficient" && !selector.IndicatorAvailable &&
                    geometry.Lines.Length == 1 && geometry.AcceptedSourcesCovered && currentFrame != null &&
                    ShortDialoguePanelEvidence(currentFrame, geometry.Lines[0].AnchorBounds,
                        ref state.ShortDialoguePanel, ref state.ShortDialogueFrame))
                    decision = decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute", Reason = "short_line_in_dialogue_panel" };
                if (decision.Reason == "type_evidence_insufficient" && !selector.IndicatorAvailable &&
                    state.Decision?.Kind != RegionKind.Menu && currentFrame != null &&
                    ReviewShortCaptionPanel(currentFrame, geometry, region.BackgroundTolerance) is { } caption)
                {
                    var view = new Rectangle(bounds.X - observedViewport.X, bounds.Y - observedViewport.Y, bounds.Width, bounds.Height);
                    var decorations = new[] { caption.Marker, caption.TopRail }
                        .Select(box => Rectangle.Intersect(box, view)).Where(box => !box.IsEmpty);
                    region.MatchedGraphics = analysisRegion.MatchedGraphics =
                        (region.MatchedGraphics ?? Array.Empty<RectangleF>())
                        .Concat(decorations.Select(box => ProfileGeometry.ToRelative(box, view))).Distinct().ToArray();
                    state.CurrentGeometry = geometry = geometry with { Lines = new[] { caption.Body } };
                    raw = RegionChangeDetector.Analyze(source, analysisRegion, monitored:true, preserveResolution:true);
                    decision = decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute", Reason = "short_line_in_verified_wide_panel" };
                }
                // 2026-11-22 Steve Peng：數列相近短行曾在寬句結尾仍與選單分數打平。
                // 僅在當幀確定同一封閉對話面板、左對齊及明顯長句結尾時確認段落。
                // 2026-11-28 Steve Peng：上一頁已確認是對話時，兩行短開頭、長結尾可沿用此檢查。
                if (decision.Reason == "type_evidence_insufficient" && !selector.IndicatorAvailable &&
                    currentFrame != null && state.Decision?.Kind != RegionKind.Menu &&
                    geometry is { AcceptedSourcesCovered: true, Lines.Length: >= 2 } &&
                    (geometry.Lines.Length >= 3 || state.Decision?.Kind == RegionKind.Dialogue) &&
                    geometry.Lines.All(line => line.ColumnId == geometry.Lines[0].ColumnId))
                {
                    var rows = geometry.Lines.Select(line => line.AnchorBounds).OrderBy(line => line.Top).ToArray();
                    var first = rows[0];
                    var last = rows[^1];
                    if (rows.All(row => Math.Abs(row.Left - first.Left) <= first.Height * .45) &&
                        rows.Zip(rows.Skip(1), (a,b) => b.Top - a.Top).All(gap => gap >= first.Height * .75 && gap <= first.Height * 1.6) &&
                        last.Width >= rows.Take(rows.Length - 1).Max(row => row.Width) * 2 &&
                        last.Width >= last.Height * 8 &&
                        ShortDialoguePanelEvidence(currentFrame,first,ref state.ShortDialoguePanel,
                            ref state.ShortDialogueFrame,geometry.Bounds,requireLowerHalf:false,
                            lastLine: rows.Length == 2 ? last : Rectangle.Empty))
                        decision = decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute", Reason = "aligned_panel_with_wide_closing_line" };
                }
                if (decision.Reason == "type_evidence_insufficient" && !selector.IndicatorAvailable &&
                    state.Decision?.Kind != RegionKind.Menu && geometry.AcceptedSourcesCovered &&
                    geometry.Lines.All(line => line.ColumnId == geometry.Lines[0].ColumnId))
                {
                    // 2026-11-25 Steve Peng：當幀同面板補證只裁掉偵測留邊，原字框仍完整。
                    // 允許正文實體行在狹窄留白分開；原彩色面板及亮度行複核仍須通過。
                    bool narrowLineGap = region.ClippedDialogueRow is { } clipped && clipped.Model == clipped.Text;
                    var review = ReviewPhysicalDialogueRows(source, raw, items, analysisRegion.BackgroundTolerance, narrowLineGap);
                    if (review != null)
                    {
                        var rules = new { original = decision.Rules, physical_rows = review.Rows,
                            luminance_rows = review.LuminanceRows, luminance_overlap = review.LuminanceOverlap,
                            luminance_minimum_overlap = DialogueRowMinimumOverlap,
                            phase_background = review.PhaseBackground, background_tolerance = analysisRegion.BackgroundTolerance,
                            cross_check_reason = review.Reason };
                        decision = review.Reason == "same_panel_and_luminance"
                            ? decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute",
                                Reason = review.Rows.Length == 2 ? "two_physical_dialogue_rows" :
                                    "fragmented_physical_dialogue_rows", Rules = rules }
                            : decision with { Rules = rules };
                    }
                }
                // 2026-11-17 Steve Peng：短行的戰鬥段落可先被判成無游標選單，末行補齊後仍沿用舊分類。
                // 同幀以實體行投影、同行接續的 V3 原子與已核對的寬對話框辨識完整段落；既有選單指標仍優先。
                // 2026-11-17 Steve Peng：沿用中的區域當幀可能沒有幾何，無法覆核三行新段落。
                if (!selector.IndicatorAvailable && currentFrame != null && geometry != null &&
                    geometry.Bounds.Top >= currentFrame.Height / 2 &&
                    (decision.Reason is "type_evidence_insufficient" or "selector_temporarily_unavailable") &&
                    geometry.Lines.Length >= 3 && geometry.Lines.All(line => line.ColumnId == geometry.Lines[0].ColumnId) &&
                    geometry.Lines.OrderBy(line => line.Bounds.Top).Last().CandidateIds.Length > 1)
                {
                    var ordered = geometry.Lines.OrderBy(line => line.AnchorBounds.Top).ToArray();
                    var physical = SceneRegionDetector.TextRows(raw);
                    var originY = bounds.Y - observedViewport.Y;
                    bool rowsAligned = physical.Count == ordered.Length && ordered.Zip(physical, (line, band) =>
                    {
                        var anchor = line.AnchorBounds;
                        int y = anchor.Top + anchor.Height / 2 - originY;
                        return y >= band.Top && y < band.Bottom;
                    }).All(aligned => aligned);
                    var first = ordered[0].AnchorBounds;
                    if (rowsAligned)
                        first = new Rectangle(first.X, originY + physical[0].Top, first.Width, physical[0].Height);
                    bool panelVerified = rowsAligned && ShortDialoguePanelEvidence(currentFrame, first,
                        ref state.ShortDialoguePanel, ref state.ShortDialogueFrame, geometry.Bounds);
                    DiagnosticLog.Write("region.compact_dialogue_review", new { regionId = region.Id, captureId = frameId,
                        candidate = geometry.Bounds, physical, rowsAligned, panelVerified, state.ShortDialoguePanel });
                    if (panelVerified)
                        decision = decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute",
                            Reason = "compact_rows_in_dialogue_panel" };
                }
                // 2026-11-28 Steve Peng：短首列與較長續行原先停在未分類。
                // 未分類須核對面板和原數字才可送出。已有送出資格的雙列也先核對原數字，
                // 讓錯讀數字的回覆在寫快取前受到同一檢查。
                bool classifiedDialogue = decision.Kind == RegionKind.Dialogue;
                if (decision.AlignedLongerTail && currentFrame != null &&
                    region.UnconfirmedSourceAreas?.Count is not > 0 && region.ConfirmedPaintAreas is { Count: 2 or 3 } atoms &&
                    (decision.Kind == RegionKind.Unclassified || classifiedDialogue && atoms.Count == 2))
                {
                    var rows = geometry.Lines.Select(line => line.AnchorBounds).OrderBy(row => row.Top).ToArray();
                    int gap = rows[1].Top - rows[0].Bottom;
                    int gapY = gap >= 0 ? rows[0].Bottom + gap / 2 : -1;
                    MonitoredRowEvidence.Source ReadRows() => MonitoredRowEvidence.Read(source, client, Point.Empty,
                        atoms.Select(area => ProfileGeometry.ToScreen(area, client)).ToArray(),
                        ConfirmedGraphicPixels(region, Array.Empty<Rectangle>(), client), region.BackgroundTolerance);
                    // 數字在續行行首時，兩個偵測框可微微重疊。改由當前雙列的實際分界查證留白。
                    MonitoredRowEvidence.Source current = atoms.Count == 2 ? ReadRows() : null;
                    if (current is { Rows.Length: 2 })
                        gapY = bounds.Y - observedViewport.Y + current.Rows[0].Bottom;
                    if (classifiedDialogue || gapY >= 0 && ShortDialoguePanelEvidence(currentFrame, rows[0], ref state.ShortDialoguePanel,
                        ref state.ShortDialogueFrame, geometry.Bounds, lastLine: rows[1], paragraphGapY: gapY))
                    {
                        var split = BattleDamage.ReadWrappedSplit(current ?? ReadRows(), source, client, atoms,
                            wrappedDamageDigits, region.BackgroundTolerance);
                        if (split != null)
                            decision = decision with { Kind = RegionKind.Dialogue, Source = "AutoScoreRoute",
                                Reason = classifiedDialogue ? decision.Reason : "same_panel_wrapped_value",
                                WrappedValue = split.Value };
                    }
                }
                // 2026-11-29 Steve Peng：原分組已有兩個完整字帶，但短句仍可能停在未分類。
                // 同一當幀面板、留白、欄位與原數字均成立才允許送譯。繪製仍須另取得局部原筆畫權限。
                if (decision.Reason == "type_evidence_insufficient" && !selector.IndicatorAvailable &&
                    currentFrame != null && state.Decision?.Kind != RegionKind.Menu &&
                    region.UnconfirmedSourceAreas?.Count is not > 0 &&
                    region.ConfirmedPaintAreas is { Count: 2 or 3 } pair &&
                    geometry is { AcceptedSourcesCovered:true, Lines.Length:2 } &&
                    geometry.Lines[0].ColumnId==geometry.Lines[1].ColumnId)
                {
                    var two=geometry.Lines.Select(line=>line.AnchorBounds).OrderBy(box=>box.Top).ToArray();
                    var height=Math.Min(two[0].Height,two[1].Height);
                    // 同一列的獨立原數值會多給一個安全框，每個實體框仍須落在可證明的同一正文列。
                    var screenOrigin = new Point(bounds.X-observedViewport.X,bounds.Y-observedViewport.Y);
                    var pairAtoms = pair.Select(a => ProfileGeometry.ToScreen(a,client)).Select(a =>
                    {
                        a.Offset(screenOrigin);
                        return a;
                    }).ToArray();
                    bool SameRow(Rectangle atom, Rectangle row) => atom.Top+atom.Height/2 >= row.Top &&
                        atom.Top+atom.Height/2 < row.Bottom && atom.Right>row.Left && atom.Left<row.Right;
                    bool rowEvidence = pairAtoms.All(atom=>two.Count(row=>SameRow(atom,row))==1) &&
                        two.All(row=>pairAtoms.Any(atom=>SameRow(atom,row)));
                    var panelCandidate=rowEvidence && two.All(box=>box.Width>=3.1*height) &&
                        Math.Abs(two[0].Left-two[1].Left)<=height*.30 &&
                        two[0].Bottom<=two[1].Top && two[1].Top-two[0].Bottom<=height*.33;
                    if (panelCandidate && ShortDialoguePanelEvidence(currentFrame,two[0],ref state.ShortDialoguePanel,
                        ref state.ShortDialogueFrame,geometry.Bounds,lastLine:two[1],
                        paragraphGapY:(two[0].Bottom+two[1].Top)/2) &&
                        wrappedDamageDigits.Value?.HasClosedNumericInk(source,client)==true)
                        decision=decision with { Kind=RegionKind.Dialogue,Source="AutoScoreRoute",
                            Reason="two_current_mixed_text_rows" };
                }
                if (decision.Kind == RegionKind.Menu)
                {
                    state.ShortDialogueFrame = null;
                    state.ShortDialoguePanel = Rectangle.Empty;
                }
                if (decision.Kind == RegionKind.Menu && trackedMenuSelector == null)
                {
                    if(layout==null)
                        decision=decision with { Kind=RegionKind.Unclassified, Source="NeedsManual", Reason="ambiguous_item_slots" };
                    else
                    {
                        region.RowEdges=analysisRegion.RowEdges=layout.RowEdges;
                        region.ColumnEdges=analysisRegion.ColumnEdges=layout.ColumnEdges;
                        decision=decision with { MenuItems=layout.Items,
                            PanelCaptionVerified=selector.Reason=="verified_captioned_menu_rows" };
                        state.CurrentGeometry=geometry;
                    }
                }
                // 2026-11-30 Steve Peng：文字來源已完整取得，仍因無法決定選單／對話而拒送。
                // 本受控版先保留原自動派送資格；僅NN涵蓋不足以批准未分類圖元。新資格研究另保留拒絕結果。
                decision=decision with { TextSourceQualified=geometry is {AcceptedSourcesCovered:true,Lines.Length:>0} &&
                    geometry.Lines.Length==items.Length && raw.HasText &&
                    decision.Kind!=RegionKind.Unclassified };
                FrameClassificationMs+=Stopwatch.GetElapsedTime(classificationStarted).TotalMilliseconds;
                if(decision.Kind!=RegionKind.Menu)
                {
                    region.RowEdges=analysisRegion.RowEdges=new List<float>{0,1};
                    region.ColumnEdges=analysisRegion.ColumnEdges=new List<float>{0,1};
                }
                state.Decision=decision;
                // 2026-11-30 Steve Peng：版面未分類與文字處理角色分開。
                // 前版把傳輸用對話角色寫回來源；現在保留真正分類，請求與顯示各使用獨立快照。
                region.Kind=analysisRegion.Kind=decision.Kind;
                region.AutomaticCachePolicy=AutomaticPolicyFor(state);
                state.SelectorMenu=decision.Kind==RegionKind.Menu;
                apply=state.SelectorMenu&&selector.IndicatorAvailable;
                DiagnosticLog.Write("region.decision",new {region_id=region.Id,text_revision=state.Revision,frame_id=frameId,
                    active_viewport=observedViewport,screen_text_crop=bounds,decision,text_source_qualified=decision.TextSourceQualified,rules=decision.Rules,selector},state.Operation);
                Volatile.Write(ref geometryDiagnostic,Volatile.Read(ref geometryDiagnostic)+
                    $"\r\n正式判斷 {region.Name}：{decision.Kind}／{decision.Source}（{decision.Reason}）");
            }

            DiagnosticLog.Write("region.selector_decision",new {region_id=region.Id,capture_id=frameId,
                selector,applied=apply,kind=region.Kind.ToString(),qualified_menu=state.SelectorMenu},state.Operation);
            if(!apply)return raw;
            if(verifiedFringe.Length>0)
            {
                state.CurrentVerifiedTextPaint=verifiedFringe.Select(run=>ProfileGeometry.ToRelative(run,client)).ToArray();
                region.ConfirmedPaintAreas=analysisRegion.ConfirmedPaintAreas=
                    (region.ConfirmedPaintAreas??Array.Empty<RectangleF>())
                    .Concat(state.CurrentVerifiedTextPaint).Distinct().ToArray();
            }
            // 2026-11-30 Steve Peng：沒有分離附點的普通選單也可能通過完整當幀選項與游標覆核。
            // 這是同一成功入口的原有許可，不讓後續通用文字帶重設其排字契約。
            state.CurrentVerifiedTextPaint=region.ConfirmedPaintAreas?.ToArray()??Array.Empty<RectangleF>();
            // 2026-11-11 Steve Peng：沿用當幀已證實的游標與尖端留白，判穩和畫權使用同一遮罩。
            selectorAreas=selector.Footprint.Select(run=>ProfileGeometry.ToRelative(run,client)).ToArray();
            // 2026-11-08 Steve Peng：同幀已證分隔且選單成立後，才用實際指標取代此筆樣本外框；其他排除不變。
            var matches = region.MatchedGraphics ?? Array.Empty<RectangleF>();
            if (!learnedBox.IsEmpty) matches = matches.Where(box => ProfileGeometry.ToScreen(box, client) != learnedBox).ToArray();
            // 完整選單已另外核對同幀游標及字形。縮放後的游標樣本若落在選項內，
            // 不授權挖掉正文；使用者在文字內明確標記的排除區仍經由 IgnoreAreas 生效。
            if(region.AutomaticallyDetected && state.Decision?.MenuItems is {Length:>0} layoutItems)
            {
                var body=layoutItems.Where(area=>!area.IsEmpty).Select(area=>ProfileGeometry.ToScreen(area,client)).ToArray();
                var rejected=matches.Where(area=>
                {
                    var box=ProfileGeometry.ToScreen(area,client);
                    return body.Any(item=>item.Contains(box))&&!selector.Footprint.Any(box.IntersectsWith);
                }).ToArray();
                if(rejected.Length>0)
                {
                    matches=matches.Except(rejected).ToArray();
                    DiagnosticLog.Write("region.menu_template_text_conflict",new {capture_id=frameId,region_id=region.Id,
                        rejected,body,selector=selector.Footprint,reason="template_inside_confirmed_item"},state.Operation);
                }
            }
            if (selector.ClippedTip) menuWireFringe=selectorAreas.Except(matches).ToArray();
            region.MatchedGraphics=analysisRegion.MatchedGraphics=matches.Concat(selectorAreas).Distinct().ToArray();
            return RegionChangeDetector.Analyze(source,analysisRegion,monitored:true);

        }

        internal sealed record DialogueRowReview(Rectangle[] Rows, Rectangle[] LuminanceRows,
            double[] LuminanceOverlap, bool PhaseBackground, string Reason);
        private const double DialogueRowMinimumOverlap = .75;

        // 2026-11-20 Steve Peng：同一正文行的短碎框原被計為獨立列。先以當幀筆畫帶連回同行，
        // 再以原彩色面板和灰階特徵複核。只回傳分類證據，原始文字框和回貼範圍由原流程持有。
        internal static DialogueRowReview ReviewPhysicalDialogueRows(Bitmap source, RegionChangeDetector.Feature feature,
            IReadOnlyList<Rectangle> items, int backgroundTolerance, bool narrowLineGap = false)
        {
            if (items.Count < 3) return null;
            var rows = SceneRegionDetector.TextRows(feature, narrowLineGap: narrowLineGap);
            bool multiple = rows.Count >= 3;
            if (multiple
                ? rows.Count >= items.Count || items.Count(item => item.Width >= item.Height * DialogueParagraphAspect) < 2
                : rows.Count != 2 || items.Count(item => item.Width >= item.Height * 3.75) != 2) return null;
            var bodies = new Rectangle[rows.Count];
            var adjacentFragments = new List<(Rectangle Left, Rectangle Right)>();
            int covered = 0;
            for (int i = 0; i < rows.Count; ++i)
            {
                var row = rows[i];
                var members = items.Where(item => item.Top + item.Height / 2 >= row.Top &&
                    item.Top + item.Height / 2 < row.Bottom).ToArray();
                covered += members.Length;
                if (members.Length == 0) return null;
                if (multiple)
                {
                    var ordered = members.OrderBy(item => item.Left).ToArray();
                    for (int j = 1; j < ordered.Length; ++j)
                    {
                        var left = ordered[j - 1];
                        var right = ordered[j];
                        if (right.Left - left.Right > 1.25 * Math.Max(left.Height, right.Height)) return null;
                        adjacentFragments.Add((Rectangle.Intersect(left, row), Rectangle.Intersect(right, row)));
                    }
                }
                var body = members.Aggregate(Rectangle.Union);
                bodies[i] = Rectangle.FromLTRB(body.Left, row.Top, body.Right, row.Bottom);
            }
            // 2026-11-23 Steve Peng：同一報告的短開頭不須和後兩字帶等寬。只在同幀碎框確實併成
            // 三行以上、其餘均為長句時接受開頭；後續原對齊、行距及彩色／灰階證據仍必須成立。
            if (covered != items.Count ||
                bodies[0].Width < bodies[0].Height * (multiple ? 4 : DialogueParagraphAspect) ||
                bodies.Skip(1).Any(row => row.Width < row.Height * DialogueParagraphAspect)) return null;
            var rowPairs = bodies.Zip(bodies.Skip(1), (first, second) => (First: first, Second: second)).ToArray();
            foreach (var (first, second) in rowPairs)
            {
                double height = (first.Height + second.Height) * .5;
                double pitch = (second.Top + second.Height * .5 - first.Top - first.Height * .5) / height;
                int overlap = Math.Min(first.Right, second.Right) - Math.Max(first.Left, second.Left);
                if (Math.Abs(first.Left - second.Left) > height * .85 || pitch < .6 ||
                    pitch > (multiple ? 2.0 : 1.65) || overlap < Math.Min(first.Width, second.Width) * DialogueRowMinimumOverlap ||
                    Math.Min(first.Height, second.Height) < height * .7) return null;
            }
            var panel = new TextPanelMap(source, backgroundTolerance);
            var domain = Rectangle.Intersect(new Rectangle(Point.Empty, source.Size), bodies.Aggregate(Rectangle.Union));
            var backdrop = panel.BackgroundPattern(domain, bodies);
            if (rowPairs.Any(pair => !panel.SamePanel(pair.First, pair.Second, confirmedBackdrop: backdrop)))
                return new(bodies, Array.Empty<Rectangle>(), Array.Empty<double>(), backdrop != null, "color_panel_divided");
            if (adjacentFragments.Any(pair => !panel.SamePanel(pair.Left, pair.Right, confirmedBackdrop: backdrop)))
                return new(bodies, Array.Empty<Rectangle>(), Array.Empty<double>(), backdrop != null, "fragment_panel_divided");

            var light = feature.Luminance;
            if (light == null || light.Length != feature.Pixels.Length ||
                !new Rectangle(0, 0, feature.Width, feature.Height).Contains(domain))
                return new(bodies, Array.Empty<Rectangle>(), Array.Empty<double>(), backdrop != null, "luminance_unavailable");
            int Brightness(Color color) => (77 * color.R + 150 * color.G + 29 * color.B) >> 8;
            var background = backdrop?.Select(Brightness).ToArray();
            int solid = background == null ? Brightness(panel.Background(domain)) : 0;
            int contrast = Math.Max(12, backgroundTolerance / 2);
            var ink = new byte[domain.Width * domain.Height];
            for (int y = domain.Top; y < domain.Bottom; y++)
                for (int x = domain.Left; x < domain.Right; x++)
                {
                    int index = y * feature.Width + x;
                    if (feature.Pixels[index] == 0) continue;
                    int level = background == null ? solid : background[(x & 1) | ((y & 1) << 1)];
                    if (Math.Abs(light[index] - level) >= contrast)
                        ink[(y - domain.Top) * domain.Width + x - domain.Left] = 1;
                }
            var luminanceRows = SceneRegionDetector.TextRows(new RegionChangeDetector.Feature {
                Width = domain.Width, Height = domain.Height, Pixels = ink, HasText = true },
                narrowLineGap: narrowLineGap).ToArray();
            for (int i = 0; i < luminanceRows.Length; i++) luminanceRows[i].Offset(domain.Location);
            var agreement = luminanceRows.Length == bodies.Length ? bodies.Zip(luminanceRows, (body, row) =>
                Math.Max(0, Math.Min(body.Bottom, row.Bottom) - Math.Max(body.Top, row.Top)) /
                    (double)Math.Max(body.Height, row.Height)).ToArray() : Array.Empty<double>();
            // 沿用實體字列的 0.75 重疊支持；灰階不負責否決彩色分隔線。
            bool aligned = agreement.Length == bodies.Length && agreement.All(score => score >= DialogueRowMinimumOverlap);
            return new(bodies, luminanceRows, agreement, backdrop != null,
                aligned ? "same_panel_and_luminance" : "luminance_rows_not_confirmed");
        }

        private bool CanUseCompactNumberCaption(Bitmap frame, TranslationRegion region, Rectangle canvas,
            IEnumerable<Rectangle> graphics, IEnumerable<Rectangle> cursors, ref TextPanelMap pixels)
        {
            var bounds = ProfileGeometry.ToScreen(region.Bounds,canvas);
            var row = ProfileGeometry.ToScreen(region.DetectorSafeAreas[0],RegionBorderDetector.TextRectangle(region,bounds));
            if (row.Height < 12 || row.Width < 3 * row.Height || row.Width > 9 * row.Height ||
                row.Top < canvas.Height / 2 || !canvas.Contains(row)) return false;
            pixels ??= new TextPanelMap(frame);
            var seed = Rectangle.Inflate(row,-1,-Math.Max(1,row.Height/9));
            var panel = SceneRegionDetector.FlatFieldPanel(pixels,seed,canvas);
            if (panel.IsEmpty || !panel.Contains(seed) || panel.Height > 3 * row.Height ||
                panel.Width > canvas.Width * .48 || panel.Width <= row.Width ||
                graphics.Any(panel.IntersectsWith) || cursors.Any(panel.IntersectsWith))
                return false;
            var bg = pixels.Background(seed);
            if (bg.IsEmpty) return false;
            // 幾何面板可能包含小段斜角邊框。只用實際字高內縮檢查區，邊框仍在回貼範圍外。
            var interior = Rectangle.Inflate(panel,-Math.Max(1,row.Height/12),-Math.Max(1,row.Height/12));
            Color stroke = Color.Empty;
            int left=panel.Right,right=panel.Left,top=panel.Bottom,bottom=panel.Top;
            for (int y=interior.Top;y<interior.Bottom;y++)
            for (int x=interior.Left;x<interior.Right;x++)
            {
                if (pixels.IsBackdrop(x,y,bg,null)) continue;
                if (!row.Contains(x,y)) return false;
                Color ink = pixels.Pixel(x,y);
                if (!stroke.IsEmpty && stroke!=ink) return false;
                stroke=ink;
                left=Math.Min(left,x);right=Math.Max(right,x+1);
                top=Math.Min(top,y);bottom=Math.Max(bottom,y+1);
            }
            var glyphs=Rectangle.FromLTRB(left,top,right,bottom);
            if (stroke.IsEmpty || glyphs.Height < row.Height * .54 || glyphs.Width < 3 * glyphs.Height)
                return false;
            var crop=Rectangle.Inflate(glyphs,1,1);
            if (!panel.Contains(crop)) return false;
            bool hasDigit=wrappedDamageDigits.Value?.HasClosedNumericInk(frame,crop)==true;
            if (hasDigit)
                DiagnosticLog.Write("region.compact_number_caption",new { region_id=region.Id, row, panel, glyphs });
            return hasDigit;
        }

        // 2026-11-10 Steve Peng：短句有完整實體行時，額外用當幀對話面板佐證。
        // 以已偵測字行為定位錨，保留面板以下的正文空間；不將通過的面板當成送圖或繪製範圍。
        internal static bool ShortDialoguePanelEvidence(Bitmap frame, Rectangle body, ref Rectangle priorPanel,
            ref TranslationRegion priorFrame, Rectangle paragraph = default, bool requireLowerHalf = true,
            Rectangle lastLine = default, int paragraphGapY = -1)
        {
            if (body.Height <= 0 || (requireLowerHalf && body.Top < frame.Height / 2) || body.Width < body.Height * 2) return false;
            var frameBounds = new Rectangle(Point.Empty, frame.Size);
            bool RoomForParagraph(Rectangle panel) => (paragraph.IsEmpty ? panel.Contains(body) :
                SceneRegionDetector.SimilarBounds(paragraph, Rectangle.Intersect(panel, paragraph))) &&
                panel.Width >= panel.Height * 2 && panel.Width >= frame.Width * .4 &&
                body.Left - panel.Left <= body.Height * 2 && body.Top - panel.Top <= body.Height * 2 &&
                panel.Bottom - body.Bottom >= body.Height * 2;
            if (lastLine.IsEmpty && priorFrame != null && RoomForParagraph(RegionBorderDetector.TextRectangle(priorFrame, priorPanel)) &&
                RegionBorderDetector.TryValidateTrackedLocation(frame, priorFrame, priorPanel, out _)) return true;
            var search = Rectangle.Intersect(frameBounds, Rectangle.FromLTRB(body.Left - body.Height * 2,
                body.Top - body.Height * 2, Math.Max(body.Right, paragraph.Right) + body.Height * 8,
                Math.Max(body.Bottom, paragraph.Bottom) + body.Height * 4));
            if (!search.Contains(body) || search.Height < body.Height * 3) return false;
            using var patch = frame.Clone(search, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var scope = new Rectangle(Point.Empty, patch.Size);
            // 2026-11-28 Steve Peng：兩行接續只找當幀純色面板與分隔線，避免重新偵測所有區域。
            // ponytail: 非純色或邊界不完整時仍交回原有分類守門。
            if (!lastLine.IsEmpty)
            {
                var pixels = new TextPanelMap(patch);
                var first = body;
                first.Offset(-search.X, -search.Y);
                lastLine.Offset(-search.X, -search.Y);
                var panel = SceneRegionDetector.FlatFieldPanel(pixels, first, scope,
                    paragraphGapY < 0 ? -1 : paragraphGapY - search.Y);
                if (panel.IsEmpty || !panel.Contains(lastLine) || !pixels.SamePanel(first, lastLine)) return false;
                panel.Offset(search.Location);
                return panel.Contains(paragraph) && RoomForParagraph(panel);
            }
            foreach (var candidate in SceneRegionDetector.Detect(patch, geometryOnly: true))
            {
                var outer = ProfileGeometry.ToScreen(candidate.Bounds, scope);
                outer.Offset(search.Location);
                if (!RoomForParagraph(RegionBorderDetector.TextRectangle(candidate, outer))) continue;
                priorPanel = outer;
                priorFrame = candidate;
                return true;
            }
            return false;
        }

        // 2026-11-29 Steve Peng 補足一行正文附近的面板證據。裁掉偵測留邊只供分類。
        // 當幀兩側有框、正文後方保留足夠空間，短框則須與實際續頁圖元對應。這裡不增加畫權。
        private static (RegionGeometryDiagnostics.Line Body, Rectangle Marker, Rectangle TopRail)? ReviewShortCaptionPanel(
            Bitmap frame, RegionGeometryDiagnostics.Region geometry, int tolerance)
        {
            if (geometry is not { AcceptedSourcesCovered: true, Lines.Length: >= 1 and <= 2 }) return null;
            var lead = geometry.Lines.MaxBy(line => line.AnchorBounds.Width);
            var anchor = lead.AnchorBounds;
            if (anchor.Height < 8 || anchor.Top < frame.Height / 2 || anchor.Width < 3 * anchor.Height ||
                anchor.Right + 8 * anchor.Height >= frame.Width) return null;
            var pixels = new TextPanelMap(frame, tolerance);
            var panel = SceneRegionDetector.FlatFieldPanel(pixels, anchor, new Rectangle(Point.Empty, frame.Size));
            var body = Rectangle.Intersect(panel, anchor);
            if (panel.Right <= anchor.Right + 8 * anchor.Height || panel.Width < 2 * panel.Height ||
                panel.Width < .4 * frame.Width || body.Width != anchor.Width || body.Bottom != anchor.Bottom ||
                body.Top - anchor.Top > Math.Max(2, anchor.Height / 8) || body.Height < 8 ||
                body.Left - panel.Left > 2 * body.Height || body.Top - panel.Top > 2 * body.Height ||
                panel.Bottom - body.Bottom < 2 * body.Height) return null;
            var marker = InlineDialoguePageTriangle(frame, panel, geometry, tolerance, body);
            if (geometry.Lines.Length == 2)
            {
                var extra = geometry.Lines.First(line => line != lead).AnchorBounds;
                if (marker.IsEmpty || !marker.IntersectsWith(extra) || extra.Width >= body.Height ||
                    extra.Height >= body.Height || !panel.Contains(extra)) return null;
                var background = pixels.Background(anchor);
                for (int y = extra.Top; y < extra.Bottom; y++) for (int x = extra.Left; x < extra.Right; x++)
                    if (!marker.Contains(x, y) && !pixels.IsBackdrop(x, y, background, null)) return null;
            }
            // 2026-11-29 Steve Peng：續頁圖元閃動會改變偵測框寬度。只排除當幀面板外、
            // 橫跨裁圖且經原色確認的實線上框，保留所有可能屬於正文的內緣筆畫。
            var view = geometry.Bounds;
            int outsideTop = panel.Top - 1;
            var rail = Rectangle.Empty;
            if (view.Top < outsideTop && outsideTop - view.Top <= Math.Max(2, body.Height / 8) &&
                panel.Left <= view.Left && panel.Right >= view.Right && view.Contains(body))
            {
                var color = pixels.Pixel(view.Left, outsideTop - 1);
                var background = pixels.Background(anchor);
                if (!pixels.IsBackdrop(view.Left, outsideTop - 1, background, null) &&
                    Enumerable.Range(view.Top, outsideTop - view.Top).All(y =>
                        Enumerable.Range(view.Left, view.Width).All(x => pixels.Pixel(x, y) == color)))
                    rail = Rectangle.FromLTRB(view.Left, view.Top, view.Right, outsideTop);
            }
            return (lead, marker, rail);
        }

        // 2026-11-08 Steve Peng：游標並非選單必需條件。短項的窄直欄須有獨立完整列槽及
        // 同幀實體留白；長橫排、短碎框、欄界歧義都不能用這條路代替原守門。
        private static bool ConfirmSeparatedMenuRows(RegionChangeDetector.Feature raw, RegionGeometryDiagnostics.Region geometry,
            IReadOnlyList<Rectangle> items)
        {
            if(items.Count<3||!geometry.AcceptedSourcesCovered||geometry.Lines.Select(line=>line.ColumnId).Distinct().Count()!=1)
                return false;
            var ordered=items.OrderBy(box=>box.Top).ToArray();
            int height=ordered.Select(box=>box.Height).Order().ElementAt(ordered.Length/2);
            if(height<=0||ordered.Any(box=>box.Height<height*.7||box.Height>height*1.35||box.Width>height*4)||
                ordered.Max(box=>box.Left)-ordered.Min(box=>box.Left)>height*.22||
                ordered.Max(box=>box.Right)-ordered.Min(box=>box.Left)>height*4) return false;
            int left=ordered.Min(box=>box.Left),right=ordered.Max(box=>box.Right);
            if(left<0||right>raw.Width||raw.Pixels.Length!=(long)raw.Width*raw.Height) return false;
            for(int i=1;i<ordered.Length;i++)
            {
                var above=ordered[i-1];var below=ordered[i];
                int upper=above.Top+above.Height/2,lower=below.Top+below.Height/2;
                if(lower-upper<height*.85||lower-upper>height*1.45) return false;
                int from=Math.Max(upper+1,Math.Min(above.Bottom,below.Top)-height/8);
                int to=Math.Min(lower-1,Math.Max(above.Bottom,below.Top)+height/8);
                bool separated=false;
                for(int y=Math.Max(0,from);y<=Math.Min(raw.Height-1,to)&&!separated;y++)
                {
                    separated=true;
                    for(int x=left;x<right;x++)if(raw.Pixels[y*raw.Width+x]!=0){separated=false;break;}
                }
                if(!separated)return false;
            }
            return true;
        }

        // 只在既有欄列可靠但外接框阻礙游標辨識時檢查同幀附近。分析框與正式來源框分開。
        private RegionCursorAnalysis.Observation ReviewMenuSelector(Bitmap frame,Rectangle bounds,TranslationRegion region,
            RegionGeometryDiagnostics.Region geometry,Rectangle[] items,long frameId,out Rectangle[] checkedItems,
            out Rectangle[] verifiedFringe,out Rectangle learnedBox)
        {
            checkedItems=items;
            verifiedFringe=Array.Empty<Rectangle>();
            learnedBox=Rectangle.Empty;
            var client=new Rectangle(Point.Empty,bounds.Size);
            var height=items.Select(item=>item.Height).Order().ElementAt(items.Length/2);
            var frameBounds=bounds;
            frameBounds.Offset(-observedViewport.X,-observedViewport.Y);
            // 規律單欄的游標可能完整落在文字框之外。只擴同幀局部複核，送圖範圍及保字檢查仍獨立。
            bool singleColumn=geometry.Lines.All(line=>line.ColumnId==geometry.Lines[0].ColumnId);
            var search=Rectangle.Intersect(Rectangle.Inflate(frameBounds,singleColumn?height:height/2,0),
                new Rectangle(Point.Empty,frame.Size));
            var inSearch=new Point(frameBounds.X-search.X,frameBounds.Y-search.Y);
            var searchClient=new Rectangle(Point.Empty,search.Size);
            var selectorItems=items.Select(item=>
            {
                item.Offset(inSearch);
                return item;
            }).ToArray();
            var layout=BuildMenuSlots(geometry.Lines.Select((line,i)=>(line.ColumnId,selectorItems[i])).ToArray(),searchClient);
            if(layout==null)return null;
            using var sample=frame.Clone(search,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var analysis=new TranslationRegion{PanelColorArgb=region.PanelColorArgb,BackgroundTolerance=region.BackgroundTolerance};
            var feature=RegionChangeDetector.Analyze(sample,analysis,monitored:true);
            if(feature.Width!=sample.Width||feature.Height!=sample.Height)return null;
            int columnCount=layout.ColumnEdges.Count-1;
            var itemIndices=selectorItems.Select((box,index)=>(box,index)).ToDictionary(item=>item.box,item=>item.index);
            for(int column=0;column<columnCount;column++)
            {
                var rows=Enumerable.Range(0,layout.RowEdges.Count-1)
                    .Where(row=>!layout.Items[row*columnCount+column].IsEmpty).ToArray();
                var starts=rows.Select(row=>ProfileGeometry.ToScreen(layout.Items[row*columnCount+column],searchClient).Left).Order().ToArray();
                foreach(int row in rows)
                {
                    var original=ProfileGeometry.ToScreen(layout.Items[row*columnCount+column],searchClient);
                    int start=Math.Max(original.Left,starts[starts.Length/2]);
                    var box=Rectangle.FromLTRB(start,
                        Math.Max(original.Top,(int)Math.Round(layout.RowEdges[row]*searchClient.Height)),
                        original.Right,Math.Min(original.Bottom,(int)Math.Round(layout.RowEdges[row+1]*searchClient.Height)));
                    // 以行槽內連續留白確認文字起點，只調整辨識用框。正式裁圖仍需逐像素核對。
                    bool Blank(int x) => Enumerable.Range(box.Top,box.Height).All(y=>feature.Pixels[y*feature.Width+x]==0);
                    int limit=Math.Min(box.Right-1,box.Left+height/4);
                    int gap=box.Left;
                    while(gap<limit&&!Blank(gap))gap++;
                    int end=gap;
                    while(end<limit&&Blank(end))end++;
                    if(gap<end&&end<limit)
                        box=Rectangle.FromLTRB(end,box.Top,box.Right,box.Bottom);
                    selectorItems[itemIndices[original]]=box;
                }
            }
            var observation=RegionCursorAnalysis.Analyze(feature,selectorItems,frameId,verifiedSlots:true);
            var background=Color.FromArgb(region.PanelColorArgb);
            TextPanelMap panel=null;
            Color[] pattern=null;
            void ReadBackdrop(Rectangle pointer)
            {
                panel=new TextPanelMap(sample,region.BackgroundTolerance);
                pattern=panel.BackgroundPattern(searchClient,selectorItems.Append(pointer).ToArray(),tolerateQuantization:true);
            }
            bool Backdrop(int x,int y) => panel.IsBackdrop(x,y,background,pattern);
            RegionChangeDetector.Feature NativeSelectorMask()
            {
                var pixels=new byte[feature.Pixels.Length];
                for (int y=0;y<searchClient.Height;y++)
                    for (int x=0;x<searchClient.Width;x++)
                        if (!Backdrop(x,y)) pixels[y*searchClient.Width+x]=1;
                return new RegionChangeDetector.Feature {Width=searchClient.Width,Height=searchClient.Height,Pixels=pixels};
            }
            // 2026-11-16 Steve Peng：唯一的單欄游標被 V3 併入字框時，先核對原輪廓和留白。
            // 分數、字框衝突與實際裁掉的每個像素仍交原檢查，保留與箭尖相鄰的完整字形。
            if (!observation.IndicatorAvailable && singleColumn && region.AutomaticallyDetected &&
                RegionCursorAnalysis.Analyze(feature,selectorItems,frameId,verifiedSlots:true,alignPointerSpine:true)
                    .Candidates is { Length: 1 } aligned)
            {
                var selectorBox=aligned[0].Bounds;
                var originalItem=items[aligned[0].ItemIndex];
                originalItem.Offset(inSearch);
                if (originalItem.IntersectsWith(selectorBox))
                {
                    ReadBackdrop(selectorBox);
                    var verified=RegionCursorAnalysis.Analyze(NativeSelectorMask(),selectorItems,frameId,
                        verifiedSlots:true,alignPointerSpine:true,nativeContourSeam:true);
                    if (verified.IndicatorAvailable && verified.Candidates.Any(candidate =>
                        candidate.Decision=="Confirmed" && candidate.ItemIndex==aligned[0].ItemIndex &&
                        candidate.Side==aligned[0].Side && candidate.Bounds.Contains(selectorBox)))
                        observation=verified;
                }
            }
            // 2026-11-29 Steve Peng：偵測框稍微併入回頁後的前導游標，原矩形間距無法核對。
            // 只重試唯一異色三角與當幀文字外緣。其後仍逐列核對原圖底色及所有被裁除像素。
            if (!observation.IndicatorAvailable && observation.Candidates.Length==0 && singleColumn &&
                region.AutomaticallyDetected && selectorItems.Length>=3)
            {
                var parts=RegionChangeDetector.Components(feature).Where(points=>points.Count>=4)
                    .Select(points=>(Points:points,Box:RegionCursorAnalysis.ComponentBounds(points))).ToArray();
                byte Shade(Point point)=>feature.Colors[point.Y*feature.Width+point.X];
                bool DifferentInk(Rectangle item,Rectangle pointer,byte color)
                {
                    var next=parts.Where(part=>part.Box.Left>=pointer.Right && part.Box.Left<=pointer.Right+item.Height/2 &&
                        item.Contains(part.Box)).ToArray();
                    return next.Length>=2 && next.Max(part=>part.Box.Bottom)-next.Min(part=>part.Box.Top)>=pointer.Height &&
                        next.All(part=>part.Points.All(point=>Shade(point)!=color));
                }
                var overlaps=(from index in Enumerable.Range(0,selectorItems.Length)
                              let item=selectorItems[index]
                              from part in parts
                              let box=part.Box
                              where box.Left<item.Left && box.Right>item.Left && box.Top>=item.Top &&
                                    box.Bottom<=item.Bottom && box.Right-item.Left<=Math.Max(2,item.Height/8) &&
                                    RegionCursorAnalysis.IsPointer(part.Points,box)
                              let color=Shade(part.Points[0])
                              where color>1 && part.Points.All(point=>Shade(point)==color) && DifferentInk(item,box,color)
                              select (index,box)).Take(2).ToArray();
                if (overlaps is [(int itemIndex, Rectangle overlappingPointer)])
                {
                    var tested=(Rectangle[])selectorItems.Clone();
                    var item=tested[itemIndex];
                    tested[itemIndex]=Rectangle.FromLTRB(overlappingPointer.Right,item.Top,item.Right,item.Bottom);
                    ReadBackdrop(overlappingPointer);
                    var verified=RegionCursorAnalysis.Analyze(NativeSelectorMask(),tested,frameId,
                        verifiedSlots:true,alignPointerSpine:true,nativeContourSeam:true);
                    if (verified.IndicatorAvailable && verified.Candidates.Any(candidate=>candidate.Decision=="Confirmed" &&
                        candidate.ItemIndex==itemIndex && candidate.Side=="Left" && candidate.Bounds==overlappingPointer))
                    {
                        selectorItems=tested;
                        observation=verified;
                    }
                    else panel=null;
                }
            }
            if(DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("region.selector_local_review",new{search,selectorItems,observation});
            if(!observation.IndicatorAvailable)
            {
                // 2026-11-11 Steve Peng：底色有規律色紋時，沿用監看正文的相位對比確認游標。
                // 僅接受原本已分離的完整列；辨識用框不取代送圖範圍，不為清乾淨邊角裁掉文字。
                if (!singleColumn || !ConfirmSeparatedMenuRows(feature,geometry,selectorItems)) return null;
                var evidence = MonitoredRowEvidence.Read(sample,searchClient,Point.Empty,selectorItems,null,region.BackgroundTolerance);
                var (bodies, cursor) = MonitoredRowEvidence.FindCurrentMenuSelector(evidence,frameId);
                if (cursor?.IndicatorAvailable != true) return null;

                // 2026-11-11 Steve Peng：原圖已證游標和正文之間有空白。若只有尖端
                // 落入欄外緣、游標中心仍在欄外，保留該原像素送出；遮罩仍供判穩與回貼。
                var confirmed=cursor.Candidates.Single(candidate=>candidate.Decision=="Confirmed");
                var shape=confirmed.Bounds;
                var pointer=MonitoredRowEvidence.MenuSelectorProtection(confirmed,bodies[confirmed.ItemIndex]);
                pointer.Offset(-inSearch.X,-inSearch.Y);
                pointer=Rectangle.Intersect(pointer,client);
                var visible=pointer.Width>0 && pointer.Height>0 ? new[]{pointer} : Array.Empty<Rectangle>();
                bool left=confirmed.Side=="Left";
                int centerX=shape.Left+shape.Width/2-inSearch.X;
                bool clippedTip=visible.Length>0&&(left?centerX<items.Min(item=>item.Left):
                    centerX>=items.Max(item=>item.Right));
                // 已匹配的模板若對應同一個欄外游標，而且不與已核對的任何正文相交，沿用游標判定。
                if (clippedTip)
                {
                    var center = new Point(shape.Left + shape.Width / 2, shape.Top + shape.Height / 2);
                    foreach (var matched in matchedGraphics)
                    {
                        var localMatch = matched;
                        localMatch.Offset(-observedViewport.X-search.X,-observedViewport.Y-search.Y);
                        if (!matched.IntersectsWith(bounds) || !localMatch.Contains(center) || bodies.Any(localMatch.IntersectsWith)) continue;
                        learnedBox = Rectangle.Intersect(matched,bounds);
                        learnedBox.Offset(-bounds.X,-bounds.Y);
                        break;
                    }
                }
                return cursor with { Footprint=visible, Reason="phase_aligned_menu_selector", ClippedTip=clippedTip };
            }
            var selected=observation.Candidates.Single(candidate=>candidate.Decision=="Confirmed");
            // 補回與指標連通的原始弱邊。若連到裁區外或文字，保留整區來源並要求補正。
            if (panel==null) ReadBackdrop(selected.Bounds);
            var pixelScope=Rectangle.Intersect(Rectangle.Inflate(selected.Bounds,height/8,height/8),searchClient);
            var pixels=new byte[pixelScope.Width*pixelScope.Height];
            for(int y=0;y<pixelScope.Height;y++)
                for(int x=0;x<pixelScope.Width;x++)
                    if(!Backdrop(pixelScope.X+x,pixelScope.Y+y))
                        pixels[y*pixelScope.Width+x]=1;
            var strong=observation.Footprint[0].Location;
            strong.Offset(-pixelScope.X,-pixelScope.Y);
            var weakComponent=RegionChangeDetector.Components(new RegionChangeDetector.Feature
            {
                Width=pixelScope.Width,Height=pixelScope.Height,Pixels=pixels
            }).FirstOrDefault(part=>part.Contains(strong));
            if(weakComponent==null||weakComponent.Any(point=>point.X==0||point.Y==0||
                point.X==pixelScope.Width-1||point.Y==pixelScope.Height-1))return null;
            var graphic=Rectangle.FromLTRB(weakComponent.Min(p=>p.X),weakComponent.Min(p=>p.Y),
                weakComponent.Max(p=>p.X)+1,weakComponent.Max(p=>p.Y)+1);
            graphic.Offset(pixelScope.Location);
            if(selectorItems.Any(graphic.IntersectsWith))return null;
            var weakPixels=weakComponent.Select(point=>new Point(point.X+pixelScope.X,point.Y+pixelScope.Y)).ToHashSet();
            graphic.Offset(-inSearch.X,-inSearch.Y);
            var proposed=(Rectangle[])items.Clone();
            for(int i=0;i<items.Length;i++)
            {
                if(geometry.Lines[i].ColumnId!=geometry.Lines[selected.ItemIndex].ColumnId)continue;
                var item=items[i];
                int edge=selected.Side=="Left"?Math.Max(item.Left,graphic.Right):Math.Min(item.Right,graphic.Left);
                var kept=selected.Side=="Left"?Rectangle.FromLTRB(edge,item.Top,item.Right,item.Bottom):
                    Rectangle.FromLTRB(item.Left,item.Top,edge,item.Bottom);
                if(kept.Width<=0)return null;
                var removed=selected.Side=="Left"?Rectangle.FromLTRB(item.Left,item.Top,kept.Left,item.Bottom):
                    Rectangle.FromLTRB(kept.Right,item.Top,item.Right,item.Bottom);
                for(int y=removed.Top+inSearch.Y;y<removed.Bottom+inSearch.Y;y++)
                    for(int x=removed.Left+inSearch.X;x<removed.Right+inSearch.X;x++)
                        if(!weakPixels.Contains(new Point(x,y))&&!Backdrop(x,y))return null;
                proposed[i]=kept;
            }
            if(proposed.Any(graphic.IntersectsWith))return null;
            // 只收掉最外欄跨到的直框線。要求整條框線及與文字分離的實際像素證據。
            foreach(bool left in new[]{true,false})
            {
                int outer=left?proposed.Min(item=>item.Left):proposed.Max(item=>item.Right)-1;
                int direction=left?1:-1;
                int span=height/8;
                bool RuleColumn(int x,double fraction)
                {
                    x+=inSearch.X;
                    if(x<0||x>=sample.Width)return false;
                    for(int part=0;part<4;part++)
                    {
                        int top=part*sample.Height/4,bottom=(part+1)*sample.Height/4;
                        if(Enumerable.Range(top,bottom-top).Count(y=>feature.Pixels[y*feature.Width+x]!=0)<(bottom-top)*fraction)
                            return false;
                    }
                    return true;
                }
                int? core=Enumerable.Range(-span,span*2+1).Select(offset=>outer+offset*direction)
                    .Where(x=>RuleColumn(x,.85)).OrderBy(x=>Math.Abs(x-outer)).Select(x=>(int?)x).FirstOrDefault();
                if(!core.HasValue)continue;
                int boundary=core.Value;
                while(Math.Abs(boundary-outer)<=span&&RuleColumn(boundary,.45))boundary+=direction;
                if(Math.Abs(boundary-outer)>span)continue;
                int rule=boundary-direction+inSearch.X,interior=boundary+inSearch.X;
                if(interior<0||interior>=sample.Width||rule<0||rule>=sample.Width)continue;
                bool connected=proposed.Where(item=>left?item.Left<boundary:item.Right>boundary+1).Any(item=>
                    Enumerable.Range(item.Top+inSearch.Y,item.Height).Any(y=>feature.Pixels[y*feature.Width+rule]!=0&&
                        feature.Pixels[y*feature.Width+interior]!=0));
                if(DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("source.menu_outer_rule",new{frameId,left,outer,core,boundary,connected});
                if(connected)continue;
                for(int i=0;i<proposed.Length;i++)
                {
                    var item=proposed[i];
                    proposed[i]=left?Rectangle.FromLTRB(Math.Max(item.Left,boundary),item.Top,item.Right,item.Bottom):
                        Rectangle.FromLTRB(item.Left,item.Top,Math.Min(item.Right,boundary+1),item.Bottom);
                    if(proposed[i].Width<=0)return null;
                }
            }
            // 回貼的起點取該項第一個有原圖像素的位置，避免游標移入偵測框的空白邊時推動譯文字級或位置。
            for(int i=0;i<proposed.Length;i++)
            {
                var item=proposed[i];
                int left=item.Left,limit=Math.Min(item.Right-1,item.Left+height/4);
                while(left<limit&&Enumerable.Range(item.Top,item.Height).All(y=>
                    sample.GetPixel(left+inSearch.X,y+inSearch.Y).ToArgb()==background.ToArgb()))left++;
                proposed[i]=Rectangle.FromLTRB(left,item.Top,item.Right,item.Bottom);
            }
            // 2026-11-03 Steve Peng：V3 首列上緣可能落在字形中。只追蹤與該列相連的原圖筆畫。
            var confirmedFringe=new List<Rectangle>();
            foreach(var column in Enumerable.Range(0,proposed.Length).GroupBy(i=>geometry.Lines[i].ColumnId))
            {
                int index=column.OrderBy(i=>proposed[i].Top).First();
                var item=proposed[index];
                int top=item.Top;
                var fringe=new List<Rectangle>();
                var previous=Enumerable.Range(item.Left,item.Width).Where(x=>
                    feature.Pixels[(top+inSearch.Y)*feature.Width+x+inSearch.X]!=0).ToHashSet();
                int earliest=Math.Max(client.Top,item.Top-height/8);
                while(top>earliest && previous.Count>0)
                {
                    int y=top-1;
                    var connected=Enumerable.Range(item.Left,item.Width).Where(x=>
                        !graphic.Contains(x,y) &&
                        (previous.Contains(x-1)||previous.Contains(x)||previous.Contains(x+1)) &&
                        sample.GetPixel(x+inSearch.X,y+inSearch.Y).ToArgb()!=background.ToArgb()).ToHashSet();
                    if(connected.Count==0)break;
                    // 將同幀已追蹤的筆畫交給回貼遮罩，避免來源完整但原本的 V3 原子仍截掉上緣。
                    foreach(int x in connected.Order())
                    {
                        if(fringe.Count>0&&fringe[^1].Top==y&&fringe[^1].Right==x)
                        {
                            var run=fringe[^1]; run.Width++; fringe[^1]=run;
                        }
                        else fringe.Add(new Rectangle(x,y,1,1));
                    }
                    top=y;
                    previous=connected;
                }
                if(top>earliest || previous.Count==0)
                {
                    proposed[index]=Rectangle.FromLTRB(item.Left,top,item.Right,item.Bottom);
                    confirmedFringe.AddRange(fringe);
                }
            }
            verifiedFringe=confirmedFringe.ToArray();
            checkedItems=proposed;
            var visibleGraphic=Rectangle.Intersect(graphic,client);
            var footprint=visibleGraphic.Width>0&&visibleGraphic.Height>0?new[]{visibleGraphic}:Array.Empty<Rectangle>();
            return observation with {Footprint=footprint};
        }

        // 2026-11-29 Steve Peng：選單縮成一欄時，分離的濁點可能被當成獨立選項。
        // 使用同幀筆畫、色系及兩側留白確認附點只屬下列。畫權仍使用原遮罩。
        private (RegionGeometryDiagnostics.Region Geometry, Rectangle[] Items, int Removed, Rectangle[] Fringe)? ReviewDetachedMenuMark(
            Bitmap source, Rectangle bounds, State state, RegionGeometryDiagnostics.Region geometry,
            Rectangle[] items, RegionCursorAnalysis.Observation selector)
        {
            if (items.Length < 4 || geometry.Lines.Any(line => line.ColumnId != geometry.Lines[0].ColumnId)) return null;
            int height = items.Select(box => box.Height).Order().ElementAt(items.Length / 2);
            var fragments = Enumerable.Range(0, items.Length).Where(i =>
                items[i].Height <= height / 4 && items[i].Width <= height / 2).Take(2).ToArray();
            if (fragments is not [int index] || index == 0 || index + 2 >= items.Length ||
                selector.Candidates.Any(candidate => candidate.ItemIndex == index)) return null;
            var origin = new Point(bounds.X - observedViewport.X, bounds.Y - observedViewport.Y);
            Rectangle Frame(Rectangle box) { box.Offset(origin); return box; }
            var client = new Rectangle(Point.Empty, source.Size);
            var previous = items[index - 1];
            var mark = items[index];
            var next = items[index + 1];
            var following = items[index + 2];
            var probe = Rectangle.Inflate(mark, Math.Max(1, height / 12), 0);
            if (!client.Contains(probe) || mark.Left < next.Left || mark.Right > next.Left + height / 2 ||
                Math.Abs(next.Top - mark.Bottom) > height / 6 ||
                state.Region.IgnoreAreas.Concat(state.Region.MatchedGraphics ?? Array.Empty<RectangleF>())
                    .Select(area => ProfileGeometry.ToScreen(area, client)).Concat(selector.Footprint)
                    .Any(probe.IntersectsWith)) return null;

            var map = new TextPanelMap(source, state.Region.BackgroundTolerance);
            int background = map.Background(client).ToArgb();
            (Point At, int Colour)[] Ink(Rectangle area) =>
                (from y in Enumerable.Range(area.Top, area.Height)
                 from x in Enumerable.Range(area.Left, area.Width)
                 let color = map.Pixel(x, y).ToArgb() where color != background select (new Point(x, y), color)).ToArray();
            var dots = Ink(probe);
            if (dots.Length < 4 || dots.Any(p => p.At.X == probe.Left || p.At.X == probe.Right - 1)) return null;
            int colour = dots[0].Colour;
            var bands = dots.GroupBy(p => p.At.Y).Select(row => row.Select(p => p.At.X).ToArray()).ToArray();
            if (dots.Any(p => p.Colour != colour) || bands.Length < 2 ||
                bands.Any(row => row.Zip(row.Skip(1), (a, b) => b - a).Count(gap => gap > 1) != 1) ||
                bands[^1][0] <= bands[0][0] || bands[^1][0] - bands[0][0] > height / 8 ||
                bands[^1][^1] - bands[0][^1] != bands[^1][0] - bands[0][0]) return null;

            int markTop = dots.Min(pixel => pixel.At.Y);
            var upper = Ink(Rectangle.FromLTRB(previous.Left, previous.Top, previous.Right, Math.Min(previous.Bottom, markTop)));
            var lower = Ink(Rectangle.FromLTRB(next.Left, next.Top, Math.Min(next.Right, mark.Right + height / 4),
                next.Top + next.Height / 3));
            if (upper.Length == 0 || lower.Length < dots.Length || upper.Any(p => p.Colour == colour) ||
                lower.Any(p => p.Colour != colour)) return null;
            var lost = Rectangle.Intersect(previous, Rectangle.FromLTRB(previous.Left, markTop, previous.Right, previous.Bottom));
            if (!lost.IsEmpty && Ink(lost).Any(p => !probe.Contains(p.At))) return null;
            int seam = Math.Min(next.Bottom, following.Top);
            int left = Math.Min(next.Left, dots.Min(pixel => pixel.At.X));
            if (seam <= next.Top + next.Height / 2 ||
                Ink(Rectangle.FromLTRB(left, seam - 1, next.Right, seam)).Length != 0 ||
                Ink(Rectangle.FromLTRB(left, markTop, next.Right, next.Top)).Any(p => !probe.Contains(p.At))) return null;
            var ink = Rectangle.FromLTRB(left, markTop, next.Right, seam);
            var rows = (Rectangle[])items.Clone();
            if (previous.Bottom > markTop)
                rows[index - 1] = Rectangle.FromLTRB(previous.Left, previous.Top, previous.Right, markTop);
            if (rows[index - 1].Height < height * .65) return null;
            rows[index + 1] = ink;
            var removed = geometry.Lines[index];
            var body = geometry.Lines[index + 1];
            var lines = geometry.Lines.Select((line, i) => i != index + 1 ? line : body with
            {
                Bounds = Frame(ink), VerticalAnchor = null,
                CandidateIds = body.CandidateIds.Concat(removed.CandidateIds).ToArray()
            }).Where((_, i) => i != index).ToArray();
            var candidates = geometry.Candidates.Select(candidate => candidate.LineId != removed.LineId ? candidate :
                candidate with { LineId = body.LineId, Reason = "current_verified_detached_menu_mark" }).ToArray();
            // 只把已逐點核對的兩筆附點交給原畫權遮罩。
            var fringe = dots.Select(p => new Rectangle(p.At.X, p.At.Y, 1, 1)).ToArray();
            return (geometry with { Lines = lines, Candidates = candidates },
                rows.Where((_, i) => i != index).ToArray(), index, fringe);
        }

        // 2026-11-07 Steve Peng：游標的 V3 外接框可與首項框重疊，導致在讀原像素前就被當成第六項。
        // 僅複核單欄的一個短框。確認獨立的指標輪廓、原尺寸底紋及每一像素歸屬後，才用原分數門檻重排。
        private (RegionGeometryDiagnostics.Region Geometry, Rectangle[] Items, RegionCursorAnalysis.Observation Selector, Rectangle LearnedBox)?
            ReviewOverlappingSelector(Bitmap frame, Rectangle bounds, TranslationRegion region,
                RegionGeometryDiagnostics.Region geometry, long frameId, bool refineLearned)
        {
            (RegionGeometryDiagnostics.Region, Rectangle[], RegionCursorAnalysis.Observation, Rectangle)? Reject(string reason, object evidence = null)
            {
                DiagnosticLog.Write("region.selector_overlap_rejected",new {capture_id=frameId,reason,evidence});
                return null;
            }
            var lines = geometry.Lines;
            if (lines.Length < 3 || lines.Any(line => line.ColumnId != lines[0].ColumnId)) return Reject("not_one_column");
            int height = lines.Select(line => line.Bounds.Height).Order().ElementAt(lines.Length / 2);
            // 2026-11-08 Steve Peng：箭頭可能已被合入文字列。候選 ID 只用於找到複核位置，
            // 仍需同幀輪廓、底色分隔與剩餘文字完整性，不能憑外側短框排除筆畫。
            var candidates = geometry.Candidates.ToDictionary(candidate => candidate.CandidateId);
            var pairs = new List<(int? Id, Rectangle Detected, Rectangle Body, Rectangle[] Retained)>();
            foreach (var line in lines)
            foreach (int id in line.CandidateIds)
            {
                var detectedAtom = candidates[id].Bounds;
                int centerX = detectedAtom.Left + detectedAtom.Width / 2;
                if (line.CandidateIds.Length > 1)
                {
                    var remainder = line.CandidateIds.Where(x => x != id).Select(x => candidates[x].Bounds).Aggregate(Rectangle.Union);
                    if (lines.Length >= 4 && remainder.Height >= height * .75 && detectedAtom.Height <= remainder.Height &&
                        (centerX < remainder.Left || centerX >= remainder.Right))
                        pairs.Add((id, detectedAtom, remainder, lines.Select(x => x == line ? remainder : x.Bounds).ToArray()));
                }
                else if (line.Bounds.Height < height * .55)
                    foreach (var other in lines.Where(x => x != line && x.Bounds.Height >= height * .75 &&
                        detectedAtom.Top < x.Bounds.Bottom && detectedAtom.Bottom > x.Bounds.Top &&
                        (centerX < x.Bounds.Left || centerX >= x.Bounds.Right) &&
                        Math.Max(x.Bounds.Left-detectedAtom.Right, detectedAtom.Left-x.Bounds.Right)<=x.Bounds.Height*.85))
                        pairs.Add((id, detectedAtom, other.Bounds, lines.Where(x => x != line).Select(x => x.Bounds).ToArray()));
            }
            // 2026-11-08 Steve Peng：只在文字列已獨立成立時，讓當幀學習圖元提供檢查位置。
            // 模型可能沒有另報游標；樣本外框本身不可用來裁字，仍須走下方原像素分隔。
            if (pairs.Count == 0 && refineLearned)
            {
                var rows = lines.Select(line => line.Bounds).ToArray();
                foreach (var matched in matchedGraphics)
                {
                    var box = matched;
                    box.Offset(-observedViewport.X, -observedViewport.Y);
                    if (!box.IntersectsWith(geometry.Bounds)) continue;
                    int mid = box.Left + box.Width / 2;
                    var adjacent = rows.Where(row => (mid < row.Left || mid >= row.Right) &&
                        Math.Abs(box.Top + box.Height * .5 - row.Top - row.Height * .5) <= row.Height * .35 &&
                        Math.Max(row.Left - box.Right, box.Left - row.Right) <= row.Height * .85).ToArray();
                    if (adjacent.Length == 1) pairs.Add((null, box, adjacent[0], rows));
                }
            }
            if (pairs.Count == 0) return Reject("no_unique_outboard_candidate");
            // 不採用試算結果。先找出扣除後文字仍完整且達原門檻的唯一候選，再查其原圖輪廓。
            var supported = pairs.Select(pair => (Pair: pair, Geometry: pair.Id is int id
                ? RegionGeometryDiagnostics.WithoutSelectorCandidate(geometry, region, id, frameId) : geometry))
                .Where(trial => trial.Geometry.AcceptedSourcesCovered &&
                    trial.Geometry.Lines.Select(line => line.Bounds).SequenceEqual(trial.Pair.Retained) &&
                    (trial.Pair.Retained.Length == 2
                        ? DecideAutomaticRegion(trial.Geometry, trial.Pair.Retained, true, null, frameId).Kind == RegionKind.Menu
                        : trial.Geometry.Menu.LowerBound >= 60)).Take(2).ToArray();
            if (supported.Length != 1) return Reject(supported.Length == 0
                ? "retained_menu_geometry_unverified" : "ambiguous_outboard_candidates");
            var ((candidateId, detected, body, retained), checkedGeometry) = supported[0];
            var center = new Point(detected.Left + detected.Width / 2, detected.Top + detected.Height / 2);
            bool left = center.X < body.Left;
            long started = Stopwatch.GetTimestamp();

            var area = Rectangle.Intersect(Rectangle.Inflate(Rectangle.Union(body, detected), height / 2, 0),
                new Rectangle(Point.Empty, frame.Size));
            using var patch = frame.Clone(area, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            Rectangle Local(Rectangle box) { box.Offset(-area.X, -area.Y); return box; }
            var client = new Rectangle(Point.Empty, area.Size);
            var panel = new TextPanelMap(patch, region.BackgroundTolerance);
            // 2026-11-08 Steve Peng：已擷取的底紋相位可能分布在相鄰色階；只對此局部圖元複核用相位容差眾數。
            var pattern = panel.BackgroundPattern(client, new[] { Local(body), Local(detected) },tolerateQuantization:true);
            var solid=panel.Background(client);
            bool SolidBackground(Color color) => Math.Abs(color.R-solid.R)<=region.BackgroundTolerance &&
                Math.Abs(color.G-solid.G)<=region.BackgroundTolerance && Math.Abs(color.B-solid.B)<=region.BackgroundTolerance;
            var localBodyBox=Local(body);
            var localFragment=Local(detected);
            if(pattern==null)
            {
                int checkedPixels=0,matching=0;
                for(int y=0;y<area.Height;y++)for(int x=0;x<area.Width;x++)
                    if(!localBodyBox.Contains(x,y)&&!localFragment.Contains(x,y))
                    {checkedPixels++;if(SolidBackground(panel.Pixel(x,y)))matching++;}
                if(checkedPixels==0||matching*2<=checkedPixels)return Reject("background_unverified");
            }
            bool IsBackdrop(int x,int y)=>pattern==null?SolidBackground(panel.Pixel(x,y)):panel.NativeBackground(pattern,x,y);
            var mask = new byte[checked(area.Width * area.Height)];
            for (int y = 0; y < area.Height; y++)
                for (int x = 0; x < area.Width; x++)
                    if (!IsBackdrop(x,y)) mask[y * area.Width + x] = 1;
            center.Offset(-area.X, -area.Y);
            var components = RegionChangeDetector.Components(new RegionChangeDetector.Feature
                { Width = area.Width, Height = area.Height, Pixels = mask });
            var points = components.FirstOrDefault(part => part.Contains(center));
            if (points == null) return Reject("missing_center_component");
            var pointer = Rectangle.FromLTRB(points.Min(p => p.X), points.Min(p => p.Y),
                points.Max(p => p.X) + 1, points.Max(p => p.Y) + 1);
            bool pointerShape=RegionCursorAnalysis.IsPointer(points,pointer);
            // 2026-11-16 Steve Peng：外緣網紋曾把完整箭身判成斷線。沿用現有箭身對齊查形狀；
            // 裁圖／背景分隔及圖元保護仍核對原始輪廓與完整筆畫。
            bool alignedSpine=!pointerShape&&RegionCursorAnalysis.PointerWithAlignedSpine(points,pointer);
            DiagnosticLog.Write("region.selector_overlap_probe",new {frameId,area,body,detected,pointer,pointerShape,
                alignedSpine,pixels=points.Count,pattern=pattern!=null});
            if (pointer.Left == 0 || pointer.Top == 0 || pointer.Right == area.Width || pointer.Bottom == area.Height ||
                (!pointerShape && !alignedSpine) || pointer.Width > body.Height * 1.25 ||
                pointer.Height < body.Height * .25 || pointer.Height > body.Height * 1.25 ||
                Math.Abs(area.Y + pointer.Top + pointer.Height * .5 - body.Top - body.Height * .5) > body.Height * .35)
                return Reject("pointer_shape_or_bounds");

            // 2026-11-08 Steve Peng：不得把留在裁圖內、接到已定位文字的筆畫當成分隔失敗。
            // 沿用原底色分隔；第二點若接到完整留在文字側的獨立筆畫，V3 短框與學習圖元同樣保留該筆畫。
            // 以下仍逐像素驗證所有實際捨去的範圍，原圖、底色容差及偵測門檻不變。
            HashSet<Point> retainedInk = null;
            int retainedSeamPixels = 0;
            bool OnTextSide(Point point) => left ? point.X >= pointer.Right : point.X < pointer.Left;
            foreach(var inkRow in points.GroupBy(point=>point.Y))
            {
                int seamX=left?inkRow.Max(point=>point.X)+1:inkRow.Min(point=>point.X)-2;
                if(seamX<0||seamX+2>area.Width)return Reject("no_seam_domain");
                int y = inkRow.Key, near = left ? seamX : seamX+1, far = left ? seamX+1 : seamX;
                int rowStart = y * area.Width;
                if(mask[rowStart+near]!=0||mask[rowStart+far]!=0)
                {
                    if(mask[rowStart+near] == 0 &&
                        localBodyBox.Contains(far,y) && OnTextSide(new Point(far,y)))
                    {
                        retainedInk ??= components.Where(part => part.All(OnTextSide) &&
                            part.Any(point => localBodyBox.Contains(point) && !localFragment.Contains(point)))
                            .SelectMany(part => part).ToHashSet();
                        if(retainedInk.Contains(new Point(far,y))) { retainedSeamPixels++; continue; }
                    }
                    if(DiagnosticLog.Current?.Enabled != true) return Reject("seam_contains_ink");
                    int x = mask[rowStart+near] != 0 ? near : far;
                    int phase = (x & 1) | ((y & 1) << 1);
                    return Reject("seam_contains_ink", new { x = area.X + x, y = area.Y + y, phase,
                        rgb = panel.Pixel(x,y).ToArgb(), backdrop = (pattern == null ? solid : pattern[phase]).ToArgb(),
                        region.BackgroundTolerance, learned = candidateId == null, nearest_is_backdrop = mask[rowStart+near] == 0,
                        pointer_row_from = area.X + inkRow.Min(point=>point.X), pointer_row_to = area.X + inkRow.Max(point=>point.X) });
                }
            }
            var pointerPixels = points.ToHashSet();
            pointer.Offset(area.Location);
            int edge = left ? pointer.Right : pointer.Left;
            var adjusted = retained.Select(box => left
                ? Rectangle.FromLTRB(Math.Max(box.Left, edge), box.Top, box.Right, box.Bottom)
                : Rectangle.FromLTRB(box.Left, box.Top, Math.Min(box.Right, edge), box.Bottom)).ToArray();
            if (adjusted.Any(box => box.Width <= 0)) return Reject("lost_rows");

            // 2026-11-08 Steve Peng：學習圖元的搜尋域可包含面板外框，不能當作會從送圖移除的像素。
            // 逐像素檢查實際整欄裁切的差集；學習樣本本身另由下方圖元範圍驗證。
            var column = retained.Aggregate(Rectangle.Union);
            var strip = candidateId == null
                ? (left ? Rectangle.FromLTRB(column.Left,column.Top,Math.Max(column.Left,edge),column.Bottom)
                        : Rectangle.FromLTRB(Math.Min(column.Right,edge),column.Top,column.Right,column.Bottom))
                : Rectangle.FromLTRB(left ? Math.Min(detected.Left,column.Left) : edge,Math.Min(detected.Top,column.Top),
                    left ? edge : Math.Max(detected.Right,column.Right),Math.Max(detected.Bottom,column.Bottom));
            if (strip.Width <= 0 && candidateId.HasValue) return Reject("no_removable_strip");
            if (strip.Width > 0)
            {
                using var stripImage = frame.Clone(strip, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var stripPanel = new TextPanelMap(stripImage, region.BackgroundTolerance);
                int phaseOffset = ((strip.X - area.X) & 1) | (((strip.Y - area.Y) & 1) << 1);
                var stripPattern = pattern==null?null:Enumerable.Range(0, 4).Select(phase => pattern[phase ^ phaseOffset]).ToArray();
                for (int y = strip.Top; y < strip.Bottom; y++)
                    for (int x = strip.Left; x < strip.Right; x++)
                        if (!(stripPattern==null?SolidBackground(stripPanel.Pixel(x-strip.X,y-strip.Y)):
                                stripPanel.NativeBackground(stripPattern,x-strip.X,y-strip.Y)) &&
                            !pointerPixels.Contains(new Point(x - area.X, y - area.Y))) return Reject("unexplained_strip_ink",
                                new { x, y, strip, rgb = stripPanel.Pixel(x-strip.X,y-strip.Y).ToArgb(), learned = candidateId == null });
            }

            // 2026-11-08 Steve Peng：縮小學習圖元只會影響當幀來源內的遮罩；欄外原圖不會被送出或覆蓋。
            // 偵測到的文字候選仍查完整框；在會改動的來源內，未知筆畫一律保留原判斷。
            var offset = new Point(observedViewport.X - bounds.X, observedViewport.Y - bounds.Y);
            var affected = candidateId.HasValue ? detected :
                Rectangle.Intersect(detected, new Rectangle(-offset.X, -offset.Y, bounds.Width, bounds.Height));
            for (int y = affected.Top; y < affected.Bottom; y++)
                for (int x = affected.Left; x < affected.Right; x++)
                    if (!adjusted.Any(box => box.Contains(x, y)) &&
                        !IsBackdrop(x-area.X,y-area.Y) &&
                        !pointerPixels.Contains(new Point(x - area.X, y - area.Y))) return Reject("unexplained_fragment_ink",
                            new { x, y, detected, affected, rgb = panel.Pixel(x-area.X,y-area.Y).ToArgb(), learned = candidateId == null });
            // 2026-11-14 Steve Peng：上游已從模板中心追到完整輪廓，再核對留白和裁掉的筆畫。
            // 學習樣本的邊界只供找位置，後續排除使用當幀實際游標，避免模板微移拒送整欄。
            for (int i = 0; i < adjusted.Length; i++) adjusted[i].Offset(offset);
            var nativePointer = pointer;
            nativePointer.Offset(offset);
            var clientBounds = new Rectangle(Point.Empty, bounds.Size);
            nativePointer = Rectangle.Intersect(nativePointer, clientBounds);
            var learnedBox = Rectangle.Empty;
            if (candidateId == null)
            {
                detected.Offset(offset);
                learnedBox = Rectangle.Intersect(detected, clientBounds);
            }
            DiagnosticLog.Write("region.selector_overlap_verified", new { capture_id = frameId, detector_candidate = candidateId.HasValue ? detected : (Rectangle?)null,
                original_pointer = pointer, kept_rows = adjusted, removed_id = candidateId, learned_box = learnedBox,
                original_score = geometry.Menu.LowerBound, retained_score = checkedGeometry.Menu.LowerBound,
                retained_seam_pixels = retainedSeamPixels, elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
            return (checkedGeometry, adjusted, new RegionCursorAnalysis.Observation(frameId, Array.Empty<RegionCursorAnalysis.Candidate>(),
                nativePointer.Width > 0 && nativePointer.Height > 0 ? new[] { nativePointer } : Array.Empty<Rectangle>(),
                true, "verified_original_pixel_separation", Stopwatch.GetElapsedTime(started).TotalMilliseconds), learnedBox);
        }

        // 2026-11-13 Steve Peng：自動雙欄的濁點及重疊 V3 框可形成假列。用同幀原像素
        // 和兩欄的留白核對行槽，再用原游標與分類評分。分析副本不改原始影像或手動登錄。
        private (RegionGeometryDiagnostics.Region Geometry, Rectangle[] Items, RegionCursorAnalysis.Observation Selector, Rectangle[] TextFringe)?
            ReviewTwoColumnMenu(Bitmap frame, Rectangle bounds, TranslationRegion region,
                RegionGeometryDiagnostics.Region geometry, long frameId, bool requireCaption = false)
        {
            var columns = geometry.Lines.GroupBy(line => line.ColumnId).OrderBy(column => column.Min(line => line.Bounds.Left)).ToArray();
            var candidates = geometry.Candidates.Where(candidate => candidate.LineId.HasValue).ToArray();
            bool existingColumns=columns.Length==2&&columns.All(column=>column.Count()>=3);
            if(!existingColumns&&(requireCaption||columns.Length!=1||profile.MenuTransport!=MenuTransportMode.PerColumn||candidates.Length<6))return null;

            long started = Stopwatch.GetTimestamp();
            (RegionGeometryDiagnostics.Region, Rectangle[], RegionCursorAnalysis.Observation, Rectangle[])? Reject(string reason)
            {
                DiagnosticLog.Write("region.menu_columns_rejected", new { capture_id = frameId, bounds, reason,
                    original_items = geometry.Lines.Length, elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
                return null;
            }
            int height = geometry.Lines.Select(line => line.Bounds.Height).Order().ElementAt(geometry.Lines.Length / 2);
            var source = bounds;
            source.Offset(-observedViewport.X, -observedViewport.Y);
            var client = new Rectangle(Point.Empty, source.Size);
            int? captionBottom = null;
            Rectangle[] captionedRows = null;
            if (requireCaption)
            {
                int rows = columns.Min(column => column.Count());
                var leading = columns.MaxBy(column => column.Count()).OrderBy(line => line.Bounds.Top)
                    .SkipLast(rows).ToArray();
                if (leading.Length == 0) return null;
                var title = leading[^1];
                var options = geometry.Lines.Except(leading).ToArray();
                // 2026-11-17 Steve Peng：錄影中的等待標記在頂框外，也曾把兩欄誤拉成五列。
                // 只有同一頂框上可證的標題與框外上方候選可排除；框內真選項仍須保留。
                if (title.Bounds.Bottom > options.Min(option => option.Bounds.Top) ||
                    !MenuCaptionAtTopBorder(frame, source, title.Bounds, leading.Take(leading.Length - 1), options,
                        height, region.BackgroundTolerance))
                    return null;
                var layout = BuildMenuSlots(options.Select(line =>
                    (line.ColumnId, new Rectangle(line.Bounds.X - source.X, line.Bounds.Y - source.Y,
                        line.Bounds.Width, line.Bounds.Height))).ToArray(), client);
                if (layout == null || layout.Items.Any(item => item.IsEmpty)) return null;
                captionedRows = layout.Items.Chunk(2).Select(row => row
                    .Select(item => ProfileGeometry.ToScreen(item, client)).Aggregate(Rectangle.Union)).ToArray();
                captionBottom = title.Bounds.Bottom - source.Top;
                DiagnosticLog.Write("region.menu_caption_confirmed", new { capture_id = frameId,
                    bounds, caption = title.Bounds, caption_candidates = title.CandidateIds,
                    above_border = leading.Take(leading.Length - 1).Select(line => line.Bounds).ToArray(),
                    option_lines = options.Length });
                var excludedLines = leading.Select(line => line.LineId).ToHashSet();
                candidates = candidates.Where(candidate => !excludedLines.Contains(candidate.LineId.Value)).ToArray();
                geometry = geometry with { Candidates = geometry.Candidates.Select(candidate =>
                    candidate.LineId is int id && excludedLines.Contains(id)
                        ? candidate with { LineId = null, Disposition = "Excluded",
                            Reason = id == title.LineId ? "confirmed_panel_caption" : "above_verified_menu_border" }
                        : candidate).ToArray() };
            }
            var evidence = MonitoredRowEvidence.Read(frame, source, source.Location, null, null, region.BackgroundTolerance);
            if (evidence == null) return null;
            int gap = Math.Max(2, client.Height / 80);
            var mask = evidence.Ink.Select(ink => ink != 0 ? (byte)1 : (byte)0).ToArray();
            var feature = new RegionChangeDetector.Feature { Width = client.Width, Height = client.Height, Pixels = mask };
            var components = RegionChangeDetector.Components(feature)
                .Select(points => (Points: points, Bounds: RegionCursorAnalysis.ComponentBounds(points))).ToArray();

            // 只忽略全部像素落在裁圖邊緣的橫框及連接的側線，欄間或連到正文的元件仍參與歸屬檢查。
            int edge = height / 8;
            var parts = components.Where(part => part.Points.Count >= 4 &&
                (!captionBottom.HasValue || part.Bounds.Bottom > captionBottom.Value) &&
                !(part.Bounds.Width >= client.Width * .85 && part.Points.All(point =>
                    point.X < edge || point.X >= client.Width - edge ||
                    point.Y < edge || point.Y >= client.Height - edge)) &&
                !(!existingColumns&&part.Bounds.Height>=client.Height*.85&&
                    (part.Bounds.Right<=edge||part.Bounds.Left>=client.Width-edge))).ToArray();
            Array.Clear(mask);
            foreach (var part in parts)
                foreach (var point in part.Points) mask[point.Y * client.Width + point.X] = 1;

            // 合併濁點旁的短空隙。兩欄共同使用行帶，但每項只取自己欄內的完整筆畫。
            var bands = new List<Rectangle>();
            int previousInk = -1;
            for (int y = 0; y < client.Height; y++)
            {
                if (Array.IndexOf(mask, (byte)1, y * client.Width, client.Width) < 0) continue;
                if (previousInk < 0 || y - previousInk - 1 > gap)
                    bands.Add(new Rectangle(0, y, client.Width, 1));
                else
                    bands[^1] = Rectangle.FromLTRB(0, bands[^1].Top, client.Width, y + 1);
                previousInk = y;
            }
            if (captionedRows != null)
            {
                // 「どうぐ」的濁點與字身在灰階投影會中斷。同一幀原文字框支持同一選項時合併行帶。
                // 仍須每帶對得上獨立列槽，保留所有濁點，沿用原行高及雙欄游標守門。
                var joined = new Rectangle[captionedRows.Length];
                foreach (var band in bands)
                {
                    var matchingRows = Enumerable.Range(0, captionedRows.Length).Where(index =>
                        captionedRows[index].Top <= band.Top && captionedRows[index].Bottom >= band.Bottom).ToArray();
                    if (matchingRows.Length != 1) return Reject("caption_option_band_unassigned");
                    int row = matchingRows[0];
                    joined[row] = joined[row].IsEmpty ? band : Rectangle.Union(joined[row], band);
                }
                bands = joined.ToList();
            }
            if (bands.Count < 3 || bands.Any(band => band.Height < height * .55 || band.Height > height * 1.35))
                return Reject("incomplete_physical_rows");
            bool physicalGutter = !existingColumns;
            int split;
            Rectangle gutterSelector = Rectangle.Empty;
            if(existingColumns)
            {
                int left=columns[0].Max(line=>line.Bounds.Right);
                int right=columns[1].Min(line=>line.Bounds.Left);
                split=left<right ? (left+right)/2-source.Left : 0;
            }
            else split=0;
            if(split==0)
            {
                physicalGutter=true;
                // V3 外緣可占掉部分欄間空白。沿用半個實體行高的欄距，從同幀連通元件的留白求欄界。
                int minimumGutter=bands.Min(b=>b.Height)/2;
                var ordered = parts.OrderBy(part=>part.Bounds.Left).ToArray();
                int FindGutter(List<Point> omitted = null)
                {
                    int right = 0, middle = 0;
                    foreach (var part in ordered)
                    {
                        if (ReferenceEquals(part.Points, omitted)) continue;
                        if (right > 0 && part.Bounds.Left - right >= minimumGutter)
                        {
                            if (middle != 0) return 0;
                            middle = (right + part.Bounds.Left) / 2;
                        }
                        right = Math.Max(right, part.Bounds.Right);
                    }
                    return middle;
                }
                split = FindGutter();
                // 2026-11-14 Steve Peng：游標在欄間時會切斷原留白。先用整個三角輪廓試算欄界，
                // 並保留原遮罩，後段仍要在實體列和留白中證明同一個游標。
                if (split == 0)
                {
                    foreach (var part in ordered)
                    {
                        if (!RegionCursorAnalysis.IsPointer(part.Points, part.Bounds) &&
                            !RegionCursorAnalysis.PointerWithAlignedSpine(part.Points, part.Bounds)) continue;
                        int trial = FindGutter(part.Points);
                        if (trial <= part.Bounds.Left || trial >= part.Bounds.Right) continue;
                        if (split != 0) return Reject("physical_column_gutter_unverified");
                        split = trial;
                        gutterSelector = part.Bounds;
                    }
                }
                if (split == 0) return Reject("physical_column_gutter_unverified");
            }
            if (split <= 0 || split >= client.Width || parts.Any(part => part.Bounds != gutterSelector &&
                part.Bounds.Left < split && part.Bounds.Right > split))
                return Reject("ink_crosses_column_boundary");

            var groups = Enumerable.Range(0, 2).SelectMany(column => bands.Select(band => parts.Where(part =>
                part.Bounds != gutterSelector && band.Contains(part.Bounds) &&
                (column == 0 ? part.Bounds.Right <= split : part.Bounds.Left >= split)).ToArray())).ToArray();
            var occupied=Enumerable.Range(0,groups.Length).Where(i=>groups[i].Length>0).ToArray();
            bool sparse=occupied.Length!=groups.Length;
            if(sparse && (profile.MenuTransport!=MenuTransportMode.PerColumn ||
                occupied.Count(i=>i<bands.Count)<3||occupied.Count(i=>i>=bands.Count)<3||
                Enumerable.Range(0,bands.Count).Any(row=>groups[row].Length==0&&groups[row+bands.Count].Length==0)))
                return Reject("missing_column_row_support");
            var envelopes = occupied.Select(i=>groups[i].Select(part=>part.Bounds).Aggregate(Rectangle.Union)).ToArray();
            if(sparse)
                for(int i=0;i<groups.Length;i++)
                {
                    if(groups[i].Length>0)continue;
                    int column=i/bands.Count;
                    var side=envelopes.Where((_,n)=>occupied[n]/bands.Count==column).Aggregate(Rectangle.Union);
                    var band=bands[i%bands.Count];
                    var cell=Rectangle.FromLTRB(side.Left,band.Top,side.Right,band.Bottom);
                    if(!MenuCellBackground(evidence,cell,region.BackgroundTolerance))
                        return Reject("empty_slot_background_unverified");
                }

            // 在重疊框中找與正文分離的同幀游標。原有形狀、單一位置、留白與 85 分守門都要通過。
            var selector = RegionCursorAnalysis.Analyze(feature, envelopes, frameId, verifiedSlots: true,
                alignPointerSpine: true, components: parts);
            var items = envelopes;
            if (!selector.IndicatorAvailable)
            {
                for (int index = 0; index < occupied.Length; index++)
                {
                    var group = groups[occupied[index]];
                    if (group.Length < 2) continue;
                    foreach (var part in group.Where(part => part.Bounds.Left == envelopes[index].Left || part.Bounds.Right == envelopes[index].Right))
                    {
                        if (!RegionCursorAnalysis.IsPointer(part.Points, part.Bounds) &&
                            !RegionCursorAnalysis.PointerWithAlignedSpine(part.Points, part.Bounds)) continue;
                        // 2026-11-17 Steve Peng：標題已分離的雙欄中，短橫筆畫也可能像箭尖。
                        // 要有同欄其他實體列支持的空側，再用現有原輪廓留縫查驗緊貼正文的游標。
                        if (captionedRows != null)
                        {
                            int column = occupied[index] / bands.Count;
                            var body = envelopes.Where((_, i) => i != index && occupied[i] / bands.Count == column)
                                .Aggregate(Rectangle.Union);
                            if (part.Bounds.Left < body.Right && part.Bounds.Right > body.Left) continue;
                        }
                        var trial = (Rectangle[])envelopes.Clone();
                        trial[index] = group.Where(other => other.Points != part.Points).Select(other => other.Bounds).Aggregate(Rectangle.Union);
                        var observed = RegionCursorAnalysis.Analyze(feature, trial, frameId, verifiedSlots: true,
                            alignPointerSpine: true, components: parts, nativeContourSeam: captionedRows != null);
                        if (!observed.Candidates.Any(candidate => candidate.Decision == "Confirmed" && candidate.Bounds == part.Bounds)) continue;
                        if (selector.IndicatorAvailable) return Reject("multiple_possible_selectors");
                        selector = observed;
                        items = trial;
                    }
                }
            }
            if (!selector.IndicatorAvailable) return Reject("no_separated_selector");
            var pointer = selector.Candidates.Single(candidate => candidate.Decision == "Confirmed").Bounds;
            if (!gutterSelector.IsEmpty && pointer != gutterSelector) return Reject("gutter_selector_not_confirmed");

            // V3 外接框可碰到鄰列的獨立濁點。欄界、實際行間留白及完整元件決定分屬；
            // 要有當列獨立候選支持，不用空白邊界或一個跨多列的大框推導新項目。
            var owners = new Dictionary<int, int[]>();
            var anchors = new HashSet<int>();
            var supportedParts = new HashSet<List<Point>>();
            var columnIds = geometry.Lines.ToDictionary(line => line.LineId, line => line.ColumnId);
            foreach (var candidate in candidates)
            {
                var local = candidate.Bounds;
                local.Offset(-source.X, -source.Y);
                var ink = parts.Where(part => part.Bounds.IntersectsWith(local) && part.Points.Any(local.Contains)).ToArray();
                var matches = Enumerable.Range(0, items.Length)
                    .Where(i => ink.Any(part => items[i].Contains(part.Bounds))).ToArray();
                if (matches.Length == 0 && ink.Length > 0 && ink.All(part => pointer.Contains(part.Bounds))) continue;
                if (matches.Length == 0) return Reject("candidate_ink_without_row");
                int column = existingColumns ? (columnIds[candidate.LineId.Value] == columns[0].Key ? 0 : 1)
                    : occupied[matches[0]]/bands.Count;
                if (matches.Any(i => occupied[i] / bands.Count != column) ||
                    ink.Any(part => !matches.Any(i => items[i].Contains(part.Bounds)) && !pointer.Contains(part.Bounds)))
                    return Reject("candidate_ink_without_row");
                foreach (var part in ink)
                    if (matches.Any(i => items[i].Contains(part.Bounds))) supportedParts.Add(part.Points);
                owners.Add(candidate.CandidateId, matches.Select(i=>occupied[i]).ToArray());
                double center = local.Top + local.Height * .5;
                double Distance(int slot) => Math.Abs(center - items[slot].Top - items[slot].Height * .5);
                int anchor = matches.MinBy(Distance);
                if (Distance(anchor) <= height * .4) anchors.Add(anchor);
            }
            if (anchors.Count != items.Length) return Reject("row_without_independent_detector_support");
            // 細小墨點不參與分帶或游標評分。與已確認項目在同一行帶且接近字身者仍保留在裁圖。
            for (int i = 0; i < items.Length; i++)
            {
                var body = items[i];
                int slot=occupied[i];
                var band=bands[slot%bands.Count];
                var row = Rectangle.Intersect(Rectangle.Inflate(body, gap, gap),
                    Rectangle.FromLTRB(slot < bands.Count ? 0 : split, band.Top,
                        slot < bands.Count ? split : client.Width, band.Bottom));
                foreach (var part in components.Where(part => part.Points.Count < 4 && row.Contains(part.Bounds) &&
                    !pointer.IntersectsWith(part.Bounds)))
                    items[i] = Rectangle.Union(items[i], part.Bounds);
            }
            // 濁點可能落在原 V3 畫權之外。用相同的 RGB 墨跡分析補齊已核對的完整元件，
            // 讓回貼的前景檢查看見完整筆畫。游標、框線和未核對的元件仍不取得畫權。
            var paint = region.ConfirmedPaintAreas?.Select(area => ProfileGeometry.ToScreen(area, client)).ToArray()
                ?? Array.Empty<Rectangle>();
            var fringe = Array.Empty<Rectangle>();
            if (paint.Length > 0 && supportedParts.Any(part => part.Any(point => !paint.Any(area => area.Contains(point)))))
            {
                using var sample = frame.Clone(source, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var colorFeature = RegionChangeDetector.Analyze(sample, new TranslationRegion
                {
                    Kind = RegionKind.Menu, PanelColorArgb = region.PanelColorArgb,
                    BackgroundTolerance = region.BackgroundTolerance, MinimumBackgroundFraction = region.MinimumBackgroundFraction,
                    MatchedGraphics = new[] { ProfileGeometry.ToRelative(pointer, client) }
                }, monitored: true, preserveResolution: true);
                var supported = new byte[mask.Length];
                foreach (var part in supportedParts)
                    foreach (var point in part) supported[point.Y * client.Width + point.X] = 1;
                fringe = RegionChangeDetector.Components(colorFeature, separateColors: true)
                    .Where(part =>
                    {
                        var box = RegionCursorAnalysis.ComponentBounds(part);
                        return items.Any(item => item.Contains(box)) && !pointer.IntersectsWith(box) &&
                            part.Any(point => supported[point.Y * client.Width + point.X] != 0);
                    })
                    .SelectMany(part => part).Where(point => !paint.Any(area => area.Contains(point)))
                    .GroupBy(point => point.Y).SelectMany(line =>
                    {
                        var runs = new List<Rectangle>();
                        foreach (var point in line.OrderBy(point => point.X))
                            if (runs.Count > 0 && runs[^1].Right == point.X)
                                runs[^1] = Rectangle.FromLTRB(runs[^1].Left, point.Y, point.X + 1, point.Y + 1);
                            else runs.Add(new Rectangle(point, new Size(1, 1)));
                        return runs;
                    }).ToArray();
            }
            var frameItems = new Rectangle[groups.Length];
            for(int i=0;i<items.Length;i++) { var item=items[i]; item.Offset(source.Location);frameItems[occupied[i]]=item; }
            var revised = RegionGeometryDiagnostics.WithConfirmedMenuItems(geometry, frameItems, owners, frameId);
            if (DiagnosticLog.Current?.Enabled == true)
                DiagnosticLog.Write("region.menu_columns_reconciled", new { capture_id = frameId, source,
                    original_items = geometry.Lines.Length, physical_rows = bands.Count, original_score = geometry.Menu.Value,
                    column_geometry_score = revised.Menu.Value, frameItems, pointer, owners, confirmed_fringe = fringe,
                    physical_gutter=physicalGutter, gutter_selector=gutterSelector,
                    blank_slots=Enumerable.Range(0,groups.Length).Except(occupied).ToArray(),
                    elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
            return (revised, items, selector with { Footprint = new[] { pointer },
                Reason = requireCaption ? "verified_captioned_menu_rows" : "verified_two_column_text_rows" }, fringe);
        }

        // 2026-11-23 Steve Peng：單欄游標已成立仍可能把頂框殘缺標題列為首項。
        // 用同幀四角、頂框留白及框內行驗證其角色，保留所有真正選項的原始座標。
        private RegionGeometryDiagnostics.Region? ReviewSingleColumnCaption(
            Bitmap frame, Rectangle bounds, TranslationRegion region, RegionGeometryDiagnostics.Region geometry,
            Rectangle[] items, long captureId)
        {
            var lines = geometry.Lines;
            if (lines.Length < 4 || lines.Length != items.Length || lines.Any(line => line.ColumnId != lines[0].ColumnId))
                return null;
            var source = bounds;
            source.Offset(-observedViewport.X, -observedViewport.Y);
            var options = lines[1..];
            int height = options.Select(line => line.AnchorBounds.Height).Order().ElementAt(options.Length / 2);
            var title = lines[0].Bounds;
            // 分組原框可能包括游標，四角檢查用本幀已分離指標的項目位置。
            var verifiedOptions = options.Select((line, i) =>
            {
                var item = items[i + 1];
                item.Offset(source.Location);
                return line with { Bounds = item };
            }).ToArray();
            if (height < 8 || verifiedOptions.Any(line => title.Bottom >= line.Bounds.Top ||
                Math.Abs(line.Bounds.Left - verifiedOptions[0].Bounds.Left) > height / 2)) return null;
            // 左側保有指標通道，另一側可能有未佔用的面板寬度。此處只提供四角搜尋起點。
            var hint = Rectangle.Intersect(new Rectangle(Point.Empty, frame.Size), Rectangle.FromLTRB(
                source.Left - 2 * height / 3, title.Top + title.Height / 4,
                source.Right + 3 * height / 2, source.Bottom + height / 4));
            var titleProbe = Rectangle.Inflate(title, 0, Math.Max(0, (height - title.Height) / 2));
            if (!MenuCaptionAtTopBorder(frame, hint, titleProbe, Array.Empty<RegionGeometryDiagnostics.Line>(),
                verifiedOptions, height, region.BackgroundTolerance)) return null;
            var selectedGeometry = geometry with { Lines = options, Candidates = geometry.Candidates.Select(candidate =>
                candidate.LineId == lines[0].LineId
                    ? candidate with { LineId = null, Disposition = "Excluded", Reason = "confirmed_panel_caption" }
                    : candidate).ToArray() };
            selectedGeometry = RegionGeometryDiagnostics.WithVerifiedSelectorRows(selectedGeometry, items[1..], captureId);
            DiagnosticLog.Write("region.menu_caption_confirmed", new { capture_id = captureId,
                bounds, caption = title, option_lines = options.Length });
            return selectedGeometry;
        }

        // 2026-11-17 Steve Peng：V3 首行只有在角色名稱位置與同幀完整框角、水平框線相符時可排除。
        // 在原圖對齊四角，且獨立的兩欄項目都要位於框內。使用既有框線「長水平連線」證據。
        private static bool MenuCaptionAtTopBorder(Bitmap frame, Rectangle source, Rectangle caption,
            IEnumerable<RegionGeometryDiagnostics.Line> above, IReadOnlyList<RegionGeometryDiagnostics.Line> options,
            int letterHeight, int tolerance)
        {
            var search = Rectangle.Intersect(new Rectangle(Point.Empty, frame.Size),
                Rectangle.Inflate(source, letterHeight, letterHeight / 2));
            if (!search.Contains(source)) return false;
            using var sample = frame.Clone(search, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var local = source;
            local.Offset(-search.X, -search.Y);
            var image = new Rectangle(Point.Empty, sample.Size);
            var hint = new TranslationRegion { TextBounds = ProfileGeometry.ToRelative(local, image) };
            if (!RegionBorderDetector.TryGetCornerBounds(sample, hint, out var border)) return false;
            var title = caption;
            title.Offset(-search.X, -search.Y);
            if (title.Top > border.Top || title.Bottom <= border.Top || title.Left <= border.Left ||
                title.Right >= border.Right ||
                above.Any(line => line.AnchorBounds.Top + line.AnchorBounds.Height / 2 >= search.Y + border.Top)) return false;
            foreach (var option in options)
            {
                var box = option.Bounds;
                box.Offset(-search.X, -search.Y);
                if (!border.Contains(box)) return false;
            }
            var rail = title.Left - border.Left > border.Right - title.Right
                ? Rectangle.FromLTRB(border.Left, title.Top, title.Left, title.Bottom)
                : Rectangle.FromLTRB(title.Right, title.Top, border.Right, title.Bottom);
            var map = new TextPanelMap(sample, tolerance);
            bool HasRail(Rectangle box) => map.HasExcludedRule(box, (_, _) => false,
                allowRuleFringe: (line, _) => line.Height != 1);
            // 連續頂框壓到 V3 框時，不能把框內第一項當作鑲在框上的標題。
            return HasRail(rail) && !HasRail(title);
        }

        private static bool MenuCellBackground(MonitoredRowEvidence.Source evidence, Rectangle cell, int tolerance)
        {
            var client=new Rectangle(Point.Empty,evidence.Domain.Size);
            if(cell.IsEmpty||!client.Contains(cell))return false;
            for(int y=cell.Top;y<cell.Bottom;y++)
                for(int x=cell.Left;x<cell.Right;x++)
                {
                    int at=y*client.Width+x;
                    if(evidence.Excluded[at]||Math.Abs((int)evidence.Ink[at])>tolerance)return false;
                }
            return true;
        }

        // 欄內項目已由幾何分組。跨欄只與固定行中心比對，來源仍保留原始項目框。
        internal sealed record MenuSlots(List<float> RowEdges,List<float> ColumnEdges,RectangleF[] Items);

        internal static MenuSlots BuildMenuSlots(IReadOnlyList<(int ColumnId,Rectangle Bounds)> items,Rectangle client)
        {
            if(items.Count<2 || items.Any(item=>item.Bounds.IsEmpty || !client.Contains(item.Bounds)))return null;
            var columns=items.GroupBy(item=>item.ColumnId).OrderBy(column=>column.Min(item=>item.Bounds.Left)).ToArray();
            var sides=columns.Select(column=>column.Select(item=>item.Bounds).Aggregate(Rectangle.Union)).ToArray();
            if(sides.Zip(sides.Skip(1),(a,b)=>a.Right>=b.Left).Any(overlap=>overlap))return null;

            static double Center(Rectangle item)=>item.Top+item.Height*.5;
            var rowHeight=items.Select(item=>item.Bounds.Height).Order().ElementAt(items.Count/2);
            var rowAnchors=new List<Rectangle>();
            var rows=new List<Rectangle[]>();
            var ordered=columns.SelectMany((column,index)=>column.Select(item=>(Column:index,Box:item.Bounds)))
                .OrderBy(item=>Center(item.Box)).ThenBy(item=>item.Column);
            foreach(var item in ordered)
            {
                if(rowAnchors.Count==0 || Center(item.Box)-Center(rowAnchors[^1])>rowHeight*.4)
                {
                    rowAnchors.Add(item.Box);
                    rows.Add(new Rectangle[columns.Length]);
                }
                else if(!rows[^1][item.Column].IsEmpty)return null;
                rows[^1][item.Column]=item.Box;
            }
            if(rows.Count<2)return null;
            var rowExtents=rows.Select(row=>row.Where(item=>!item.IsEmpty).Aggregate(Rectangle.Union));
            var rowEdges=Edges(rowExtents.Select(b=>(b.Top,b.Bottom)),client.Height);
            if(rowEdges.Zip(rowEdges.Skip(1),(first,next)=>first>=next).Any(reversed=>reversed))return null;
            return new MenuSlots(rowEdges,Edges(sides.Select(b=>(b.Left,b.Right)),client.Width),
                rows.SelectMany(row=>row.Select(item=>item.IsEmpty?RectangleF.Empty:ProfileGeometry.ToRelative(item,client))).ToArray());

            static List<float> Edges(IEnumerable<(int Start,int End)> boxes,int extent)
            {
                var spans=boxes.ToArray();var edges=new List<float>{0};
                for(int i=1;i<spans.Length;i++)edges.Add((spans[i-1].End+spans[i].Start)/(2f*extent));
                edges.Add(1);return edges;
            }
        }

        // image 所有權轉入此函式；變更或清空時即釋放舊圖並撤下舊譯文。
        // 2026-10-07 Steve Peng：觀察跨度以獨立擷取計算；幾何及狀態更新不再重設內容版本或撤譯。
        // image 的所有權由此方法接手；請求仍使用既有 clone，已接受內容只在證據不相容時清除。
        public void Observe(string regionId, Bitmap image, Rectangle bounds, DateTimeOffset now, long? captureId = null)
            => ObserveSource(regionId, image, bounds, now, captureId, null);

        // 2026-11-29 Steve Peng：對話偵測框只可能看見續頁三角形的上緣。本幀須在
        // 末列下方找到完整輪廓及周圍留白，才回傳圖元保護範圍。原圖及正文框保持原座標。
        private static Rectangle CurrentDialoguePageTriangle(Bitmap frame, Rectangle textBounds,
            RegionGeometryDiagnostics.Region geometry, int backgroundTolerance)
        {
            if (geometry is not { AcceptedSourcesCovered: true, Lines.Length: >= 2 } ||
                geometry.Lines.Any(line => line.ColumnId != geometry.Lines[0].ColumnId))
                return Rectangle.Empty;

            // 2026-12-01 Steve Peng：對話內的橫向選擇沿用當幀完整輪廓與字帶分析。
            // 此處提供本幀圖元保護；內容比較使用相同分析，兩者不沿用歷史固定遮罩。
            var choiceSource = MonitoredRowEvidence.Read(frame, textBounds, textBounds.Location,
                geometry.Lines.Select(line => line.AnchorBounds).ToArray(), null, backgroundTolerance);
            var choice = MonitoredRowEvidence.WithDialogueSelector(choiceSource);
            if (choice != null && !choice.SelectorBounds.IsEmpty) return choice.SelectorBounds;

            var last = geometry.Lines.MaxBy(line => line.AnchorBounds.Top).AnchorBounds;
            if (!textBounds.Contains(last) || last.Height < 8) return Rectangle.Empty;
            int gap = Math.Max(2, last.Height / 10);
            var scope = Rectangle.FromLTRB(last.Left, last.Bottom - gap, last.Right, last.Bottom + last.Height / 2);
            var raw = MonitoredRowEvidence.Read(frame, scope, scope.Location, null, null, backgroundTolerance);
            if (raw == null) return Rectangle.Empty;
            var feature = new RegionChangeDetector.Feature { Width = scope.Width, Height = scope.Height,
                Pixels = raw.Ink.Select(ink => (byte)(ink != 0 ? 1 : 0)).ToArray() };
            Rectangle found = Rectangle.Empty;
            foreach (var points in RegionChangeDetector.Components(feature, diagonal: true))
            {
                var box = RegionCursorAnalysis.ComponentBounds(points);
                if (box.Left < scope.Width / 2 || box.Right >= scope.Width ||
                    box.Top < gap || box.Bottom >= scope.Height || box.Width < 2 * gap ||
                    box.Width > last.Height * .65 || box.Height > last.Height * .4 ||
                    box.Width < box.Height || points.Count(p => p.Y == box.Top) < box.Width * .8)
                    continue;

                var rotated = points.Select(p => new Point(p.Y - box.Top, p.X - box.Left)).ToList();
                if (!RegionCursorAnalysis.IsPointer(rotated, new Rectangle(0, 0, box.Height, box.Width))) continue;
                var clear = Rectangle.Inflate(box, Math.Max(1, gap / 2), Math.Max(1, gap / 2));
                if (!new Rectangle(Point.Empty, scope.Size).Contains(clear) ||
                    clear.Width * clear.Height <= points.Count) continue;
                int inkCount = 0;
                for (int y = clear.Top; y < clear.Bottom; y++)
                    for (int x = clear.Left; x < clear.Right; x++)
                        if (raw.Ink[y * scope.Width + x] != 0) inkCount++;
                if (inkCount != points.Count) continue;
                if (!found.IsEmpty) return Rectangle.Empty;
                found = box;
                found.Offset(scope.Location);
            }
            if (!found.IsEmpty) return found;
            return InlineDialoguePageTriangle(frame,textBounds,geometry,backgroundTolerance);
        }

        // 2026-11-29 Steve Peng：末列旁的完整續頁三角會閃動。只以同幀末列、留白與封實輪廓證明圖元。
        private static Rectangle InlineDialoguePageTriangle(Bitmap frame, Rectangle textBounds,
            RegionGeometryDiagnostics.Region geometry, int backgroundTolerance, Rectangle verifiedSingleBody = default)
        {
            if (verifiedSingleBody.IsEmpty && (geometry is not { AcceptedSourcesCovered: true, Lines.Length: >= 2 } ||
                geometry.Lines.Any(line=>line.ColumnId!=geometry.Lines[0].ColumnId))) return Rectangle.Empty;
            // 小圖元可能另列成框。已確認或當幀的正文長列只提供搜尋位置。
            var last = verifiedSingleBody.IsEmpty ? geometry.Lines.Select(line=>line.AnchorBounds)
                .Where(line=>line.Width>=3*line.Height).DefaultIfEmpty().MaxBy(line=>line.Top) : verifiedSingleBody;
            if (last.Height<8 || !textBounds.Contains(last)) return Rectangle.Empty;
            int gap = Math.Max(2,last.Height/8);
            var scope = Rectangle.Intersect(textBounds,Rectangle.FromLTRB(last.Right-2*last.Height,last.Top,
                last.Right+last.Height,last.Bottom));
            var raw = MonitoredRowEvidence.Read(frame,scope,scope.Location,null,null,backgroundTolerance);
            if (raw == null) return Rectangle.Empty;
            var feature = new RegionChangeDetector.Feature { Width=scope.Width, Height=scope.Height,
                Pixels=raw.Ink.Select(ink=>(byte)(ink != 0 ? 1 : 0)).ToArray() };
            Rectangle found = Rectangle.Empty;
            foreach (var points in RegionChangeDetector.Components(feature,diagonal:true))
            {
                var box = RegionCursorAnalysis.ComponentBounds(points);
                if (box.Width < 2*gap || box.Height < 2*gap || box.Width > last.Height*.8 ||
                    box.Height > last.Height*.8 || box.Left+scope.Left < last.Right-last.Height ||
                    box.Right+scope.Left < last.Right-last.Height/4 || box.Width < box.Height*.7 || box.Width > box.Height*1.4)
                    continue;
                var ring = Rectangle.Inflate(box,gap,gap);
                if (!new Rectangle(Point.Empty,scope.Size).Contains(ring) ||
                    points.Count(point=>point.Y==box.Top) != box.Width)
                    continue;
                int isolatedInk = 0;
                bool precedingInk = false;
                for (int y=ring.Top;y<ring.Bottom;y++)
                    for (int x=0;x<scope.Width;x++)
                        if (raw.Ink[y*scope.Width+x]!=0)
                        {
                            if (x<ring.Left) precedingInk=true;
                            else isolatedInk++;
                        }
                if (isolatedInk!=points.Count || !precedingInk) continue;
                bool solid = true;
                int previousLeft=box.Left,previousRight=box.Right-1;
                for (int y=box.Top;y<box.Bottom&&solid;y++)
                {
                    int left=box.Right,right=box.Left-1,count=0;
                    for (int x=box.Left;x<box.Right;x++)
                        if (raw.Ink[y*scope.Width+x]!=0){left=Math.Min(left,x);right=x;count++;}
                    solid=count>0 && count==right-left+1 && left>=previousLeft && right<=previousRight &&
                        Math.Abs(left+right-box.Left-box.Right+1)<=gap &&
                        (y!=box.Bottom-1 || count<=box.Width/3);
                    previousLeft=left;
                    previousRight=right;
                }
                if (!solid) continue;
                if (!found.IsEmpty) return Rectangle.Empty;
                found=box;
                found.Offset(scope.Location);
            }
            return found;
        }

        private void ObserveSource(string regionId, Bitmap image, Rectangle bounds, DateTimeOffset now, long? captureId, string absentReason,
            IReadOnlyList<Rectangle> detectedTextBounds = null, bool provisionalEarly = false, Bitmap currentFrame = null,
            Rectangle? verifiedMenuCrop = null, RegionCursorAnalysis.Observation trackedMenuSelector = null,
            RowCaptureCheck trackedMenuRows = null)
        {
            long observationId = captureId ?? ++captureSequence;
            captureSequence = Math.Max(captureSequence, observationId);
            var observeTimer = Stopwatch.StartNew();
            State state = states.Single(s => s.Region.Id == regionId);
            if (observationId < state.LastObservedCaptureId || observationId < state.LastCaptureId)
            {
                image?.Dispose();
                return;
            }
            if (!provisionalEarly) state.LastObservedCaptureId = Math.Max(state.LastObservedCaptureId, observationId);
            // 2026-11-17 Steve Peng：已離場的自動候選每幀重複記錄四個無輸入節點，讓有效日誌提前輪替。
            // 保留首筆離場、狀態更新與原有決策紀錄，只省略同一已離場區的四個明細。
            bool logSourceAnalysis = DiagnosticLog.Current?.Enabled == true &&
                !(image == null && state.Image == null && state.Feature == null && state.Lines == null &&
                    state.Region.AutomaticallyDetected && absentReason == "secondary_auto_dialogue" && state.ObserveReason == absentReason);
            string analysisOutcome="completed";
            try
            {
                var captureBounds = bounds;
                var frameBounds = bounds;
                var textCrop = new Rectangle(Point.Empty, bounds.Size);
                string reason = absentReason;
                IReadOnlyList<(Rectangle Bounds, GraphicSample Sample)> backgrounds = null;
                bounds = RegionBorderDetector.TextRectangle(state.Region, bounds);
                var analysisRegion = state.Region;
                RegionChangeDetector.Feature feature = null;
                double frameLocateMs = 0, featureAnalysisMs = 0;
                var actualFrame = new Rectangle(Point.Empty, captureBounds.Size);
                if (verifiedMenuCrop.HasValue) textCrop = verifiedMenuCrop.Value;
                if (image != null && (verifiedMenuCrop.HasValue || RegionBorderDetector.TryLocate(image, state.Region, out actualFrame, out textCrop, out reason)))
                {
                    frameLocateMs = observeTimer.Elapsed.TotalMilliseconds;
                    frameBounds = new Rectangle(captureBounds.X + actualFrame.X, captureBounds.Y + actualFrame.Y, actualFrame.Width, actualFrame.Height);
                    bounds = new Rectangle(captureBounds.X + textCrop.X, captureBounds.Y + textCrop.Y, textCrop.Width, textCrop.Height);
                    state.Region.GraphicPolicy = graphicPolicy;
                    state.Region.MatchedGraphics = matchedGraphics.Select(b => Rectangle.Intersect(b, bounds))
                        .Where(b => b.Width > 0 && b.Height > 0).Select(b => ProfileGeometry.ToRelative(b, bounds)).ToArray();
                    if (!provisionalEarly && currentFrame?.Size == observedViewport.Size &&
                        state.Region is { AutomaticallyDetected: true, Kind: RegionKind.Dialogue } &&
                        state.GeometryCaptureId == observationId)
                    {
                        var local = bounds;
                        local.Offset(-observedViewport.X, -observedViewport.Y);
                        var marker = CurrentDialoguePageTriangle(currentFrame, local, state.CurrentGeometry,
                            state.Region.BackgroundTolerance);
                        var footprint = Rectangle.Intersect(marker, local);
                        if (footprint.Width > 0 && footprint.Height > 0)
                        {
                            state.Region.MatchedGraphics = state.Region.MatchedGraphics
                                .Append(ProfileGeometry.ToRelative(footprint, local)).Distinct().ToArray();
                            DiagnosticLog.Write("region.dialogue_page_triangle", new { region_id = regionId,
                                capture_id = observationId, marker, footprint }, state.Operation);
                        }
                    }
                    // 此 list 僅代表本次原圖的完整匹配；保留未裁切起點，避免跨裁切邊界時畫錯背景。
                    backgrounds = matchedBackgrounds.Where(m => m.Bounds.IntersectsWith(bounds)).Select(m =>
                        (new Rectangle(m.Bounds.X - bounds.X, m.Bounds.Y - bounds.Y, m.Bounds.Width, m.Bounds.Height), m.Sample)).ToArray();
                    using var text = image.Clone(textCrop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    RefreshCapturedPanelColor(state.Region, text);
                    // 2026-10-14 Steve Peng：手動框原只用 NN 確認有字，邊框仍混入來源起點。
                    // 本輪正向文字框限制分析副本；只借用矩形值，不寫回設定、不保存 Bitmap。
                    if (!state.Region.AutomaticallyDetected && detectedTextBounds?.Count > 0)
                    {
                        analysisRegion = CloneRegion(state.Region);
                        analysisRegion.CursorFeatures = state.Region.CursorFeatures;
                        analysisRegion.DetectorTextAreas = new() { new(0,0,1,1) };
                        // 正文框外的 1～2px 濁點仍是完整字形；沿用擦除邊距，且限制在登錄內框。
                        analysisRegion.DetectorSafeAreas = detectedTextBounds.Select(b=>Rectangle.Intersect(Rectangle.Inflate(b,2,2),textCrop))
                            .Where(b=>b.Width>0&&b.Height>0).Select(b=>ProfileGeometry.ToRelative(b,textCrop)).ToList();
                        // 同欄／段落的 NN 框只提供定位，漏框的字尾及分離濁點仍須由完整原圖保留。
                        // 保留原子框供字高與圖形判斷，另加入同欄正文包絡；不跨欄、不擴大到整個面板。
                        var textClient=new Rectangle(Point.Empty,text.Size);
                        var atoms=analysisRegion.DetectorSafeAreas.Select(a=>ProfileGeometry.ToScreen(a,textClient)).ToArray();
                        var columns=state.Region.Kind==RegionKind.Menu?state.Region.ColumnEdges:new List<float>{0,1};
                        for(int column=0;column<columns.Count-1;column++)
                        {
                            var domain=ProfileGeometry.ToScreen(new RectangleF(columns[column],0,columns[column+1]-columns[column],1),textClient);
                            var members=atoms.Where(b=>domain.Contains(new Point(b.Left+b.Width/2,b.Top+b.Height/2))).ToArray();
                            if(members.Length==0)continue;
                            var envelope=members.Aggregate(Rectangle.Union);
                            if(state.Region.Kind==RegionKind.Dialogue)
                                envelope=Rectangle.Inflate(envelope,0,members.Select(b=>b.Height).Order().ElementAt(members.Length/2)/2);
                            envelope=Rectangle.Intersect(envelope,domain);
                            if(envelope.Width>0&&envelope.Height>0)
                                analysisRegion.DetectorSafeAreas.Add(ProfileGeometry.ToRelative(envelope,textClient));
                        }
                    }
                    feature = RegionChangeDetector.Analyze(text, analysisRegion, monitored:true);
                    featureAnalysisMs = observeTimer.Elapsed.TotalMilliseconds - frameLocateMs;
                    if (DiagnosticLog.Current?.Enabled == true)
                        DiagnosticLog.Write("analysis.node",new {action="source.prepare_and_analyze",capture_id=observationId,region_id=state.Region.Id,
                            revision=state.Revision,elapsed_ms=featureAnalysisMs,parent_action="source.observe",start_offset_ms=frameLocateMs,
                            end_offset_ms=frameLocateMs+featureAnalysisMs,outcome=feature?.HasText==true?"text":"no_text",
                            parameters=new {input_width=text.Width,input_height=text.Height,monitored=true,kind=analysisRegion.Kind.ToString(),
                                analysisRegion.BackgroundTolerance,analysisRegion.SmallChangeFraction}},state.Operation);
                }
                if (logSourceAnalysis)
                    DiagnosticLog.Write("analysis.node",new {action="source.locate",capture_id=observationId,region_id=state.Region.Id,
                        revision=state.Revision,elapsed_ms=frameLocateMs>0?frameLocateMs:image==null?0:observeTimer.Elapsed.TotalMilliseconds,
                        parent_action="source.observe",start_offset_ms=0,
                        outcome=image==null?"not_run":frameLocateMs>0?"located":"not_located",
                        parameters=new {capture_bounds=captureBounds,text_crop=textCrop,reason,kind=state.Region.Kind.ToString()}},state.Operation);
                double beforeMaskMs = observeTimer.Elapsed.TotalMilliseconds;
                var rawFeature = feature;
                var previousFeature = state.Feature;
                var previousDecision = state.Decision;
                var previousRows = state.Region.RowEdges;
                var previousColumns = state.Region.ColumnEdges;
                // 2026-10-09 Steve Peng：同一原圖座標內的裁切邊界抖動曾跳過游標學習。
                // 只在兩份完整原圖涵蓋同一裁切時對齊分析；模板座標同步轉換，不把未知變動當游標。
                bool alignedDomain=state.Image!=null&&captureBounds==state.CaptureBounds&&state.TextCrop!=textCrop&&
                    state.Region.Kind==RegionKind.Menu&&new Rectangle(Point.Empty,state.Image.Size).Contains(textCrop);
                if(alignedDomain&&rawFeature?.HasText==true)
                {
                    // 舊閃動差集屬於舊尺寸；不得交給新裁切索引，也不將未知差集當游標證據。
                    state.PersistentChanges=null;state.BlinkFeature=null;
                    state.Region.CursorFeatures=CursorFeaturesInCrop(state.Region.CursorFeatures,state.TextCrop,textCrop);
                }
                using var monitoredText = rawFeature == null ? null : image.Clone(textCrop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                int visibleMenuRows = 0;
                bool inspectManualMenu = !provisionalEarly && monitoredText != null && !state.Region.AutomaticallyDetected &&
                    !ShopPanelLayout.IsAdaptive(state.Region) &&
                    state.Region.Kind == RegionKind.Menu && state.Region.ColumnEdges.Count == 2 &&
                    !state.Region.ManualSourceBounds.HasValue && state.Region.ManualSourceFragments?.Count is not > 0;
                if (inspectManualMenu && (state.ObservationRows == null || state.ManualMenuConflictRows > 0 ||
                    !SameSourcePixels(state.Image,image)))
                {
                    var rows = MonitoredRowEvidence.Read(monitoredText,new Rectangle(Point.Empty,monitoredText.Size),
                        Point.Empty,null,null,state.Region.BackgroundTolerance);
                    visibleMenuRows=MonitoredRowEvidence.ConfirmMenuItemBands(rows,observationId);
                }
                RectangleF[] selectorAreas=Array.Empty<RectangleF>();
                RectangleF[] menuWireFringe=Array.Empty<RectangleF>();
                var verifiedPointers=new List<RectangleF>();
                if(!provisionalEarly && rawFeature?.HasText==true)
                {
                    var roleInput=rawFeature;
                    // 2026-11-23 Steve Peng：寬正文的受限比較遮罩和原圖尺寸不同，舊入口會略過分類。
                    // 只給需要判型的自動區原尺寸像素。逐幀內容與穩定比較繼續沿用原受限遮罩。
                    if((roleInput.Width!=textCrop.Width||roleInput.Height!=textCrop.Height) &&
                        state.Region is { AutomaticallyDetected:true, Kind:RegionKind.Unclassified } &&
                        state.GeometryCaptureId==observationId && state.CurrentGeometry?.AcceptedSourcesCovered==true)
                        roleInput=RegionChangeDetector.Analyze(monitoredText,analysisRegion,monitored:true,preserveResolution:true);
                    if(roleInput.HasText && roleInput.Width==textCrop.Width && roleInput.Height==textCrop.Height)
                    {
                        var classified=ApplyCurrentSelector(state,analysisRegion,roleInput,monitoredText,bounds,observationId,currentFrame,
                            out selectorAreas,out menuWireFringe,trackedMenuSelector);
                        if (ReferenceEquals(roleInput,rawFeature) || !ReferenceEquals(classified,roleInput))
                            rawFeature=classified;
                    }
                }
                feature = TextRegionMap.SelectDetected(RegionChangeDetector.WithoutKnownCursors(rawFeature, state.Region), analysisRegion, rawFeature, monitoredImage: monitoredText,
                    monitoredFrame:image==null?null:(image,textCrop),singleDialogue:!state.Region.AutomaticallyDetected&&profile.ClientAspectRatio>0,
                    diagnosticCaptureId:observationId,diagnosticOperation:state.Operation,confirmedPointer:verifiedPointers.Add);
                if (state.Region.AutomaticallyDetected && rawFeature?.HasText == true && feature?.HasText == false)
                    reason = "文字太少或排列特殊；需要時請手動框選";
                double textMaskMs = observeTimer.Elapsed.TotalMilliseconds - beforeMaskMs;
                if (logSourceAnalysis)
                    DiagnosticLog.Write("analysis.node",new {action="source.select_detected",capture_id=observationId,region_id=state.Region.Id,
                        revision=state.Revision,elapsed_ms=textMaskMs,parent_action="source.observe",start_offset_ms=beforeMaskMs,
                        end_offset_ms=beforeMaskMs+textMaskMs,outcome=feature?.HasText==true?"text":"no_text",
                        parameters=new {single_dialogue=!state.Region.AutomaticallyDetected&&profile.ClientAspectRatio>0,
                            raw_width=rawFeature?.Width,raw_height=rawFeature?.Height,cursor_count=state.Region.CursorFeatures.Count,
                            kind=state.Region.Kind.ToString(),text_areas=feature?.TextAreas,safe_areas=feature?.SafeAreas}},state.Operation);
                int cursorCount = state.Region.CursorFeatures.Count;
                // 2026-11-11 Steve Peng：監看的排除須來自這一幀已確認的游標或已登錄模板。
                // 不以兩次變動的形狀學習新的圖元，避免把閃爍數字當成游標。
                // 2026-10-19 Steve Peng：下方同次原圖會重算含 observationHash 的最終證據，移除先前必被覆寫的兩次hash。
                var cursorAreas = RegionChangeDetector.CursorAreas(rawFeature, state.Region);
                var cursorProof=cursorAreas.Concat(selectorAreas).Concat(verifiedPointers).Where(a=>!a.IsEmpty)
                    .Select(a=>ProfileGeometry.ToScreen(a,textCrop)).Distinct().ToArray();
                var dialogueGraphics = state.Region.AutomaticallyDetected && state.Region.Kind == RegionKind.Dialogue
                    ? verifiedPointers.Concat(state.Region.MatchedGraphics ?? Array.Empty<RectangleF>())
                        .Where(area => !area.IsEmpty).Select(area => ProfileGeometry.ToScreen(area, textCrop)).Distinct().ToArray()
                    : Array.Empty<Rectangle>();
                if(feature?.GraphicAreas!=null)cursorAreas=cursorAreas.Concat(feature.GraphicAreas).Distinct().ToList();
                if(state.Region.VerifiedPanelRole is (PanelFieldRole.HorizontalOptions or PanelFieldRole.VerticalOptions) && selectorAreas.Length>0)
                    cursorAreas=cursorAreas.Concat(selectorAreas).Distinct().ToList();
                cursorAreas = cursorAreas.Concat(state.Region.MatchedGraphics ?? Array.Empty<RectangleF>()).Distinct().ToList();
                // 2026-10-26 Steve Peng：當次RGB排除原只到送圖／貼回，原尺度觀察雜湊仍包含游標。
                // 同一份已確認孔隨raw快照保存；Pixels仍是原分析資料，未知筆畫與原比較guard保持。
                if(rawFeature!=null&&feature?.GraphicAreas?.Count>0)
                    rawFeature=new RegionChangeDetector.Feature {Width=rawFeature.Width,Height=rawFeature.Height,
                        Pixels=rawFeature.Pixels,Colors=rawFeature.Colors,Luminance=rawFeature.Luminance,
                        HasText=rawFeature.HasText,Hash=rawFeature.Hash,ExactContentHash=rawFeature.ExactContentHash,
                        TextAreas=rawFeature.TextAreas,SafeAreas=rawFeature.SafeAreas,ExcludedRules=rawFeature.ExcludedRules,
                        GraphicAreas=(rawFeature.GraphicAreas??Array.Empty<RectangleF>()).Concat(feature.GraphicAreas).Distinct().ToArray()};
                if(bounds!=state.Bounds||!cursorAreas.SequenceEqual(state.CursorAreas))
                    DiagnosticLog.Write("region.source_graphics",new {region_id=state.Region.Id,capture_id=observationId,
                        revision=state.Revision,geometry_version=state.GeometryVersion,bounds,
                        holes=cursorAreas,text_areas=feature?.TextAreas,safe_areas=feature?.SafeAreas},state.Operation);
                if (monitoredText != null) RefreshCapturedPanelColor(state.Region, monitoredText, feature);
                bool paintEdgeChanged = false;
                if (!provisionalEarly)
                {
                    var prior = state.AssociatedEdge.Edge;
                    var edge = feature?.HasText == true ? ReadAssociatedPaintEdge(state,currentFrame,bounds,cursorAreas) : null;
                    // 比較的是已確認清除區的幾何。來源正文字形仍走下方原有對齊與容差判定。
                    if (prior != null && edge != null && prior.Bounds == edge.Bounds &&
                        prior.Ink.SequenceEqual(edge.Ink) && prior.Foreground == edge.Foreground) edge = prior;
                    paintEdgeChanged = !ReferenceEquals(prior,edge);
                    state.AssociatedEdge = (edge,observationId);
                    if (paintEdgeChanged && DiagnosticLog.Current?.Enabled == true)
                        DiagnosticLog.Write("overlay.source_edge",new {region_id=state.Region.Id,capture_id=observationId,
                            crop=bounds,edge=edge?.Bounds,ink_pixels=edge?.Ink.Length},state.Operation);
                }
                string observationHash = null;
                var evidence = default((string Ink, string Mapping));
                var workPreviousFeature = state.Feature;
                var workPreviousTextCrop = state.TextCrop;
                long hashStartedTimestamp = 0, hashCompletedTimestamp = 0;
                long measureStartedTimestamp = 0, measureCompletedTimestamp = 0, sourceWorkCompletedTimestamp = 0;
                bool invalidationRecorded = false, earlyClear = false;
                long invalidationRevision = 0;
                string contract = null;
                bool duplicate = false, sameContent = false;
                bool noSourceUnchanged = false, noTextUnchanged = false;
                string comparisonReason = null;
                bool sourceRecheckUncertain=false;
                ContentEvidence currentEvidence = ContentEvidence.ContentChanged;
                ContentEvidence? localEvidence = null;
                bool newlyOccluded=false, comparableSource=false;

                ContentEvidence CompareLocalSource()
                {
                    if(localEvidence.HasValue)return localEvidence.Value;
                    var trimFrame = state.EvidencePendingSince is { } pending &&
                        (now-pending).TotalMilliseconds >= profile.StableMs ? currentFrame : null;
                    var result = CompareSourceRows(state,image,textCrop,bounds,feature,cursorProof,observationId,
                        selectorAreas.Length>0, trackedMenuRows, dialogueGraphics, trimFrame);
                    state.ChangedSourceFraction = result.Difference;
                    newlyOccluded = result.Occluded;
                    comparableSource = result.Rows.Length > 0 && result.Rows.All(row => row.Outside == 0);
                    comparisonReason = result.Reason;
                    localEvidence = result.Content switch
                    {
                        MonitoredRowEvidence.Content.Same => ContentEvidence.SameContent,
                        MonitoredRowEvidence.Content.Changed => ContentEvidence.ContentChanged,
                        _ => ContentEvidence.EvidenceUnavailable
                    };
                    return localEvidence.Value;
                }

                void RecordSourceWork()
                {
                    if (!invalidationRecorded) return;
                    DiagnosticLog.Write("translation.source_work", new { region_id=state.Region.Id,capture_id=observationId,revision=invalidationRevision,
                        hash_status=hashStartedTimestamp==0?"NOT_RUN":hashCompletedTimestamp>0?"COMPLETED":"STARTED",
                        hash_started_timestamp=hashStartedTimestamp,hash_completed_timestamp=hashCompletedTimestamp,
                        metrics_status=measureStartedTimestamp==0?"NOT_RUN":measureCompletedTimestamp>0?"MEASURED":"STARTED",
                        measure_started_timestamp=measureStartedTimestamp,measure_completed_timestamp=measureCompletedTimestamp,
                        source_work_completed_timestamp=sourceWorkCompletedTimestamp },state.Operation);
                }
                void RecordInvalidationDecision(DisplayIntent intent, long revision)
                {
                    invalidationRecorded = true; invalidationRevision = revision;
                    DiagnosticLog.Write("translation.invalidation_decided", new { region_id=state.Region.Id,capture_id=observationId,
                        intent=intent.ToString(),decision_timestamp=Stopwatch.GetTimestamp(),revision },state.Operation);
                    if (sourceWorkCompletedTimestamp > 0) RecordSourceWork();
                }
                void CompleteSourceWork()
                {
                    long completeStarted = Stopwatch.GetTimestamp();
                    IReadOnlyList<Rectangle> currentRawGraphics = null;
                    string completeOutcome="completed";
                    try
                    {
                        if (feature != null && image != null)
                        {
                            using var original = image.Clone(textCrop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            hashStartedTimestamp = Stopwatch.GetTimestamp();
                            // 2026-10-31 Steve Peng：原本 observation hash 與 evidence 各算同一次 raw 孔洞。
                            // 游標學習後只算本次 current source；只讀清單不跨幀，previous 仍走獨立舊路徑。
                            long holesStarted = Stopwatch.GetTimestamp();
                            if (rawFeature != null)
                            {
                                var holes = new List<Rectangle>();
                                TextRegionMap.Select(rawFeature,state.Region,holes.Add,holesOnly:true);
                                currentRawGraphics = holes.AsReadOnly();
                            }
                            if (DiagnosticLog.Current?.Enabled == true)
                                DiagnosticLog.Write("analysis.node",new {action="source.raw_graphics",capture_id=observationId,region_id=state.Region.Id,
                                    revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(holesStarted).TotalMilliseconds,
                                    outcome=rawFeature==null?"unavailable":"completed",parameters=new {raw_width=rawFeature?.Width,raw_height=rawFeature?.Height,
                                        holes_only=true,scope="current_source_work",hole_count=currentRawGraphics?.Count??0,
                                        cursor_count=state.Region.CursorFeatures.Count,kind=state.Region.Kind.ToString()}},state.Operation);
                            observationHash = TextRegionMap.WithExactContent(rawFeature, original, state.Region, rawFeature, false,
                                backgrounds: backgrounds,verifiedRawGraphics:currentRawGraphics)?.ExactContentHash;
                            if (feature.HasText) feature = TextRegionMap.WithExactContent(feature, original, state.Region, rawFeature, observationHash: observationHash, backgrounds: backgrounds);
                            if ((cursorCount != state.Region.CursorFeatures.Count || alignedDomain) && state.Image != null && state.RawFeature != null)
                            {
                                using var previous = state.Image.Clone(workPreviousTextCrop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                                var previousRegion=CloneRegion(state.Region);
                                if(alignedDomain)previousRegion.CursorFeatures=CursorFeaturesInCrop(state.Region.CursorFeatures,textCrop,workPreviousTextCrop);
                                state.ObservationHash = TextRegionMap.WithExactContent(state.RawFeature, previous, previousRegion, state.RawFeature, false, backgrounds: state.Backgrounds)?.ExactContentHash;
                                workPreviousFeature = TextRegionMap.WithExactContent(workPreviousFeature, previous, previousRegion, state.RawFeature, observationHash: state.ObservationHash, backgrounds: state.Backgrounds);
                                if (!earlyClear) state.Feature = workPreviousFeature;
                                // 2026-10-08 Steve Peng：新學到箭頭後，舊 RGB 證據仍含箭頭，第一次換列會被當成改字而撤譯重送。
                                // 以同一已驗證輪廓重算舊原圖證據；正文 RGB 與 row_ID 仍須完全相符，不放寬快取。
                                var previousEvidence = TextRegionMap.SourceEvidence(previous,previousRegion,previousFeature,state.RawFeature,state.Backgrounds);
                                state.InkEvidence=previousEvidence.Ink;state.MappingEvidence=previousEvidence.Mapping;
                            }
                            hashCompletedTimestamp = Stopwatch.GetTimestamp();
                            if (DiagnosticLog.Current?.Enabled == true)
                                DiagnosticLog.Write("analysis.node",new {action="source.exact_content",capture_id=observationId,region_id=state.Region.Id,
                                    revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(hashStartedTimestamp,hashCompletedTimestamp).TotalMilliseconds,
                                    outcome="completed",parameters=new {input_width=original.Width,input_height=original.Height,
                                        shared_current_holes=currentRawGraphics!=null,previous_recomputed=cursorCount!=state.Region.CursorFeatures.Count||alignedDomain,
                                        masked_content=feature.HasText}},state.Operation);
                        }
                        if(feature?.HasText==true&&image!=null)
                        {
                            using var source=image.Clone(textCrop,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            IReadOnlyList<RectangleF> uploadAreas=null;
                            if(state.Region.AutomaticallyDetected&&state.Region.Kind!=RegionKind.Menu&&feature.TextAreas?.Count==1)
                            {
                                uploadAreas=TextRegionMap.SourceTextAreas(source,state.Region,feature.SafeAreas??feature.TextAreas,
                                    protectedAreas:cursorAreas,sourceFeature:feature,monitored:true);
                                if(uploadAreas.Count==1&&!uploadAreas[0].IsEmpty&&state.Region.UnconfirmedSourceAreas?.Count>0)
                                    uploadAreas=new[]{state.Region.UnconfirmedSourceAreas.Prepend(uploadAreas[0]).Aggregate(RectangleF.Union)};
                            }
                            long evidenceStarted=Stopwatch.GetTimestamp();
                            evidence=TextRegionMap.SourceEvidence(source,state.Region,feature,rawFeature,backgrounds,uploadAreas,
                                verifiedRawGraphics:currentRawGraphics);
                            if (DiagnosticLog.Current?.Enabled == true)
                                DiagnosticLog.Write("analysis.node",new {action="source.evidence",capture_id=observationId,region_id=state.Region.Id,
                                    revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(evidenceStarted).TotalMilliseconds,outcome="completed",
                                    parameters=new {input_width=source.Width,input_height=source.Height,shared_current_holes=currentRawGraphics!=null,
                                        hole_count=currentRawGraphics?.Count??0,upload_areas=uploadAreas,has_ink=evidence.Ink!=null,has_mapping=evidence.Mapping!=null}},state.Operation);
                            if(state.SourceMetrics==null||evidence.Ink!=state.InkEvidence||evidence.Mapping!=state.MappingEvidence||
                                !TextRegionMap.SameAreas(feature.TextAreas,workPreviousFeature?.TextAreas)||!TextRegionMap.SameAreas(feature.SafeAreas,workPreviousFeature?.SafeAreas)||
                                source.Size!=new Size(state.SourceMetrics.SourceWidth,state.SourceMetrics.SourceHeight))
                            {
                                var metricsTimer=Stopwatch.StartNew();
                                measureStartedTimestamp = Stopwatch.GetTimestamp();
                                state.SourceMetrics=TextRegionMap.MeasureSourceText(source,state.Region,feature,observationId,
                                    monitoredAnalysis:true,diagnosticOperation:state.Operation);
                                measureCompletedTimestamp = Stopwatch.GetTimestamp();
                                DiagnosticLog.Write("text.metrics",new {region_id=state.Region.Id,capture_id=observationId,
                                    source_width=source.Width,source_height=source.Height,visible_glyph_heights=state.SourceMetrics.VisibleGlyphHeights,
                                    line_pitches=state.SourceMetrics.LinePitches,confidence=state.SourceMetrics.Confidence,measure_ms=metricsTimer.Elapsed.TotalMilliseconds,
                                    hash_started_timestamp=hashStartedTimestamp,measure_started_timestamp=measureStartedTimestamp,
                                    measure_completed_timestamp=measureCompletedTimestamp},state.Operation);
                            }
                        }
                    }
                    catch (Exception ex) { completeOutcome=ex.GetType().Name; throw; }
                    finally
                    {
                        sourceWorkCompletedTimestamp = Stopwatch.GetTimestamp(); RecordSourceWork();
                        if (logSourceAnalysis || completeOutcome != "completed")
                            DiagnosticLog.Write("analysis.node",new {action="source.complete_work",capture_id=observationId,region_id=state.Region.Id,
                                revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(completeStarted).TotalMilliseconds,
                                outcome=completeOutcome,parameters=new {has_text=feature?.HasText==true,has_image=image!=null,
                                    shared_current_holes=currentRawGraphics!=null,scope="single_invocation"}},state.Operation);
                    }
                }
                void DecideObservation()
                {
                    sourceRecheckUncertain=false;
                    currentEvidence = ContentEvidence.ContentChanged;
                    // 分列浮點座標屬幾何；真正讀序由完整字形對 row_ID 的 mapping 證據檢查。
                    string layout = state.Region.Kind + ":" + state.Region.RowEdges.Count + ":" +
                        TextRegionMap.ReplyCount(state.Region, feature?.TextAreas) + ":";
                    contract = layout + TranslationCache.SourcePolicyFor(state.Region);
                    // 只合併四邊近乎重合、種類與列槽相同、且完整外框皆成立的登錄，保留清單前面的區域。
                    duplicate = feature?.HasText == true && state.Region.BorderTemplate.Length > 0 &&
                        states.TakeWhile(s => s != state).Any(s => s.Image != null && s.Region.BorderTemplate.Length > 0 &&
                            s.Region.Kind == state.Region.Kind && s.Region.RowEdges.SequenceEqual(state.Region.RowEdges) &&
                            TranslationCache.SameColumns(s.Region.ColumnEdges, state.Region.ColumnEdges) && SameFrame(frameBounds, s.FrameBounds));
                    var decisionFeature = duplicate ? null : feature;
                    noSourceUnchanged = decisionFeature == null && state.Feature == null && bounds == state.Bounds;
                    noTextUnchanged = decisionFeature?.HasText == false && state.Feature?.HasText == false && state.Lines == null &&
                        bounds == state.Bounds && captureBounds == state.CaptureBounds && state.Contract == contract;
                    if (!duplicate && state.ObservationRows != null && (absentReason == "manual_frame_not_found" ||
                        absentReason == "frame_missing"))
                    {
                        currentEvidence = ContentEvidence.EvidenceUnavailable;
                        sourceRecheckUncertain = true;
                        comparisonReason = "current_source_mapping_unavailable";
                        return;
                    }
                    if (duplicate || image == null || state.ObservationImage == null) return;
                    if (decisionFeature?.HasText != true)
                    {
                        var proof = CompareSourceRows(state, image, textCrop, bounds, decisionFeature, cursorProof, observationId,
                            dialogueGraphics: dialogueGraphics);
                        if (!proof.Gone)
                        {
                            newlyOccluded=proof.Occluded;
                            currentEvidence=ContentEvidence.EvidenceUnavailable;
                            sourceRecheckUncertain=true;
                        }
                        return;
                    }

                    currentEvidence = CompareLocalSource();
                    bool sameRows = currentEvidence == ContentEvidence.SameContent;
                    // Confirmed dialogue can survive a temporary lack of classification evidence. A
                    // different confirmed type or slot topology still needs its own request contract.
                    if (sameRows && state.Region.Kind == RegionKind.Unclassified && HasTrackedDialogueBody(state, previousDecision))
                    {
                        state.Decision = previousDecision with { Source = "LastConfirmed", Reason = "same_dialogue_body",
                            CaptureId = observationId, Rules = null };
                        state.Region.Kind = analysisRegion.Kind = RegionKind.Dialogue;
                        state.Region.AutomaticCachePolicy = AutomaticPolicyFor(state);
                        contract = state.Contract;
                    }
                    if (sameRows && state.Region.Kind == RegionKind.Unclassified && previousDecision?.Kind == RegionKind.Menu &&
                        state.Contract?.StartsWith("Menu:",StringComparison.Ordinal) == true)
                    {
                        state.Decision=previousDecision with {Source="LastConfirmed",Reason="same_menu_rows",CaptureId=observationId,Rules=null};
                        state.Region.Kind=analysisRegion.Kind=RegionKind.Menu;
                        state.Region.RowEdges=analysisRegion.RowEdges=previousRows;
                        state.Region.ColumnEdges=analysisRegion.ColumnEdges=previousColumns;
                        state.Region.AutomaticCachePolicy=AutomaticPolicyFor(state);
                        contract=state.Contract;
                    }
                    // 2026-11-29 Steve Peng：由單欄回到已在當幀逐項核對的雙欄，可以更新來源契約。
                    // 暫未核對區域原樣保留，仍由原穩定、快取及回貼遮罩限制。
                    bool verifiedColumns = !provisionalEarly && state.GeometryCaptureId == observationId &&
                        profile.MenuTransport == MenuTransportMode.PerColumn &&
                        state.CurrentGeometry is { GeometrySource: "current_frame_menu_ink", AcceptedSourcesCovered: true };
                    bool newLayout = state.Contract != contract && state.Region.AutomaticallyDetected &&
                        state.Decision?.CaptureId == observationId && state.Decision.Kind == RegionKind.Menu &&
                        state.Decision.MenuItems?.Count(area => !area.IsEmpty) > (state.ObservationMenuItems?.Count(area => !area.IsEmpty) ?? 0) &&
                        (state.Region.UnconfirmedSourceAreas?.Count is not > 0 || verifiedColumns);
                    bool shopLayoutChanged = ShopPanelLayout.IsAdaptive(state.Region) && verifiedMenuCrop.HasValue &&
                        state.Contract != null && !state.Contract.StartsWith(layout, StringComparison.Ordinal);
                    if (newLayout || shopLayoutChanged)
                    {
                        comparisonReason = "layout_contract_revised";
                        currentEvidence = ContentEvidence.ContentChanged;
                    }
                    else if (!provisionalEarly &&
                        (PendingDialogue(state) ||
                         state.Region.AutomaticallyDetected && state.Lines == null && state.Submitted != state.Revision &&
                         (flight == null || flight.State != state) && state.Contract?.StartsWith("Unclassified:", StringComparison.Ordinal) == true &&
                         state.Decision?.Source == "AutoScoreRoute") &&
                        state.Decision?.Kind == RegionKind.Dialogue &&
                        state.Decision.CaptureId == observationId && state.CurrentGeometry?.AcceptedSourcesCovered == true &&
                        comparisonReason == "source_coverage_or_local_support" &&
                        state.ObservationRows?.Domain != state.CurrentRows?.Domain)
                    {
                        // 2026-11-30 Steve Peng：原規則只接受特定末列形狀，逐字顯示的其他完整段落會卡在舊裁圖。
                        // 只更新尚未送出、沒有譯文或在途請求的候選；當幀已由原分類與完整來源證據確認為對話。
                        // 已確認的新段落也可取代逐字顯示時暫列未分類的小框；不借此增加清底或回貼畫權。
                        // 沿用原穩定條件核對新裁圖，既有譯文與已送工作不走這個分支。
                        comparisonReason = "pending_dialogue_crop_updated";
                        currentEvidence = ContentEvidence.ContentChanged;
                    }
                    else if (!provisionalEarly && state.Lines == null && state.Submitted != state.Revision &&
                        (flight == null || flight.State != state) &&
                        state.Region.AutomaticallyDetected &&
                        (state.Region.VerifiedPanelRole == PanelFieldRole.VerticalOptions &&
                         previousDecision is { Source: "LastConfirmed", Reason: "selector_temporarily_unavailable" } &&
                         state.Decision is { Kind: RegionKind.Menu, Source: "VerifiedPanelFields" } ||
                         state.Decision is { Kind: RegionKind.Menu, Source: "AutoScoreRoute", MenuItems.Length: >= 2 } &&
                         state.CurrentGeometry?.AcceptedSourcesCovered == true && cursorProof.Length > 0) &&
                        state.Decision.CaptureId == observationId && state.CurrentRowsCaptureId == observationId &&
                        comparisonReason == "source_coverage_or_local_support" &&
                        state.ObservationRows?.Domain != state.CurrentRows?.Domain)
                    {
                        // 2026-11-28 Steve Peng：回頁首幀無游標時，整欄候選尚未確定。
                        // 完整選項由當前影格證實後，更新尚未派送的裁切，再走原本穩定及快取檢查。
                        // 2026-11-30 Steve Peng：相同缺口亦出現在一般選單；當幀完整選項和游標證據齊備後，
                        // 重新取得尚無譯文、未送出且無在途請求的來源。不沿用窄裁區，也不借此授予畫權。
                        comparisonReason = "pending_menu_crop_verified";
                        currentEvidence = ContentEvidence.ContentChanged;
                    }
                    else if (sameRows && state.Contract != contract)
                    {
                        // 2026-11-14 Steve Peng：同段正文的行暫列待確認時，來源政策也會換名稱。
                        // 只對完整對齊且已有送出資格的單段保留原回覆契約；未確認區仍由本幀畫權規則處理。
                        bool sameDispatchedDialogue = HasTrackedDialogueBody(state, previousDecision) &&
                            state.Region.Kind == RegionKind.Dialogue && state.Submitted == state.Revision &&
                            state.Region.UnconfirmedSourceAreas is { Count: > 0 } pending &&
                            TextRegionMap.ReplyCount(state.Region, feature?.TextAreas) == 1 &&
                            state.ObservationRows is { } anchor && pending.All(area =>
                            {
                                var pixels = ProfileGeometry.ToScreen(area, state.CurrentRows.Domain);
                                // 逐行比較已核對邊界筆畫。待確認文字框可含新裁圖的空白邊緣。
                                return pixels.Width > 0 && pixels.Height > 0 && anchor.Domain.Contains(pixels.Left + pixels.Width / 2,
                                    pixels.Top + pixels.Height / 2);
                            });
                        if (sameDispatchedDialogue)
                        {
                            var confirmed = CloneRegion(state.Region);
                            confirmed.UnconfirmedSourceAreas = Array.Empty<RectangleF>();
                            sameDispatchedDialogue = state.Contract == layout + TranslationCache.SourcePolicyFor(confirmed);
                        }
                        if (sameDispatchedDialogue)
                        {
                            contract = state.Contract;
                            if (DiagnosticLog.Current?.Enabled == true)
                                DiagnosticLog.Write("region.same_dialogue_contract_retained", new { capture_id = observationId,
                                    region_id = state.Region.Id, state.Revision, state.ChangedSourceFraction,
                                    reason = "pending_fragments_inside_aligned_source" }, state.Operation);
                        }
                        else currentEvidence = ContentEvidence.EvidenceUnavailable;
                    }
                    sameContent = currentEvidence == ContentEvidence.SameContent;
                    sourceRecheckUncertain = currentEvidence == ContentEvidence.EvidenceUnavailable;
                    if (sameContent)
                    {
                        if (HasTrackedDialogueBody(state, previousDecision)) state.SameDialogueBodyCapture = observationId;
                        if (bounds != state.Bounds || textCrop != state.ObservationCrop || !cursorProof.SequenceEqual(state.ObservationCursorProof))
                            currentEvidence = ContentEvidence.DecorationOnly;
                    }
                }
                void InstallChangedGeometry()
                {
                    state.Suspended = false;
                    state.GeometryVersion++;
                    state.MatchingObservationCount = 0;
                    RecordMatchingObservation(state, observationId, now);
                    state.Bounds = bounds; state.FrameBounds = frameBounds; state.CaptureBounds = captureBounds;
                    state.Viewport = observedViewport;
                    state.TextCrop = textCrop; state.CursorAreas = cursorAreas; state.Feature = duplicate ? null : feature;
                    state.CursorProof=cursorProof;
                    state.DialogueGraphicProof = dialogueGraphics;
                    state.MenuWireFringe=menuWireFringe;
                }
                void CancelAndPublishClear()
                {
                    var current = duplicate ? null : feature;
                    Publish(state, null, current?.HasText == true ? "等待文字穩定" : duplicate ? "同一外框由前面的區域處理" : image == null ? absentReason == "manual_source_owned_elsewhere" ? "目前原文由另一個手動區域處理" : absentReason == "manual_region_priority" ? "目前文字由手動區域處理" : absentReason == "new_detected_text" ? "新文字出現，等待重新確認" : absentReason == "secondary_auto_dialogue" ? "已略過次要文字區塊" : absentReason == "detector_text_absent" ? "未偵測到文字" : absentReason == "manual_layout_conflict" ? "目前畫面與登錄的列欄不符" : absentReason == "manual_dialogue_panel_unresolved" ? "未確認到此區的對話正文" : "擷取不可用，請切回遊戲" : reason ?? "尚未找到可確認的文字", intent: DisplayIntent.ClearTranslation);
                    if (flight?.State == state) flight.Revoke("region_changed");
                }
                // 2026-11-11 Steve Peng：來源版本只由這次逐行結果決定。顏色與舊快取摘要的計算
                // 留在判定之後；不因摘要不同重新推翻正文，也不在同一呼叫裡重判一次。
                DecideObservation();
                int configuredMenuRows = state.Region.RowEdges.Count-1;
                if (visibleMenuRows>configuredMenuRows)
                {
                    bool newConflict=state.ManualMenuConflictRows!=visibleMenuRows;
                    state.ManualMenuConflictRows=visibleMenuRows;
                    if (newConflict)
                    {
                        DiagnosticLog.Write("menu.layout_conflict",new {region_id=state.Region.Id,capture_id=observationId,
                            configured_rows=configuredMenuRows,visible_rows=visibleMenuRows,columns=state.Region.ColumnEdges.Count-1,
                            reason="confirmed_item_bands_disagree_with_registration"},state.Operation);
                        if (state.Submitted==state.Revision || state.Lines!=null)
                        {
                            sameContent=false;
                            sourceRecheckUncertain=false;
                            comparisonReason="manual_menu_layout_conflict";
                        }
                    }
                }
                else if (!sameContent && !sourceRecheckUncertain && !provisionalEarly)
                    state.ManualMenuConflictRows=0;
                if (state.Region.AutomaticallyDetected && !sourceRecheckUncertain && !sameContent &&
                    !noSourceUnchanged && !noTextUnchanged)
                {
                    RecordInvalidationDecision(DisplayIntent.ClearTranslation, state.Revision + 1);
                    state.Revision++; state.Operation = Guid.NewGuid().ToString("N");
                    state.ObserveReason = state.PumpReason = null;
                    state.Submitted = -1; state.Failures = 0; state.RetryAt = now;
                    earlyClear = true;
                    InstallChangedGeometry();
                    CancelAndPublishClear();
                }
                if (provisionalEarly && (sameContent || sourceRecheckUncertain)) return;
                if (!sourceRecheckUncertain) CompleteSourceWork();
                if (duplicate) feature = null;
                if (sourceRecheckUncertain)
                {
                    // 2026-11-09 Steve Peng：不可比較的擷取只計觀察，期限從第一次未知起算。
                    // 真遮擋立即停畫；尚無可比較證據時，不升格為同頁也不更新來源基準。
                    state.SourceEvidence = ContentEvidence.EvidenceUnavailable;
                    bool opened = !state.EvidencePendingSince.HasValue;
                    if (opened) state.EvidencePendingSince = now;
                    if (observationId > state.EvidenceCapture)
                    {
                        state.EvidenceCapture = observationId;
                        state.EvidenceObservations++;
                        if (comparableSource) state.EvidenceComparableAttempts++;
                    }
                    if (opened) LogEvidenceEpisode(state, "opened", now);
                    if(opened && state.Lines==null)
                        PublishCheckStatus(state, "正在確認原文字｜目前畫面無法完整比對");
                    if (newlyOccluded || EvidenceDeadlinePassed(state, now))
                    {
                        DegradeEvidence(state, now, newlyOccluded ? "protected_ink_occluded" : "deadline");
                    }
                    RecordDecision(state,state.EvidenceDegraded?"source_evidence_degraded":"checking_visible_source",now,observation:true);
                    return;
                }
                if (state.EvidencePendingSince.HasValue)
                {
                    // 只有獨立的新擷取可結束覆核，暫定檢查及同幀重跑都不能恢復顯示。
                    if (sameContent && observationId <= state.EvidenceCapture) return;
                    if (observationId > state.EvidenceCapture) state.EvidenceComparableAttempts++;
                    LogEvidenceEpisode(state, sameContent ? "confirmed_same" : "content_changed", now);
                }
                ResetEvidenceEpisode(state);
                state.SourceEvidence=currentEvidence;
                if (sameContent)
                {
                    // 比較確認的游標也保護當幀回貼；這裡不改送圖或已完成的正文分數。
                    if (state.Region.Kind==RegionKind.Menu && state.CurrentRows is { } current)
                    {
                        var pointer=Rectangle.Intersect(current.SelectorBounds,current.Domain);
                        if (pointer.Width > 0 && pointer.Height > 0)
                        {
                            var area=ProfileGeometry.ToRelative(pointer,current.Domain);
                            if (!cursorAreas.Any(box=>box.Contains(area))) cursorAreas=cursorAreas.Append(area).ToList();
                        }
                    }
                    if (state.CurrentRows is { DialogueGraphics.Length: > 0 } verifiedRows)
                    {
                        var pointers = verifiedRows.DialogueGraphics.Select(box => ProfileGeometry.ToRelative(box, verifiedRows.Domain)).ToArray();
                        cursorAreas = cursorAreas.Concat(pointers).Distinct().ToList();
                        dialogueGraphics = dialogueGraphics.Concat(pointers.Select(area => ProfileGeometry.ToScreen(area, textCrop))).Distinct().ToArray();
                        cursorProof = cursorProof.Concat(dialogueGraphics).Distinct().ToArray();
                    }
                    state.CursorProof=cursorProof;
                    state.DialogueGraphicProof = dialogueGraphics;
                    if(currentEvidence==ContentEvidence.DecorationOnly)state.EquivalentGeometryRevision=state.Revision;
                    if (!cursorAreas.SequenceEqual(state.CursorAreas)) state.GraphicVersion++;
                    bool geometryChanged = bounds != state.Bounds || captureBounds != state.CaptureBounds ||
                        !TextRegionMap.SameAreas(feature.TextAreas, state.Feature.TextAreas) || !TextRegionMap.SameAreas(feature.SafeAreas,state.Feature.SafeAreas) || !cursorAreas.SequenceEqual(state.CursorAreas);
                    RecordMatchingObservation(state, observationId, now);
                    bool resumed = state.Suspended;
                    state.Suspended = false;
                    RecordDecision(state, state.ChangedSourceFraction > 0 ? "tracked_small_change_tolerated" : "text_unchanged", now, observation: true);
                    if (state.ObservationHash != observationHash || state.Contract != contract) { state.CacheRevision = -1; state.CacheHit = null; }
                    state.Feature = feature;
                    if (geometryChanged)
                    {
                        // 空白內框變動只改座標基準，已接受譯文仍對應相同原圖像素；不沿用舊相對座標造成位移。
                        if(!state.DeferredReply.HasValue && currentEvidence==ContentEvidence.DecorationOnly && state.Region.AutomaticallyDetected && bounds!=state.Bounds)
                            RebaseReplyGeometry(state,InCurrentViewport(state.Bounds,state.Viewport),bounds);
                        else if (!state.DeferredReply.HasValue && !state.Region.AutomaticallyDetected && captureBounds.Size == state.CaptureBounds.Size && textCrop != state.TextCrop)
                            RebaseReplyGeometry(state, new Rectangle(captureBounds.X + state.TextCrop.X,
                                captureBounds.Y + state.TextCrop.Y, state.TextCrop.Width, state.TextCrop.Height), bounds);
                        // 2026-10-29 Steve Peng：自動框變大時，舊譯文的相對範圍曾隨新框拉長並覆蓋未知圖元。
                        // 已在上游用獨立擷取及正文分數確認同文；擴框只換算既有座標，當幀畫權仍由繪製檢查。
                        else if (!state.DeferredReply.HasValue && state.Region.AutomaticallyDetected && bounds != state.Bounds && bounds.Contains(state.Bounds) &&
                            image != null && state.Image != null && state.TextCrop.Size == state.Bounds.Size &&
                            new Rectangle(Point.Empty, state.Image.Size).Contains(state.TextCrop))
                        {
                            var currentOldBounds = new Rectangle(state.Bounds.X - captureBounds.X, state.Bounds.Y - captureBounds.Y,
                                state.Bounds.Width, state.Bounds.Height);
                            if (new Rectangle(Point.Empty, image.Size).Contains(currentOldBounds))
                                RebaseReplyGeometry(state,state.Bounds,bounds);
                        }
                        state.GeometryVersion++;
                        DiagnosticLog.Write("region.geometry", new { region_id=state.Region.Id, revision=state.Revision,
                            geometry_version=state.GeometryVersion, capture_id=observationId, reason="same_source_and_row_mapping" }, state.Operation);
                        state.Bounds = bounds; state.CaptureBounds = captureBounds; state.FrameBounds = frameBounds; state.TextCrop = textCrop;
                        state.Viewport = observedViewport;
                        state.CursorAreas = cursorAreas;
                    }
                    state.RawFeature = rawFeature;
                    state.ObservationHash=observationHash; state.InkEvidence=evidence.Ink; state.MappingEvidence=evidence.Mapping;
                    // 文字相同時仍保存最新原圖，送圖遮罩必須與當前游標位置一致。
                    if (feature?.HasText == true)
                    {
                        state.Image?.Dispose(); state.Image = image; state.ImageCaptureId = observationId;
                        state.Backgrounds = backgrounds; image = null;
                        state.MenuWireFringe=menuWireFringe;
                    }
                    // 2026-10-11 Steve Peng：先保存最新原圖，再發布座標與快照，避免舊圖配新位置。
                    // 圖示變化只更新合成畫面；沿用已接受譯文，不送出新的 LLM 請求。
                    bool sourceChanged = state.Lines != null && RefreshSourceSnapshot(state);
                    if (!state.DeferredReply.HasValue && resumed && state.Lines != null)
                        Publish(state, state.Lines, "已確認原文字", intent: DisplayIntent.SetTranslation);
                    else if (!state.DeferredReply.HasValue && (geometryChanged || sourceChanged || paintEdgeChanged))
                        Publish(state, null, sourceChanged ? "文字未變，更新原圖示" : "文字未變，更新顯示位置", intent: DisplayIntent.GeometryOnly);
                    state.PersistentChanges = null;
                    state.BlinkFeature = null;
                    return;
                }
                if (noSourceUnchanged)
                { RecordDecision(state, duplicate ? "duplicate_frame" : image == null ? absentReason ?? "frame_missing" : reason ?? "no_text", now, observation: true); return; }
                // 2026-10-09 Steve Peng：無文字候選每次擷取都產生版本及 Clear；只在由有字轉無字時撤譯。
                // 仍檢查每張原圖；稍後找到文字時會走正常的新內容與穩定觀察流程。
                if (noTextUnchanged)
                {
                    state.Feature = feature; state.RawFeature = rawFeature;
                    RecordDecision(state, reason ?? "no_text_unchanged", now, observation: true);
                    return;
                }
                state.PersistentChanges = null;
                state.BlinkFeature = null;
                // 2026-10-15 Steve Peng：來源已無字仍沿用 NN 舊選單框，曾只截到新對話尾句。
                // 只讓已確認來源的消失使偵測快取失效；有效來源仍使用全圖比例，不增加輪數或定時刷新。
                if (SourceFrameUnchanged && state.Region.AutomaticallyDetected && workPreviousFeature?.HasText == true &&
                    feature?.HasText != true && (absentReason == "source_disappeared" || rawFeature?.HasText == false))
                    DetectionRefreshRequired = true;
                if (feature?.HasText != true) state.AwaitingSince = default;
                else if (state.AwaitingSince == default) state.AwaitingSince = now;
                if (!earlyClear)
                {
                    RecordInvalidationDecision(DisplayIntent.ClearTranslation, state.Revision + 1);
                    state.Revision++;
                    state.Operation = Guid.NewGuid().ToString("N");
                    state.ObserveReason = state.PumpReason = null;
                }
                DiagnosticLog.Write("translation.trigger", new { mode = "automatic", game_id = profile.Id, region_id = state.Region.Id,
                    revision = state.Revision, kind = state.Region.Kind.ToString(), has_text = feature?.HasText == true,
                    reason = feature?.HasText == true ? state.Contract != null && state.Contract != contract ? "contract_changed" :
                        comparisonReason ?? "text_support_changed" : duplicate ? "duplicate_frame" : image == null ? absentReason ?? "capture_unavailable" : reason ?? "no_text",
                    capture_x = captureBounds.X, capture_y = captureBounds.Y, capture_width = captureBounds.Width, capture_height = captureBounds.Height,
                    text_width = bounds.Width, text_height = bounds.Height, inner_width = bounds.Width, inner_height = bounds.Height, text_areas = feature?.TextAreas,
                    frame_locate_ms = frameLocateMs, feature_analysis_ms = featureAnalysisMs, text_mask_ms = textMaskMs,
                    local_observe_ms = observeTimer.Elapsed.TotalMilliseconds, required_stable_ms = profile.StableMs }, state.Operation);
                if (!earlyClear)
                {
                    state.Submitted = -1;
                    state.Failures = 0;
                    state.RetryAt = now;
                }
                state.Contract = contract; state.ObservationHash = observationHash;
                state.InkEvidence=evidence.Ink;state.MappingEvidence=evidence.Mapping;
                if (!earlyClear) InstallChangedGeometry();
                else state.Feature = feature;
                SetObservationImage(state, feature?.HasText == true ? image : null);
                state.RawFeature = rawFeature;
                state.Image?.Dispose();
                state.Image = null;
                state.Backgrounds = backgrounds;
                if (feature?.HasText == true) { state.Image = image; state.ImageCaptureId = observationId; image = null; }
                if (!earlyClear) CancelAndPublishClear();
                else if (workPreviousFeature?.HasText == true && state.Region.Kind == RegionKind.Menu &&
                    state.Region.ColumnEdges.Count > 2 && state.ObservationRows != null)
                {
                    // 自動多欄選單先撤舊譯文，再安裝新正文。快查須收到新版來源，才有獨立影格可核對。
                    Publish(state, null, "等待文字穩定");
                }
            }
            catch (Exception ex) { analysisOutcome=ex.GetType().Name; throw; }
            finally
            {
                if (logSourceAnalysis || analysisOutcome != "completed")
                    DiagnosticLog.Write("analysis.node",new {action="source.observe",capture_id=observationId,region_id=state.Region.Id,
                        revision=state.Revision,geometry_version=state.GeometryVersion,elapsed_ms=observeTimer.Elapsed.TotalMilliseconds,
                        outcome=analysisOutcome,parameters=new {bounds,provisional_early=provisionalEarly,absent_reason=absentReason,
                            kind=state.Region.Kind.ToString(),stable_ms=profile.StableMs,poll_ms=profile.PollIntervalMs,
                            small_change_fraction=state.Region.SmallChangeFraction,matching_observations=state.MatchingObservationCount,
                            has_text=state.Feature?.HasText==true,state.Suspended}},state.Operation);
                image?.Dispose();
            }
        }

        private void RecordMatchingObservation(State state, long captureId, DateTimeOffset capturedAt)
        {
            if (state.MatchingObservationCount > 0 && (state.LastCaptureId >= captureId || capturedAt < state.LastMatchingCapturedAt)) return;
            if (state.MatchingObservationCount == 0) state.FirstMatchingCapturedAt = capturedAt;
            state.LastCaptureId = captureId; state.LastMatchingCapturedAt = capturedAt; state.MatchingObservationCount++;
            state.VisibilityEpoch = observationVisibilityEpoch;
        }

        private static bool HasTrackedDialogueBody(State state, RegionDecision decision) =>
            state.Region.AutomaticallyDetected && decision?.Kind == RegionKind.Dialogue &&
            state.ObservationFeature?.HasText == true && state.Contract?.StartsWith("Dialogue:", StringComparison.Ordinal) == true;

        private static bool PendingDialogue(State state) => state.Region.AutomaticallyDetected &&
            state.Lines == null && state.Submitted != state.Revision &&
            state.Contract?.StartsWith("Dialogue:",StringComparison.Ordinal) == true;

        // 2026-11-11 Steve Peng：原裁圖與本幀的來源座標先對齊，再比較完整字帶。
        // 拿不到獨立證據時不補猜；底圖、游標與實際字形資料都留在原解析度。
        private static MonitoredRowEvidence.Source ReadMonitoredRows(State state, Bitmap image, Rectangle crop,
            Rectangle screen, Rectangle viewport, RegionChangeDetector.Feature feature, IReadOnlyList<Rectangle> graphics,
            bool hasCursorProof, IReadOnlyList<Rectangle> dialogueGraphics = null)
        {
            var origin = new Point(screen.X - viewport.X, screen.Y - viewport.Y);
            Rectangle Map(Rectangle box) { box.Offset(origin.X - crop.X, origin.Y - crop.Y); return box; }
            var manualMenu=state.Region.AutomaticallyDetected?null:state.ObservationMenuItems;
            var areas = state.Region.Kind == RegionKind.Menu && (state.Decision?.MenuItems??manualMenu) is { Length: > 0 } menu
                ? menu : feature?.SafeAreas ?? feature?.TextAreas ?? Array.Empty<RectangleF>();
            var rows = areas.Where(area => !area.IsEmpty).Select(area => Map(ProfileGeometry.ToScreen(area, crop))).ToArray();
            var source=MonitoredRowEvidence.Read(image,crop,origin,rows,graphics?.Select(Map).ToArray(),state.Region.BackgroundTolerance);
            if (source != null && dialogueGraphics?.Count > 0)
                source = source with { DialogueGraphics = dialogueGraphics.Select(Map).ToArray() };
            // 同一登錄框內的頭像與外框可遠大於正文。以當幀 V3 原文字塊計分，
            // 比較時仍保留兩幀共同覆蓋的整個正文聯集，包含原本空白而本幀新增的行。
            if(source!=null&&!state.Region.AutomaticallyDetected&&state.Region.Kind==RegionKind.Dialogue&&
                state.Region.ConfirmedPaintAreas is {Count:>0} observed)
            {
                var items=observed.Select(area=>Map(ProfileGeometry.ToScreen(area,crop))).ToArray();
                source=source with {Items=items,RegisteredBody=true};
            }
            return state.Region.Kind==RegionKind.Menu && !hasCursorProof
                ? MonitoredRowEvidence.WithCurrentMenuSelector(source,Math.Max(1,state.LastObservedCaptureId)) : source;
        }

        private MonitoredRowEvidence.Result CompareSourceRows(State state, Bitmap image, Rectangle crop, Rectangle bounds,
            RegionChangeDetector.Feature feature, IReadOnlyList<Rectangle> cursorProof, long captureId,
            bool verifiedMenuSelector=false, RowCaptureCheck trackedMenuRows=null, IReadOnlyList<Rectangle> dialogueGraphics = null,
            Bitmap trimFrame = null)
        {
            long started = Stopwatch.GetTimestamp();
            var prior = state.ObservationRows ?? ReadMonitoredRows(state, state.ObservationImage, state.ObservationCrop,
                state.ObservationBounds, state.ObservationViewport, state.ObservationFeature,state.ObservationConfirmedGraphics,
                state.ObservationCursorProof.Count>0);
            var origin = new Point(bounds.X-observedViewport.X,bounds.Y-observedViewport.Y);
            var expected = new Rectangle(origin,crop.Size);
            var graphics = ConfirmedGraphicPixels(state.Region,cursorProof,crop);
            // 2026-11-13 Steve Peng：已核對的雙欄游標遮罩含實際邊緣筆畫。不能拿回貼用外框
            // 重做正文比較；只在所有排除都屬於本幀同一游標且來源契約一致時沿用原比較。
            var selector = trackedMenuRows?.Current.SelectorBounds ?? Rectangle.Empty;
            selector.Offset(crop.X-origin.X,crop.Y-origin.Y);
            bool useTracked = verifiedMenuSelector && trackedMenuRows != null && !selector.IsEmpty &&
                graphics.Length > 0 && graphics.All(selector.Contains);
            var fast = useTracked ? trackedMenuRows : LatestRowCheck?.Invoke(state.Region.Id);
            bool reused = fast != null && fast.CaptureId == captureId && fast.Probe.Revision == state.Revision &&
                fast.Probe.Owner == state.Region.Id && fast.Probe.Epoch == observationVisibilityEpoch && fast.Probe.Geometry == state.GeometryVersion &&
                fast.Probe.Contract == state.Contract && ReferenceEquals(fast.Probe.Reference,prior) &&
                fast.Current?.Domain == expected && (useTracked || MatchesCurrentMask(fast.Current,graphics,crop));
            bool registeredDialogue=!state.Region.AutomaticallyDetected&&state.Region.Kind==RegionKind.Dialogue;
            // 快查沒有新 V3 項目。完整觀察用同份原圖的當前項目補上新行證據，
            // 不能沿用只含舊項目的快查作最終 Same 判定。
            var current = reused&&!registeredDialogue ? fast.Current :
                ReadMonitoredRows(state,image,crop,bounds,observedViewport,feature,graphics,cursorProof.Count>0,dialogueGraphics);
            var result = reused&&!registeredDialogue ? fast.Result :
                registeredDialogue ? MonitoredRowEvidence.CompareDialogueBodies(prior,current,state.Region.SmallChangeFraction) :
                MonitoredRowEvidence.Compare(prior,current,state.Region.SmallChangeFraction);
            if(reused&&registeredDialogue&&fast.RetirementReason!=null)result=fast.Result;
            if (state.Region.AutomaticallyDetected && state.Region.Kind == RegionKind.Dialogue)
            {
                (current, result) = MonitoredRowEvidence.RecheckDialogueGraphics(prior,current,result,state.Region.SmallChangeFraction);
                if (feature?.HasText==true && state.Region.VerifiedPanelRole==PanelFieldRole.None)
                    result=MonitoredRowEvidence.RecheckVisibleDialogueEdge(prior,current,result,state.Region.SmallChangeFraction);
            }
            if (state.Region.VerifiedPanelRole == PanelFieldRole.StatusColumn)
                result = CompareStatusValueChange(prior, current, result, state.Region.ConfirmedPaintAreas, state.Region.SmallChangeFraction);
            var fields=state.IndependentFields;
            if (result.Reason=="source_coverage_or_local_support" && !state.Region.AssociatedNameOnly &&
                fields.Rows!=null && prior?.Domain==fields.Name && current!=null)
            {
                var names=current.Items.Where(item=>item.IntersectsWith(fields.Name)&&item.Right<=fields.Value.Left).ToArray();
                if (names.Length==1 && current.Items.Any(fields.Value.IntersectsWith))
                {
                    var name=MonitoredRowEvidence.CompareForReuse(fields.Rows with {Items=new[]{fields.Name}},
                        current with {Items=names},state.Region.SmallChangeFraction);
                    if (name.Content==MonitoredRowEvidence.Content.Changed && !name.Gone && !name.Occluded) result=name;
                    if (DiagnosticLog.Current?.Enabled==true)
                        DiagnosticLog.Write("region.expanded_name_recheck",new {region_id=state.Region.Id,capture_id=captureId,
                            old_name=fields.Name,current_name=names[0],name.Reason,name.Difference,name.Rows},state.Operation);
                }
            }
            state.CurrentRows = current;
            state.CurrentRowsCaptureId = current == null ? 0 : captureId;
            // 2026-11-11 Steve Peng：游標使自動外框擴到飾角時，飾角不代表多出文字。
            // 只在當幀完整列、列序及游標都已證實時，另核對兩幀每列的原尺寸正文。
            // 2026-11-17 Steve Peng：錄影中的框外提示會把首帶差異推過門檻。
            // 當幀已用頂框和完整項目確認所有列，沿用原對齊及分數複核各槽正文，真換字仍失效。
            if ((result.Reason=="source_coverage_or_local_support" && result.Rows.All(row=>row.Outside==0) ||
                    state.Decision?.PanelCaptionVerified==true && result.Content!=MonitoredRowEvidence.Content.Same) &&
                verifiedMenuSelector && state.Region.AutomaticallyDetected && state.Decision?.CaptureId==captureId &&
                state.Decision.MenuItems!=null && state.Region.UnconfirmedSourceAreas?.Count is not >0 &&
                MonitoredRowEvidence.CompareCompleteMenuItems(prior,current,state.Region.SmallChangeFraction) is { } menuBody)
                result=menuBody;
            if (state.Region.Kind==RegionKind.Menu && result.Content==MonitoredRowEvidence.Content.Unknown &&
                result.Reason is "masked_ink_unverifiable" or "newly_visible_ink_unverifiable" &&
                result.Rows.All(row=>row.Outside==0) &&
                MonitoredRowEvidence.CompareOutsideGraphicMask(prior,current,state.Region.SmallChangeFraction) is { } sameBody)
                result=sameBody;
            if (result.Content != MonitoredRowEvidence.Content.Same && !result.Gone && prior != null && current != null &&
                prior.Domain != current.Domain && SceneRegionDetector.SimilarBounds(prior.Domain,current.Domain))
            {
                var aligned = MonitoredRowEvidence.CompareForReuse(prior,current,state.Region.SmallChangeFraction);
                if (aligned.Content == MonitoredRowEvidence.Content.Same) result=aligned;
            }
            // 2026-11-29 Steve Peng：原裁圖外新出現的完整尾字可能一直等不到已確認的正文。
            // 只另查當前原圖的同列文字；判定變更後仍須走既有穩定、快取和原畫保護。
            if (trimFrame?.Size == observedViewport.Size && state.ObservationViewport.Size == observedViewport.Size &&
                state.Region is { AutomaticallyDetected:true, Kind:RegionKind.Dialogue, VerifiedPanelRole:PanelFieldRole.None } &&
                state.Decision?.CaptureId == captureId && state.GeometryCaptureId == captureId &&
                state.CurrentGeometry is { AcceptedSourcesCovered:true, Lines.Length:1 } &&
                state.Region.UnconfirmedSourceAreas?.Count is not > 0 &&
                result is { Content:MonitoredRowEvidence.Content.Unknown, Reason:"source_coverage_or_local_support" })
                result=MonitoredRowEvidence.RecheckDialogueTrailingGlyph(trimFrame,prior,current,
                    state.Region.BackgroundTolerance,state.Region.SmallChangeFraction,
                    (line,glyph)=>ConfirmUncertainDialogueTail(state,line,glyph,captureId)) ?? result;

            if (trimFrame?.Size == observedViewport.Size && state.ObservationViewport.Size == observedViewport.Size &&
                state.Region is { AutomaticallyDetected:true, Kind:RegionKind.Dialogue, VerifiedPanelRole:PanelFieldRole.None } &&
                state.Decision is { Kind:RegionKind.Dialogue, Source:"AutoScoreRoute" } && state.Decision.CaptureId == captureId &&
                state.GeometryCaptureId == captureId &&
                state.CurrentGeometry is { AcceptedSourcesCovered:true, Lines.Length:>=2 } &&
                state.Region.UnconfirmedSourceAreas?.Count is not > 0 &&
                result is { Content:MonitoredRowEvidence.Content.Unknown, Reason:"source_coverage_or_local_support" })
                result=MonitoredRowEvidence.RecheckDialogueAddedRow(trimFrame,prior,current,
                    state.Region.BackgroundTolerance,state.Region.SmallChangeFraction,
                    (line,area)=>ConfirmConsecutiveDialogueAddition(state,line,area,captureId)) ?? result;
            // 2026-11-28 Steve Peng：獨立筆畫消失時偵測框可能縮小。用同次完整原圖補驗
            // 原框上緣，且僅確認來源內容變動。當前列、繪製範圍和圖元保護仍使用原判定。
            if (trimFrame?.Size == observedViewport.Size && state.ObservationViewport.Size==observedViewport.Size &&
                state.Region is { AutomaticallyDetected:true, VerifiedPanelRole:PanelFieldRole.VerticalOptions } &&
                state.Decision?.CaptureId==captureId && result is { Content:MonitoredRowEvidence.Content.Unknown,
                    Reason:"source_coverage_or_local_support" })
            {
                if (RecheckTrimmedMenuInk(trimFrame,prior,current,result,state.Region.BackgroundTolerance) is { } verifiedTrim)
                {
                    // 2026-11-28 Steve Peng：紀錄本幀確實為空的裁切邊。只用來覆核同區下一次
                    // 附點返回，不把舊列資料交給回貼、位移處理或快取。
                    state.VerifiedRemovedMenuEdge = (state.Revision + 1, observationVisibilityEpoch, current.Domain, prior);
                    result = verifiedTrim;
                }
                else if (state.VerifiedRemovedMenuEdge is { } edge && edge.Revision == state.Revision &&
                    edge.Epoch == observationVisibilityEpoch && prior?.Domain == edge.Inner &&
                    current?.Domain == edge.Original.Domain && current.Graphics.Length == 0 &&
                    current.Items.SequenceEqual(edge.Original.Items) &&
                    result.Rows.All(row=>row.Alignment == Point.Empty && row.Outside == 0 &&
                        row.Lost == 0 && row.Added == 0 && row.Hidden == 0 && row.Exposed == 0) &&
                    MonitoredRowEvidence.Compare(edge.Original,current,state.Region.SmallChangeFraction).Content ==
                        MonitoredRowEvidence.Content.Same)
                {
                    int fringeLength = (edge.Inner.Top - current.Domain.Top) * current.Domain.Width;
                    int added = 0;
                    foreach (var value in current.Ink.AsSpan(0, fringeLength))
                        if (value != 0) added++;
                    if (added >= 4)
                    {
                        var rows = result.Rows.ToArray();
                        var lead = rows[0];
                        double difference = (double)added / (lead.InkBefore + lead.InkAfter + added);
                        rows[0] = lead with { InkAfter = lead.InkAfter + added, Added = added, TextDifference = difference };
                        result = new(MonitoredRowEvidence.Content.Changed,false,false,difference,rows,"current_frame_menu_edge_restored");
                    }
                }
            }
            // 2026-11-29 Steve Peng：先排除當幀游標，再以已核對的選單列界補驗新筆畫。
            if (verifiedMenuSelector && state.Region is { AutomaticallyDetected:true, Kind:RegionKind.Menu, ColumnEdges.Count:3 } &&
                state.Decision?.CaptureId==captureId && state.GeometryCaptureId==captureId &&
                state.CurrentGeometry is { GeometrySource:"current_frame_menu_ink", AcceptedSourcesCovered:true })
                result=MonitoredRowEvidence.RecheckAddedMenuBandInk(prior,current,result,state.Region.SmallChangeFraction);
            if (DiagnosticLog.Current?.Enabled == true)
                DiagnosticLog.Write("region.row_comparison",new { region_id=state.Region.Id, capture_id=captureId,
                    anchor_capture_id=state.ObservationAnchorId, revision=state.Revision, geometry_version=state.GeometryVersion,
                    contract=state.Contract, previous=prior?.Domain,current=current?.Domain,reused_capture_comparison=reused&&!registeredDialogue,
                    reused_tracked_menu_rows=reused && useTracked,
                    elapsed_ms=Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    evidence=result.Content.ToString(),result.Reason,result.Rows,result.Difference,result.Occluded },state.Operation);
            return result;
        }

        // 2026-11-29 Steve Peng：只覆核連續兩個獨立畫格中同一個完整候選尾字。
        // 按符號筆畫與原容差比對。相同外形的未確認尾字只讀一次，筆畫後續變化才重讀。
        private bool ConfirmUncertainDialogueTail(State state,MonitoredRowEvidence.Source line,Rectangle glyph,long captureId)
            => ConfirmConsecutiveDialogueAddition(state,line,glyph,captureId) && mixedLiteral.ConfirmDialogueTail(line,glyph,captureId);

        private static bool ConfirmConsecutiveDialogueAddition(State state,MonitoredRowEvidence.Source line,Rectangle glyph,long captureId)
        {
            var ink=MonitoredRowEvidence.ReadVisibleField(line,glyph);
            var previous=state.PendingDialogueAddition;
            if (previous.Ink==null || previous.Bounds!=glyph ||
                MonitoredRowEvidence.Compare(previous.Ink,ink,state.Region.SmallChangeFraction).Content!=MonitoredRowEvidence.Content.Same)
            {
                state.PendingDialogueAddition=(captureId,glyph,ink,false);
                return false;
            }
            if (previous.Capture>=captureId || previous.Read) return false;
            state.PendingDialogueAddition=(captureId,glyph,ink,true);
            return true;
        }

        private static MonitoredRowEvidence.Result RecheckTrimmedMenuInk(Bitmap frame, MonitoredRowEvidence.Source prior,
            MonitoredRowEvidence.Source current, MonitoredRowEvidence.Result comparison, int tolerance)
        {
            if (prior == null || current == null || prior.Items.Length < 2 || prior.Items.Length != current.Items.Length ||
                prior.Graphics.Length != 0 || current.Graphics.Length != 0 || comparison.Rows.Length != prior.Items.Length ||
                prior.Domain.Left != current.Domain.Left || prior.Domain.Right != current.Domain.Right ||
                prior.Domain.Bottom != current.Domain.Bottom || current.Domain.Top <= prior.Domain.Top ||
                current.Domain.Top-prior.Domain.Top > prior.Items[0].Height/2 ||
                !prior.Items.Skip(1).SequenceEqual(current.Items.Skip(1)) ||
                Rectangle.Intersect(prior.Items[0],current.Domain) != current.Items[0])
                return null;
            var lead = comparison.Rows[0];
            if (lead.Outside < 4 || comparison.Rows.Any(row => row.Alignment != Point.Empty ||
                row.Lost != 0 || row.Added != 0 || row.Hidden != 0 || row.Exposed != 0) ||
                comparison.Rows.Skip(1).Any(row => row.Outside != 0)) return null;
            var edge = Rectangle.FromLTRB(prior.Domain.Left,prior.Domain.Top,prior.Domain.Right,current.Domain.Top);
            var oldInk = prior.OriginalInk ?? prior.Ink;
            // 舊字跨出這段表示只是裁掉字身的一部分，不能推論整個獨立筆畫已消失。
            int last = (edge.Height-1)*edge.Width;
            if (oldInk.AsSpan(last,edge.Width).ContainsAnyExcept((sbyte)0)) return null;
            var visible = MonitoredRowEvidence.Read(frame,edge,edge.Location,null,null,tolerance);
            if (visible == null || visible.Ink.Any(value => value != 0) ||
                visible.Background.Zip(prior.Background).Any(pair => Math.Abs(pair.First-pair.Second) >= prior.Contrast))
                return null;
            var rows = comparison.Rows.ToArray();
            int originalInk = lead.InkBefore + lead.Outside;
            double difference = (double)lead.Outside/(originalInk+lead.InkAfter);
            rows[0] = lead with { InkBefore=originalInk, Lost=lead.Outside, Outside=0, TextDifference=difference };
            return new(MonitoredRowEvidence.Content.Changed,false,false,difference,rows,"current_frame_menu_edge_removed");
        }

        private static bool MatchesCurrentMask(MonitoredRowEvidence.Source source, IReadOnlyList<Rectangle> graphics, Rectangle crop)
        {
            if (graphics.Count == 0) return !source.Excluded.Contains(true);
            var mask = new bool[source.Excluded.Length];
            foreach (var candidate in graphics)
            {
                var box = Rectangle.Intersect(crop,candidate);
                for (int y=box.Top; y<box.Bottom; y++)
                    Array.Fill(mask,true,(y-crop.Y)*crop.Width+box.Left-crop.X,box.Width);
            }
            return mask.AsSpan().SequenceEqual(source.Excluded);
        }

        private ContentEvidence ChangedSourceDetected(State state, Bitmap image, Rectangle crop, Rectangle bounds,
            RegionChangeDetector.Feature feature, IReadOnlyList<Rectangle> cursorProof, long captureId,
            out bool newlyOccluded, out bool comparableSource)
        {
            var result = CompareSourceRows(state, image, crop, bounds, feature, cursorProof, captureId);
            newlyOccluded = result.Occluded;
            comparableSource = result.Rows.Length > 0;
            return result.Content switch
            {
                MonitoredRowEvidence.Content.Same => ContentEvidence.SameContent,
                MonitoredRowEvidence.Content.Changed => ContentEvidence.ContentChanged,
                _ => ContentEvidence.EvidenceUnavailable
            };
        }

        private static bool AlignedTextDomain(Rectangle current, Rectangle previous) =>
            current.IntersectsWith(previous) && Math.Abs(current.Top-previous.Top)<=1 && Math.Abs(current.Bottom-previous.Bottom)<=1 &&
            (Math.Abs(current.Left-previous.Left)<=1 || Math.Abs(current.Right-previous.Right)<=1);

        private Rectangle InCurrentViewport(Rectangle screenBounds, Rectangle sourceViewport)
        {
            if (!sourceViewport.IsEmpty && sourceViewport.Size == observedViewport.Size && !screenBounds.IsEmpty)
                screenBounds.Offset(observedViewport.X - sourceViewport.X, observedViewport.Y - sourceViewport.Y);
            return screenBounds;
        }

        private static bool WithinPixel(Rectangle a, Rectangle b) =>
            Math.Abs(a.Left-b.Left)<=1&&Math.Abs(a.Top-b.Top)<=1&&Math.Abs(a.Right-b.Right)<=1&&Math.Abs(a.Bottom-b.Bottom)<=1;

        private static bool SameFrame(Rectangle left, Rectangle right)
        {
            double dx = Math.Max(2, Math.Min(left.Width, right.Width) * .01);
            double dy = Math.Max(2, Math.Min(left.Height, right.Height) * .01);
            return Math.Abs(left.Left - right.Left) <= dx && Math.Abs(left.Right - right.Right) <= dx &&
                Math.Abs(left.Top - right.Top) <= dy && Math.Abs(left.Bottom - right.Bottom) <= dy;
        }

        // 2026-10-28 Steve Peng：供已確認空白裁切及同版晚回覆共用；輸入原／現座標域，輸出固定 ID 的當前相對範圍。
        // 只換算矩形，不更改內容、列序、快取記錄或持有影像；呼叫端須先確認同一來源及契約。
        private static void RebaseReplyGeometry(State state, Rectangle from, Rectangle to)
        {
            if (from == to) return;
            RectangleF MapArea(RectangleF area)
            {
                if (area.IsEmpty) return RectangleF.Empty;
                var mapped = Rectangle.Intersect(ProfileGeometry.ToScreen(area, from), to);
                return mapped.IsEmpty ? RectangleF.Empty : ProfileGeometry.ToRelative(mapped, to);
            }
            state.TranslationAreas = state.TranslationAreas?.Select(MapArea).ToArray();
            state.PanelParts = state.PanelParts?.Select(part => new TranslationPanel
                { Row = part.Row, Text = part.Text, Area = MapArea(part.Area) }).ToArray();
        }

        // 輸入為同一原圖內的新舊裁切；輸出獨立模板清單，Edges 只讀共享，不持有影像。
        private static List<CursorFeature> CursorFeaturesInCrop(IEnumerable<CursorFeature> features,Rectangle from,Rectangle to)
        {
            var result=new List<CursorFeature>();
            foreach(var saved in features)
            {
                var box=ProfileGeometry.ToScreen(new RectangleF(saved.X,saved.Y,saved.Width,saved.Height),from);
                if(!to.Contains(box))continue;
                var mapped=ProfileGeometry.ToRelative(box,to);
                result.Add(new CursorFeature{X=mapped.X,Y=mapped.Y,Width=mapped.Width,Height=mapped.Height,
                    Edges=saved.Edges,ColorGroup=saved.ColorGroup});
            }
            return result;
        }

        private static bool SameTrackedRegion(TranslationRegion saved, TranslationRegion candidate, Rectangle viewport)
        {
            var a=ProfileGeometry.ToScreen(saved.Bounds,viewport);var b=ProfileGeometry.ToScreen(candidate.Bounds,viewport);
            if(SceneRegionDetector.SimilarBounds(a,b))return true;
            if(!saved.TextOnlyDetection||!candidate.TextOnlyDetection)return false;
            var overlap=Rectangle.Intersect(a,b);
            return Math.Abs(a.Left-b.Left)<=Math.Max(a.Height,b.Height)*.5 && Math.Abs(a.Top-b.Top)<=Math.Min(a.Height,b.Height)*.5 &&
                (long)overlap.Width*overlap.Height >= Math.Min((long)a.Width*a.Height,(long)b.Width*b.Height)*.6;
        }

        private static bool SameTrackedRegion(State state, TranslationRegion candidate, Rectangle viewport)
            => (!state.ExpansionGuard.HasValue || ProfileGeometry.ToScreen(state.ExpansionGuard.Value,viewport)
                .Contains(ProfileGeometry.ToScreen(candidate.Bounds,viewport))) && SameTrackedRegion(state.Region,candidate,viewport);

        // 2026-10-04 Steve Peng：原本小於百分比門檻的變動一律多等 1.5 秒。
        // 現在僅暫存孤立圖形的閃動候選，返回原畫面才學習；持續變更只等區域的穩定時間。
        // 每區保留一份差異遮罩，接受、返回或停止後釋放，不累積影格。
        // ponytail: 第一次遇到慢速閃動可能仍送一次；學到相同位置及輪廓後才排除。
        private bool ConfirmSmallChange(State state, RegionChangeDetector.Feature feature, DateTimeOffset now)
        {
            bool persistent = false;
            if (state.PersistentChanges != null)
                for (int i = 0; i < state.PersistentChanges.Length; i++)
                {
                    if (state.Feature.Pixels[i] == feature.Pixels[i]) state.PersistentChanges[i] = 0;
                    persistent |= state.PersistentChanges[i] != 0;
                }
            if (!persistent)
            {
                state.PersistentChanges = new byte[feature.Pixels.Length];
                for (int i = 0; i < state.PersistentChanges.Length; i++)
                    if (state.Feature.Pixels[i] != feature.Pixels[i]) state.PersistentChanges[i] = 1;
                state.SmallChangeSince = now;
                state.BlinkFeature = feature;
                return false;
            }
            return (now - state.SmallChangeSince).TotalMilliseconds >= profile.StableMs;
        }

        public void InvalidateAll(string reason)
        {
            automaticPaintScope = null;
            captureUnavailable = false;
            allowedAutomaticStates.Clear();
            RefreshAutomaticIds();
            foreach (var state in states) InvalidateSource(state, reason);
            flight?.Revoke(reason == "已停止" || reason == "已暫停" ? "monitor_stopped" : "source_invalidated");
        }

        private void InvalidateSource(State state, string reason)
        {
            if (state.Feature == null && state.Image == null) return;
            state.Revision++;
            DiagnosticLog.Write("region.invalidated", new { game_id = profile.Id, region_id = state.Region.Id, revision = state.Revision,
                reason = reason == "已暫停" || reason == "已停止" ? reason :
                    reason?.StartsWith("遊戲比例") == true ? "viewport_aspect_changed" : "capture_suspended_or_failed" }, state.Operation);
            state.Feature = null;
            ResetEvidenceEpisode(state);
            SetObservationImage(state, null);
            state.RawFeature = null;
            state.PersistentChanges = null;
            state.Image?.Dispose();
            state.Image = null;
            state.Submitted = -1;
            state.ObservationHash = null; state.MatchingObservationCount = 0;
            Publish(state, null, reason, intent: DisplayIntent.ClearTranslation);
        }

        // 2026-11-08 Steve Peng：暫時無法擷取只撤顯示，不冒充換頁。恢復須先觀察乾淨新幀。
        public void SuspendCapture(string reason)
        {
            if (captureUnavailable) return;
            captureUnavailable = true;
            flight?.Revoke("capture_unavailable");
            foreach (var state in states.Where(s => s.Feature?.HasText == true && !s.Suspended))
            {
                state.Suspended = true;
                Publish(state, null, reason, intent: DisplayIntent.SuspendTranslation);
            }
        }

        private const int EvidenceDeadlineMs = 1500;
        private static bool EvidenceDeadlinePassed(State state, DateTimeOffset now) =>
            state.EvidencePendingSince.HasValue && (now - state.EvidencePendingSince.Value).TotalMilliseconds >= EvidenceDeadlineMs;

        private static void ResetEvidenceEpisode(State state)
        {
            state.EvidencePendingSince = null;
            state.PendingDialogueAddition = default;
            state.EvidenceCapture = -1;
            state.EvidenceObservations = state.EvidenceComparableAttempts = 0;
            state.EvidenceDegraded = false;
        }

        private void DegradeEvidence(State state, DateTimeOffset now, string reason)
        {
            if (state.EvidenceDegraded) return;
            state.EvidenceDegraded = true;
            if (reason == "deadline")
            {
                if (state.Region.AutomaticallyDetected) DetectionRefreshRequired = true;
                else
                {
                    locatedManualFrames.Remove(state.Region.Id);
                    nextManualSearch.Remove(state.Region.Id);
                }
            }
            LogEvidenceEpisode(state, reason, now);
            if (state.Suspended) return;
            state.Suspended = true;
            Publish(state, null, "原文字未能確認，暫停顯示", intent: DisplayIntent.SuspendTranslation);
        }


        private void LogEvidenceEpisode(State state, string phase, DateTimeOffset now) =>
            DiagnosticLog.Write("translation.evidence_episode", new { phase, region_id=state.Region.Id, revision=state.Revision,
                observation_capture_id=state.LastObservedCaptureId, anchor_capture_id=state.ObservationAnchorId,
                request_capture_id=flight?.State==state ? (long?)flight.RequestCaptureId : null,
                started=state.EvidencePendingSince, deadline_ms=EvidenceDeadlineMs, elapsed_ms=(now-state.EvidencePendingSince).GetValueOrDefault().TotalMilliseconds,
                observed_frames=state.EvidenceObservations, comparable_attempts=state.EvidenceComparableAttempts,
                last_new_observation=state.EvidenceCapture },state.Operation);

        // 2026-11-12 Steve Peng：回覆完成後在監看執行緒保存原請求，畫面稍後由 Pump 確認。
        internal void StoreCompletedWithoutPaint(DateTimeOffset now)
        {
            if (flight?.Task?.IsCompleted == true) Finish(now, allowPaint: false);
        }

        internal async Task CompletePendingAsync(DateTimeOffset now)
        {
            if (flight != null)
            {
                flight.Revoke("monitor_stopped");
                try { await flight.Task.ConfigureAwait(false); }
                catch (Exception) { /* Finish 記錄確切終態。 */ }
                Finish(now, allowPaint: false);
            }
            await Task.WhenAll(cacheWrites).ConfigureAwait(false);
        }

        // 每輪先核對新擷取，再讓當前畫面取得回貼資格。
        public void Pump(DateTimeOffset now, Bitmap sourceFrame = null, Rectangle? sourceViewport = null, long? sourceCaptureId = null)
        {
            if (lifetime.IsCancellationRequested) { InvalidateAll("已暫停"); return; }
            if (captureUnavailable) { StoreCompletedWithoutPaint(now); return; }
            while (cacheWrites.TryPeek(out var write) && write.IsCompleted) cacheWrites.Dequeue();
            if (BypassInitialCache)
            { foreach (var state in states.Where(s => s.Image != null)) initialCacheBypass.Add(state); BypassInitialCache = false; }
            foreach(var uncertain in states.Where(s=>!s.EvidenceDegraded&&EvidenceDeadlinePassed(s,now)))
            {
                DegradeEvidence(uncertain,now,"deadline");
                RecordDecision(uncertain,"source_evidence_degraded",now);
            }
            if (flight != null)
            {
                string progress=Interlocked.Exchange(ref flight.PendingProgress,null);
                if(progress!=null&&!flight.Cancellation.IsCancellationRequested)
                {
                    if(CanTranslate(flight.State)&&flight.State.Region.Enabled&&!flight.State.Suspended&&
                        flight.State.Revision==flight.Revision&&flight.State.VisibilityEpoch==flight.VisibilityEpoch)
                        Publish(flight.State,null,progress);
                }
                if (flight.Task.IsCompleted)
                    Finish(now);
            }
            if (sourceFrame != null && sourceViewport is { } viewport && sourceCaptureId is long capture &&
                viewport.Size == sourceFrame.Size && Interlocked.Exchange(ref presentationRefreshRequested, 0) != 0)
            {
                foreach (var state in states)
                {
                    if (state.LastCaptureId != capture || state.Lines?.Any(line => !string.IsNullOrWhiteSpace(line)) != true ||
                        !CanTranslate(state) || !state.Region.Enabled || state.Feature?.HasText != true ||
                        state.Suspended || state.ForegroundOccluded || state.EvidencePendingSince.HasValue ||
                        !CanUseLatestRows(state)) continue;
                    var crop = state.Bounds;
                    crop.Offset(-viewport.X, -viewport.Y);
                    if (!new Rectangle(Point.Empty, sourceFrame.Size).Contains(crop) || crop.Width <= 0 || crop.Height <= 0) continue;
                    using var current = sourceFrame.Clone(crop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using var buffer = new System.IO.MemoryStream();
                    current.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
                    state.SourcePng = buffer.ToArray();
                    Publish(state, null, state.LastStatus ?? "更新譯文呈現", intent: DisplayIntent.GeometryOnly);
                }
            }
            int scanStart = next;
            var ready = new List<State>();
            for (int offset = 0; offset < states.Count; offset++)
            {
                int index = (scanStart + offset) % states.Count;
                State state = states[index];
                if (state.ReaderCandidatePublished && (!CaptureReaderSources || !ReaderCandidateCurrent(state) || !ReaderRequiresConfirmation(state)))
                    PublishReaderCandidate(state, false);
                if (state.Region.AutomaticallyDetected && state.Decision?.Kind is not (RegionKind.Dialogue or RegionKind.Menu) &&
                    state.Decision?.TextSourceQualified!=true)
                {
                    RecordDecision(state, "classification_needs_manual", now);
                    // 幾何未能證明是文字時留診斷，不在遊戲圖案上畫分類警告。
                    if (state.Decision?.Reason == "ambiguous_item_slots" ||
                        state.Decision?.Reason == "type_evidence_insufficient" && state.Feature?.HasText == true &&
                        state.MatchingObservationCount >= 2 &&
                        (state.LastMatchingCapturedAt - state.FirstMatchingCapturedAt).TotalMilliseconds >= profile.StableMs)
                        PublishCheckStatus(state, state.Decision.Reason == "ambiguous_item_slots"
                            ? "正在確認選單｜列與欄未對齊"
                            : "正在確認版面｜對話或選單未確認");
                    continue;
                }
                if (state.ManualMenuConflictRows > 0)
                {
                    if (state.PumpReason!="manual_menu_layout_conflict")
                        Publish(state,null,$"畫面有 {state.ManualMenuConflictRows} 個選項，目前設定為 {state.Region.RowEdges.Count-1} 列。請確認選單列數。");
                    RecordDecision(state,"manual_menu_layout_conflict",now);
                    continue;
                }
                if (!CanUseLatestRows(state))
                {
                    RecordDecision(state,"waiting_for_current_row_comparison",now);
                    PublishCheckStatus(state, "正在確認原文字｜等待當前擷取核對");
                    continue;
                }
                if (state.ForegroundOccluded || state.EvidencePendingSince.HasValue)
                {
                    RecordDecision(state,state.ForegroundOccluded?"foreground_occluded":state.Suspended?"source_evidence_degraded":"checking_visible_source",now);
                    continue;
                }
                if (state.DeferredReply is { } reply)
                {
                    if (state.Revision != reply.Revision || state.VisibilityEpoch != reply.Epoch || state.Contract != reply.Contract)
                    {
                        state.DeferredReply = null;
                        if (state.Submitted == reply.Revision) state.Submitted = -1;
                    }
                    else if (CanTranslate(state) && state.Region.Enabled && !state.Suspended && state.Feature?.HasText == true &&
                        (state.LastCaptureId == reply.CaptureId || state.SourceEvidence is ContentEvidence.SameContent or ContentEvidence.DecorationOnly))
                    {
                        state.DeferredReply = null;
                        var from = state.Region.AutomaticallyDetected ? InCurrentViewport(reply.Bounds, reply.Viewport) :
                            new Rectangle(state.CaptureBounds.X + reply.Crop.X, state.CaptureBounds.Y + reply.Crop.Y, reply.Crop.Width, reply.Crop.Height);
                        RebaseReplyGeometry(state, from, state.Bounds);
                        Publish(state, reply.Lines, state.ResultOrigin == "completed_disk" ? "快取" : "已翻譯", reply.Provider, reply.Model);
                        continue;
                    }
                }
                if (state.BlockedMenuGeometry == (state.Revision, state.GeometryVersion))
                {
                    RecordDecision(state, "awaiting_visible_menu_geometry", now);
                    PublishCheckStatus(state, "正在確認選單｜欄範圍碰到框線");
                    continue;
                }
                if (!CanTranslate(state) || !state.Region.Enabled || state.Suspended || state.Image == null || state.Submitted == state.Revision || state.Failures >= 2 || now < state.RetryAt ||
                    state.Region.AutomaticallyDetected && (now - state.FirstSeen).TotalMilliseconds < profile.FrameConfirmMs)
                {
                    string decision = state.Image == null ? "no_text_image" : state.Submitted == state.Revision ? "already_submitted" :
                        state.Failures >= 2 ? "retry_limit" : now < state.RetryAt ? "retry_delay" :
                        "frame_confirmation";
                    RecordDecision(state, decision, now);
                    if (decision == "frame_confirmation")
                        PublishCheckStatus(state, "正在確認文字區域｜等待下一張圖");
                    continue;
                }
                // 2026-10-05 Steve Peng：原本已存譯文仍須等待完整 StableMs。相同文字至少再觀察一張、
                // 並經過一輪監看後才提前查 exact 快取；未命中仍等完整時間，不提前送出逐字顯示中的新頁。
                long stableStarted=Stopwatch.GetTimestamp();
                double stableMs = (state.LastMatchingCapturedAt - state.FirstMatchingCapturedAt).TotalMilliseconds;
                bool fullyStable = state.MatchingObservationCount >= 2 && stableMs >= profile.StableMs;
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node",new {action="translation.stability",capture_id=state.LastCaptureId,region_id=state.Region.Id,
                        revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(stableStarted).TotalMilliseconds,
                        outcome=fullyStable?"stable":"waiting",parameters=new {matching_observations=state.MatchingObservationCount,
                            observed_span_ms=stableMs,required_stable_ms=profile.StableMs,required_observations=2,
                            early_cache_span_ms=Math.Min(profile.StableMs,profile.PollIntervalMs),profile.FrameConfirmMs}},state.Operation);
                if (state.MatchingObservationCount < 2 || !fullyStable && stableMs < Math.Min(profile.StableMs, profile.PollIntervalMs))
                { WaitingStable(state, now); continue; }
                // 每版本只查一次磁碟；新游標特徵或成功晚回覆會使結果失效，不反覆掃描既有 PNG。
                var cacheTimer=Stopwatch.StartNew();
                bool forceTranslation = initialCacheBypass.Contains(state);
                if (state.CacheRevision!=state.Revision || state.CacheCursorCount!=state.Region.CursorFeatures.Count ||
                    state.CacheGeometryVersion!=state.GeometryVersion)
                {
                    var rows=state.CurrentRows??state.ObservationRows;
                    string policy=TranslationCache.SourcePolicyFor(state.Region);
                    bool SameResizedSource(CacheItem record)
                    {
                        if (!state.Region.AutomaticallyDetected || state.Region.Kind!=RegionKind.Dialogue || record.Lines?.Count!=1 ||
                            state.Decision?.Kind!=RegionKind.Dialogue || state.CurrentGeometry?.AcceptedSourcesCovered!=true ||
                            state.Region.UnconfirmedSourceAreas?.Count is > 0 ||
                            MonitoredRowEvidence.CompareResizedParagraph(record.SourceRows,rows,record.SourceViewportSize,
                                observedViewport.Size,state.Region.SmallChangeFraction) is not { } proof)
                            return false;
                        DiagnosticLog.Write("cache.viewport_match",new {region_id=state.Region.Id,capture_id=state.LastCaptureId,
                            previous=record.SourceViewportSize,current=observedViewport.Size,proof.Reason,proof.Difference},state.Operation);
                        return true;
                    }
                    var battlePanel = DamagePanel(state.Bounds, state.Viewport);
                    Func<CacheItem, bool> matchDamage = null;
                    if (state.Region is { AutomaticallyDetected: true, Kind: RegionKind.Dialogue } &&
                        rows?.Rows.Length == 1 && profile.BattleDigitGlyphs?.Count >= 2)
                        matchDamage = record =>
                        {
                            var template = DamageTemplate(record);
                            var split = BattleDamage.Match(template, rows, battlePanel, profile.BattleDigitGlyphs, state.Region.SmallChangeFraction);
                            if (split == null) return false;
                            DiagnosticLog.Write("cache.damage_match", new { region_id = state.Region.Id,
                                capture_id = state.LastCaptureId, original = record.SourceLines[0],
                                current_number = split.Value, protected_bounds = split.Number }, state.Operation);
                            return true;
                        };
                    state.CacheHit = forceTranslation ? null : cache.Reverse().FirstOrDefault(record =>
                        record.SourceRows!=null && TranslationCache.CompatibleRows(record,state.Region,state.Feature,policy) &&
                        (record.BattlePanel.HasValue && matchDamage != null
                            ? matchDamage(record)
                            : TranslationCache.MatchRows(record.SourceRows,rows,state.Region,"memory",state.Operation) || SameResizedSource(record)));
                    state.CacheSource = state.CacheHit!=null ? "memory" : "disk";
                    if (!forceTranslation && rows!=null)
                        state.CacheHit ??= diskCache?.Read(state.Region,state.Feature,state.InkEvidence,state.MappingEvidence,state.Operation,rows,matchDamage);
                    state.CacheRevision=state.Revision;
                    state.CacheCursorCount=state.Region.CursorFeatures.Count;
                    state.CacheGeometryVersion=state.GeometryVersion;
                }
                var hit = state.CacheHit;
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node",new {action="translation.cache_lookup",capture_id=state.LastCaptureId,region_id=state.Region.Id,
                        revision=state.Revision,elapsed_ms=cacheTimer.Elapsed.TotalMilliseconds,outcome=hit==null?"miss":"hit",
                        parameters=new {layer=state.CacheSource,force_translation=forceTranslation,fully_stable=fullyStable,
                            cache_revision=state.CacheRevision,cursor_count=state.Region.CursorFeatures.Count,has_ink=state.InkEvidence!=null,
                            has_mapping=state.MappingEvidence!=null}},state.Operation);
                if (!fullyStable && hit == null)
                { WaitingStable(state, now); continue; }
                if (hit == null && cacheWrites.Count >= MaxPendingCacheWrites)
                {
                    RecordDecision(state, "waiting_for_cache_write_capacity", now);
                    PublishCheckStatus(state, "尚未送出｜等待前一筆快取存檔");
                    continue;
                }
                if (hit == null && flight != null)
                {
                    var comparison=state.InflightMatch;
                    if (comparison.Work!=flight || comparison.Revision!=state.Revision || comparison.Geometry!=state.GeometryVersion)
                    {
                        bool same=!forceTranslation && state.Contract==flight.RowContract &&
                            (state.Region.ColumnEdges?.Count??2)==(flight.RegionAtDispatch.ColumnEdges?.Count??2) &&
                            TranslationCache.MatchRows(flight.SourceRows,state.CurrentRows??state.ObservationRows,state.Region,"inflight",state.Operation);
                        state.InflightMatch=(flight,state.Revision,state.GeometryVersion,same);
                        if(same) DiagnosticLog.Write("translation.inflight_reused",new {region_id=state.Region.Id,
                            revision=state.Revision, request_revision=flight.Revision},flight.Operation);
                    }
                    bool reused=state.InflightMatch.Matches;
                    RecordDecision(state,reused?"waiting_same_source_request":"cache_miss_waiting_previous_request",now);
                    Publish(state,null,reused?"翻譯中：等待同一正文回覆":"翻譯中：等待前一個請求完成");
                    continue;
                }
                var plan = PlanSource(state, out var sourceProblem);
                if (plan == null)
                {
                    RecordDecision(state, "source_plan_rejected", now);
                    DiagnosticLog.Write("translation.source_plan_rejected",new {region_id=state.Region.Id,
                        text_revision=state.Revision,frame_id=state.LastCaptureId,source_problem=sourceProblem},state.Operation);
                    PublishCheckStatus(state, "尚未送出｜" + sourceProblem);
                    continue;
                }
                // 原始外框預覽獨立於 LLM 成功與否；每版本最多嘗試一次，不累積監看影格或失敗日誌。
                if (diskCache != null && !state.Region.AutomaticallyDetected && state.PreviewRevision != state.Revision)
                {
                    state.PreviewRevision = state.Revision;
                    if (diskCache.SavePreview(state.Region, state.Image)) previewSaved?.Invoke(state.Region);
                }
                if (hit != null)
                {
                    DiagnosticLog.Write("translation.cache_hit", new { game_id = profile.Id, region_id = state.Region.Id,
                        revision = state.Revision, source = state.CacheSource, sent_to_llm = false, provider = hit.ProviderName, model = hit.ModelName,
                        stable_ms = stableMs, early = !fullyStable,source_capture_id=state.LastCaptureId,geometry_version=state.GeometryVersion,
                        matching_observations=state.MatchingObservationCount,has_text=state.Feature.HasText,suspended=state.Suspended,
                        source_ink=state.InkEvidence,source_mapping=state.MappingEvidence,record_source_ink=hit.SourceInk,record_source_mapping=hit.SourceMapping,
                        source_policy_equal=hit.SourcePolicy==TranslationCache.SourcePolicyFor(state.Region) }, state.Operation);
                    DiagnosticLog.Write("cache.lookup",new {region_id=state.Region.Id,cache_lookup_ms=cacheTimer.Elapsed.TotalMilliseconds,hit=true},state.Operation);
                    state.Submitted = state.Revision;
                    Publish(state,null,"找到快取譯文，準備回貼");
                    SetObservationImage(state, state.Image);
                    state.TranslationAreas = plan.Areas;
                    state.AutomaticRowCount = 0;
                    state.LlmMetrics = null;
                    state.PanelParts = MapCachedPanels(hit, plan.Areas, state.Feature.SafeAreas??state.Feature.TextAreas);
                    state.ResultReadyTimestamp = Stopwatch.GetTimestamp();
                    state.ResultOrigin = state.CacheSource + "_source";
                    // 2026-10-09 Steve Peng：命中只重用譯文，以當頁幾何顯示；不把新圖另存到舊特徵名下。
                    state.SourceLines = hit.SourceLines ?? diskCache?.ReadSourceLines(hit);
                    hit.SourceLines = state.SourceLines;
                    state.DamageTemplate = DamageTemplate(hit);
                    Publish(state, hit.Lines, "快取", hit.ProviderName, hit.ModelName);
                    continue; // 快取不等待前一個 API，也不必每個區域多等一輪監看。
                }
                if (BatchReadyRegions) { ready.Add(state); continue; }
                next = (index + 1) % states.Count;
                var sourceAreas = plan.Areas;
                var requestBounds = plan.Bounds;
                RecordDecision(state, "cache_miss_ready", now);
                // 2026-10-16 Steve Peng：手動對話也只截完整文字區塊；整個內框可能含頭像，不再強制送出整個面板。
                var requestCrop = requestBounds;
                requestCrop.Offset(-state.Bounds.X, -state.Bounds.Y);
                state.Submitted = state.Revision;
                Publish(state, null, state.Region.Kind == RegionKind.Menu && state.Region.ColumnEdges.Count > 2 && plan.MenuAtlasParts == null
                    ? "正在擷取與處理截圖｜按欄裁切"
                    : "正在擷取與處理截圖");
                SetObservationImage(state, state.Image);
                // 2026-10-13 Steve Peng：原先送完整 ROI 及遠距區塊外接矩形；只裁當段原文字，保留整段上下文。
                // 原圖基準仍供定位；穩定比例用文字遮罩，請求裁圖只存活至 SendAsync 結束。
                long cropStarted=Stopwatch.GetTimestamp();
                // 2026-10-29 Steve Peng：分析用清孔矩形曾抹掉送圖中的游標及可能的淡字邊緣。
                // 送圖只從同一 frame 原始 RGB 裁切；分析與快取仍使用既有獨立遮罩，不回填背景或舊影格。
                var originalCrop = new Rectangle(state.TextCrop.X + requestCrop.X, state.TextCrop.Y + requestCrop.Y,
                    requestCrop.Width, requestCrop.Height);
                var image = state.Image.Clone(originalCrop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                double cropCopyMs=Stopwatch.GetElapsedTime(cropStarted).TotalMilliseconds;
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node",new {action="translation.crop",capture_id=state.LastCaptureId,region_id=state.Region.Id,
                        revision=state.Revision,elapsed_ms=cropCopyMs,outcome="completed",parameters=new {original_crop=originalCrop,
                            request_bounds=requestBounds,input_width=image.Width,input_height=image.Height,source="original_rgb"}},state.Operation);
                // 當頁的列槽及類型是請求契約；換頁重辨識不可改動晚回覆的解析或快取位置。
                var dispatchRegion = CloneRegion(state.Region);
                flight = new Flight { State = state, Revision = plan.Revision, Bounds = state.Bounds, Viewport = observedViewport,
                    CaptureBounds=state.CaptureBounds, Feature=state.Feature, RawFeature=state.RawFeature,
                    SourceRows=state.ObservationRows, SourceMetrics=state.SourceMetrics, ReplaceCache=forceTranslation,
                    RequestCaptureId = plan.CaptureId, RequestGeometryVersion = state.GeometryVersion, VisibilityEpoch = state.VisibilityEpoch,
                    SourceInk=state.InkEvidence,SourceMapping=state.MappingEvidence,SourceCrop=state.TextCrop,
                    RowContract=state.Contract, WrappedValue=state.Decision?.WrappedValue,
                    Operation = state.Operation, RegionAtDispatch = dispatchRegion,
                    RequestBounds = requestBounds,CropCopyMs=cropCopyMs, SourceAreas = sourceAreas,
                    MenuAtlasParts=plan.MenuAtlasParts,RequestAreas = RequestAreas(state, requestBounds, sourceAreas) };
                dispatchRegion.RequestAreas = flight.RequestAreas;
                // 2026-11-30 Steve Peng：可信文字可以使用段落傳輸，但不能把未分類來源改成對話。
                // RegionAtDispatch 保留送出時的來源角色供 Finish 與快取核對；既有 RequestRegion 保存傳輸快照。
                var requestRegion=dispatchRegion;
                if(dispatchRegion.Kind==RegionKind.Unclassified && state.Decision?.TextSourceQualified==true)
                {
                    requestRegion=CloneRegion(dispatchRegion);
                    requestRegion.Kind=RegionKind.Dialogue;
                    requestRegion.RequestAreas=flight.RequestAreas;
                }
                Volatile.Write(ref lastLocalVisionCrop, $"RegionId={state.Region.Id}; CropBounds={requestBounds}; OverlayLayoutBounds={state.Bounds}（分欄子圖詳見重播）");
                DiagnosticLog.Write("translation.dispatch", new { game_id = profile.Id, region_id = state.Region.Id,
                    revision = state.Revision, reason = state.Failures == 0 ? "stable_text_cache_miss" : "retry_after_failure",
                    stable_ms = stableMs, observations = state.MatchingObservationCount, capture_id = state.LastCaptureId,
                    geometry_version = state.GeometryVersion, failures = state.Failures }, flight.Operation);
                if (diskCache != null) flight.RecordedImage = (Bitmap)state.Image.Clone();
                if (CaptureReaderSources)
                { flight.ReaderPng = ReaderSnapshot(state); flight.ReaderCaptureId = state.ImageCaptureId;
                    flight.CapturedAt = state.LastMatchingCapturedAt; }
                Publish(state, null, "翻譯中：等待送出");
                var dispatched = flight;
                dispatched.StopBeforeSend = lifetime.Register(() => dispatched.Revoke("monitor_stopped"));
                dispatched.Task = SendAsync(image, requestRegion, state.MenuWireFringe, dispatched.Cancellation.Token);
                // 2026-11-01 Steve Peng：HTTP結束不等於整個SendAsync完成；只在實際Task完成後記單調時鐘。
                // 同步continuation只寫診斷時戳，不讀寫controller來源、不Finish、不publish，仍由原owner接收。
                _ = dispatched.Task.ContinueWith(task =>
                {
                    long ready = Stopwatch.GetTimestamp();
                    Volatile.Write(ref dispatched.ReadyTimestamp, ready);
                    DiagnosticLog.Write("translation.ready", new {region_id=dispatchRegion.Id,request_revision=dispatched.Revision,
                        request_capture_id=dispatched.RequestCaptureId,ready_timestamp=ready,stopwatch_frequency=Stopwatch.Frequency,
                        task_status=task.Status.ToString(),automatically_detected=dispatchRegion.AutomaticallyDetected,
                        kind=dispatchRegion.Kind.ToString(),marker="completed_task_observed"},dispatched.Operation);
                },CancellationToken.None,TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
            }
            if (ready.Count > 0) StartReadyBatch(ready, now, sourceFrame, sourceViewport, sourceCaptureId);
        }

        // 2026-10-13 Steve Peng：遠距段落合併會送背景及其他字；沿用單一請求槽，依原排程逐段送圖。
        private void StartReadyBatch(List<State> ready, DateTimeOffset now, Bitmap sourceFrame, Rectangle? sourceViewport, long? sourceCaptureId)
        {
            var state = ready.FirstOrDefault(CanTranslate);
            if (state != null) StartSingleReady(state, now);
        }

        // 2026-10-13 Steve Peng：以本機完整 source ink 定位固定 ID，空白列保留 Empty；圖片 clone 在呼叫內釋放。
        // 2026-10-31 Steve Peng：S3 補來源裁圖父節點時間；不省略前置圖元分析副本，也不改來源／回貼範圍。
        private IReadOnlyList<RectangleF> SourceAreas(State state, Bitmap observation = null)
        {
            long started=Stopwatch.GetTimestamp();
            var original=observation??state.Image;
            using var source = TextWithoutGraphics(state,original);
            void LogAreas(IReadOnlyList<RectangleF> selected)
            {
                if(DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("analysis.node",new {action="source.upload_areas",capture_id=state.LastCaptureId,
                        region_id=state.Region.Id,revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        outcome="completed",parameters=new {input_width=source.Width,input_height=source.Height,
                            input_format=source.PixelFormat.ToString(),kind=state.Region.Kind.ToString(),
                            automatically_detected=state.Region.AutomaticallyDetected,source_areas=selected,
                            copy_policy="owned_analysis_then_clone"}},state.Operation);
            }
            // 2026-10-24 Steve Peng：逐字帶歸入舊面板格子曾製造空首項；選單改先取每欄完整文字。
            // 查詢副本只用一列取得整欄，再按原設定 N 列平均分配貼回槽；原設定、影格及圖元資料不變。
            if (state.Region.VerifiedPanelRole!=PanelFieldRole.None &&
                state.Region.DetectorSafeAreas is { Count:>0 } verifiedFields)
            {
                // 同一段正文只給一個回覆槽。逐行筆畫仍由 DetectorSafeAreas 限定畫權。
                var fields = state.Region.VerifiedPanelRole is PanelFieldRole.DialogueBody or PanelFieldRole.StatusColumn
                    ? new[] { verifiedFields.Aggregate(RectangleF.Union) }
                    : verifiedFields.OrderBy(a=>state.Region.VerifiedPanelRole is PanelFieldRole.VerticalOptions or PanelFieldRole.StatusLabels?a.Top:a.Left).ToArray();
                LogAreas(fields);
                return fields;
            }
            if(state.Region.Kind==RegionKind.Menu)
            {
                int rowCount=state.Region.RowEdges.Count-1,columnCount=state.Region.ColumnEdges.Count-1;
                if (ShopPanelLayout.IsAdaptive(state.Region))
                {
                    // The complete safe name rectangle is already the source crop. Keep that rectangle for every slot.
                    var items = TextRegionMap.MenuCells(state.Region);
                    LogAreas(items);
                    return items;
                }
                if((state.Region.AutomaticallyDetected || state.Decision is { Source: "RegisteredGrid" } layout &&
                    layout.CaptureId == state.LastObservedCaptureId) && state.Decision?.MenuItems is { } detectedItems)
                {
                    LogAreas(detectedItems);
                    return detectedItems;
                }
                if(rowCount==1 && columnCount>1 && !state.Region.AutomaticallyDetected)
                {
                    var items=HorizontalMenuItems(source,state.Region,columnCount);
                    LogAreas(items);
                    return items;
                }
                if (!state.Region.AutomaticallyDetected && !state.Region.ShopItemNames && rowCount > 1 && columnCount > 2)
                {
                    var measuredSlots = TextRegionMap.SourceTextAreas(source, state.Region,
                        state.Feature.SafeAreas ?? state.Feature.TextAreas, protectedAreas: state.CursorAreas,
                        sourceFeature: state.Feature, monitored: true);
                    if (measuredSlots.Any(slot => slot.IsEmpty) && measuredSlots.Any(slot => !slot.IsEmpty))
                    {
                        var cells = TextRegionMap.MenuCells(state.Region);
                        var evidence = MonitoredRowEvidence.Read(original, state.TextCrop, Point.Empty, null, null,
                            state.Region.BackgroundTolerance);
                        var body = new Rectangle(Point.Empty, source.Size);
                        // 實體行可跨舊格線。以行中心確認對應的槽位，避免把跨界字的下緣算成新項目，
                        // 也不會把落在同一槽的兩個獨立字列簡化成一列。
                        if (evidence != null && Enumerable.Range(0, columnCount).All(PhysicalRowsMatch))
                        {
                            LogAreas(measuredSlots);
                            return measuredSlots;
                        }

                        bool PhysicalRowsMatch(int column)
                        {
                            int populated = Enumerable.Range(0, rowCount).Count(row => !measuredSlots[row * columnCount + column].IsEmpty);
                            if (populated == rowCount) return true;
                            var first = ProfileGeometry.ToScreen(cells[column], body);
                            if (populated == 0)
                                return MenuCellBackground(evidence, new Rectangle(first.X, 0, first.Width, body.Height),
                                    state.Region.BackgroundTolerance);
                            var ink = new byte[first.Width * body.Height];
                            for (int y = 0; y < body.Height; y++)
                                for (int x = 0; x < first.Width; x++)
                                    if (Math.Abs((int)evidence.Ink[y * body.Width + first.Left + x]) >= evidence.Contrast * 2)
                                        ink[y * first.Width + x] = 1;
                            var rows = SceneRegionDetector.TextRows(new RegionChangeDetector.Feature
                                { Width = first.Width, Height = body.Height, Pixels = ink, HasText = true });
                            var height = rows.Select(row => row.Height).Order().ElementAtOrDefault(rows.Count / 2);
                            // 沿用正文判斷使用的相對字高下限，濁點等短帶只影響列數，不從原圖移除。
                            var bodyRows = rows.Where(row => row.Height >= height * .6).ToArray();
                            DiagnosticLog.Write("source.registered_grid_rows", new { state.Region.Id, capture_id = state.LastCaptureId,
                                column, rows, bodyRows, populated }, state.Operation);
                            return bodyRows.Length == populated && bodyRows.All(row => Enumerable.Range(0, rowCount).Any(slot =>
                            {
                                int index = slot * columnCount + column;
                                return !measuredSlots[index].IsEmpty &&
                                    ProfileGeometry.ToScreen(cells[index], body).Contains(first.Left, row.Top + row.Height / 2);
                            }));
                        }
                    }
                }
                var columnRegion=CloneRegion(state.Region);columnRegion.RowEdges=new List<float>{0,1};
                var columns=TextRegionMap.SourceTextAreas(source,columnRegion,state.Feature.SafeAreas??state.Feature.TextAreas,
                    protectedAreas:state.CursorAreas,sourceFeature:state.Feature,monitored:true);
                var result=new RectangleF[rowCount*columnCount];var client=new Rectangle(Point.Empty,source.Size);
                var aligned=columns.Select(a=>a.IsEmpty?Rectangle.Empty:ProfileGeometry.ToScreen(a,client)).ToArray();
                var blank=new bool[result.Length];

                // 2026-11-14 Steve Peng：登錄雙欄的短欄不能被緊裁後再塞滿 N 項。
                // 只在整欄未達共同末列時，從同一張未去圖元的原圖確認設定槽保留的空白。
                if(profile.MenuTransport==MenuTransportMode.PerColumn&&columnCount==2&&rowCount>=4&&aligned.All(box=>!box.IsEmpty))
                {
                    int top=aligned.Min(box=>box.Top),bottom=aligned.Max(box=>box.Bottom);
                    int halfSlot=(bottom-top)/(2*rowCount);
                    if(halfSlot>0&&aligned.Any(box=>box.Bottom<bottom-halfSlot||box.Top>top+halfSlot))
                    {
                        var evidence=MonitoredRowEvidence.Read(original,state.TextCrop,Point.Empty,null,null,state.Region.BackgroundTolerance);
                        var cellAreas=TextRegionMap.MenuCells(state.Region);
                        var bodies=TextRegionMap.SourceTextAreas(source,state.Region,state.Feature.SafeAreas??state.Feature.TextAreas,
                            protectedAreas:state.CursorAreas,sourceFeature:state.Feature,monitored:true)
                            .Select(a=>a.IsEmpty?Rectangle.Empty:ProfileGeometry.ToScreen(a,client)).ToArray();
                        for(int i=0;i<result.Length;i++)
                        {
                            var box=aligned[i%columnCount];int row=i/columnCount;
                            int leading=top+(int)Math.Round((double)row*(bottom-top)/rowCount);
                            int trailing=top+(int)Math.Round((double)(row+1)*(bottom-top)/rowCount);
                            var cell=ProfileGeometry.ToScreen(cellAreas[i],client);
                            var bodySlot=Rectangle.Intersect(cell,Rectangle.FromLTRB(box.Left,leading,box.Right,trailing));
                            if(leading+halfSlot>=box.Bottom||trailing-halfSlot<=box.Top)
                                blank[i]=bodies[i].IsEmpty&&evidence!=null&&MenuCellBackground(evidence,bodySlot,state.Region.BackgroundTolerance);
                        }
                        if(TextRegionMap.HasSparseMenuColumns(blank.Length,i=>blank[i])&&
                            Enumerable.Range(0,result.Length).Where(i=>!blank[i]).All(i=>
                            {
                                var box=aligned[i%columnCount];int row=i/columnCount;
                                int center=top+(int)Math.Round((row+.5)*(bottom-top)/rowCount);
                                return center>=box.Top&&center<box.Bottom;
                            }))
                        {
                            var known=state.CursorAreas.Concat(state.Region.MatchedGraphics??Array.Empty<RectangleF>())
                                .Select(a=>ProfileGeometry.ToScreen(a,client)).Where(g=>!g.IsEmpty).Distinct().ToArray();
                            var foreground=new RegionChangeDetector.Feature {Width=client.Width,Height=client.Height,
                                Pixels=evidence.Ink.Select(ink=>ink!=0?(byte)1:(byte)0).ToArray()};
                            var components=RegionChangeDetector.Components(foreground).Select(points=>
                                (Points:points,Bounds:RegionCursorAnalysis.ComponentBounds(points))).ToArray();
                            for(int i=0;i<bodies.Length;i++)
                            {
                                if(blank[i]||bodies[i].IsEmpty)continue;
                                var box=Rectangle.Intersect(bodies[i],ProfileGeometry.ToScreen(cellAreas[i],client));
                                var body=Rectangle.Empty;
                                foreach(var part in components)
                                {
                                    if(!box.Contains(part.Bounds.Left+part.Bounds.Width/2,part.Bounds.Top+part.Bounds.Height/2))continue;
                                    if(known.Any(part.Bounds.IntersectsWith)&&
                                        part.Points.Count(point=>known.Any(g=>g.Contains(point)))*2>=part.Points.Count)continue;
                                    var inside=Rectangle.Intersect(box,part.Bounds);
                                    body=body.IsEmpty?inside:Rectangle.Union(body,inside);
                                }
                                if(!body.IsEmpty)result[i]=ProfileGeometry.ToRelative(body,client);
                            }
                            if(Enumerable.Range(0,result.Length).All(i=>blank[i]==result[i].IsEmpty))
                            {
                                DiagnosticLog.Write("source.menu_empty_slots",new {region_id=state.Region.Id,capture_id=state.LastCaptureId,
                                    columns=aligned,blank_slots=Enumerable.Range(0,blank.Length).Where(i=>blank[i]).ToArray()},state.Operation);
                                LogAreas(result);return result;
                            }
                            Array.Clear(result);
                        }
                    }
                }
                for(int column=0;column<columnCount;column++)
                {
                    if(columns[column].IsEmpty)continue;
                    var bounds=aligned[column];
                    if(bounds.Height<rowCount)continue;
                    for(int row=0;row<rowCount;row++)
                        result[row*columnCount+column]=ProfileGeometry.ToRelative(Rectangle.FromLTRB(bounds.Left,
                            bounds.Top+(int)Math.Round((double)row*bounds.Height/rowCount),bounds.Right,
                            bounds.Top+(int)Math.Round((double)(row+1)*bounds.Height/rowCount)),client);
                }
                LogAreas(result);return result;
            }
            var areas = TextRegionMap.SourceTextAreas(source, state.Region, state.Feature.SafeAreas ?? state.Feature.TextAreas,
                protectedAreas: state.CursorAreas, sourceFeature: state.Feature, monitored: true);
            // 待確認來源只擴本次單段原圖，不成為新文字列或可畫範圍；多欄歸屬不明時維持原分欄。
            if(state.Region.AutomaticallyDetected&&areas.Count==1&&!areas[0].IsEmpty&&state.Region.UnconfirmedSourceAreas?.Count>0)
                areas=new[]{state.Region.UnconfirmedSourceAreas.Prepend(areas[0]).Aggregate(RectangleF.Union)};
            LogAreas(areas);
            return areas;
        }

        // 2026-11-03 Steve Peng：單列多欄的等分線曾切開字。用同幀完整行的實際留白決定項目邊界；
        // 分隔數不符就要求補正，原圖不受分析影響，也不以固定像素或遊戲名稱決定邊界。
        private static RectangleF[] HorizontalMenuItems(Bitmap source,TranslationRegion region,int count)
        {
            var map=new TextPanelMap(source,region.BackgroundTolerance);
            var background=Form1.SampleProfilePanelColor(source);
            var domain=new Rectangle(Point.Empty,source.Size);
            var columns=new int[source.Width];
            var foreground=new bool[checked(source.Width*source.Height)];
            int top=source.Height,bottom=0;
            for(int y=0;y<source.Height;y++)
            {
                int ink=0;
                for(int x=0;x<source.Width;x++)
                {
                    var color=map.Pixel(x,y);
                    if(Math.Max(Math.Abs(color.R-background.R),Math.Max(Math.Abs(color.G-background.G),Math.Abs(color.B-background.B)))
                        <=region.BackgroundTolerance)continue;
                    foreground[y*source.Width+x]=true;
                    ink++;
                }
                if(ink<Math.Max(4,source.Width/100) ||
                    (y<source.Height/10||y>=source.Height-source.Height/10)&&ink>=source.Width*.85)continue;
                top=Math.Min(top,y);
                bottom=y+1;
            }
            if(bottom<=top)return Array.Empty<RectangleF>();
            for(int y=top;y<bottom;y++)
                for(int x=0;x<source.Width;x++)
                    if(foreground[y*source.Width+x])columns[x]++;
            // 只追蹤從圖緣連進來的長直線及同線反鋸齒邊。第一段空白後的字形不屬於外框。
            foreach(int edge in new[]{0,source.Width-1})
            {
                if(Enumerable.Range(0,source.Height).Count(y=>foreground[y*source.Width+edge])<source.Height*.85)continue;
                int direction=edge==0?1:-1;
                bool ContinuesFrame(int x) => top>0 && bottom<source.Height &&
                    Enumerable.Range(0,top).Count(y=>foreground[y*source.Width+x])>=top*.45 &&
                    Enumerable.Range(bottom,source.Height-bottom).Count(y=>foreground[y*source.Width+x])>=(source.Height-bottom)*.45;
                for(int x=edge;x>=0&&x<source.Width&&ContinuesFrame(x);x+=direction)
                    columns[x]=0;
            }
            int gap=Math.Max(2,(bottom-top)/2);
            var groups=new List<Rectangle>();
            int left=-1,right=-1;
            for(int x=0;x<columns.Length;x++)
            {
                if(columns[x]==0)continue;
                if(left<0 || x-right>gap)
                {
                    if(left>=0)groups.Add(Rectangle.FromLTRB(left,top,right,bottom));
                    left=x;
                }
                right=x+1;
            }
            if(left>=0)groups.Add(Rectangle.FromLTRB(left,top,right,bottom));
            DiagnosticLog.Write("source.horizontal_items",new{width=source.Width,height=source.Height,top,bottom,gap,groups,expected=count});
            if(groups.Count!=count)return Array.Empty<RectangleF>();
            return groups.Select(group=>ProfileGeometry.ToRelative(
                Rectangle.Intersect(Rectangle.Inflate(group,1,1),domain),domain)).ToArray();
        }

        // 2026-10-24 Steve Peng：原本先裁請求再清孔，且來源定位與請求準備沒有共用已排除的文字圖。
        // 輸入為本次原圖、內框與已確認圖元孔；輸出先排除圖元的內框副本，再由呼叫端緊裁文字。
        // Bitmap 由呼叫端釋放；原始影格、使用者圖元樣本及正式設定不變，沒有跨影格共用 buffer。
        private static Bitmap TextWithoutGraphics(State state, Bitmap original)
        {
            long started=Stopwatch.GetTimestamp();
            var source = original.Clone(state.TextCrop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            long copied=Stopwatch.GetTimestamp();
            var client = new Rectangle(Point.Empty, source.Size);
            using var graphics = Graphics.FromImage(source);
            using var background = new SolidBrush(Color.FromArgb(state.Region.PanelColorArgb));
            foreach (var area in state.Region.IgnoreAreas.Concat(state.Region.MatchedGraphics ?? Array.Empty<RectangleF>()).Concat(state.CursorAreas))
                graphics.FillRectangle(background, Rectangle.Intersect(ProfileGeometry.ToScreen(area, client), client));
            long completed=Stopwatch.GetTimestamp();
            if(DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("analysis.node",new {action="source.analysis_copy",capture_id=state.LastCaptureId,
                    region_id=state.Region.Id,revision=state.Revision,elapsed_ms=Stopwatch.GetElapsedTime(started,completed).TotalMilliseconds,
                    outcome="completed",parameters=new {crop=state.TextCrop,input_format=original.PixelFormat.ToString(),
                        output_format=source.PixelFormat.ToString(),input_width=source.Width,input_height=source.Height,
                        clone_count=1,copy_ms=Stopwatch.GetElapsedTime(started,copied).TotalMilliseconds,
                        graphic_mask_ms=Stopwatch.GetElapsedTime(copied,completed).TotalMilliseconds,
                        ignore_count=state.Region.IgnoreAreas.Count,matched_graphic_count=state.Region.MatchedGraphics?.Count??0,
                        cursor_count=state.CursorAreas.Count,
                        owner="source_areas_caller",scope="analysis_only"}},state.Operation);
            return source;
        }

        private IReadOnlyList<RectangleF> RequestAreas(State state, Rectangle request, IReadOnlyList<RectangleF> areas = null)
            => (areas ?? SourceAreas(state)).Select(a => a.IsEmpty ? RectangleF.Empty :
                ProfileGeometry.ToRelative(ProfileGeometry.ToScreen(a, state.Bounds), request)).ToArray();

        // 2026-10-13 Steve Peng：JSON 不保存當次匹配洞及自動資格；每次跨請求／UI 快照明確複製，避免遮罩和快取政策遺失。
        private static TranslationRegion CloneRegion(TranslationRegion region)
        {
            var copy = JsonConvert.DeserializeObject<TranslationRegion>(JsonConvert.SerializeObject(region),
                new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
            copy.MatchedGraphics = region.MatchedGraphics?.ToArray();
            copy.UnconfirmedSourceAreas = region.UnconfirmedSourceAreas?.ToArray();
            copy.RecoveredDetectorText = region.RecoveredDetectorText;
            copy.HasAssociatedShortText = region.HasAssociatedShortText;
            copy.AssociatedNameOnly = region.AssociatedNameOnly;
            copy.VerifiedPanelRole = region.VerifiedPanelRole;
            copy.PanelOptionCursor = region.PanelOptionCursor;
            copy.HeadingMargin = region.HeadingMargin;
            copy.ConfirmedPaintAreas = region.ConfirmedPaintAreas?.ToArray();
            copy.CorroboratedPaintBounds = region.CorroboratedPaintBounds?.ToArray();
            copy.RegisteredGridRows = region.RegisteredGridRows;
            copy.AutomaticTextScore = region.AutomaticTextScore;
            copy.AutomaticCachePolicy = region.AutomaticCachePolicy;
            copy.RegisteredPanelColorArgb = region.RegisteredPanelColorArgb;
            return copy;
        }

        private void StartSingleReady(State state, DateTimeOffset now)
        {
            // 上限不適合合併時沿用原單區流程；只暫時關閉本輪合併，不更改使用者設定。
            bool enabled = BatchReadyRegions;
            BatchReadyRegions = false;
            next = states.IndexOf(state);
            try { Pump(now); }
            finally { BatchReadyRegions = enabled; }
        }

        // 2026-10-06 Steve Peng：原本 HTTP continuation 直接枚舉可變 members；改用單一最新進度槽。
        // 背景只寫字串，Pump 在監看擁有者執行緒讀取及套用；不建立無界事件佇列。
        public void ReportProgress(string regionId, string status)
        {
            var active = Volatile.Read(ref flight);
            if (active == null || active.State.Region.Id != regionId || active.Cancellation.IsCancellationRequested) return;
            Interlocked.Exchange(ref active.PendingProgress,status);
        }

        // 2026-11-29 Steve Peng：同一選單只有另一欄改字時，以當幀原筆畫核對未變的一欄。
        // 來源未核對、欄位數量不同或人工重翻時仍照原派送。舊快取只提供譯文，不提供畫權。
        private (CacheItem Record, int Column) ReuseOneMenuColumn(Flight active, TranslationRegion region,
            Rectangle[] areas, Rectangle[] menuBounds)
        {
            var state = active.State;
            var current = state.CurrentRows;
            if (!region.AutomaticallyDetected || menuBounds.Length != 2 || active.ReplaceCache ||
                initialCacheBypass.Contains(state) || state.CurrentRowsCaptureId != active.RequestCaptureId ||
                current == null || menuBounds.Any(bounds => bounds.IsEmpty)) return default;

            string policy = TranslationCache.SourcePolicyFor(region);
            // 正規化欄界會隨外框縮一個像素。只在來源仍為同一畫面欄界時再逐列核對。
            bool SameSplit(CacheItem saved)
            {
                if (TranslationCache.SameColumns(saved.ColumnEdges,region.ColumnEdges)) return true;
                if (saved.ColumnEdges is not [0f,var oldMiddle,1f] ||
                    region.ColumnEdges is not [0f,var newMiddle,1f]) return false;
                var oldBounds = saved.SourceRows.Domain;
                return Math.Abs(oldBounds.Left + oldBounds.Width*oldMiddle -
                    (current.Domain.Left + current.Domain.Width*newMiddle)) <= .5;
            }
            int rows = areas.Length / 2;
            var origin = new Point(active.RequestBounds.X - active.Viewport.X, active.RequestBounds.Y - active.Viewport.Y);
            foreach (var cached in cache.Reverse().Where(entry => entry.RegionId == region.Id &&
                entry.Kind == RegionKind.Menu && entry.SourceViewportSize == active.Viewport.Size &&
                entry.SourcePolicy == policy && entry.SourceRows != null && entry.HumanRevision == 0 &&
                entry.Lines?.Count == areas.Length && entry.SourceLines?.Count == areas.Length &&
                entry.RowEdges?.Count == rows + 1 && SameSplit(entry))
                .Take(3))
            {
                bool Proven(int column)
                {
                    var field = menuBounds[column];
                    field.Offset(origin);
                    var saved = MonitoredRowEvidence.ReadVisibleField(cached.SourceRows, field);
                    var visible = MonitoredRowEvidence.ReadVisibleField(current, field);
                    if (saved == null || visible == null) return false;
                    for (int i = column; i < areas.Length; i += 2)
                    {
                        if (areas[i].IsEmpty != string.IsNullOrWhiteSpace(cached.Lines[i]) ||
                            !areas[i].IsEmpty && string.IsNullOrWhiteSpace(cached.SourceLines[i])) return false;
                        if (areas[i].IsEmpty) continue;
                        var item = areas[i];
                        item.Offset(origin);
                        var previousItems = cached.SourceRows.Items.Where(other => SceneRegionDetector.SimilarBounds(other, item)).Take(2).ToArray();
                        var currentItems = current.Items.Where(other => SceneRegionDetector.SimilarBounds(other, item)).Take(2).ToArray();
                        if (previousItems.Length != 1 || currentItems.Length != 1) return false;
                        // 讓舊字上緣和當幀完整字形都參與核對，少量附點也不能被全欄分母吃掉。
                        var glyphArea = Rectangle.Inflate(Rectangle.Union(previousItems[0],currentItems[0]),1,1);
                        var oldItem=MonitoredRowEvidence.ReadVisibleField(cached.SourceRows,glyphArea);
                        var newItem=MonitoredRowEvidence.ReadVisibleField(current,glyphArea);
                        if (oldItem==null || newItem==null ||
                            !Same(oldItem with { Items=new[]{oldItem.Domain} },newItem with { Items=new[]{newItem.Domain} }))
                            return false;
                    }
                    return Same(saved, visible);

                    bool Same(MonitoredRowEvidence.Source old, MonitoredRowEvidence.Source now) =>
                        old != null && now != null && MonitoredRowEvidence.Compare(old, now, region.SmallChangeFraction) is
                            { Content: MonitoredRowEvidence.Content.Same, Gone: false, Occluded: false };
                }
                bool left = Proven(0);
                bool right = Proven(1);
                if (left != right) return (cached, left ? 0 : 1);
            }
            return default;
        }

        private async Task<GeminiResult> SendAsync(Bitmap image, TranslationRegion region, RectangleF[] menuWireFringe, CancellationToken token)
        {
            var requestFlight = flight;
            async Task<GeminiResult> TranslatePart(Bitmap part, TranslationRegion request, CancellationToken cancellation)
            {
                // 注入的離線 transport 在 callback 入口送出；正式服務在實際 HTTP 准入才標記。
                if (!TrackHttpSendStart) requestFlight.BeginSend();
                var result = await translate(part, request, cancellation).ConfigureAwait(false);
                if (requestFlight != null && result?.EffectiveRequestKey is string key && !result.ReusedEffectiveRequest &&
                    result.HttpStatus == 200 && string.IsNullOrWhiteSpace(result.Error) && !string.IsNullOrWhiteSpace(result.Text))
                {
                    var layout = request.Kind == RegionKind.Menu
                        ? MenuTranslation.ParseMenuItems(result.Text, request.RequestAreas)
                        : ParseRequestLayout(result.Text, request.RequestAreas.Count);
                    if (request.RequestAreas.Select((area, i) => area.IsEmpty || !string.IsNullOrWhiteSpace(layout.Lines[i])).All(covered => covered))
                        requestFlight.EffectiveReplies[key] = new(result.Text, result.ProviderName, result.ModelName);
                }
                return result;
            }
            using (image)
            {
                var timer = Stopwatch.StartNew();
                var active = flight;
                void Prepared(Bitmap crop) => DiagnosticLog.Write("translation.image_prepared", new { region_id = region.Id,
                    source_width = active.CaptureBounds.Width, source_height = active.CaptureBounds.Height,
                    inner_width = crop.Width, inner_height = crop.Height,
                    text_crop_x = 0, text_crop_y = 0, text_crop_width = crop.Width, text_crop_height = crop.Height,
                    prepared_width = crop.Width, prepared_height = crop.Height, scale_x = 1.0, scale_y = 1.0,
                    text_blocks = active.Feature?.TextAreas?.Count ?? 0, local_prepare_ms = timer.Elapsed.TotalMilliseconds }, active.Operation);
                flight.RequestRegion = region;
                var client = new Rectangle(Point.Empty, image.Size);
                var areas = region.RequestAreas.Select(area => area.IsEmpty ? Rectangle.Empty : ProfileGeometry.ToScreen(area, client)).ToArray();
                // 2026-11-02 Steve Peng：先前只比父聯集會誤擋可安全分開的選單欄位與未確認字形。
                // 僅檢查使用者指定或已確認圖元，依實際 callback 裁片與原像素判斷；底色一致不算可見圖元。
                var knownGraphics = region.IgnoreAreas.Concat((region.MatchedGraphics ?? Array.Empty<RectangleF>()).Except(menuWireFringe))
                    .Where(area => !area.IsEmpty).Select(area =>
                    {
                        var bounds = ProfileGeometry.ToScreen(area, active.Bounds);
                        bounds.Offset(-active.RequestBounds.X, -active.RequestBounds.Y);
                         return bounds;
                     }).Where(bounds => bounds.IntersectsWith(client)).ToArray();
                GeminiResult GraphicConflict()
                {
                    DiagnosticLog.Write("translation.not_sent", new { region_id = region.Id, capture_id = active.RequestCaptureId,
                        reason = "known_graphic_intersects_callback_crop", sent_to_llm = false }, active.Operation);
                    return new GeminiResult { Error = "尚未送出｜圖元與文字裁圖重疊" };
                }
                // 2026-10-24 Steve Peng：前段平滑後已判為底色的 CRT 暗列，原又被 RGB guard 拒送。
                // 借用送出當下的原始分析快照，讓分面板與拒送使用同一筆畫支持；不改送圖原像素。
                // Feature 陣列為本輪建立的唯讀快照；map／委派只在本次 SendAsync 存活，不讀後續影格。
                var analysis = active.RawFeature;
                bool AnalysisInk(int x, int y)
                {
                    if (analysis?.Pixels == null) return true;
                    int fx = (int)((long)(x + active.RequestBounds.X - active.Bounds.X) * analysis.Width / active.Bounds.Width),
                        fy = (int)((long)(y + active.RequestBounds.Y - active.Bounds.Y) * analysis.Height / active.Bounds.Height);
                    return fx >= 0 && fx < analysis.Width && fy >= 0 && fy < analysis.Height &&
                        analysis.Pixels[fy * analysis.Width + fx] != 0;
                }
                bool ExcludedRule(int x, int y)
                {
                    var feature=active.Feature;
                    if(feature.ExcludedRules==null)return false;
                    int fx=(int)((long)(x+active.RequestBounds.X-active.Bounds.X)*feature.Width/active.Bounds.Width),
                        fy=(int)((long)(y+active.RequestBounds.Y-active.Bounds.Y)*feature.Height/active.Bounds.Height);
                    return fx>=0&&fx<feature.Width&&fy>=0&&fy<feature.Height&&feature.ExcludedRules[fy*feature.Width+fx]!=0;
                }
                var map = new TextPanelMap(image, region.BackgroundTolerance, AnalysisInk, ExcludedRule);
                bool explicitFragments=region.Kind==RegionKind.Dialogue && !region.AutomaticallyDetected && region.ManualSourceFragments?.Count>0;
                var panelColor=Color.FromArgb(region.PanelColorArgb);
                Color[] graphicBackground = null;
                bool sampledGraphicBackground = false;
                // 沿用當幀底紋與既有色差容差。相交的框裡有底色微差時，不能因此拒送。
                // 此檢查只管送圖。使用者的排除區與原繪製遮罩仍保留。
                bool HasKnownGraphic(Rectangle crop, Func<Rectangle,Rectangle,bool> allowGraphicFringe = null)
                {
                    foreach (var known in knownGraphics)
                    {
                        var overlap=Rectangle.Intersect(known,crop);
                        if(overlap.Width<=0||overlap.Height<=0||allowGraphicFringe?.Invoke(known,overlap)==true)continue;
                        if(!sampledGraphicBackground)
                        {
                            graphicBackground=map.BackgroundPattern(client,knownGraphics,tolerateQuantization:true);
                            sampledGraphicBackground=true;
                        }
                        for(int y=overlap.Top;y<overlap.Bottom;y++)
                            for(int x=overlap.Left;x<overlap.Right;x++)
                            {
                                if(map.IsBackdrop(x,y,panelColor,graphicBackground))continue;
                                if(DiagnosticLog.Current?.Enabled==true)
                                    DiagnosticLog.Write("source.graphic_conflict",new{crop,known,x,y,
                                        pixel=map.Pixel(x,y).ToArgb(),background=panelColor.ToArgb(),
                                        tolerance=region.BackgroundTolerance,patterned=graphicBackground!=null},active.Operation);
                                return true;
                            }
                    }
                    return false;
                }
                bool contaminated=explicitFragments?areas.Any(area=>HasContrastingHeader(map,area,panelColor)):
                    HasContrastingHeader(map,client,panelColor);
                if(contaminated)
                {
                    DiagnosticLog.Write("translation.not_sent",new{capture_id=active.RequestCaptureId,
                        reason="possible_embedded_status_strip",sent_to_llm=false},active.Operation);
                    return new GeminiResult{Error="來源疑似含有畫面狀態條，請使用乾淨畫面或調整文字範圍。"};
                }
                var panelAtoms = (active.Feature.SafeAreas ?? active.Feature.TextAreas).Select(area =>
                {
                    var box = ProfileGeometry.ToScreen(area, active.Bounds);
                    box.Offset(-active.RequestBounds.X, -active.RequestBounds.Y);
                    return Rectangle.Intersect(box, client);
                }).ToArray();
                // 2026-10-26 Steve Peng：手動框已指定同一文字區；不再用框內 RGB 色條重分群。
                // 正式框選由既有ClientAspectRatio確認登錄；無登錄上下文的直接來源仍保留舊多面板防護。
                bool explicitManual=!region.AutomaticallyDetected&&profile.ClientAspectRatio>0;
                var panels = !explicitManual||map.HasExcludedRule(client,(_,_)=>true,knownOnly:true)
                    ? map.Groups(panelAtoms) : new[] { client };
                bool Confirmed(int x,int y)
                {
                    int fx=(int)((long)(x+active.RequestBounds.X-active.Bounds.X)*active.Feature.Width/active.Bounds.Width),
                        fy=(int)((long)(y+active.RequestBounds.Y-active.Bounds.Y)*active.Feature.Height/active.Bounds.Height);
                    if(fx>=0&&fx<active.Feature.Width&&fy>=0&&fy<active.Feature.Height&&
                        active.Feature.ExcludedRules!=null&&active.Feature.ExcludedRules[fy*active.Feature.Width+fx]!=0)return false;
                    int margin=active.Feature.Width==active.Bounds.Width&&active.Feature.Height==active.Bounds.Height?0:1;
                    for(int yy=Math.Max(0,fy-margin);yy<=Math.Min(active.Feature.Height-1,fy+margin);yy++)
                        for(int xx=Math.Max(0,fx-margin);xx<=Math.Min(active.Feature.Width-1,fx+margin);xx++)
                            if(active.Feature.Pixels[yy*active.Feature.Width+xx]!=0)return true;
                    return false;
                }
                // 指定子區以原比例和段落順序放入同一張新圖；空間只屬於新畫布，原圖及回貼位置不變。
                if(explicitFragments)
                {
                    if(areas.Any(area=>HasKnownGraphic(area)))return GraphicConflict();
                    if(areas.Any(area=>map.HasExcludedRule(area,Confirmed,knownOnly:true)))
                        return new GeminiResult{Error="指定的文字子區包含已確認框線，請調整子區。"};
                    if((long)client.Width*client.Height>16_000_000)
                        return new GeminiResult{Error="指定的文字子區合計範圍過大。"};
                    using var atlas=new Bitmap(client.Width,client.Height,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    using(var graphics=Graphics.FromImage(atlas))
                    {
                        graphics.Clear(Color.FromArgb(region.PanelColorArgb));
                        foreach(var area in areas)
                        {
                            using var part=image.Clone(area,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            graphics.DrawImageUnscaled(part,area.Location);
                        }
                    }
                    DiagnosticLog.Write("source.manual_dialogue_atlas",new{capture_id=active.RequestCaptureId,areas,active.RequestBounds},active.Operation);
                    token.ThrowIfCancellationRequested();
                    Prepared(atlas);
                    var result=await TranslatePart(atlas,region,token).ConfigureAwait(false);
                    if(result?.HttpStatus==200&&string.IsNullOrWhiteSpace(result.Error) &&
                        ParseRequestLayout(result.Text,areas.Length).Lines.Any(string.IsNullOrWhiteSpace))
                        throw new FormatException("有來源的對話子區缺少譯文。");
                    return result;
                }
                // 2026-11-05 Steve Peng：原先為避開對話內圖元而逐行送圖，會使同一句話失去上下文。
                // 使用者已允許完整對話附帶圖元送出；本次原尺寸來源只呼叫一次，回貼仍沿用當幀圖元保護。
                if (region.Kind == RegionKind.Dialogue)
                {
                    if (areas.Length == 1 && active.SourceRows is { Rows.Length: 1 } originalRows && client.Width > client.Height)
                    {
                        var punctuationGraphics = knownGraphics.Concat(originalRows.Graphics.Select(graphic =>
                        {
                            graphic.Offset(active.Viewport.X - active.RequestBounds.X, active.Viewport.Y - active.RequestBounds.Y);
                            return graphic;
                        })).ToArray();
                        var punctuationSource = originalRows.Domain.Size == client.Size && punctuationGraphics.Length == 0
                            ? originalRows : MonitoredRowEvidence.Read(image, client, Point.Empty, areas,
                                punctuationGraphics, region.BackgroundTolerance);
                        if (MonitoredRowEvidence.OnlyRepeatedExclamationMarks(punctuationSource, region.SmallChangeFraction))
                        {
                            active.OnlyPunctuation = true;
                            DiagnosticLog.Write("translation.not_sent", new { region_id = region.Id, capture_id = active.RequestCaptureId,
                                reason = "repeated_exclamation_marks_only", width = image.Width, height = image.Height,
                                sent_to_llm = false }, active.Operation);
                            return null;
                        }
                    }
                    // 短標題保留同面板的底色留白供辨讀。請求座標另算，畫權仍限原欄位。
                    if (region.VerifiedPanelRole == PanelFieldRole.Heading && region.HeadingMargin != default)
                    {
                        var (left, top, right, bottom) = region.HeadingMargin;
                        var wireBounds = new Rectangle(0, 0, image.Width + left + right, image.Height + top + bottom);
                        using var heading = new Bitmap(wireBounds.Width, wireBounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        using (var graphics = Graphics.FromImage(heading))
                        {
                            graphics.Clear(panelColor);
                            graphics.DrawImageUnscaled(image, left, top);
                        }
                        var request = CloneRegion(region);
                        request.RequestAreas = areas.Select(area =>
                        {
                            if (area.IsEmpty) return RectangleF.Empty;
                            area.Offset(left, top);
                            return ProfileGeometry.ToRelative(area, wireBounds);
                        }).ToArray();
                        active.HeadingWireHeight = wireBounds.Height;
                        token.ThrowIfCancellationRequested();
                        Prepared(heading);
                        return await TranslatePart(heading, request, token).ConfigureAwait(false);
                    }
                    DiagnosticLog.Write("source.dialogue_whole_image", new {
                        capture_id = active.RequestCaptureId, region_id = region.Id,
                        width = image.Width, height = image.Height, areas,
                        graphic_count = knownGraphics.Length, callback_count = 1,
                        policy = "whole_dialogue_graphics_allowed_overlay_protected_v1"
                    }, active.Operation);
                    token.ThrowIfCancellationRequested();
                    Prepared(image);
                    return await TranslatePart(image, region, token).ConfigureAwait(false);
                }
                // 2026-10-24 Steve Peng：選單每欄一張完整原像素圖，不能被字帶分群拆成逐列請求。
                // 所屬欄以已知 N 列固定 ID 回覆；其他欄維持 Empty，完成所有欄後才交既有 Finish 提交。
                if(region.Kind==RegionKind.Menu)
                {
                    int menuColumns=region.ColumnEdges.Count-1;
                    var menuLines=new string[areas.Length];GeminiResult menuResult=null;
                    var menuSources=new string[areas.Length];
                    var menuBounds=Enumerable.Range(0,menuColumns).Select(columnIndex=>
                    {
                        var members=Enumerable.Range(0,areas.Length).Where(index=>index%menuColumns==columnIndex)
                            .Select(index=>areas[index]).Where(area=>!area.IsEmpty).ToArray();
                        return members.Length==0?Rectangle.Empty:members.Aggregate(Rectangle.Union);
                    }).ToArray();
                    bool sparse=active.MenuAtlasParts==null&&menuColumns==2&&TextRegionMap.HasSparseMenuColumns(areas.Length,i=>areas[i].IsEmpty);
                    if(sparse)TextRegionMap.AlignMenuColumnHeights(menuBounds);
                    var transportBounds=active.MenuAtlasParts?.Select(part=>part.Bounds).ToArray()??menuBounds;
                    if(menuWireFringe.Length>0)
                        DiagnosticLog.Write("source.menu_selector_tip_allowed",new{capture_id=active.RequestCaptureId,
                            request_bounds=active.RequestBounds,fringe_runs=menuWireFringe.Length},active.Operation);
                    // 2026-11-12 Steve Peng：逐欄原圖的外緣殘線曾阻擋完整選單。沿用已確認字形，
                    // 只讓正文之外的線段與裁到邊緣的圖元通過送圖檢查。回貼遮罩與其他入口不使用此例外。
                    bool allowColumnFringe = region.AutomaticallyDetected && menuColumns > 1 && active.MenuAtlasParts == null &&
                        region.UnconfirmedSourceAreas?.Count is not > 0 && active.State.Decision?.MenuItems != null || sparse;
                    var selectorProof=active.State.CursorProof.Select(proof=>
                    {
                        proof.Offset(active.Bounds.X-active.RequestBounds.X-active.SourceCrop.X,
                            active.Bounds.Y-active.RequestBounds.Y-active.SourceCrop.Y);
                        return proof;
                    }).Where(box=>!box.IsEmpty).ToArray();
                    var explicitExclusions=region.IgnoreAreas.Where(area=>!area.IsEmpty).Select(area=>
                    {
                        var box=ProfileGeometry.ToScreen(area,active.Bounds);
                        box.Offset(-active.RequestBounds.X,-active.RequestBounds.Y);
                        return box;
                    }).ToArray();
                    foreach(var column in transportBounds)
                    {
                        if (column.IsEmpty) continue;
                        Rectangle? textInk = null;
                        Rectangle allowedRules = Rectangle.Empty, allowedGraphics = Rectangle.Empty;
                        Rectangle? rejectedRule = null;
                        bool OutsideText(Rectangle footprint)
                        {
                            if (!allowColumnFringe) return false;
                            textInk ??= map.InkBounds(column, Confirmed);
                            return !textInk.Value.IsEmpty && !textInk.Value.IntersectsWith(footprint);
                        }
                        bool AllowGraphic(Rectangle graphic, Rectangle overlap)
                        {
                            if(explicitExclusions.Any(box=>box.IntersectsWith(overlap)))return false;
                            var center = new Point(graphic.Left + graphic.Width / 2, graphic.Top + graphic.Height / 2);
                            var selector=selectorProof.Where(box=>box.IntersectsWith(graphic)).DefaultIfEmpty().Aggregate(Rectangle.Union);
                            // 原有同幀游標輪廓可留極少邊緣像素。整段新圖元或正文交界仍須重新判斷。
                            bool edgeOfSelector=active.MenuAtlasParts==null&&!selector.IsEmpty&&
                                (selector.Left<=column.Left||selector.Right>=column.Right)&&
                                selector.Contains(graphic);
                            if(sparse)
                            {
                                // 已確認的游標可有少量殘邊。真正相交、使用者的排除範圍仍走原拒送。
                                var screenGraphic=graphic;screenGraphic.Offset(active.RequestBounds.Location);
                                if(region.MatchedGraphics?.Any(a=>ProfileGeometry.ToScreen(a,active.Bounds)==screenGraphic)!=true||
                                    areas.Any(area=>area.IntersectsWith(overlap)))return false;
                            }
                            else if (!edgeOfSelector&&(column.Contains(center) || !OutsideText(overlap))) return false;
                            allowedGraphics = allowedGraphics.IsEmpty ? overlap : Rectangle.Union(allowedGraphics, overlap);
                            return true;
                        }
                        bool AllowRule(Rectangle rule, bool confirmed)
                        {
                            // 檢查整條掃描帶，避免只看到未貼到正文的前半截，就放行穿越正文的線。
                            var stripe = confirmed ? rule : rule.Height == 1
                                ? new Rectangle(column.Left, rule.Top, column.Width, 1)
                                : new Rectangle(rule.Left, column.Top, 1, column.Height);
                            if (!OutsideText(stripe)) { rejectedRule = rule; return false; }
                            allowedRules = allowedRules.IsEmpty ? rule : Rectangle.Union(allowedRules, rule);
                            return true;
                        }
                        if (HasKnownGraphic(column, allowColumnFringe||selectorProof.Length>0 ? AllowGraphic : null)) return GraphicConflict();
                        bool hasRule = map.HasExcludedRule(column, Confirmed, knownOnly:explicitManual, allowRuleFringe:AllowRule);
                        if ((!allowedRules.IsEmpty || !allowedGraphics.IsEmpty) && DiagnosticLog.Current?.Enabled == true)
                            DiagnosticLog.Write("source.menu_column_fringe_allowed", new { capture_id=active.RequestCaptureId,
                                column, text_ink=textInk, rules=allowedRules, graphics=allowedGraphics,
                                active.RequestBounds, reason="outside_confirmed_column_text" }, active.Operation);
                        if (!hasRule) continue;
                        if(DiagnosticLog.Current?.Enabled==true)
                        {
                            var known=Enumerable.Range(column.Left,column.Width).SelectMany(x=>
                                Enumerable.Range(column.Top,column.Height).Where(y=>ExcludedRule(x,y)).Select(y=>new Point(x,y))).ToArray();
                            DiagnosticLog.Write("source.menu_column_rule_conflict",new{column,rule=rejectedRule,text_ink=textInk,known_rule_pixels=known.Length,
                                known_min_x=known.Length>0?(int?)known.Min(p=>p.X):null,known_max_x=known.Length>0?(int?)known.Max(p=>p.X):null,
                                known_min_y=known.Length>0?(int?)known.Min(p=>p.Y):null,known_max_y=known.Length>0?(int?)known.Max(p=>p.Y):null,
                                blocked_slots=Enumerable.Range(0,areas.Length).Where(i=>known.Any(areas[i].Contains)).Select(MenuTranslation.RowId).ToArray(),
                                active.RequestBounds,areas},active.Operation);
                        }
                        active.BlockedMenuGeometry = true;
                        return new GeminiResult{Error="選單欄文字範圍跨到框線，等待重新定位。"};
                    }
                    DiagnosticLog.Write("translation.transport_plan",new{mode=(region.ShopItemNames ? MenuTransportMode.PerColumn : profile.MenuTransport).ToString(),
                        capture_id=active.RequestCaptureId,revision=active.Revision,columns=menuBounds,items=areas,
                        atlas_parts=active.MenuAtlasParts},active.Operation);
                    if(active.MenuAtlasParts is { } atlasParts)
                    {
                        if(atlasParts.Length==0)return new GeminiResult{Error="沒有可翻譯的選單欄位。"};
                        // 2026-11-22 Steve Peng：水平選項保留同面板原位置及間距。沿用已驗證的原尺寸字片，
                        // 項間使用該面板底色，避免把游標、數值或其他未驗證的字帶進請求。
                        bool preservePanel = region.VerifiedPanelRole == PanelFieldRole.HorizontalOptions;
                        int width = preservePanel ? image.Width : atlasParts.Max(part => part.Bounds.Width);
                        int height = preservePanel ? image.Height : atlasParts.Sum(part => part.Bounds.Height);
                        if((long)width*height>16_000_000)return new GeminiResult{Error="選單拼圖超出大小限制，請改用逐欄送圖。"};
                        using var atlas=new Bitmap(width,height,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        var atlasAreas=new RectangleF[areas.Length];
                        using(var graphics=Graphics.FromImage(atlas))
                        {
                            graphics.Clear(Color.FromArgb(region.PanelColorArgb));
                            int top=0;
                            foreach(var fragment in atlasParts)
                            {
                                var box=fragment.Bounds;
                                using var part=image.Clone(box,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                                var destination = preservePanel ? box.Location : new Point(0, top);
                                graphics.DrawImageUnscaled(part, destination);
                                foreach(int item in fragment.Slots)
                                {
                                    var itemBox=areas[item];
                                    itemBox.Offset(destination.X - box.X, destination.Y - box.Y);
                                    atlasAreas[item]=ProfileGeometry.ToRelative(itemBox,new Rectangle(0,0,width,height));
                                }
                                top+=box.Height;
                            }
                        }
                        var request=CloneRegion(region);
                        request.IsMenuAtlas=true;
                        request.RequestAreas=atlasAreas;
                        DiagnosticLog.Write("translation.atlas_mapping",new{source_items=areas,atlas_items=atlasAreas,width,height,
                            layout=preservePanel?"same_panel":"stacked"},active.Operation);
                        token.ThrowIfCancellationRequested();
                        Prepared(atlas);
                        var atlasResult=await TranslatePart(atlas,request,token).ConfigureAwait(false);
                        if(atlasResult?.HttpStatus==200&&string.IsNullOrWhiteSpace(atlasResult.Error))
                            MenuTranslation.ParseMenuItems(atlasResult.Text,atlasAreas);
                        return atlasResult;
                    }
                    var (cachedColumn, reusedColumn) = ReuseOneMenuColumn(active, region, areas, menuBounds);
                    for(int columnIndex=0;columnIndex<menuColumns;columnIndex++)
                    {
                        var columnIds=Enumerable.Range(0,areas.Length).Where(index=>index%menuColumns==columnIndex).ToArray();
                        if (cachedColumn != null && columnIndex == reusedColumn)
                        {
                            foreach (int index in columnIds)
                            {
                                menuLines[index] = cachedColumn.Lines[index];
                                menuSources[index] = cachedColumn.SourceLines[index];
                            }
                            DiagnosticLog.Write("cache.menu_column_reused", new { column = reusedColumn,
                                capture_id = active.RequestCaptureId, region_id = region.Id }, active.Operation);
                            continue;
                        }
                        var columnAreas=columnIds.Select(index=>areas[index]).Where(area=>!area.IsEmpty).ToArray();
                        if(columnAreas.Length==0)continue;
                        token.ThrowIfCancellationRequested();
                        var columnBounds=menuBounds[columnIndex];
                        var menuRequest=CloneRegion(region);
                        menuRequest.HasEmptyMenuSlot=sparse&&columnIds.Any(i=>areas[i].IsEmpty);
                        menuRequest.RequestAreas=areas.Select((area,index)=>index%menuColumns==columnIndex&&!area.IsEmpty?
                            ProfileGeometry.ToRelative(area,columnBounds):RectangleF.Empty).ToArray();
                        long columnCopyStarted=Stopwatch.GetTimestamp();
                        using var columnCrop=image.Clone(columnBounds,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                        active.CropCopyMs+=Stopwatch.GetElapsedTime(columnCopyStarted).TotalMilliseconds;
                        // 2026-10-28 Steve Peng：診斷必須記錄當張子裁圖的實體位置；原固定ID及送圖行為不變。
                        active.CallbackBounds=new Rectangle(active.RequestBounds.X+columnBounds.X,active.RequestBounds.Y+columnBounds.Y,columnBounds.Width,columnBounds.Height);
                        GeminiResult columnResult;
                        try{Prepared(columnCrop);columnResult=await TranslatePart(columnCrop,menuRequest,token).ConfigureAwait(false);}
                        finally{active.CallbackBounds=Rectangle.Empty;}
                        if(columnResult==null||columnResult.HttpStatus!=200||!string.IsNullOrWhiteSpace(columnResult.Error))return columnResult;
                        var columnLayout=MenuTranslation.ParseMenuItems(columnResult.Text,menuRequest.RequestAreas);
                        foreach (int index in columnIds)
                        {
                            menuLines[index] = columnLayout.Lines[index];
                            menuSources[index] = columnLayout.SourceLines?[index];
                        }
                        if(menuResult==null)menuResult=columnResult;
                        else
                        {
                            menuResult.ReusedEffectiveRequest &= columnResult.ReusedEffectiveRequest;
                            menuResult.Usage=null;
                            if(menuResult.ProviderName!=columnResult.ProviderName)menuResult.ProviderName="多個供應商";
                            if(menuResult.ModelName!=columnResult.ModelName)menuResult.ModelName="多個模型";
                        }
                    }
                    if(menuResult==null)return new GeminiResult{Error="沒有可翻譯的選單欄位。"};
                    menuResult.Text=JsonConvert.SerializeObject(menuLines.Select((line,index)=>new{id=MenuTranslation.RowId(index),
                        text=line??"",has_text=!string.IsNullOrWhiteSpace(line),source_text=menuSources[index]}), TranslationWithSourceJson);
                    return menuResult;
                }
                if(region.AutomaticallyDetected)
                {
                    if(map.HasExcludedRule(client,Confirmed))return new GeminiResult {Error="文字範圍跨到框線，等待重新定位。"};
                    if(HasKnownGraphic(client))return GraphicConflict();
                    Prepared(image);return await TranslatePart(image,region,token).ConfigureAwait(false);
                }
                if(panels.Length<=1&&!map.HasExcludedRule(client,Confirmed,knownOnly:explicitManual))
                {
                    if(!HasKnownGraphic(client)){Prepared(image);return await TranslatePart(image,region,token).ConfigureAwait(false);}
                    if(panels.Length!=1||panels[0]==client)return GraphicConflict();
                }
                // 四角框的標題可能與內文共用黑底；矩形聯集若帶回已排除線段，改裁各原文字槽。
                // 同一固定 ID 仍使用既有 PanelParts 保存其多個實體文字範圍，不拼接圖片。
                panels=panels.SelectMany(panel=>!map.HasExcludedRule(panel,Confirmed,knownOnly:explicitManual)?new[]{panel}:
                    areas.Select(area=>Rectangle.Intersect(area,panel)).Where(area=>area.Width>0&&area.Height>0)
                        .SelectMany(area=>map.HasExcludedRule(area,Confirmed,knownOnly:explicitManual)?map.TextBands(area,Confirmed):new[]{area}))
                    .Select(panel=>map.InkBounds(panel,Confirmed)).Where(panel=>!panel.IsEmpty).ToArray();
                if(panels.Length==0)return new GeminiResult {Error="無法確認不含框線的文字範圍。"};
                if(panels.Any(panel=>map.HasExcludedRule(panel,Confirmed,knownOnly:explicitManual)))
                    return new GeminiResult {Error="文字範圍跨到框線，等待重新定位。"};
                if(panels.Any(panel=>HasKnownGraphic(panel)))return GraphicConflict();

                // 2026-10-23 Steve Peng：文字群雖分開，最後 Union 仍曾把中間框線再次送出。
                // 登錄區依當次面板逐張裁原像素；固定 ID 位置不變，空白 ID 不接受其他面板的回覆。
                // Bitmap 僅存活於各次 await；任一失敗仍由既有整區重試處理，不建立另一套排程或快取。
                var lines = new string[areas.Length];
                var sources = new string[areas.Length];
                GeminiResult combined = null;
                foreach (var panel in panels)
                {
                    token.ThrowIfCancellationRequested();
                    var request = CloneRegion(region);
                    request.RequestAreas = areas.Select(area =>
                    {
                        var part = Rectangle.Intersect(area, panel);
                        return part.Width > 0 && part.Height > 0 ? ProfileGeometry.ToRelative(part, panel) : RectangleF.Empty;
                    }).ToArray();
                    long panelCopyStarted=Stopwatch.GetTimestamp();
                    using var crop = image.Clone(panel, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    active.CropCopyMs+=Stopwatch.GetElapsedTime(panelCopyStarted).TotalMilliseconds;
                    active.CallbackBounds=new Rectangle(active.RequestBounds.X+panel.X,active.RequestBounds.Y+panel.Y,panel.Width,panel.Height);
                    GeminiResult result;
                    try{Prepared(crop);result=await TranslatePart(crop,request,token).ConfigureAwait(false);}
                    finally{active.CallbackBounds=Rectangle.Empty;}
                    if (result == null || result.HttpStatus != 200 || !string.IsNullOrWhiteSpace(result.Error)) return result;
                    var layout = ParseRequestLayout(result.Text, areas.Length);
                    for (int i = 0; i < lines.Length; i++)
                        if (!request.RequestAreas[i].IsEmpty)
                        {
                            if(!string.IsNullOrWhiteSpace(layout.Lines[i]))
                            {
                                lines[i] = string.IsNullOrEmpty(lines[i]) ? layout.Lines[i] : lines[i] + "\n" + layout.Lines[i];
                                // A missing panel fragment makes the original for that slot incomplete.
                                string original = layout.SourceLines?[i];
                                sources[i] = original == null || sources[i] == string.Empty ? string.Empty :
                                    sources[i] == null ? original : sources[i] + "\n" + original;
                            }
                            var part=Rectangle.Intersect(areas[i],panel);
                            part.Offset(active.RequestBounds.Location);
                            active.PanelParts.Add(new TranslationPanel {Row=i,Text=layout.Lines[i],Area=ProfileGeometry.ToRelative(part,active.Bounds)});
                        }
                    if (combined == null) combined = result;
                    else
                    {
                        combined.ReusedEffectiveRequest &= result.ReusedEffectiveRequest;
                        // 多張回覆沒有單一模型字高；原圖本機量測仍是貼回依據。
                        combined.Usage = null;
                        if (combined.ProviderName != result.ProviderName) combined.ProviderName = "多個供應商";
                        if (combined.ModelName != result.ModelName) combined.ModelName = "多個模型";
                    }
                }
                combined.Text = JsonConvert.SerializeObject(lines.Select((line, i) => new {
                    id = MenuTranslation.RowId(i), text = line ?? "", has_text = !string.IsNullOrWhiteSpace(line),
                    source_text = string.IsNullOrWhiteSpace(sources[i]) ? null : sources[i] }), TranslationWithSourceJson);
                return combined;
            }
        }

        // 2026-11-03 Steve Peng：淺色正文頂部若帶有反色且內含亮字的狀態條，原像素已混入其他介面。
        // 只標疑似污染並暫停本次送出；不對來源像素補畫，也不把單條框線當成狀態文字。
        private static bool HasContrastingHeader(TextPanelMap map,Rectangle crop,Color background)
        {
            if(background.GetBrightness()<.6f||crop.Width<16||crop.Height<16)return false;
            var runs=new List<Rectangle>();
            int minimumWidth=crop.Width/4;
            int limit=crop.Top+crop.Height/4;
            for(int y=crop.Top;y<limit;y++)
            {
                int start=-1;
                for(int x=crop.Left;x<=crop.Right;x++)
                {
                    if(x<crop.Right&&map.Pixel(x,y).GetBrightness()<.28f)
                    {if(start<0)start=x;continue;}
                    if(start>=0&&x-start>=minimumWidth)runs.Add(new Rectangle(start,y,x-start,1));
                    start=-1;
                }
            }
            foreach(var top in runs)
                foreach(var bottom in runs.Where(r=>r.Y>=top.Y+4&&Math.Abs(r.Left-top.Left)<=2&&Math.Abs(r.Right-top.Right)<=2))
                {
                    int y=(top.Y+bottom.Y)/2,light=0,dark=0;
                    for(int x=top.Left;x<top.Right;x++)
                    {
                        float value=map.Pixel(x,y).GetBrightness();
                        if(value>.68f)light++;
                        if(value<.28f)dark++;
                    }
                    if(light>=Math.Max(2,top.Width/25)&&dark>=top.Width/3)return true;
                }
            return false;
        }

        private void Finish(DateTimeOffset now, bool allowPaint = true)
        {
            var finishTimer = Stopwatch.StartNew();
            var finished = flight;
            flight = null;
            foreach (var observed in states)
                if (observed.InflightMatch.Work==finished) observed.InflightMatch=default;
            State state = finished.State;
            long finishTimestamp = Stopwatch.GetTimestamp();
            long readyTimestamp = Volatile.Read(ref finished.ReadyTimestamp);
            DiagnosticLog.Write("translation.finish_enter",new {region_id=state.Region.Id,request_revision=finished.Revision,
                source_revision=state.Revision,source_capture_id=state.LastCaptureId,geometry_version=state.GeometryVersion,
                finish_timestamp=finishTimestamp,ready_timestamp=readyTimestamp,stopwatch_frequency=Stopwatch.Frequency,
                ready_to_finish_ms=readyTimestamp>0?Stopwatch.GetElapsedTime(readyTimestamp,finishTimestamp).TotalMilliseconds:(double?)null,
                bounds=state.Bounds,frame_bounds=state.FrameBounds,cancelled=finished.Cancellation.IsCancellationRequested,
                lifetime_cancelled=lifetime.IsCancellationRequested},finished.Operation);
            // 2026-10-18 Steve Peng：自動框尺寸曾另行否決容差內的同版回覆；改用既有原座標文字比例比對。
            // 仍檢查來源版本、取消及完整來源範圍，不因框邊緣抖動而丟棄重送。
            // 2026-10-20 Steve Peng：手動同版也會因定位框微調遭精確 SourceAreas 否決而反覆重送。
            // 定位不再額外否決已通過原穩定判斷的同版回覆；版本、取消、有效文字及自動原比例檢查維持不變。
            bool requestCurrent = !captureUnavailable && !lifetime.IsCancellationRequested && !finished.Cancellation.IsCancellationRequested &&
                state.VisibilityEpoch == finished.VisibilityEpoch && state.Region.Kind == finished.RegionAtDispatch.Kind && state.Contract == finished.RowContract &&
                CanTranslate(state) && state.Region.Enabled && state.Revision == finished.Revision && state.Feature?.HasText == true;
            bool contentCurrent = allowPaint && requestCurrent && !state.ForegroundOccluded &&
                !state.EvidencePendingSince.HasValue && CanUseLatestRows(state) &&
                (state.LastCaptureId == finished.RequestCaptureId ||
                    state.SourceEvidence is ContentEvidence.SameContent or ContentEvidence.DecorationOnly);
            bool current=contentCurrent&&!state.Suspended;
            if(!requestCurrent&&state.Revision==finished.Revision)state.Submitted=-1;
            try
            {
                GeminiResult result = finished.Task.GetAwaiter().GetResult();
                finished.Cancellation.Token.ThrowIfCancellationRequested();
                if (finished.OnlyPunctuation)
                {
                    if (requestCurrent)
                    {
                        state.RetryAt = DateTimeOffset.MaxValue;
                        Publish(state, null, "只有標點，保留原畫面",
                            intent: contentCurrent ? DisplayIntent.ClearTranslation : DisplayIntent.StatusOnly);
                    }
                    return;
                }
                if (finished.BlockedMenuGeometry)
                {
                    if (requestCurrent)
                    {
                        state.Submitted = -1;
                        state.BlockedMenuGeometry = (finished.Revision, finished.RequestGeometryVersion);
                        if (contentCurrent && state.GeometryVersion == finished.RequestGeometryVersion)
                            Publish(state, null, result.Error, intent: DisplayIntent.ClearTranslation);
                    }
                    DiagnosticLog.Write("translation.complete", new { success = false, displayed = false,
                        reason = "awaiting_visible_menu_geometry", sent_to_llm = false, revision = finished.Revision }, finished.Operation);
                    return;
                }
                if (result?.AutomaticProviderRoundFailed == true && requestCurrent)
                {
                    // 2026-11-04 Steve Peng：原先一次備援失敗會重跑全部模型，同一頁可重送完全相同的圖。
                    // 已送出的備援輪結束後停止該頁。新內容仍會重設送出狀態；未送出的限速延後另行處理。
                    state.RetryAt = DateTimeOffset.MaxValue;
                    DiagnosticLog.Write("translation.complete", new { success = false, displayed = false,
                        reason = "provider_round_exhausted", revision = finished.Revision }, finished.Operation);
                    Publish(state, null, (result.Error ?? "本次模型未回傳可用譯文") + "；本頁已停止重送，換頁後繼續");
                    return;
                }
                if (result == null || result.HttpStatus != 200 || !string.IsNullOrWhiteSpace(result.Error) || string.IsNullOrWhiteSpace(result.Text))
                    throw new InvalidOperationException(result?.Error ?? "翻譯失敗");
                var layout = ParseRequestLayout(result.Text, finished.RequestRegion.RequestAreas.Count);
                IReadOnlyList<string> lines = layout.Lines.Select((line, i) => finished.SourceAreas[i].IsEmpty ? "" : line).ToArray();
                var sources = layout.SourceLines?.Select((source, i) => string.IsNullOrWhiteSpace(lines[i]) ? null : source).ToArray();
                if (lines.All(string.IsNullOrWhiteSpace))
                {
                    if (requestCurrent) Publish(state, null, "沒有可讀文字",
                        intent: contentCurrent ? DisplayIntent.ClearTranslation : DisplayIntent.StatusOnly);
                    DiagnosticLog.Write("translation.response_validated", new { reason="no_readable_text" }, finished.Operation);
                    return;
                }
                // 數值保護區來自送出時的原圖。回覆漏值或錯值時保留原畫並拒絕存入快取。
                if (finished.WrappedValue is string value && !BattleDamage.MatchesWrappedReply(value, sources, lines))
                {
                    if (requestCurrent)
                    {
                        state.RetryAt = DateTimeOffset.MaxValue;
                        Publish(state, null, "傷害文字或數值無法核對，保留原畫面",
                            intent: contentCurrent ? DisplayIntent.ClearTranslation : DisplayIntent.StatusOnly);
                    }
                    DiagnosticLog.Write("translation.response_validated",
                        new { reason = "wrapped_caption_reply_unverified", revision = finished.Revision }, finished.Operation);
                    return;
                }
                // 2026-11-11 Steve Peng：原先先查當頁而丟棄晚回覆。解析及快取只用送出時的來源。
                var (areas, metrics) = ReadReplyLayout(finished, layout);
                var parts = finished.PanelParts.Count > 1 ? finished.PanelParts.ToArray() : null;
                var originalRegion = finished.RegionAtDispatch;
                var record = new CacheItem { RegionId = originalRegion.Id, RegionName = originalRegion.Name, Kind = originalRegion.Kind,
                    RowEdges = originalRegion.RowEdges.ToArray(), ColumnEdges = originalRegion.ColumnEdges.ToArray(),
                    TranslationAreas = areas, LlmMetrics = metrics,
                    Feature = RegionChangeDetector.WithoutKnownCursors(finished.Feature, originalRegion), TextAreas = finished.Feature.TextAreas,
                    SourceInk=finished.SourceInk, SourceMapping=finished.SourceMapping, SourceCrop=finished.SourceCrop,
                    SourceRows=finished.SourceRows, SourceViewportSize=finished.Viewport.Size, SourcePolicy=TranslationCache.SourcePolicyFor(originalRegion),
                    Lines=lines, SourceLines=sources, PanelParts=parts, ProviderName=result.ProviderName, ModelName=result.ModelName,
                    EffectiveReplies=finished.EffectiveReplies };
                if (originalRegion is { AutomaticallyDetected: true, Kind: RegionKind.Dialogue } && BattleDamage.HasProtectedValue(sources))
                    record.BattlePanel = DamagePanel(finished.Bounds, finished.Viewport);
                DiagnosticLog.Write("translation.response_validated", new { revision=finished.Revision, rows=lines.Count }, finished.Operation);
                SaveCompletedRecord(finished, record);
                if (!requestCurrent)
                {
                    // 2026-12-01 Steve Peng：合法晚回覆原只寫快取，外部歷史因此漏掉短戰鬥訊息。
                    // 只投遞原請求快照；不改當頁、版本表或畫權，停止／取消及矛盾回覆仍拒收。
                    var historyLines = ValidReaderReply(sources, lines);
                    if (historyLines != null && CaptureReaderSources && finished.SendStarted && !lifetime.IsCancellationRequested &&
                        !finished.Cancellation.IsCancellationRequested && finished.ReaderPng != null &&
                        finished.SourceInk != null && finished.SourceMapping != null)
                        publish(new Update { ReaderHistoryOnly = true, ReaderRequestId = finished.Operation,
                            ReaderCapturedAt = finished.CapturedAt, ReaderReceivedAt = now,
                            Region = CloneRegion(originalRegion), Sequence = ++updateSequence,
                            Revision = finished.Revision, VisibilityEpoch = finished.VisibilityEpoch,
                            SourceCaptureId = finished.RequestCaptureId, Bounds = finished.Bounds,
                            CaptureBounds = finished.CaptureBounds, SourceViewport = finished.Viewport,
                            TranslationLines = historyLines, TranslationSourceLines = sources,
                            TranslationRevision = finished.Revision, TranslationEpoch = finished.VisibilityEpoch,
                            TranslationCaptureId = finished.RequestCaptureId, TranslationCurrent = false,
                            ReaderSourcePng = finished.ReaderPng, ReaderAreas = finished.SourceAreas,
                            ReaderSourceCaptureId = finished.RequestCaptureId, ReaderSnapshotCaptureId = finished.ReaderCaptureId,
                            Intent = DisplayIntent.StatusOnly, DisplayState = DisplayIntent.StatusOnly,
                            Status = "合法晚回覆 · 僅存翻譯紀錄", ProviderName = result.ProviderName, ModelName = result.ModelName,
                            DiagnosticOperation = finished.Operation });
                    DiagnosticLog.Write("translation.complete", new { game_id=profile.Id, region_id=originalRegion.Id,
                        revision=finished.Revision, success=true, displayed=false, cached=true, reason="late_response_cache_only" }, finished.Operation);
                    return;
                }
                // 內容已通過回覆契約及原請求核對，畫權等待不再丟失其他呈現的全文。
                state.AcceptedTranslation = (lines.ToArray(), sources?.ToArray(),
                    finished.Revision, finished.VisibilityEpoch, finished.RequestCaptureId);
                state.TranslationAreas=areas;
                state.LlmMetrics=metrics;
                state.AutomaticRowCount=0;
                state.PanelParts=parts;
                state.SourceLines=sources;
                state.DamageTemplate=DamageTemplate(record);
                state.ResultReadyTimestamp = finished.ReadyTimestamp;
                state.ResultOrigin = result.ReusedEffectiveRequest ? "completed_disk" : "provider";
                // 快取保留送出時的原圖座標；同版回覆顯示前才換成目前內框，包含等待期間的移窗。
                if(current&&state.Region.AutomaticallyDetected&&state.EquivalentGeometryRevision==state.Revision&&finished.Bounds!=state.Bounds)
                    RebaseReplyGeometry(state,InCurrentViewport(finished.Bounds,finished.Viewport),state.Bounds);
                else if (current && !state.Region.AutomaticallyDetected && finished.SourceCrop != state.TextCrop)
                    RebaseReplyGeometry(state, new Rectangle(state.CaptureBounds.X + finished.SourceCrop.X,
                        state.CaptureBounds.Y + finished.SourceCrop.Y, finished.SourceCrop.Width, finished.SourceCrop.Height), state.Bounds);
                DiagnosticLog.Write("translation.complete", new { game_id = profile.Id, region_id = state.Region.Id,
                    revision = finished.Revision, success = true, displayed = false, submitted_to_ui = current,
                    result_origin = state.ResultOrigin, reason = current ? "current_page" : "waiting_for_paint_confirmation",
                    rows = lines.Count, response_processing_ms = finishTimer.Elapsed.TotalMilliseconds }, finished.Operation);
                if (current) Publish(state, lines, result.ReusedEffectiveRequest ? "快取" : "已翻譯", result.ProviderName, result.ModelName);
                else
                {
                    state.DeferredReply = (lines, result.ProviderName, result.ModelName, finished.Bounds, finished.SourceCrop, finished.Viewport,
                        finished.Revision, finished.VisibilityEpoch, finished.RowContract, finished.RequestCaptureId);
                    Publish(state,null,"已收到譯文，正在確認目前畫面");
                }
            }
            catch (TranslationDeferredException ex) when (requestCurrent)
            {
                DiagnosticLog.Write("translation.deferred", new { requires_settings_change = ex.RequiresSettingsChange, retry_after_seconds = ex.RetryAfterSeconds }, finished.Operation);
                state.Submitted = -1;
                state.RetryAt = ex.RequiresSettingsChange ? DateTimeOffset.MaxValue : ex.NotBefore??now.AddSeconds(Math.Max(1, ex.RetryAfterSeconds));
                Publish(state, null, ex.Message);
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("translation.complete", new { success = false, current, exception_type = ex.GetType().Name,
                    retry_number = requestCurrent ? state.Failures + 1 : 0, retry_limit = 2 }, finished.Operation);
                if (!requestCurrent) return;
                state.Failures++;
                state.Submitted = -1;
                state.RetryAt = now.AddSeconds(2 * state.Failures);
                string reason = ex is OperationCanceledException ? "等待超時" : ex.Message;
                Publish(state, null, state.Failures >= 2 ? reason + "；本頁已停止重試" : reason + "；稍後重試");
                // 2026-12-01 Steve Peng：自動送圖拒絕後原畫仍可能有效。只提供玩家確認的外部快照，
                // 不放行自動重試、不授予畫權，也不把這份裁圖當成已取得譯文。
                if (CaptureReaderSources && ReaderRequiresConfirmation(state) && ReaderCandidateCurrent(state))
                    PublishReaderCandidate(state, true);
            }
            finally
            {
                DiagnosticLog.Write("translation.work_finished",new {revision=finished.Revision,send_started=finished.SendStarted,
                    cancelled=finished.Cancellation.IsCancellationRequested,task_status=finished.Task.Status.ToString()},finished.Operation);
                if (DiagnosticLog.Current?.Enabled == true)
                    DiagnosticLog.Write("analysis.node",new {action="translation.finish",capture_id=state.LastCaptureId,region_id=state.Region.Id,
                        revision=state.Revision,elapsed_ms=finishTimer.Elapsed.TotalMilliseconds,outcome="handled",
                        parameters=new {request_revision=finished.Revision,content_current=contentCurrent,display_current=current,
                            cancelled=finished.Cancellation.IsCancellationRequested,task_status=finished.Task.Status.ToString(),
                            failures=state.Failures,geometry_version=state.GeometryVersion}},finished.Operation);
                finished.StopBeforeSend.Dispose();
                finished.Cancellation.Dispose();
                finished.RecordedImage?.Dispose();
            }
        }

        private void SaveCompletedRecord(Flight completed, CacheItem record)
        {
            if (completed.ReplaceCache)
            {
                var kept = cache.Where(item => item.SourceInk != record.SourceInk || item.SourceMapping != record.SourceMapping ||
                    item.SourcePolicy != record.SourcePolicy).ToArray();
                cache.Clear(); foreach (var item in kept) cache.Enqueue(item);
            }
            cache.Enqueue(record);
            // 2026-11-19 Steve Peng：本輪整列回覆照原欄位完成。下次監看再載入新增證據，
            // 避免剛收到合法整列回覆便切成名稱契約，使該回覆失去畫權或再送一次。
            while (cache.Count > 300) cache.Dequeue();
            int retained = 0;
            long evidenceBytes = 0;
            foreach (var item in cache.Reverse())
            {
                if (item.SourceRows == null) continue;
                evidenceBytes += 3L * item.SourceRows.Ink.Length;
                if (++retained > 32 || evidenceBytes > 32L * 1024 * 1024) item.SourceRows = null;
            }
            foreach (var state in states) state.CacheRevision = -1;
            if (completed.State.Revision == completed.Revision) initialCacheBypass.Remove(completed.State);
            DiagnosticLog.Write("cache.memory_saved", new { region_id=record.RegionId, revision=completed.Revision }, completed.Operation);

            if (completed.RecordedImage is not { } image || diskCache == null) return;
            var saved = record.CopyForSave();
            saved.SourceRows = null;
            var previous = cacheWrites.Count == 0 ? Task.CompletedTask : cacheWrites.Last();
            completed.RecordedImage = null; // 位圖交給有界寫入工作；停止監看及管理快取會等它完成。
            cacheWrites.Enqueue(Task.Run(async () =>
            {
                using (image)
                {
                    await previous.ConfigureAwait(false);
                    bool persisted=false;
                    try
                    {
                        persisted=diskCache.Save(saved,image,completed.RegionAtDispatch,replaceExisting:completed.ReplaceCache);
                        if (persisted && completed.ReplaceCache)
                            diskCache.UpdateRecord(saved.RecordPath,record.Lines,completed.RegionAtDispatch,manualOverride:false);
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Write("cache.disk_write_failed",new {exception_type=ex.GetType().Name},completed.Operation);
                    }
                    DiagnosticLog.Write("cache.disk_write_completed",new {region_id=record.RegionId,persisted},completed.Operation);
                }
            }));
        }

        // 只重用文字。分片依本幀合法段落槽重建，繪製仍扣本幀的圖元。
        private static IReadOnlyList<TranslationPanel> MapCachedPanels(CacheItem hit,IReadOnlyList<RectangleF> current,
            IReadOnlyList<RectangleF> currentSafeAreas)
        {
            if (hit.PanelParts?.Count is not >1 || hit.TranslationAreas?.Count!=current.Count) return null;
            var parts=new List<TranslationPanel>(hit.PanelParts.Count);
            foreach (var part in hit.PanelParts)
            {
                var from=hit.TranslationAreas[part.Row];
                var to=current[part.Row];
                if (from.IsEmpty || to.IsEmpty) return null;
                var area=RectangleF.Intersect(to,new RectangleF(
                    to.Left+(part.Area.Left-from.Left)*to.Width/from.Width,
                    to.Top+(part.Area.Top-from.Top)*to.Height/from.Height,
                    part.Area.Width*to.Width/from.Width,part.Area.Height*to.Height/from.Height));
                if (area.IsEmpty || currentSafeAreas?.Any(safe=>safe.Contains(area))!=true) return null;
                parts.Add(new TranslationPanel {Row=part.Row,Area=area,Text=part.Text});
            }
            return parts;
        }

        // 舊的單段 translate delegate 可回純文字；正式 service 仍以 ParseLayout 驗證 JSON，禁止說明文字進入覆蓋。
        private static readonly JsonSerializerSettings TranslationWithSourceJson = new() { NullValueHandling = NullValueHandling.Ignore };

        private static MenuTranslation.LayoutResult ParseRequestLayout(string text, int count)
        {
            if (count == 1 && !text.TrimStart().StartsWith("[", StringComparison.Ordinal))
                return new MenuTranslation.LayoutResult { Lines = new[] { text }, HasText = !string.IsNullOrWhiteSpace(text) };
            return MenuTranslation.ParseLayout(text, count,maximumCount:100);
        }

        // 2026-10-11 Steve Peng：位置由完整請求比例換回該區原位；格子外的 bbox 只捨棄 metadata。
        // 字高／行距使用實際原圖高，與整圖縮放比例無關；無效項沿用當頁本機量測，不改譯文。
        private static (RectangleF[] Areas, SourceTextMetrics Metrics) ReadReplyLayout(Flight member, MenuTranslation.LayoutResult layout)
        {
            int count = member.RequestAreas.Count;
            int wireHeight = member.HeadingWireHeight > 0 ? member.HeadingWireHeight : member.RequestBounds.Height;
            var areas = new RectangleF[count]; var heights = new float[count]; var pitches = new float[count];
            bool measured = false;
            for (int i = 0; i < count; i++)
            {
                if (member.SourceAreas[i].IsEmpty) continue;
                var expected = ProfileGeometry.ToScreen(member.SourceAreas[i], member.Bounds);
                var chosen = expected;
                // 2026-10-13 Steve Peng：LLM bbox 可能只回首行；anchor 與擦除域固定採完整本機 source ink。
                areas[i] = ProfileGeometry.ToRelative(chosen, member.Bounds);
                float height = (layout.GlyphHeightFractions?[i] ?? 0) * wireHeight;
                bool valid = float.IsFinite(height) && height >= 6 && height <= chosen.Height;
                heights[i] = valid ? height : member.SourceMetrics?.VisibleGlyphHeights?.ElementAtOrDefault(i) ?? 0;
                float pitch = (layout.LinePitchFractions?[i] ?? 0) * wireHeight;
                pitches[i] = float.IsFinite(pitch) && pitch >= heights[i] && pitch <= expected.Height ? pitch :
                    member.SourceMetrics?.LinePitches?.ElementAtOrDefault(i) ?? 0;
                measured |= valid;
            }
            return (areas, measured ? new SourceTextMetrics { SourceWidth=member.Bounds.Width, SourceHeight=member.Bounds.Height,
                CaptureId=member.RequestCaptureId, VisibleGlyphHeights=heights, LinePitches=pitches, Confidence=.7f } : null);
        }

        // 自動列欄由 LLM 判斷，貼回位置沿用當次原圖安全文字框；單欄仍是一段，多欄按原圖列序分欄。
        private static IReadOnlyList<RectangleF> AutomaticTranslationAreas(IReadOnlyList<RectangleF> sourceAreas,
            int rowCount, int columnCount, IReadOnlyList<RectangleF> fallbackAreas)
        {
            if (sourceAreas == null || sourceAreas.Count == 0 || columnCount <= 0) return fallbackAreas;
            if (sourceAreas.Count == columnCount && sourceAreas.All(area => !area.IsEmpty)) return sourceAreas;
            if (columnCount == 1)
            {
                var nonEmpty = sourceAreas.Where(area => !area.IsEmpty).ToArray();
                return nonEmpty.Length == 0 ? fallbackAreas : new[] { nonEmpty.Aggregate(RectangleF.Union) };
            }
            if (rowCount <= 0 || sourceAreas.Count != rowCount * columnCount) return fallbackAreas;
            var columns = new RectangleF[columnCount];
            for (int column = 0; column < columnCount; column++)
            {
                var cells = Enumerable.Range(0, rowCount).Select(row => sourceAreas[row * columnCount + column])
                    .Where(area => !area.IsEmpty).ToArray();
                columns[column] = cells.Length > 0 ? cells.Aggregate(RectangleF.Union) : fallbackAreas?.ElementAtOrDefault(column) ?? RectangleF.Empty;
            }
            return columns;
        }

        // 2026-10-05 Steve Peng：只記錄決策，不改動穩定、排程或重試時間。
        // 同一區域的相同觀察／排程原因最多每五秒一筆，持續等待仍可追查。
        private void RecordDecision(State state, string reason, DateTimeOffset now, bool observation = false)
        {
            string previous = observation ? state.ObserveReason : state.PumpReason;
            var loggedAt = observation ? state.ObserveLoggedAt : state.PumpLoggedAt;
            if (reason == previous && (now - loggedAt).TotalSeconds < 5) return;
            if (observation) { state.ObserveReason = reason; state.ObserveLoggedAt = now; }
            else { state.PumpReason = reason; state.PumpLoggedAt = now; }
            DiagnosticLog.Write("translation.decision", new { game_id = profile.Id, region_id = state.Region.Id, revision = state.Revision,
                reason, observation, has_text = state.Feature?.HasText == true,
                stable_ms = state.Feature?.HasText == true ? Math.Max(0, (state.LastMatchingCapturedAt - state.FirstMatchingCapturedAt).TotalMilliseconds) : 0,
                observations = state.MatchingObservationCount, capture_id = state.LastCaptureId, geometry_version = state.GeometryVersion,
                changed_source_fraction = state.ChangedSourceFraction,
                small_change_limit = state.Region.SmallChangeFraction,
                small_change_source = state.Region.AutomaticallyDetected ? "game.ScreenChangeFraction" : "region.SmallChangeFraction",
                content_evidence = state.SourceEvidence.ToString(), graphic_version = state.GraphicVersion,
                evidence_recheck_count = state.EvidenceObservations,
                required_stable_ms = profile.StableMs, failures = state.Failures, request_in_progress = flight != null }, state.Operation);
        }

        // 2026-11-17 Steve Peng：監看卡在不同檢查時曾都顯示等待，測試者無法知道原因。
        // 只更新已有文字的待處理區域。訊息相同不重送 UI，不影響判穩、派送或已貼譯文。
        private void PublishCheckStatus(State state, string status)
        {
            if (CaptureReaderSources && ReaderRequiresConfirmation(state) && ReaderCandidateCurrent(state))
                PublishReaderCandidate(state, true);
            if (state.Region.Enabled && state.Feature?.HasText == true && state.Lines == null &&
                !state.Suspended && !state.ForegroundOccluded && state.LastStatus != status)
                Publish(state, null, status);
        }

        private void WaitingStable(State state, DateTimeOffset now)
        {
            PublishCheckStatus(state, state.MatchingObservationCount < 2
                ? "等待文字穩定｜等下一次擷取"
                : "等待文字穩定｜尚未達設定時間");
            RecordDecision(state,state.AwaitingSince!=default&&(now-state.AwaitingSince).TotalSeconds>=2?"text_animating_or_unverified":"waiting_text_stable",now);
        }

        // 2026-10-11 Steve Peng：來源 Bitmap 由 controller 擁有，快照只保存文字內框的原始 RGB。
        // PNG 為管理記憶體，每區只保留最新一份；內容相同沿用原陣列，UI 解碼後自行釋放 Bitmap。
        private static bool RefreshSourceSnapshot(State state)
        {
            // 2026-12-01 Steve Peng：原位與外部原文曾重複編碼相同當幀裁圖。
            // 重用既有來源／裁切驗證與有界 PNG；不改內容判定、畫權或原圖所有權。
            var pixels = ReaderSnapshot(state);
            if (pixels == null)
            { bool hadSource = state.SourcePng != null; state.SourcePng = null; return hadSource; }
            if (state.SourcePng != null && pixels.AsSpan().SequenceEqual(state.SourcePng)) return false;
            state.SourcePng = pixels;
            return true;
        }

        // 2026-12-01 Steve Peng：每區只保留目前來源裁圖；不保存整場遊戲，不重用舊畫權。
        // 輸入為已核對當前文字的 State，輸出為獨立 PNG。無法證明原圖範圍時不提供裁圖。
        private static byte[] ReaderSnapshot(State state)
        {
            var crop = state.TextCrop;
            if (state.Image == null || crop.Size != state.Bounds.Size || crop.Width <= 0 || crop.Height <= 0 ||
                !new Rectangle(Point.Empty, state.Image.Size).Contains(crop)) return null;
            // 2026-12-01 Steve Peng：新的觀察可能沿用同一來源影像；同一影格也可能改裁切。
            // 以不可變原圖的 Capture ID 與實際裁切保存 PNG，不以觀察序號代替影像身分。
            // 只影響原畫對照與手動快照；當前內容核對及畫權仍由原呼叫端獨立判定。
            if (state.ReaderCapture == state.ImageCaptureId && state.ReaderRevision == state.Revision &&
                state.ReaderBounds == state.Bounds && state.ReaderCrop == crop) return state.ReaderPng;
            using var image = state.Image.Clone(crop, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var buffer = new System.IO.MemoryStream();
            image.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
            state.ReaderCapture = state.ImageCaptureId; state.ReaderRevision = state.Revision;
            state.ReaderBounds = state.Bounds; state.ReaderCrop = crop;
            return state.ReaderPng = buffer.ToArray();
        }

        private bool ReaderCandidateCurrent(State state) => state.Region.Enabled && state.Feature?.HasText == true &&
            !state.Suspended && !state.ForegroundOccluded && !state.EvidencePendingSince.HasValue &&
            state.MatchingObservationCount >= 2 && CanUseLatestRows(state) &&
            (state.LastMatchingCapturedAt-state.FirstMatchingCapturedAt).TotalMilliseconds >= profile.StableMs;

        private static bool ReaderRequiresConfirmation(State state) => state.Region.AutomaticallyDetected &&
            (state.Decision?.Kind is not (RegionKind.Dialogue or RegionKind.Menu) && state.Decision?.TextSourceQualified != true ||
                state.Failures > 0 && state.Lines == null);

        // 2026-12-01 Steve Peng：候選僅供玩家確認來源；不放行自動翻譯、不授予原位置畫權。
        // 與正常譯文使用同一序號及 Session/Capture 契約，失效時撤除候選。每區只持有一份有界裁圖。
        private void PublishReaderCandidate(State state, bool current)
        {
            byte[] png = current ? ReaderSnapshot(state) : null;
            current &= png != null;
            if (!current && !state.ReaderCandidatePublished) return;
            state.ReaderCandidatePublished = current;
            publish(new Update { Region = CloneRegion(state.Region), Sequence = ++updateSequence,
                Revision = state.Revision, GeometryVersion = state.GeometryVersion,
                VisibilityEpoch = state.VisibilityEpoch, SourceCaptureId = state.LastCaptureId,
                Bounds = state.Bounds, CaptureBounds = state.CaptureBounds, FrameBounds = state.FrameBounds,
                SourceViewport = state.Viewport, Intent = DisplayIntent.StatusOnly, DisplayState = DisplayIntent.ClearTranslation,
                ReaderPendingConfirmation = current, ReaderSourcePng = png, ReaderSourceCaptureId = state.LastCaptureId,
                ReaderSnapshotCaptureId = state.ImageCaptureId,
                Status = current ? "候選文字尚未自動送譯，請確認原畫" : "候選來源已失效",
                HasText = current, DiagnosticOperation = state.Operation });
        }

        // 2026-12-01 Steve Peng：只重用當幀已確認游標證據；不新增形狀辨識、不靠游標取得翻譯資格。
        // 單一游標在文字左側或上側、與一個回覆槽唯一對齊時才提供選取。交疊、遠距或多選取皆未知。
        private static int? ReaderSelection(State state, RectangleF[] areas)
        {
            if (state.Region.Kind != RegionKind.Menu || areas == null || areas.Length < 2 ||
                state.CursorProof?.Count is not > 0 || state.CursorProof.Count > 512 || state.TextCrop.IsEmpty) return null;
            // CursorProof可能逐列保存同一游標的水平run，不能把run數量當作游標數量。
            // ponytail: 已驗證足跡最多512段，使用原始矩形的O(n²)鄰接；超出即未知，不擴大影像掃描。
            var proof = state.CursorProof.Where(p => p.Width > 0 && p.Height > 0).ToArray();
            var visited = new bool[proof.Length]; var components = new List<Rectangle>();
            for (int seed = 0; seed < proof.Length; seed++)
            {
                if (visited[seed]) continue;
                var queue = new Queue<int>(); queue.Enqueue(seed); visited[seed] = true;
                var component = proof[seed];
                while (queue.Count > 0)
                {
                    int at = queue.Dequeue(); component = Rectangle.Union(component, proof[at]);
                    var adjacent = Rectangle.Inflate(proof[at], 1, 1);
                    for (int i = 0; i < proof.Length; i++)
                        if (!visited[i] && adjacent.IntersectsWith(proof[i])) { visited[i] = true; queue.Enqueue(i); }
                }
                components.Add(component);
            }
            if (components.Count != 1) return null;
            var cursor = components[0];
            var hits = new List<int>();
            for (int i = 0; i < areas.Length; i++)
            {
                var a = areas[i]; if (a.IsEmpty) continue;
                var box = ProfileGeometry.ToScreen(a, state.TextCrop);
                float height = box.Height, cy = cursor.Top + cursor.Height / 2f, cx = cursor.Left + cursor.Width / 2f;
                bool left = cursor.Right <= box.Left && box.Left - cursor.Right <= height * 1.5f && cy >= box.Top && cy < box.Bottom;
                bool above = cursor.Bottom <= box.Top && box.Top - cursor.Bottom <= height && cx >= box.Left && cx < box.Right;
                if (left || above) hits.Add(i);
            }
            return hits.Count == 1 ? hits[0] : null;
        }

        private static RectangleF? DamagePanel(Rectangle bounds, Rectangle viewport)
            => bounds.IsEmpty || viewport.IsEmpty || !viewport.Contains(bounds) ? null : ProfileGeometry.ToRelative(bounds, viewport);

        private BattleDamage.Template DamageTemplate(CacheItem record)
            => record.TranslationOrigin == "human" || record.PanelParts?.Count > 0 ? null :
                BattleDamage.Create(record.SourceRows, record.SourceLines, record.Lines, record.BattlePanel, profile.BattleDigitGlyphs);


        // 2026-11-28 Steve Peng：同一狀態區的分離比值列原被當成整段對話清底。
        // 從當幀已定位原子內的原始筆畫找斜線及兩側前景，只設保護孔，不辨讀或重畫數值。
        internal static Rectangle[] FindStandaloneRatioBands(MonitoredRowEvidence.Source source,
            IReadOnlyList<RectangleF> paintAreas) => FindStandaloneRatioEvidence(source, paintAreas).Select(row => row.Band).ToArray();

        private static (Rectangle Band, Rectangle Slash, int Step)[] FindStandaloneRatioEvidence(
            MonitoredRowEvidence.Source source, IReadOnlyList<RectangleF> paintAreas)
        {
            if (source == null || paintAreas is not { Count: >= 3 }) return Array.Empty<(Rectangle, Rectangle, int)>();
            var canvas = new Rectangle(Point.Empty, source.Domain.Size);
            var ink = source.OriginalInk ?? source.Ink;
            var bands = new List<(Rectangle Field, Rectangle Band, Rectangle Slash, int Step)>();
            var fields = paintAreas.Where(area => !area.IsEmpty).Select(area => ProfileGeometry.ToScreen(area, canvas))
                .Where(field => field.Height >= 7 && field.Width >= field.Height * 2.5 &&
                    field.Width <= field.Height * 9 && field.Width < canvas.Width * .86).ToArray();
            foreach (var field in fields)
            {
                if (!fields.Any(other => other != field && Math.Abs(other.Right - field.Right) <= field.Height / 2 &&
                    Math.Abs(other.Top - field.Top) >= field.Height)) continue;
                var scan = Rectangle.Intersect(Rectangle.Inflate(field, 0, Math.Max(1, field.Height / 5)), canvas);
                var pixels = new byte[scan.Width * scan.Height];
                for (int y = 0; y < scan.Height; y++)
                    for (int x = 0; x < scan.Width; x++)
                        if (ink[(scan.Y + y) * canvas.Width + scan.X + x] != 0)
                            pixels[y * scan.Width + x] = 1;
                var parts = RegionChangeDetector.Components(new RegionChangeDetector.Feature {
                    Width = scan.Width, Height = scan.Height, Pixels = pixels
                }).Select(points => (Bounds: RegionCursorAnalysis.ComponentBounds(points), Count: points.Count)).ToArray();
                var (inkRow, separator, step) = ReadRatioInkEvidence(parts, scan.Width, scan.Height, field.Height).FirstOrDefault();
                if (!inkRow.IsEmpty)
                {
                    separator.Offset(scan.Location);
                    bands.Add((field, Rectangle.FromLTRB(0, scan.Y + inkRow.Top, canvas.Width, scan.Y + inkRow.Bottom), separator, step));
                }
            }
            if (bands.Count < 2 || bands.Max(b => b.Field.Right) - bands.Min(b => b.Field.Right) >
                bands.Min(b => b.Field.Height) / 2) return Array.Empty<(Rectangle, Rectangle, int)>();
            var ordered = bands.Select(b => (b.Band, b.Slash, b.Step)).OrderBy(b => b.Band.Top).ToArray();
            // 有上下互不相交、靠同一欄右界的比值列，才有個別狀態列的分隔證據。
            return ordered.Zip(ordered.Skip(1), (a, b) => a.Band.Bottom < b.Band.Top).All(separate => separate)
                ? ordered : Array.Empty<(Rectangle, Rectangle, int)>();
        }

        // 只讀本列當前前景。先找格點斜線，再核對同列兩側夠高的原筆畫；不辨讀數值。
        internal static IEnumerable<Rectangle> ReadRatioInkRows(
            (Rectangle Bounds, int Count)[] parts, int width, int height, int referenceHeight) =>
            ReadRatioInkEvidence(parts, width, height, referenceHeight).Select(row => row.Ink);

        private static IEnumerable<(Rectangle Ink, Rectangle Slash, int Step)> ReadRatioInkEvidence(
            (Rectangle Bounds, int Count)[] parts, int width, int height, int referenceHeight)
        {
            // ponytail: 只支援同格點陣的分離斜線。反鋸齒或相連筆畫須獨立取證。
            var cells = parts.Where(p => p.Bounds.Width == p.Bounds.Height &&
                    p.Bounds.Width <= referenceHeight / 5 && p.Count == p.Bounds.Width * p.Bounds.Height)
                .Select(p => p.Bounds).ToHashSet();
            foreach (var first in cells)
            {
                int step = first.Width;
                var previous = first;
                previous.Offset(step, -step);
                if (cells.Contains(previous)) continue;
                var tail = first;
                tail.Offset(-step, step);
                int count = 1;
                while (cells.Contains(tail)) { count++; tail.Offset(-step, step); }
                int span = step * count;
                if (count < 5 || span < referenceHeight * .62 || span > referenceHeight * 1.12) continue;
                var stripe = Rectangle.FromLTRB(0, first.Top, width, Math.Min(height, tail.Top + step));
                var rowParts = parts.Select(p => p.Bounds).Where(box => box.IntersectsWith(stripe)).ToArray();
                bool left = rowParts.Any(box => box.Right <= tail.Right + step && box.Height >= span * .70);
                bool right = rowParts.Any(box => box.Left >= first.Right && box.Height >= span * .70);
                if (!left || !right) continue;
                var row = rowParts.Aggregate(Rectangle.Union);
                if (row.Top >= first.Top - step && row.Bottom < height)
                    yield return (row, Rectangle.FromLTRB(tail.X + step, first.Top, first.Right, tail.Top), step);
            }
        }

        // 2026-11-28 Steve Peng：已確認狀態欄的原數值變動原會觸發同名重送。
        // 兩幀皆能解開完整比值、且其餘原字通過同域比較時，只重用譯文，不傳遞原圖或畫權。
        internal static MonitoredRowEvidence.Result CompareStatusValueChange(
            MonitoredRowEvidence.Source prior, MonitoredRowEvidence.Source current, MonitoredRowEvidence.Result change,
            IReadOnlyList<RectangleF> atoms, double tolerance)
        {
            if (change.Content != MonitoredRowEvidence.Content.Changed || change.Gone || change.Occluded ||
                prior == null || current == null || prior.Domain != current.Domain || atoms is not { Count: > 0 } ||
                !prior.Excluded.AsSpan().SequenceEqual(current.Excluded)) return change;
            var before = FindStandaloneRatioEvidence(prior, atoms);
            var after = FindStandaloneRatioEvidence(current, atoms);
            if (before.Length != 2 || after.Length != before.Length ||
                !before.Select(row => row.Band).SequenceEqual(after.Select(row => row.Band))) return change;

            bool[] excluded = null;
            int width = prior.Domain.Width;
            foreach (var pair in before.Zip(after))
            {
                var band = pair.First.Band;
                int offset = band.Top * width;
                int count = band.Height * width;
                if (prior.Gray.AsSpan(offset, count).SequenceEqual(current.Gray.AsSpan(offset, count))) continue;
                if (!IsCompleteStatusRatio(prior, pair.First) || !IsCompleteStatusRatio(current, pair.Second)) return change;
                excluded ??= (bool[])prior.Excluded.Clone();
                Array.Fill(excluded, true, offset, count);
            }
            if (excluded == null) return change;
            var proof = MonitoredRowEvidence.Compare(prior with { Excluded = excluded }, current with { Excluded = excluded }, tolerance);
            return proof.Content == MonitoredRowEvidence.Content.Same && !proof.Occluded &&
                proof.Rows.Any(row => row.InkBefore > 0 && row.InkAfter > 0)
                ? proof with { Reason = "same_status_text_independent_values" } : change;
        }

        // ponytail: only the independently reviewed integer-grid font; a different or incomplete glyph retains normal comparison.
        private static readonly HashSet<ulong> StatusDigitInk = new()
        {
            0x7EC3C3C3C3C3C37E, 0x0303F30F0F030303, 0xFF3C3C3C3C3C3F3C,
            0xFF061C6060C3C37E, 0x7EC3C37878C3C37E, 0x60FF636262667C78,
            0x7EC3C0C0C07F03FF, 0x7EC3C37F7F03C37E, 0x1C1C386060C3C3FF, 0x7EC3C0FEFEC3C37E
        };

        private static bool IsCompleteStatusRatio(MonitoredRowEvidence.Source source,
            (Rectangle Band, Rectangle Slash, int Step) row)
        {
            var (band, slash, step) = row;
            if (step <= 0 || band.Height != 8 * step || (slash.Top - band.Top) % step != 0) return false;
            int right = slash.Right + slash.Top - band.Top;
            int left = right - band.Height;
            if (left <= band.Left || right >= band.Right) return false;
            int width = source.Domain.Width;
            var ink = source.OriginalInk ?? source.Ink;
            bool HasInk(int x, int y) => ink[y * width + x] != 0;
            int foreground = -1, background = -1;
            for (int y = band.Top; y < band.Bottom; y++)
            {
                int cell = right - (1 + (y - band.Top) / step) * step;
                for (int x = band.Left; x < band.Right; x++)
                {
                    int index = y * width + x;
                    if (source.Excluded[index]) return false;
                    bool filled = HasInk(x, y);
                    int gray = source.Gray[index];
                    if (filled)
                    {
                        if (foreground >= 0 && foreground != gray) return false;
                        foreground = gray;
                    }
                    else
                    {
                        if (background >= 0 && background != gray) return false;
                        background = gray;
                    }
                    // 例如 62/145 的斜線末格可接觸 2。完整格點斜線必須有原像素，分界中不能多出任何筆畫。
                    if (x >= left && x < right && filled != (x >= cell && x < cell + step)) return false;
                }
            }

            bool ReadOperand(int begin, int end)
            {
                int count = 0, start = -1, top = band.Bottom, bottom = band.Top;
                for (int x = begin; x <= end; x++)
                {
                    int first = band.Bottom, last = band.Top;
                    if (x < end)
                        for (int y = band.Top; y < band.Bottom; y++)
                            if (HasInk(x, y)) { first = Math.Min(first, y); last = y + 1; }
                    if (last > first)
                    {
                        if (start < 0) start = x;
                        top = Math.Min(top, first);
                        bottom = Math.Max(bottom, last);
                        continue;
                    }
                    if (start < 0) continue;
                    int w = x - start, h = bottom - top;
                    if (++count > 5 || w < step * 2 || w > h || h != band.Height - step ||
                        w % step != 0 || (top - band.Top) % step != 0) return false;
                    for (int dy = 0; dy < h; dy++)
                        for (int dx = 0; dx < w; dx++)
                            if (HasInk(start + dx, top + dy) != HasInk(start + dx / step * step, top + dy / step * step))
                                return false;
                    ulong mask = 0;
                    for (int dy = 0; dy < 8; dy++)
                        for (int dx = 0; dx < 8; dx++)
                            if (HasInk(start + (2 * dx + 1) * w / 16, top + (2 * dy + 1) * h / 16))
                                mask |= 1UL << (8 * dy + dx);
                    if (!StatusDigitInk.Contains(mask)) return false;
                    start = -1; top = band.Bottom; bottom = band.Top;
                }
                return count > 0;
            }
            return ReadOperand(band.Left, left) && ReadOperand(right, band.Right);
        }

        // 只投影已對應到當幀正文帶的譯文。原始送圖、原文和快取完整保留。
        // 2026-11-29 Steve Peng：以原始數字為主的多行對話原會將譯文重新併成段落，
        // 使保留的數值落在文字下方。只有原段、回覆與實測行帶一一對應時才分行排字。
        private static (RectangleF[] Areas, RectangleF[] Paint, string[] Lines, string[] Sources)? ProjectNumberedCaption(
            MonitoredRowEvidence.Source current, Rectangle canvas, RectangleF[] permitted, Rectangle number,
            string source, string translated, string value)
        {
            var ja = source.Split('\n', StringSplitOptions.TrimEntries);
            var zh = translated.Split('\n', StringSplitOptions.TrimEntries);
            if (ja.Length < 2 || ja.Length != zh.Length || current.Rows.Length != ja.Length ||
                ja.Any(string.IsNullOrWhiteSpace) || zh.Any(string.IsNullOrWhiteSpace)) return null;
            int index = Array.FindIndex(ja, line => line.StartsWith(value, StringComparison.Ordinal));
            if (index < 1 || !zh[index].StartsWith(value, StringComparison.Ordinal)) return null;
            zh[index] = zh[index][value.Length..].TrimStart();
            if (!zh[index].Any(char.IsLetter)) return null;

            var atoms = permitted.Select(area => ProfileGeometry.ToScreen(area,canvas)).ToArray();
            var areas = new RectangleF[ja.Length];
            var paint = new List<RectangleF>();
            int priorBottom = 0;
            for (int i = 0; i < areas.Length; i++)
            {
                var row = current.Rows[i];
                int top = row.Top-current.Domain.Top, bottom = row.Bottom-current.Domain.Top;
                if (top < priorBottom || bottom > canvas.Height) return null;
                priorBottom = bottom;
                var band = Rectangle.FromLTRB(0,top,canvas.Right,bottom);
                if (band.IntersectsWith(number) != (i == index)) return null;
                if (i == index) band = Rectangle.FromLTRB(number.Right,top,canvas.Right,bottom);
                var spans = atoms.Select(atom => Rectangle.Intersect(atom,band))
                    .Where(span => span.Width>0 && span.Height>=Math.Max(1,row.Height*3/4)).ToArray();
                if (spans.Length == 0) return null;
                areas[i] = ProfileGeometry.ToRelative(spans.Aggregate(Rectangle.Union),canvas);
                paint.AddRange(spans.Select(span=>ProfileGeometry.ToRelative(span,canvas)));
            }
            return (areas,paint.ToArray(),zh,ja);
        }

        private static (RectangleF[] Rows, RectangleF[] Paint, string[] Lines, string[] Sources)? ProjectStandaloneRatioRows(
            Rectangle canvas, Rectangle[] protectedBands, IReadOnlyList<RectangleF> paintAreas,
            IReadOnlyList<string> lines, IReadOnlyList<string> sources)
        {
            var original = sources is { Count: 1 } ? sources[0]?.Split('\n', StringSplitOptions.TrimEntries) : null;
            var translated = lines is { Count: 1 } ? lines[0]?.Split('\n', StringSplitOptions.TrimEntries) : null;
            if (original?.Length != protectedBands.Length * 2 || translated?.Length != original.Length)
                return null;
            var atoms = paintAreas.Select(area => ProfileGeometry.ToScreen(area, canvas)).ToArray();
            var rows = new List<RectangleF>();
            var paint = new List<RectangleF>();
            int top = 0;
            for (int i = 0; i < protectedBands.Length; i++)
            {
                int slot = i * 2;
                var operands = original[slot + 1].Replace('／', '/').Split('/');
                if (string.IsNullOrWhiteSpace(original[slot]) || string.IsNullOrWhiteSpace(translated[slot]) ||
                    operands.Length != 2 || operands.Any(part => part.Length == 0 || !part.All(char.IsDigit)))
                    return null;
                var guard = protectedBands[i];
                var slab = Rectangle.FromLTRB(0, top, canvas.Width, guard.Top);
                var text = atoms.Select(atom => Rectangle.Intersect(atom, slab))
                    .Where(area => area.Width > 0 && area.Height >= guard.Height / 2).ToArray();
                if (text.Length == 0) return null;
                rows.Add(ProfileGeometry.ToRelative(text.Aggregate(Rectangle.Union), canvas));
                paint.AddRange(text.Select(area => ProfileGeometry.ToRelative(area, canvas)));
                top = guard.Bottom;
            }
            if (atoms.Any(atom => atom.Top >= top)) return null;
            return (rows.ToArray(), paint.ToArray(), translated.Where((_, i) => i % 2 == 0).ToArray(),
                original.Where((_, i) => i % 2 == 0).ToArray());
        }

        private void Publish(State state, IReadOnlyList<string> lines, string status, string provider = null, string model = null, DisplayIntent? intent = null,
            Rectangle visibleAssociatedLabel = default, Bitmap visibleAssociatedFrame = null)
        {
            bool readerOnly = ReaderOnlyPresentation;
            var displayIntent = intent ?? (lines == null ? DisplayIntent.StatusOnly : DisplayIntent.SetTranslation);
            if (!CanTranslate(state) && displayIntent is not DisplayIntent.ClearTranslation and not DisplayIntent.SuspendTranslation) return;
            state.LastStatus = status;
            // 2026-10-16 Steve Peng：模型多回的空白行使手動監看也把兩行算成三行，字級過小。
            // 2026-10-18 Steve Peng：自動整塊中的空行是原列位置，移除會讓雙欄文字上移；手動監看保持原處理。
            if (lines != null && !(state.Region.AutomaticallyDetected && state.AutomaticRowCount > 0))
                lines = lines.Select(line => string.Join("\n", line.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(part => !string.IsNullOrWhiteSpace(part)))).ToArray();
            if (displayIntent == DisplayIntent.ClearTranslation || displayIntent == DisplayIntent.SetTranslation) state.Lines = lines;
            if (displayIntent == DisplayIntent.ClearTranslation) { state.TranslationAreas = null; state.LlmMetrics = null; state.SourcePng = null; state.AutomaticRowCount = 0; state.PanelParts=null; state.DeferredReply=null;
                state.SourceLines = null; state.DamageTemplate = null; state.ResultReadyTimestamp = 0; state.ResultOrigin = null; }
            if (displayIntent == DisplayIntent.SetTranslation && state.Lines != null) RefreshSourceSnapshot(state);
            // 每區只複製目前已接受的文字；換頁 Clear 先清 state.Lines，畫權局部拒絕不丟棄完整譯文。
            if (displayIntent == DisplayIntent.ClearTranslation) state.AcceptedTranslation = null;
            if (displayIntent == DisplayIntent.SetTranslation && state.Lines != null)
                state.AcceptedTranslation = (state.Lines.ToArray(), state.SourceLines?.ToArray(),
                    state.Revision, state.VisibilityEpoch, state.LastCaptureId);
            var accepted = state.AcceptedTranslation;
            var translationLines = accepted?.Lines?.ToArray();
            var translationSources = accepted?.Sources?.ToArray();
            // 此處尚未進行原位置投影；順序是已通過回覆核對的原始項目順序。
            var readerAreas = state.TranslationAreas?.ToArray();
            bool translationCurrent = accepted is { } content && content.Revision == state.Revision &&
                content.Epoch == state.VisibilityEpoch && state.Region.Enabled &&
                translationLines?.Any(line => !string.IsNullOrWhiteSpace(line)) == true &&
                state.Feature?.HasText == true && !state.Suspended && !state.ForegroundOccluded &&
                !state.EvidencePendingSince.HasValue && CanUseLatestRows(state) &&
                (content.Capture == state.LastCaptureId || state.SourceEvidence is ContentEvidence.SameContent or ContentEvidence.DecorationOnly);
            // 2026-11-30 Steve Peng：來源樣板快取保留原始回覆，閱讀視窗不能把舊傷害／恢復數值標成當前。
            // 沿既有兩側正文與當幀字形核對，只更新本次輸出的單一數值；快取、請求及原位置畫權不變。
            BattleDamage.Split currentCaption = null;
            if (translationCurrent && state.ResultOrigin is "memory_source" or "disk_source" &&
                BattleDamage.HasProtectedValue(translationSources))
            {
                currentCaption = BattleDamage.Match(state.DamageTemplate,
                    state.CurrentRowsCaptureId == state.LastCaptureId ? state.CurrentRows : null,
                    DamagePanel(state.Bounds, state.Viewport), profile.BattleDigitGlyphs, state.Region.SmallChangeFraction);
                const string digits = "[0-9０-９]+";
                if (currentCaption != null && translationLines is [string caption] && translationSources is [string source] &&
                    Regex.Matches(caption, digits).Count == 1 && Regex.Matches(source, digits).Count == 1)
                {
                    translationLines = new[] { Regex.Replace(caption, digits, currentCaption.Value) };
                    translationSources = new[] { Regex.Replace(source, digits, currentCaption.Value) };
                }
                else { translationCurrent = false; translationLines = null; translationSources = null; }
            }
            var updateRegion = CloneRegion(state.Region);
            // 呈現採既有段落排版，來源與快取身分不隨呈現方式改變，畫權仍由當幀證據取得。
            if(updateRegion.Kind==RegionKind.Unclassified && state.Decision?.TextSourceQualified==true)
                updateRegion.Kind=RegionKind.Dialogue;
            // 2026-10-21 Steve Peng：手動外框可在全畫面移位搜尋；UI 快照改帶本輪外框座標，仍能拒絕視窗移動後的舊回覆。
            if (!state.CaptureBounds.IsEmpty && !observedViewport.IsEmpty && observedViewport.Contains(state.CaptureBounds))
            {
                updateRegion.Bounds = ProfileGeometry.ToRelative(state.CaptureBounds, observedViewport);
                updateRegion.TextBounds = ProfileGeometry.ToRelative(state.TextCrop,
                    new Rectangle(Point.Empty, state.CaptureBounds.Size));
            }
            var visibleAreas = state.TranslationAreas?.ToArray() ?? state.Feature?.TextAreas?.ToArray();
            var safeAreas = (state.Feature?.SafeAreas ?? state.Feature?.TextAreas)?.ToArray();
            var visibleLines = state.Lines?.ToArray();
            var visibleSourceLines = state.SourceLines?.ToArray();
            string paintLimit = null;
            // 2026-11-30 Steve Peng：既有完整選單已核對來源槽與當幀字形，通用文字帶不能重設其排版畫區。
            // 重設 CorroboratedPaintBounds 曾讓二倍選項縮成6px；同 Capture、同選項槽的既有許可沿用。
            bool currentLiteralAuthority=state.Region.Kind==RegionKind.Menu &&
                state.Decision is {Kind:RegionKind.Menu,MenuItems:{Length:>0} currentSlots} &&
                currentSlots.Length==visibleLines?.Length && state.VerifiedTextPaintCaptureId==state.LastCaptureId &&
                state.CurrentVerifiedTextPaint.Length>0;
            if (state.Region is { AutomaticallyDetected: true, TextOnlyDetection: true, Kind: RegionKind.Menu } &&
                visibleLines != null && visibleAreas?.Length == visibleLines.Length &&
                visibleSourceLines?.Length == visibleLines.Length)
            {
                // 2026-11-23 Steve Peng：未確認來源列原先參加全欄共同字級搜尋。
                // 鄰列的一點幾何重疊不給這列畫權。保留原槽及回覆，只讓已核對列參與繪製。
                foreach (var pending in state.Region.UnconfirmedSourceAreas ?? Array.Empty<RectangleF>())
                {
                    var center = new PointF(pending.Left + pending.Width / 2, pending.Top + pending.Height / 2);
                    if (pending.IsEmpty || updateRegion.ConfirmedPaintAreas?.Any(area => area.Contains(center)) == true) continue;
                    var slots = Enumerable.Range(0, visibleAreas.Length)
                        .Where(i => !visibleAreas[i].IsEmpty && visibleAreas[i].Contains(center)).Take(2).ToArray();
                    if (slots.Length != 1) continue;
                    int slot = slots[0];
                    updateRegion.IgnoreAreas.Add(visibleAreas[slot]);
                    visibleLines[slot] = "";
                    paintLimit = "部分選項已翻譯｜未確認欄位保留原字";
                    DiagnosticLog.Write("overlay.menu_slot_kept_original", new { region_id = state.Region.Id,
                        capture_id = state.LastCaptureId, slot, pending }, state.Operation);
                }
                for (int i = 0; i < visibleLines.Length; i++)
                {
                    if (!KeepOriginalMenuValue(visibleSourceLines[i], visibleAreas[i], state.Bounds.Size)) continue;
                    visibleLines[i] = string.Empty;
                    visibleAreas[i] = RectangleF.Empty;
                    DiagnosticLog.Write("region.original_menu_value_kept",
                        new { region_id = state.Region.Id, capture_id = state.LastCaptureId, slot = i }, state.Operation);
                }

                if (displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly)
                {
                    var rejected = ProtectMenuNumberSuffixes(state,updateRegion,visibleAreas,visibleSourceLines,visibleLines);
                    // 2026-11-30 Steve Peng：數量一列不可靠時只拒絕該列全文，其他選項及原有回貼／快取照舊。
                    if (translationLines?.Length == visibleLines.Length)
                        foreach (int row in rejected) translationLines[row] = "";
                }
            }
            var png = state.SourcePng;
            RectangleF paintLabel = RectangleF.Empty;
            if (!visibleAssociatedLabel.IsEmpty)
            {
                var domain = state.Bounds;
                domain.Offset(-observedViewport.X, -observedViewport.Y);
                paintLabel = ProfileGeometry.ToRelative(visibleAssociatedLabel, domain);
            }
            // 2026-11-20 Steve Peng：首筆整列回覆已確認尾欄原值時，仍照舊保存原圖與完整回覆。
            // 只有回覆槽一對一屬於兩個分離的當幀安全框，才將數值從繪製投影移除。
            else if (state.Region is { AutomaticallyDetected: true, TextOnlyDetection: true, HasAssociatedShortText: true,
                         Kind: RegionKind.Dialogue, DetectorSafeAreas.Count: 2, ConfirmedPaintAreas.Count: 2 } &&
                     state.PanelParts == null && visibleAreas is { Length: 2 } &&
                     HasIdenticalIndependentNumber(visibleLines, visibleSourceLines))
            {
                var label = state.Region.ConfirmedPaintAreas[0];
                var numeric = state.Region.ConfirmedPaintAreas[1];
                if (label.Left > numeric.Left) (label, numeric) = (numeric, label);
                if (label.Right <= numeric.Left && !visibleAreas[0].IsEmpty && !visibleAreas[1].IsEmpty)
                {
                    // 2026-11-21 Steve Peng：送出槽可包含同欄的原字上緣及內距，繪製框可能較窄。
                    // 當幀兩個安全來源框皆可一對一核對時，依來源框確認欄位，繪製仍使用原名稱框。
                    var nameSource = state.Region.DetectorSafeAreas[0];
                    var valueSource = state.Region.DetectorSafeAreas[1];
                    if (nameSource.Left > valueSource.Left) (nameSource, valueSource) = (valueSource, nameSource);
                    if (label.Contains(visibleAreas[0]) && numeric.Contains(visibleAreas[1]) ||
                        nameSource.Right <= valueSource.Left && nameSource.Contains(label) && valueSource.Contains(numeric) &&
                        nameSource.Contains(visibleAreas[0]) && valueSource.Contains(visibleAreas[1]))
                        paintLabel = label;
                }
            }
            if (!paintLabel.IsEmpty && visibleAreas != null)
            {
                // 投影只影響當幀繪製，完整回覆、快取與請求來源照原契約。
                var visible = paintLabel;
                var kept = Enumerable.Range(0, Math.Min(visibleLines?.Length ?? 0, visibleAreas.Length))
                    .Select(i => (Index: i, Area: RectangleF.Intersect(visibleAreas[i], visible)))
                    .Where(item => item.Area.Width > 0 && item.Area.Height > 0).ToArray();
                visibleLines = kept.Select(item => visibleLines[item.Index]).ToArray();
                visibleSourceLines = visibleSourceLines == null ? null :
                    kept.Select(item => item.Index < visibleSourceLines.Length ? visibleSourceLines[item.Index] : null).ToArray();
                visibleAreas = kept.Select(item => item.Area).ToArray();
                RectangleF[] Intersections(IEnumerable<RectangleF> areas) => areas?.Select(a => RectangleF.Intersect(a, visible))
                    .Where(a => a.Width > 0 && a.Height > 0).ToArray();
                safeAreas = Intersections(safeAreas);
                updateRegion.ConfirmedPaintAreas = Intersections(updateRegion.ConfirmedPaintAreas);
                updateRegion.DetectorSafeAreas = Intersections(updateRegion.DetectorSafeAreas)?.ToList();
                if (visibleAssociatedFrame != null)
                {
                    using var buffer = new System.IO.MemoryStream();
                    visibleAssociatedFrame.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
                    png = buffer.ToArray();
                }
            }
            var panels = visibleAssociatedLabel.IsEmpty ? state.PanelParts : null;
            bool automaticDialoguePaint = visibleLines != null && state.Region.AutomaticallyDetected &&
                updateRegion.Kind==RegionKind.Dialogue;
            bool hasBattleSourceValue = automaticDialoguePaint && BattleDamage.HasProtectedValue(visibleSourceLines);
            bool wrappedValueRequired = automaticDialoguePaint && state.Decision?.WrappedValue != null;
            var current = state.CurrentRowsCaptureId == state.LastCaptureId ? state.CurrentRows : null;
            // 2026-11-23 Steve Peng：回覆漏辨讀數值時原先會落入整句清底。
            // 當幀有數字或取不到已啟用字形查核的原圖時，必須先證明兩側畫權。
            // 已由戰鬥分割取得當幀畫區者，數字已排除，不以整塊原圖再次撤銷。
            bool battlePaintReviewed = wrappedValueRequired || hasBattleSourceValue || automaticDialoguePaint &&
                profile.BattleDigitGlyphs?.Count is >= 2 and <= 10 &&
                (current == null || BattleDamage.HasVisibleValue(current, profile.BattleDigitGlyphs));
            if (battlePaintReviewed)
            {
                var template = state.DamageTemplate;
                var split = hasBattleSourceValue && !wrappedValueRequired ? currentCaption ?? BattleDamage.Match(template, current, DamagePanel(state.Bounds, state.Viewport),
                    profile.BattleDigitGlyphs, state.Region.SmallChangeFraction) : null;
                var canvas = new Rectangle(Point.Empty, state.Bounds.Size);
                var permitted = updateRegion.ConfirmedPaintAreas ?? Array.Empty<RectangleF>();
                var words = (Left: template?.Left, Right: template?.Right);
                bool wrapped = false;
                if (split == null && hasBattleSourceValue && state.ImageCaptureId == state.LastCaptureId &&
                    current?.Domain == new Rectangle(state.Bounds.X - state.Viewport.X,
                        state.Bounds.Y - state.Viewport.Y, canvas.Width, canvas.Height) &&
                    BattleDamage.FindWrapped(current,state.Image,state.TextCrop,permitted,visibleSourceLines,
                        visibleLines,wrappedDamageDigits,state.Region.BackgroundTolerance) is { } currentWrap)
                {
                    split = currentWrap.Split;
                    words = (currentWrap.Left,currentWrap.Right);
                    wrapped = true;
                }
                bool inline = false;
                if (split == null && hasBattleSourceValue && !wrappedValueRequired &&
                    state.ImageCaptureId == state.LastCaptureId &&
                    current?.Domain == new Rectangle(state.Bounds.X-state.Viewport.X,
                        state.Bounds.Y-state.Viewport.Y,canvas.Width,canvas.Height) &&
                    BattleDamage.FindInline(current,state.Image,state.TextCrop,visibleSourceLines,
                        visibleLines,wrappedDamageDigits,state.Region.BackgroundTolerance) is { } currentInline)
                {
                    split=currentInline.Split;
                    words=(currentInline.Left,currentInline.Right);
                    inline=true;
                }
                bool clippedBattleInk = false;
                RectangleF[] ToPaint(Rectangle box)
                {
                    if (box.IsEmpty) return Array.Empty<RectangleF>();
                    box.Offset(-current.Domain.X, -current.Domain.Y);
                    // 2026-11-23 Steve Peng：框只少量截頂時，使用當幀許可內的同欄交集。
                    // 未獲准的字緣保留原畫，任何區域均不得跨過數字。
                    var safe = permitted.Select(area => Rectangle.Intersect(ProfileGeometry.ToScreen(area, canvas),box))
                        .Where(area => area.Width == box.Width).OrderByDescending(area => area.Height).FirstOrDefault();
                    clippedBattleInk |= safe != box;
                    return !safe.IsEmpty && safe.Height >= box.Height - Math.Max(2,box.Height/8)
                        ? new[] { ProfileGeometry.ToRelative(safe,canvas) } : Array.Empty<RectangleF>();
                }
                var left = Array.Empty<RectangleF>();
                var right = Array.Empty<RectangleF>();
                if (split != null && current.Domain.Size == canvas.Size)
                {
                    left = ToPaint(split.Before);
                    right = ToPaint(split.After);
                    var number = split.Number;
                    number.Offset(-current.Domain.X, -current.Domain.Y);
                    updateRegion.IgnoreAreas.Add(ProfileGeometry.ToRelative(number, canvas));
                }
                panels = null;
                visibleSourceLines = null;
                visibleAreas = safeAreas = left.Concat(right).ToArray();
                updateRegion.ConfirmedPaintAreas = safeAreas;
                updateRegion.DetectorSafeAreas = safeAreas.ToList();
                if (safeAreas.Length < 2 || clippedBattleInk) paintLimit = "部分戰鬥文字已翻譯｜數值及未確認畫區保留原字";
                visibleLines = (left.Length == 0 ? Enumerable.Empty<string>() : new[] { words.Left })
                    .Concat(right.Length == 0 ? Enumerable.Empty<string>() : new[] { words.Right }).ToArray();
                if (visibleLines.Length == 0)
                {
                    // 需要撤掉同區舊譯，即使這筆完整回覆仍是有效的快取。
                    displayIntent = DisplayIntent.ClearTranslation;
                    visibleLines = null;
                }
                DiagnosticLog.Write("overlay.damage_projection", new { region_id = state.Region.Id, capture_id = state.LastCaptureId,
                    value = split?.Value, retained_original = split?.Number, drawn_ranges = safeAreas.Length, clipped_ink = clippedBattleInk,
                    reason = split != null ? (inline ? "current_inline_split" : wrapped ? "current_wrapped_split" : "current_split") : current == null ? "current_rows_unavailable" :
                        hasBattleSourceValue ? "unproven_split" : "unmapped_current_value" }, state.Operation);
                currentLiteralAuthority=visibleLines is {Length:>0} && safeAreas is {Length:>0};
            }
            bool statusColumn = state.Region.VerifiedPanelRole == PanelFieldRole.StatusColumn;
            if (automaticDialoguePaint && displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly)
            {
                var portions = panels == null && visibleAreas is { Length: 1 } && visibleLines is { Length: 1 } &&
                    current?.Domain == new Rectangle(state.Bounds.X - state.Viewport.X, state.Bounds.Y - state.Viewport.Y,
                        state.Bounds.Width, state.Bounds.Height) && png != null
                    ? FindStandaloneRatioBands(current, updateRegion.ConfirmedPaintAreas) : Array.Empty<Rectangle>();
                if (portions.Length > 0 || statusColumn)
                {
                    var canvas = new Rectangle(Point.Empty, state.Bounds.Size);
                    var projected = portions.Length > 0
                        ? ProjectStandaloneRatioRows(canvas, portions, updateRegion.ConfirmedPaintAreas,
                            visibleLines, visibleSourceLines) : null;
                    // 2026-11-30 Steve Peng：獨立 HP／MP 原值會變動，全文不能把首次回覆的數值當成目前值。
                    // 只有本幀完整狀態欄及原／譯文逐列對應成立時，保留名稱與狀態，數值明示由遊戲原畫讀取。
                    // 不新增數字分類、API 或畫權；未證明的數值全文不標記為當前內容。
                    if (statusColumn && translationCurrent)
                    {
                        var full = translationLines is [string caption] ? caption.Split('\n') : null;
                        var source = translationSources is [string original] ? original.Split('\n') : null;
                        const string ratio = @"\A\s*[0-9０-９]+[/／][0-9０-９]+\s*\z";
                        bool paired = projected != null && source?.Length == portions.Length * 2 && full?.Length == source.Length &&
                            Enumerable.Range(0, portions.Length).All(i => Regex.IsMatch(source[i * 2 + 1], ratio) &&
                                Regex.IsMatch(full[i * 2 + 1], ratio) && source[i * 2 + 1].Trim().Normalize(NormalizationForm.FormKC) ==
                                    full[i * 2 + 1].Trim().Normalize(NormalizationForm.FormKC));
                        if (paired)
                            translationLines = new[] { string.Join("\n", full.Select((line, i) => i % 2 == 0 ? line : "〔數值請看遊戲原畫〕")) };
                        else { translationCurrent = false; translationLines = null; translationSources = null; }
                    }
                    updateRegion.IgnoreAreas.AddRange(portions.Select(box => ProfileGeometry.ToRelative(box, canvas)));
                    safeAreas = projected?.Paint ?? Array.Empty<RectangleF>();
                    currentLiteralAuthority=projected!=null && safeAreas.Length>0;
                    updateRegion.ConfirmedPaintAreas = safeAreas;
                    updateRegion.DetectorSafeAreas = safeAreas.ToList();
                    visibleAreas = projected?.Rows;
                    visibleLines = projected?.Lines;
                    visibleSourceLines = projected?.Sources;
                    paintLimit = "原始數值保留";
                    // 回覆漏列或次序無法核對時撤下本區舊譯，仍保留完整回覆供原來源重用。
                    if (projected == null) displayIntent = DisplayIntent.ClearTranslation;
                    DiagnosticLog.Write("overlay.standalone_ratio_rows", new { region_id = state.Region.Id,
                        capture_id = state.LastCaptureId, guards = portions, painted_rows = projected?.Rows.Length ?? 0 }, state.Operation);
                }
                // 2026-11-29 Steve Peng：整段對話框不能自行授予數字及不明筆畫的清底權。
                // 只投影當幀原筆畫獨立確認的文字。其餘像素一律保留原畫，完整譯文仍可入快取。
                // 2026-12-01 Steve Peng：純外部模式不產生原位置清底／局部中文字投影。
                // 已核對正文、快取原值補驗、選單數值拒收及狀態欄動態原值處理仍保留。
                else if (!readerOnly && !battlePaintReviewed)
                {
                    var canvas = new Rectangle(Point.Empty,state.Bounds.Size);
                    bool currentSnapshot = state.ImageCaptureId == state.LastCaptureId && state.Image != null &&
                        current?.Domain == new Rectangle(state.Bounds.X-state.Viewport.X,state.Bounds.Y-state.Viewport.Y,
                            canvas.Width,canvas.Height) && state.TextCrop.Size == canvas.Size && png != null &&
                        new Rectangle(Point.Empty,state.Image.Size).Contains(state.TextCrop);
                    bool translatedNumber = MixedLiteralProjection.ContainsNumber(visibleLines);
                    var claimed = visibleSourceLines is [string source]
                        ? System.Text.RegularExpressions.Regex.Matches(
                            source.Normalize(System.Text.NormalizationForm.FormKC),@"([0-9]+)([両円]?)")
                        : null;
                    bool reported = claimed is { Count:>0 } || MixedLiteralProjection.ContainsNumber(visibleSourceLines) ||
                        translatedNumber;
                    bool keepMoneyUnit = claimed is { Count:1 } && claimed[0].Groups[2].Length>0;
                    var holes = currentSnapshot && !translatedNumber
                        ? wrappedDamageDigits.Value?.NumericPaintHoles(state.Image,state.TextCrop,keepMoneyUnit,
                            guardUnreported: !reported) : null;
                    bool IsConfirmedNumber() => holes is { Length:1 } && holes[0].Confirmed is { } observedValue &&
                        claimed is { Count:1 } && claimed[0].Groups[1].Value==observedValue;
                    bool knownSourceNumber=IsConfirmedNumber();
                    if (knownSourceNumber && keepMoneyUnit && !translatedNumber && visibleLines is [string moneyText])
                    {
                        var normalized=moneyText.Normalize(NormalizationForm.FormKC);
                        var amount=TrailingWrittenCurrency.Match(normalized);
                        if (amount.Success && (claimed[0].Groups[2].Value=="両"
                            ? amount.Groups[2].Value=="兩" : amount.Groups[2].Value is "圓" or "元"))
                        {
                            var numeral=amount.Groups[1].Value[0];
                            int value=numeral is '〇' ? 0 : numeral is '兩' ? 2 : "零一二三四五六七八九".IndexOf(numeral);
                            var preceding=normalized[..amount.Index].TrimEnd();
                            bool same=value>=0 && claimed[0].Groups[1].Value==value.ToString(
                                System.Globalization.CultureInfo.InvariantCulture);
                            if (same && preceding.Any(char.IsLetter))
                                visibleLines=new[]{preceding};
                            else
                            {
                                knownSourceNumber=false;
                                visibleLines=null;
                            }
                            DiagnosticLog.Write("overlay.trailing_currency",new {region_id=state.Region.Id,
                                capture_id=state.LastCaptureId,value,confirmed=same},state.Operation);
                        }
                    }
                    bool localVeto = !reported && holes is { Length: > 0 };
                    if (reported || localVeto)
                    {
                        MixedLiteralProjection.Part local = null;
                        if (reported && currentSnapshot)
                        {
                            var exclusions = updateRegion.IgnoreAreas.Concat(state.CursorAreas ?? Array.Empty<RectangleF>())
                                .Concat(updateRegion.MatchedGraphics ?? Array.Empty<RectangleF>())
                                .Select(box=>ProfileGeometry.ToScreen(box,canvas)).ToArray();
                            if (translatedNumber)
                                local = mixedLiteral.Project(state.Image,state.TextCrop,safeAreas,exclusions,
                                    visibleSourceLines,visibleLines,updateRegion.VerifiedPanelRole == PanelFieldRole.CompactNumberCaption);
                            // 2026-11-29 Steve Peng：原圖的數字已留在同段，回覆中的同一數字不再重畫。
                            // 先比對實際原筆畫與單一明示值。多值、異值或不完整貨幣均不能取得整段畫權。
                            if (local==null && translatedNumber && claimed is { Count:1 } &&
                                visibleLines is [string translated] && safeAreas is { Length:>0 })
                            {
                                var normalized=translated.Normalize(System.Text.NormalizationForm.FormKC);
                                var values=System.Text.RegularExpressions.Regex.Matches(normalized,@"([0-9]+)([兩圓元]?)");
                                if (values.Count==1 && values[0].Groups[1].Value==claimed[0].Groups[1].Value &&
                                    (!keepMoneyUnit || values[0].Groups[2].Length==1))
                                {
                                    var value=values[0];
                                    int width=keepMoneyUnit ? value.Length : value.Groups[1].Length;
                                    string remainder=normalized.Remove(value.Index,width).Trim();
                                    if (remainder.Any(char.IsLetter))
                                    {
                                        holes=wrappedDamageDigits.Value?.NumericPaintHoles(state.Image,state.TextCrop,keepMoneyUnit);
                                        knownSourceNumber=IsConfirmedNumber();
                                        var textRows=visibleSourceLines[0].Normalize(System.Text.NormalizationForm.FormKC).Split('\n');
                                        int rowIndex=Array.FindIndex(textRows,row=>row.TrimStart().StartsWith(
                                            claimed[0].Groups[1].Value,StringComparison.Ordinal));
                                        bool firstRow=rowIndex==0 && value.Index==0 && claimed[0].Index==0;
                                        string suffix=normalized[(value.Index+width)..].Trim();
                                        bool followingRow=rowIndex>0 && value.Index>0 && suffix.Any(char.IsLetter);
                                        if (!knownSourceNumber && !keepMoneyUnit && textRows.Length>=2 &&
                                            current.Rows.Length==textRows.Length && (firstRow||followingRow) &&
                                            current.Rows[rowIndex].Height is >= 12 and <= 90 && state.TextCrop.Width<=800 &&
                                            wrappedDamageDigits.Value is { } reader)
                                        {
                                            // 2026-11-29 Steve Peng：多列正文可能在別列有相似數字的筆畫。
                                            // 原文列數須與當幀一致。只在數字所在列確認原筆畫與鄰字，
                                            // 保留原數字；後續列只顯示數字後方的語意，其餘原樣保留。
                                            var line=current.Rows[rowIndex];
                                            var localBand=new Rectangle(0,line.Top-current.Domain.Top,canvas.Width,line.Height);
                                            var imageBand=localBand;
                                            imageBand.Offset(state.TextCrop.Location);
                                            using var rowImage=state.Image.Clone(imageBand,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                                            var leading=firstRow ? reader.ReadLeadingModelCrop(rowImage) : null;
                                            var limit=localBand;
                                            var nativeGuard=Rectangle.Empty;
                                            if (leading?.Value==value.Value && leading.Glyphs.All(glyph=>glyph.Confidence>=.97f))
                                                nativeGuard=Rectangle.Inflate(leading.Bounds,2,2);
                                            else if (followingRow)
                                            {
                                                var localHoles=reader.NumericPaintHoles(rowImage,
                                                    new Rectangle(Point.Empty,rowImage.Size),guardUnreported:true);
                                                if (localHoles.Length>0 && localHoles[0].Confirmed==value.Value)
                                                {
                                                    var number=localHoles[0].Bounds;
                                                    var prefix=new Rectangle(line.Left,line.Top,number.Left,line.Height);
                                                    int next=localHoles.Skip(1).Select(hole=>hole.Bounds.Left).DefaultIfEmpty(rowImage.Width).Min();
                                                    // 字首完整、前方確為底色。鄰字接觸列界或後方有疑似數字時，
                                                    // 仍保留原加標記區，只准在兩個保護範圍之間顯示後段。
                                                    if (number.Top>0 && number.Bottom<rowImage.Height && next>number.Right &&
                                                        MonitoredRowEvidence.ReadVisibleField(current,prefix) is { } clear &&
                                                        clear.Ink.All(ink=>ink==0))
                                                    {
                                                        nativeGuard=number;
                                                        limit=Rectangle.FromLTRB(number.Right,localBand.Top,next,localBand.Bottom);
                                                    }
                                                }
                                            }
                                            if (!nativeGuard.IsEmpty)
                                            {
                                                var guard=nativeGuard;
                                                guard.Offset(localBand.Location);
                                                guard=Rectangle.Intersect(canvas,guard);
                                                if (!exclusions.Any(box=>box.IntersectsWith(guard)))
                                                {
                                                    var band = ProfileGeometry.ToRelative(limit,canvas);
                                                    var confirmed = safeAreas.Select(box=>RectangleF.Intersect(box,band))
                                                        .Where(box=>box is { Width:>0, Height:>0 }).ToArray();
                                                    if (confirmed.Length>0)
                                                    {
                                                        holes = reader.NumericPaintHoles(state.Image,state.TextCrop,guardUnreported:true)
                                                            .Append((guard,value.Value)).ToArray();
                                                        safeAreas=confirmed;
                                                        visibleAreas=new[]{confirmed.Aggregate(RectangleF.Union)};
                                                        if (followingRow)
                                                        {
                                                            var outside=new[]{Rectangle.FromLTRB(0,0,canvas.Right,limit.Top),
                                                                Rectangle.FromLTRB(0,limit.Bottom,canvas.Right,canvas.Bottom),
                                                                Rectangle.FromLTRB(0,limit.Top,limit.Left,limit.Bottom),
                                                                Rectangle.FromLTRB(limit.Right,limit.Top,canvas.Right,limit.Bottom)};
                                                            updateRegion.IgnoreAreas.AddRange(outside.Where(box=>box.Width>0 && box.Height>0)
                                                                .Select(box=>ProfileGeometry.ToRelative(box,canvas)));
                                                            remainder=suffix;
                                                        }
                                                        knownSourceNumber=true;
                                                    }
                                                }
                                            }
                                            DiagnosticLog.Write("overlay.first_band_value",new {
                                                region_id=state.Region.Id, capture_id=state.LastCaptureId,
                                                band=line, row_index=rowIndex, number_box=nativeGuard, local_limit=limit,
                                                confirmed=knownSourceNumber },state.Operation);
                                        }
                                        if (knownSourceNumber)
                                        {
                                            var projectedRows = !keepMoneyUnit && visibleAreas is { Length:1 } &&
                                                holes is [var held] && held.Confirmed == value.Value
                                                ? ProjectNumberedCaption(current,canvas,safeAreas,held.Bounds,
                                                    visibleSourceLines[0],normalized,value.Value) : null;
                                            if (projectedRows is { } verified)
                                            {
                                                visibleAreas=verified.Areas;
                                                safeAreas=verified.Paint;
                                                visibleLines=verified.Lines;
                                                visibleSourceLines=verified.Sources;
                                                DiagnosticLog.Write("region.numbered_caption_rows",new {
                                                    region_id=state.Region.Id,capture_id=state.LastCaptureId,rows=visibleAreas.Length
                                                },state.Operation);
                                            }
                                            else visibleLines=new[]{remainder};
                                        }
                                    }
                                }
                            }
                            if (local==null && !knownSourceNumber)
                                local=MixedLiteralProjection.BlankCaption(state.Image,state.TextCrop,exclusions,
                                    visibleSourceLines,visibleLines,updateRegion.Style.Padding);
                        }
                        panels = null;
                        bool useHoles = local==null && safeAreas is { Length: > 0 } &&
                            (localVeto || knownSourceNumber);
                        if (useHoles)
                            updateRegion.IgnoreAreas.AddRange(holes.Select(hole=>ProfileGeometry.ToRelative(hole.Bounds,canvas)));
                        else if (local == null)
                        {
                            displayIntent = DisplayIntent.ClearTranslation;
                            visibleLines = visibleSourceLines = null;
                            visibleAreas = safeAreas = Array.Empty<RectangleF>();
                        }
                        else
                        {
                            var area = local.Bounds;
                            // 明確排除核准筆畫以外的畫區，禁止下游清底或字緣補取跨出本幀證據。
                            var outside = new[] { Rectangle.FromLTRB(0,0,canvas.Width,area.Top),
                                Rectangle.FromLTRB(0,area.Bottom,canvas.Width,canvas.Height),
                                Rectangle.FromLTRB(0,area.Top,area.Left,area.Bottom),
                                Rectangle.FromLTRB(area.Right,area.Top,canvas.Width,area.Bottom) };
                            updateRegion.IgnoreAreas.AddRange(outside.Where(box=>box.Width>0&&box.Height>0)
                                .Select(box=>ProfileGeometry.ToRelative(box,canvas)));
                            visibleAreas = safeAreas = new[] { ProfileGeometry.ToRelative(area,canvas) };
                            visibleLines = new[] { local.Translation };
                            visibleSourceLines = new[] { local.Source };
                        }
                        updateRegion.ConfirmedPaintAreas = safeAreas;
                        updateRegion.DetectorSafeAreas = safeAreas.ToList();
                        // 2026-11-30 Steve Peng：未報數值的保護孔不證明其餘筆畫屬於文字。
                        // 保留疑似數字孔，仍須執行下方當幀文字歸屬；已核對數值投影沿原證據。
                        currentLiteralAuthority=local!=null || useHoles && knownSourceNumber;
                        paintLimit = "原數值與未確認筆畫保留";
                        DiagnosticLog.Write("overlay.current_mixed_literal",new { region_id=state.Region.Id,
                            capture_id=state.LastCaptureId, authority=local?.Bounds, literal=local?.Source, localVeto, useHoles,
                            held = useHoles ? holes.Select(hole=>hole.Bounds).ToArray() : null },state.Operation);
                    }
                }
            }
            // 2026-11-29 Steve Peng：單列自動正文在複雜地圖上仍可送譯，但模型文字框不能批准清除框內圖元。
            // 本幀底色無法覆核時撤掉清底及繪製，來源與合法快取維持原契約。已有分離欄位仍走原畫權。
            if (!readerOnly && automaticDialoguePaint && displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly &&
                state.Region is { TextOnlyDetection: true, AssociatedNameOnly: false, VerifiedPanelRole: PanelFieldRole.None } &&
                !battlePaintReviewed && paintLabel.IsEmpty && panels == null && visibleLines is [string text] &&
                !text.Contains('\n') && current is { Rows.Length: 1 } && state.ImageCaptureId == state.LastCaptureId &&
                state.Image != null && state.TextCrop.Size == current.Domain.Size &&
                !new TextPanelMap(state.Image, state.Region.BackgroundTolerance)
                    .HasCurrentPaintBackdrop(state.TextCrop, state.Region.MinimumBackgroundFraction))
            {
                displayIntent = DisplayIntent.ClearTranslation;
                visibleLines = visibleSourceLines = null;
                visibleAreas = safeAreas = Array.Empty<RectangleF>();
                updateRegion.ConfirmedPaintAreas = safeAreas;
                updateRegion.DetectorSafeAreas = new List<RectangleF>();
                paintLimit = "原畫背景與圖元待確認";
                DiagnosticLog.Write("overlay.textured_backdrop_preserved", new { region_id = state.Region.Id,
                    capture_id = state.LastCaptureId, source = current.Domain }, state.Operation);
            }

            if (!readerOnly && automaticDialoguePaint && visibleLines != null && panels == null &&
                displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly &&
                state.ImageCaptureId == state.LastCaptureId &&
                current?.Domain == new Rectangle(state.Bounds.X-state.Viewport.X,state.Bounds.Y-state.Viewport.Y,
                    state.Bounds.Width,state.Bounds.Height) &&
                MonitoredRowEvidence.FindDialogueTopGraphic(current) is { IsEmpty: false } topGraphic)
            {
                var canvas = new Rectangle(Point.Empty,state.Bounds.Size);
                var body = ProfileGeometry.ToRelative(Rectangle.FromLTRB(0,topGraphic.Bottom,canvas.Right,canvas.Bottom),canvas);
                RectangleF[] Inside(IEnumerable<RectangleF> areas) =>
                    areas?.Select(area=>RectangleF.Intersect(area,body)).ToArray();
                updateRegion.IgnoreAreas.Add(ProfileGeometry.ToRelative(topGraphic,canvas));
                updateRegion.ConfirmedPaintAreas=Inside(updateRegion.ConfirmedPaintAreas);
                updateRegion.DetectorSafeAreas=Inside(updateRegion.DetectorSafeAreas)?.ToList();
                visibleAreas=Inside(visibleAreas);
                safeAreas=Inside(safeAreas);
                DiagnosticLog.Write("overlay.dialogue_top_graphic",new { region_id=state.Region.Id,
                    capture_id=state.LastCaptureId, guard=topGraphic },state.Operation);
            }
            if (!readerOnly && state.Region.VerifiedPanelRole==PanelFieldRole.StatusLabels &&
                displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly)
            {
                var fields=new List<RectangleF>();
                if (state.ImageCaptureId==state.LastCaptureId && state.Image!=null &&
                    visibleAreas?.Length==visibleLines?.Length && visibleLines?.Length==visibleSourceLines?.Length &&
                    visibleAreas is {Length:>0})
                {
                    var canvas=new Rectangle(Point.Empty,state.TextCrop.Size);
                    var approved=updateRegion.ConfirmedPaintAreas ?? Array.Empty<RectangleF>();
                    var originalFields=visibleAreas.Select(area=>ProfileGeometry.ToScreen(area,canvas)).ToArray();
                    var checkedFields=mixedLiteral.ConfirmStatusLabels(state.Image,state.TextCrop,originalFields,visibleSourceLines);
                    visibleLines=visibleLines.ToArray();
                    for(int row=0;row<visibleAreas.Length;row++)
                    {
                        var local=checkedFields[row];
                        if (local.IsEmpty || !approved.Any(scope=>ProfileGeometry.ToScreen(scope,canvas).Contains(local)))
                        {
                            visibleLines[row]="";
                            continue;
                        }
                        fields.Add(ProfileGeometry.ToRelative(local,canvas));
                    }
                }
                updateRegion.ConfirmedPaintAreas=safeAreas=fields.ToArray();
                updateRegion.DetectorSafeAreas=fields;
                if (fields.Count==0) { displayIntent=DisplayIntent.ClearTranslation;visibleLines=null; }
                paintLimit="已核對的狀態標籤，數值及未核對筆畫保留原畫";
                currentLiteralAuthority=fields.Count>0;
                DiagnosticLog.Write("overlay.status_labels_verified",new {region_id=state.Region.Id,
                    capture_id=state.LastCaptureId,painted_fields=fields.Count},state.Operation);
            }
            // 2026-11-30 Steve Peng：未分類來源可分析、派送與保存合法譯文，但數字排除孔不證明剩餘內容。
            // 以既有雙視圖本機原文核對授予局部畫權；不相符的回覆不能清掉角色欄或未知圖元。
            // 保留來源及快取，只抑制沒有當幀原文字詞證據的呈現；既有已分類混合列沿原路徑。
            if(!readerOnly && state.Region.Kind==RegionKind.Unclassified && state.Decision?.TextSourceQualified==true &&
                visibleLines is {Length:>0} && panels==null && paintLabel.IsEmpty &&
                displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly)
            {
                var fields=new List<RectangleF>();
                var canvas=new Rectangle(Point.Empty,state.TextCrop.Size);
                if(state.ImageCaptureId==state.LastCaptureId && state.Image!=null &&
                    state.TextCrop.Size==state.Bounds.Size && visibleAreas?.Length==visibleLines.Length &&
                    visibleSourceLines?.Length==visibleLines.Length)
                {
                    var approved=updateRegion.ConfirmedPaintAreas??Array.Empty<RectangleF>();
                    var originalFields=visibleAreas.Select(area=>ProfileGeometry.ToScreen(area,canvas)).ToArray();
                    var checkedFields=mixedLiteral.ConfirmStatusLabels(state.Image,state.TextCrop,originalFields,visibleSourceLines);
                    visibleLines=visibleLines.ToArray();
                    for(int row=0;row<visibleLines.Length;row++)
                    {
                        var word=checkedFields[row];
                        if(word.IsEmpty || !approved.Any(scope=>ProfileGeometry.ToScreen(scope,canvas).Contains(word)))
                            visibleLines[row]="";
                        else fields.Add(ProfileGeometry.ToRelative(word,canvas));
                    }
                }
                updateRegion.ConfirmedPaintAreas=safeAreas=fields.ToArray();
                updateRegion.CorroboratedPaintBounds=fields.ToArray();
                updateRegion.DetectorSafeAreas=fields;
                currentLiteralAuthority=fields.Count>0;
                if(fields.Count==0) { displayIntent=DisplayIntent.ClearTranslation;visibleLines=null; }
                paintLimit="未分類來源僅顯示當幀原文核對成功的字詞";
                DiagnosticLog.Write("overlay.unclassified_literal_authority",new {region_id=state.Region.Id,
                    capture_id=state.LastCaptureId,verified_fields=fields.Count},state.Operation);
            }
            // 2026-11-30 Steve Peng：原普通NN矩形把人物、句首圖示及空欄符號一起授權清底。
            // 已由當幀字形／數值分割核對的路徑沿用其證據；其他自動文字需先取得本幀文字列支持。
            // 不變更已送請求、完整來源、快取或手動快捷流程；證據不足僅撤銷不可靠的繪製資格。
            if(!readerOnly && state.Region is {AutomaticallyDetected:true,TextOnlyDetection:true} && !currentLiteralAuthority &&
                visibleLines is {Length:>0} && panels==null && paintLabel.IsEmpty &&
                displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly)
            {
                var canvas=new Rectangle(Point.Empty,state.TextCrop.Size);
                bool currentImage=state.ImageCaptureId==state.LastCaptureId && state.Image!=null &&
                    state.TextCrop.Size==state.Bounds.Size && current?.Domain==
                    new Rectangle(state.Bounds.X-state.Viewport.X,state.Bounds.Y-state.Viewport.Y,state.Bounds.Width,state.Bounds.Height);
                var proposals=(updateRegion.ConfirmedPaintAreas??Array.Empty<RectangleF>())
                    .Select(area=>ProfileGeometry.ToScreen(area,canvas)).ToArray();
                // 已確認選單的來源槽與回覆逐項對應，兩字標籤不套用一般段落的三字條件。
                // 同幀原圖及已核對欄位缺一即沿用一般文字條件，游標與數字孔仍獨立保護。
                bool separatedLabels=state.Decision is {Kind:RegionKind.Menu,MenuItems: {Length:>0} slots} &&
                    slots.Length==visibleSourceLines?.Length && slots.Length==visibleLines.Length &&
                    state.CurrentRowsCaptureId==state.LastCaptureId &&
                    // 已核對欄位的入口不建立一般 CurrentGeometry；不得因此撤銷其當幀文字證據。
                    (state.Decision.Source=="VerifiedPanelFields" || state.CurrentGeometry?.AcceptedSourcesCovered==true);
                var uncertain=Array.Empty<Rectangle>();
                var owned=currentImage?MixedLiteralProjection.CurrentTextRows(state.Image,state.TextCrop,proposals,
                    visibleSourceLines,state.Region.BackgroundTolerance,out uncertain,separatedLabels):Array.Empty<Rectangle>();
                // 2026-11-30 Steve Peng：字內碎筆補救曾取代有效原字帶，讓裝備等已通過標籤消失。
                // 原有當幀證據優先；只對未核准的實體選單列補查，完整涵蓋且無未知前景交集才併入。
                if(currentImage && separatedLabels && visibleAreas?.Length==visibleLines.Length)
                    foreach(var sourceArea in visibleAreas)
                    {
                        var slot=ProfileGeometry.ToScreen(sourceArea,canvas);
                        if(owned.Any(area=>area.Contains(slot)))continue;
                        var localProposals=proposals.Select(area=>Rectangle.Intersect(area,slot))
                            .Where(area=>area.Width>0 && area.Height>0).Distinct().ToArray();
                        var extra=MixedLiteralProjection.CurrentTextRows(state.Image,state.TextCrop,localProposals,
                            visibleSourceLines,state.Region.BackgroundTolerance,out var unknown,true,true);
                        if(!unknown.Any(slot.IntersectsWith) && extra.Any(area=>area.Contains(slot)))
                            owned=owned.Concat(extra).Distinct().ToArray();
                    }
                // 2026-11-30 Steve Peng：只在本次顯示快照加孔，來源、使用者設定及舊快取不變。
                // 當幀圖元使用既有 MatchedGraphics，不寫入有32項上限的使用者 IgnoreAreas。
                // renderer 的清底、文字與最後裁切共用此保護，沒有刪減或放寬設定上限。
                updateRegion.MatchedGraphics=(updateRegion.MatchedGraphics??Array.Empty<RectangleF>())
                    .Concat(uncertain.Select(area=>ProfileGeometry.ToRelative(area,canvas))).Distinct().ToArray();
                // 2026-11-30 Steve Peng：新文字帶縮小時曾丟掉既有選單已逐像素核對的濁點。
                // 僅併回同 Capture 的原生選單覆核證據；不因小尺寸、顏色或靠近文字就自授附點畫權。
                var fringe=currentImage && state.VerifiedTextPaintCaptureId==state.LastCaptureId
                    ? state.CurrentVerifiedTextPaint : Array.Empty<RectangleF>();
                updateRegion.ConfirmedPaintAreas=owned.Select(area=>ProfileGeometry.ToRelative(area,canvas))
                    .Concat(fringe).Distinct().ToArray();
                updateRegion.CorroboratedPaintBounds=updateRegion.ConfirmedPaintAreas;
                // 2026-11-30 Steve Peng：未獲畫權的一列曾把整組選單共同字級壓到1px。
                // 只清空本次顯示投影的該列，保留空槽、完整來源及快取；其他列不能借用其畫區。
                if(separatedLabels && visibleAreas?.Length==visibleLines.Length)
                {
                    var permitted=updateRegion.ConfirmedPaintAreas.Select(area=>ProfileGeometry.ToScreen(area,canvas)).ToArray();
                    visibleLines=visibleLines.Select((text,row)=>permitted.Any(area=>
                        area.Contains(ProfileGeometry.ToScreen(visibleAreas[row],canvas)))?text:"").ToArray();
                }
                paintLimit="當幀文字列已核對，其他筆畫保留原畫";
                DiagnosticLog.Write("overlay.current_plain_text_authority",new {region_id=state.Region.Id,
                    capture_id=state.LastCaptureId,currentImage,proposals,owned,uncertain},state.Operation);
            }
            // 2026-11-30 Steve Peng：內容矛盾只影響該列的全文呈現，不能取消其他正確列或改變既有畫權／快取。
            translationLines = ValidReaderReply(translationSources, translationLines);
            if (translationLines == null)
            {
                translationCurrent = false;
                translationLines = translationSources = null;
            }
            var update = new Update { Region = updateRegion,
                ReaderSourcePng = CaptureReaderSources && translationCurrent ? ReaderSnapshot(state) : null,
                ReaderAreas = translationCurrent && readerAreas?.Length == translationLines?.Length ? readerAreas : null,
                ReaderSourceCaptureId = state.LastCaptureId,
                ReaderSnapshotCaptureId = state.ImageCaptureId,
                ReaderSelectedIndex = translationCurrent ? ReaderSelection(state, readerAreas) : null,
                ReaderHasSelectionEvidence = translationCurrent && state.CursorProof?.Count > 0,
                TranslationLines = translationLines, TranslationSourceLines = translationSources,
                TranslationCurrent = translationCurrent, TranslationRevision = accepted?.Revision,
                TranslationEpoch = accepted?.Epoch, TranslationCaptureId = accepted?.Capture,
                Intent = displayIntent,
                // 2026-11-23 Steve Peng：數值守門仍保留完整快取。清除指令也要撤銷 UI 顯示狀態，避免舊浮窗留在原數字上。
                DisplayState = state.Suspended ? DisplayIntent.SuspendTranslation :
                    displayIntent == DisplayIntent.ClearTranslation || state.Lines == null
                        ? DisplayIntent.ClearTranslation : DisplayIntent.SetTranslation,
                Sequence = ++updateSequence, GeometryVersion = state.GeometryVersion,
                Bounds = state.Bounds, CaptureBounds = state.CaptureBounds, FrameBounds = state.FrameBounds, SourceViewport = state.Viewport,
                CursorAreas = state.CursorAreas.ToArray(),
                TextAreas = visibleAreas,
                PanelParts = panels,
                // 2026-10-11 Steve Peng：整段位置框不能取代分離文字遮罩；缺少專用遮罩時沿用原文字群，保留中間圖示。
                SafeAreas = safeAreas,
                // 2026-10-14 Steve Peng：模型及舊快取的猜測字高曾覆蓋手動登錄原圖的 33px 量測。
                // 手動登錄的監控顯示只採當頁本機字高，低可信時由既有樣式處理；一般手動翻譯不經此入口。
                // 2026-10-15 Steve Peng：實測自動回覆把 28px 原字高猜成 12px；自動區域也優先採可信原圖量測。
                SourceMetrics = state.SourceMetrics,
                SourcePng = !readerOnly && state.Lines != null && !state.Suspended && (displayIntent is DisplayIntent.SetTranslation or DisplayIntent.GeometryOnly) ? png : null,
                SourceCaptureId = state.LastCaptureId, VisibilityEpoch = state.VisibilityEpoch,
                Retirement = (!state.Suspended || state.ForegroundOccluded) && state.Feature?.HasText == true ? MakeRetirementProbe(state) : null,
                GraphicVersion = state.GraphicVersion, ResultReadyTimestamp = state.ResultReadyTimestamp, ResultOrigin = state.ResultOrigin,
                ForegroundOccluded = state.ForegroundOccluded, PaintLimitNotice = paintLimit,
                VisibleAssociatedLabel = visibleAssociatedLabel,
                Lines = readerOnly ? null : visibleLines, SourceLines = state.Lines == null ? null : visibleSourceLines,
                Status = status, Revision = state.Revision, ProviderName = provider, ModelName = model, HasText = state.Feature?.HasText == true,
                AutomaticRowCount = state.AutomaticRowCount,
                WaitingForTranslation = state.Feature?.HasText == true && lines == null && state.Failures < 2 && state.RetryAt < DateTimeOffset.MaxValue, DiagnosticOperation = state.Operation };
            if (displayIntent is DisplayIntent.ClearTranslation or DisplayIntent.SuspendTranslation)
                DiagnosticLog.Write("translation.invalidation_published", new { region_id=update.Region.Id,revision=update.Revision,
                    update.Sequence,intent=displayIntent.ToString(),display_state=update.DisplayState.ToString(),source_capture_id=update.SourceCaptureId,
                    published_timestamp=update.PublishedTimestamp },update.DiagnosticOperation);
            publish(update);
        }

        public void Dispose()
        {
            // 呼叫端先取消 lifetime 並等 PendingTask 結束，避免釋放仍在上傳的圖片。
            InvalidateAll("已停止");
            mixedLiteral.Dispose();
            if (flight != null)
            {
                // 正常停止由 CompletePendingAsync 收尾。直接 Dispose 是終止擁有者。
                var pending = flight;
                pending.StopBeforeSend.Dispose();
                pending.Cancellation.Cancel();
                _ = pending.Task.ContinueWith(task =>
                {
                    _ = task.Exception;
                    pending.Cancellation.Dispose();
                    pending.RecordedImage?.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                flight = null;
            }
            if (wrappedDamageDigits.IsValueCreated) wrappedDamageDigits.Value?.Dispose();
            localGraphicFilter.Dispose();
            manualPaintDetector?.Dispose();manualPaintDetector=null;manualPaintDetections=null;manualFreshDetection=null;
        }
    }
}
