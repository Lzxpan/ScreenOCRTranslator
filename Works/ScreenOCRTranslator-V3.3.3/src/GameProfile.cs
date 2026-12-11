using System;
using System.Collections.Generic;
using System.Drawing;
using Newtonsoft.Json;

namespace ScreenOCRTranslator
{
    internal sealed class ProfileDocument
    {
        [JsonProperty(Required = Required.Always)]
        public int Version { get; set; } = 1;
        [JsonProperty(Required = Required.Always)]
        public List<GameProfile> Profiles { get; set; } = new List<GameProfile>();
    }

    internal sealed class GameProfile
    {
        [JsonProperty(Required = Required.Always)]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = string.Empty;
        public string WindowProcessName { get; set; } = string.Empty;
        public string WindowTitleHint { get; set; } = string.Empty;
        [JsonProperty(Required = Required.Always)]
        public RectangleF Viewport { get; set; } = new RectangleF(0, 0, 1, 1);
        public double ClientAspectRatio { get; set; }
        [JsonProperty(Required = Required.Always)]
        public List<TranslationRegion> Regions { get; set; } = new List<TranslationRegion>();
        // 2026-10-04 Steve Peng：原本須先框選每個區域；全畫面模式保存自動找到的相對外框與游標特徵。
        // 手動區域原樣保留。自動區域按遊戲保存，關閉後仍可使用同一區域的翻譯快取。
        public bool AutoDetectRegions { get; set; } = true;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, string> BattleDigitGlyphs { get; set; }
        public List<TranslationRegion> DetectedRegions { get; set; } = new List<TranslationRegion>();
        // 2026-10-09 Steve Peng：排除圖元按遊戲保存即時取樣，不保存圖元在畫面上的位置。
        public List<GraphicTemplate> ExcludedGraphics { get; set; } = new List<GraphicTemplate>();
        // 2026-10-27 Steve Peng：原偵測參數固定於建構子；每次監看載入一份完整快照，舊設定保留原 v3。
        public DetectorOptions Detector { get; set; } = DetectorOptions.Baseline();
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string DetectorGameId { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string ApprovedDetectorSha256 { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public DetectorOptions PreviousGoodDetector { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string ValidatedDetectorTrial { get; set; }
        public GraphicPipelineOptions GraphicProcessing { get; set; } = new GraphicPipelineOptions();
        // 2026-10-28 Steve Peng：舊行篩選可能丟失多列共用的側邊字形；新策略明確選用，0保留V2.2.0基線可回退。
        public int AutomaticRegionPolicyVersion { get; set; }
        public MenuTransportMode MenuTransport { get; set; }
        public bool ShouldSerializeMenuTransport() => MenuTransport != MenuTransportMode.PerColumn;
        public bool ShouldSerializeAutomaticRegionPolicyVersion() => AutomaticRegionPolicyVersion != 0;
        // 2026-11-17 Steve Peng：舊格式省略原始 V3；新版保存明確選擇，讓 V3 重啟後仍生效。
        public bool ShouldSerializeDetector() => Detector != null;
        public bool ShouldSerializeGraphicProcessing() => GraphicProcessing != null && JsonConvert.SerializeObject(GraphicProcessing) != JsonConvert.SerializeObject(new GraphicPipelineOptions());
        public int PollIntervalMs { get; set; } = 250;
        // 2026-11-02 Steve Peng：原局部監看可能永久忽略遠處新區；每個遊戲可設定低頻完整尋找間隔。
        // 舊設定缺少欄位時使用文件建議的 1000 ms 試驗值，不變更其他既有時間設定。
        public int FullDiscoveryIntervalMs { get; set; } = 1000;
        public bool ShouldSerializeFullDiscoveryIntervalMs() => FullDiscoveryIntervalMs != 1000;
        public int StableMs { get; set; } = 500;
        // 2026-12-08 Steve Peng：外部面板原先把2px微移當換字；容差只供完整正文對齊，單位為擷取pixels。
        // 各遊戲保存同一欄位，未提供時沿用5；不改DPI／客戶區映射或原位畫權。
        private int geometryTolerancePx = RememberedDialogueMonitor.MaxGeometryTolerancePx;
        public int GeometryTolerancePx
        {
            get => geometryTolerancePx;
            set => geometryTolerancePx = Math.Clamp(value, 0, RememberedDialogueMonitor.MaxGeometryTolerancePx);
        }
        public int FrameConfirmMs { get; set; } = 250;
        public int DisappearMs { get; set; } = 500;
        public int RequestBudgetMs { get; set; } = 15000;
        public int MinRequestIntervalMs { get; set; } = 1000;
        public int RequestsPerMinute { get; set; } = 20;
        // 2026-10-26 Steve Peng：P10同批比較保留10%穩定容許，新增／恢復預設採20分／3區／2.5字。
        // 僅調整既有監看設定的初值；已保存的明確值、NN與來源安全guard、手動快捷流程均保留。
        public double ScreenChangeFraction { get; set; } = 0.1;
        // 2026-10-17 Steve Peng：原合併距離固定兩字元；改為每個遊戲可保存的字元數，舊設定預設仍為 2。
        public double TextMergeDistanceCharacters { get; set; } = 2.5;
        // 2026-10-13 Steve Peng：原自動候選未依集合與小框面積計分，也沒有每畫面可調上限。
        // 分數未超過保存值時排除；設定按遊戲保存，手動框選不受限制。
        public double AutoTextExcludeScore { get; set; } = 20;
        public int MaxAutoTextRegions { get; set; } = 3;
    }

    internal enum RegionKind { Dialogue, Menu, Unclassified }
    internal enum PanelFieldRole { None, HorizontalOptions, Name, Prompt, Heading, DialogueBody, VerticalOptions, StatusColumn, CompactNumberCaption, StatusLabels }
    internal enum MenuTransportMode { PerColumn, AtlasSingle }

    internal sealed class TranslationRegion
    {
        // 2026-12-05 Steve Peng：既有區域沿用原行為；非零尺寸表示玩家保存的完整手動面板。
        // 此參考只核對座標／DPI，不是文字內容相等證據，也不授予原位置畫權。
        public int ManualClientWidth { get; set; }
        public int ManualClientHeight { get; set; }
        public uint ManualDpi { get; set; }
        public int ManualSelectionWidth { get; set; }
        public int ManualSelectionHeight { get; set; }
        public string ManualContentType { get; set; }
        [JsonProperty(Required = Required.Always)]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public RegionKind Kind { get; set; }
        [JsonProperty(Required = Required.Always)]
        public RectangleF Bounds { get; set; } = new RectangleF(0, 0, 1, 1);
        [JsonProperty(Required = Required.Always)]
        public List<RectangleF> IgnoreAreas { get; set; } = new List<RectangleF>();
        [JsonProperty(Required = Required.Always)]
        public List<float> RowEdges { get; set; } = new List<float> { 0, 1 };
        // 2026-10-11 Steve Peng：原本選單只有列槽；增加欄分隔，舊設定維持單欄，空格仍保留固定位置。
        public List<float> ColumnEdges { get; set; } = new List<float> { 0, 1 };
        // 2026-11-15 Steve Peng：購物只登錄品名欄，既有選單設定仍沿用原用途。
        public bool ShopItemNames { get; set; }
        public bool ShouldSerializeShopItemNames() => ShopItemNames;
        // 2026-11-17 Steve Peng：此登錄的價格在另一個面板，舊單欄價名同框設定維持預設值。
        public bool ShopPriceSeparate { get; set; }
        public bool ShouldSerializeShopPriceSeparate() => ShopItemNames && ShopPriceSeparate;
        public float CursorWidth { get; set; }
        public int PanelColorArgb { get; set; } = Color.FromArgb(255, 246, 238, 214).ToArgb();
        // 2026-10-23 Steve Peng：當次顏色供監看分析與貼回；保留登錄底色作快取契約，避免 1 RGB 抖動使同頁換版。
        [JsonIgnore] internal int? RegisteredPanelColorArgb { get; set; }
        public int BackgroundTolerance { get; set; } = 36;
        public double MinimumBackgroundFraction { get; set; } = 0.55;
        // 2026-10-11 Steve Peng：區域文字小幅變動預設容許 10%，仍由原有筆畫安全條件確認。
        public double SmallChangeFraction { get; set; } = 0.1;
        public RectangleF TextBounds { get; set; } = new RectangleF(0, 0, 1, 1);
        public RectangleF? ManualSourceBounds { get; set; }
        public bool ShouldSerializeManualSourceBounds() => ManualSourceBounds.HasValue;
        public List<RectangleF> ManualSourceFragments { get; set; } = new();
        public bool ShouldSerializeManualSourceFragments() => ManualSourceFragments?.Count > 0;
        public byte[] BorderTemplate { get; set; } = Array.Empty<byte>();
        public bool AutomaticallyDetected { get; set; }
        // 2026-10-06 Steve Peng：模型幾何與外框分開保存；舊設定缺少欄位時維持原辨識方式。
        public bool TextOnlyDetection { get; set; }
        public List<RectangleF> DetectorTextAreas { get; set; }
        // 2026-10-07 Steve Peng：邏輯段落仍用 DetectorTextAreas；原子文字框供遮罩及安全繪製，舊 profile 缺省為 null。
        public List<RectangleF> DetectorSafeAreas { get; set; }
        // 2026-11-18 Steve Peng：當幀同列短字已由分組確認，僅供幾何接收使用。
        [JsonIgnore] internal bool HasAssociatedShortText { get; set; }
        [JsonIgnore] internal AutoTranslationController.AssociatedPaintEdge AssociatedScoreEdge { get; set; }
        [JsonIgnore] internal bool HasAssociatedEdgeEvidence => AssociatedScoreEdge != null;
        [JsonIgnore] internal bool AssociatedNameOnly { get; set; }
        [JsonIgnore] internal PanelFieldRole VerifiedPanelRole { get; set; }
        [JsonIgnore] internal Rectangle PanelOptionCursor { get; set; }
        [JsonIgnore] internal (int Left, int Top, int Right, int Bottom) HeadingMargin { get; set; }
        // 2026-11-18 Steve Peng：保留本幀模型大框到已分離正文的對應。圖元像素沒有畫權。
        [JsonIgnore] internal (Rectangle Model, Rectangle Text)? RecoveredDetectorText { get; set; }
        // 同幀確認正文跨到外框時，保存該筆 NN 及可安全使用的框內部分。僅供畫權核對。
        [JsonIgnore] internal (Rectangle Model, Rectangle Text)? ClippedDialogueRow { get; set; }
        internal Rectangle EffectiveDetectorBounds(Rectangle raw) =>
            RecoveredDetectorText is { } proof && proof.Model == raw ? proof.Text : raw;
        // 2026-10-29 Steve Peng：待確認的當幀來源只供原圖保留，不能當成確認文字或繪製許可；不保存至設定。
        [JsonIgnore] internal IReadOnlyList<RectangleF> UnconfirmedSourceAreas { get; set; }
        // 當幀獨立文字原子提供的監看繪製上限；空集合表示證據不足，null保留既有獨立renderer呼叫契約。
        [JsonIgnore] internal bool HasEmptyMenuSlot { get; set; }
        [JsonIgnore] internal IReadOnlyList<RectangleF> ConfirmedPaintAreas { get; set; }
        // 2026-11-17 Steve Peng：當幀確認的格狀選單等高列範圍，保留空槽並統一字級，不保存至登錄。
        [JsonIgnore] internal RectangleF? RegisteredGridRows { get; set; }
        // 當幀原候選且有另一次原圖定位支持的字緣上限；不是整框畫權，只可容納完整且相交的當前元件。
        [JsonIgnore] internal IReadOnlyList<RectangleF> CorroboratedPaintBounds { get; set; }
        // 2026-10-03 Steve Peng：原本只有共用變動門檻；各遊戲、各區域保存從截圖學到的游標輪廓。
        public List<CursorFeature> CursorFeatures { get; set; } = new List<CursorFeature>();
        public string GraphicPolicy { get; set; }
        [JsonIgnore] public IReadOnlyList<RectangleF> MatchedGraphics { get; set; }
        // 當次本機模型的幾何分數；不寫入 profile，舊區域須重新取得本輪候選資格。
        [JsonIgnore] public double? AutomaticTextScore { get; set; }
        // 自動候選的分數／上限與送圖規則只隨當次監看快照傳遞，不保存為另一套設定。
        [JsonIgnore] internal string AutomaticCachePolicy { get; set; }
        // 本次原圖請求的固定區域，不保存到遊戲設定。
        [JsonIgnore] internal IReadOnlyList<RectangleF> RequestAreas { get; set; }
        [JsonIgnore] internal bool IsMenuAtlas { get; set; }
        [JsonProperty(Required = Required.Always)]
        public OverlayStyle Style { get; set; } = new OverlayStyle();
    }

    // 2026-10-23 Steve Peng：同一固定選單 ID 可含分開的實體面板；保存本次回覆各片的原位，ID 仍屬原設定。
    internal sealed class TranslationPanel
    {
        public int Row { get; set; }
        public RectangleF Area { get; set; }
        public string Text { get; set; }
    }

    // 原始 crop 的可見字高，不保存字串或字型推測；只隨目前內容傳給 overlay，不改 profile 檔案格式。
    internal sealed class SourceTextMetrics
    {
        public int Version { get; init; } = 1;
        public long CaptureId { get; init; }
        public int SourceWidth { get; init; }
        public int SourceHeight { get; init; }
        public IReadOnlyList<float> VisibleGlyphHeights { get; init; }
        public IReadOnlyList<float> LinePitches { get; init; }
        public float Confidence { get; init; }
    }

    internal sealed class CursorFeature
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Width { get; set; }
        public float Height { get; set; }
        public byte[] Edges { get; set; } = Array.Empty<byte>();
        // 0 保留舊資料相容性；非 0 為此遊戲截圖中學到的顏色群，避免相連的文字一起被遮掉。
        public byte ColorGroup { get; set; }
    }

    internal sealed class GraphicTemplate
    {
        public List<GraphicSample> Samples { get; set; } = new List<GraphicSample>();
    }

    internal sealed class GraphicSample
    {
        public int Width { get; set; }
        public int Height { get; set; }
        public float RelativeWidth { get; set; }
        public float RelativeHeight { get; set; }
        public byte[] Bgr { get; set; } = Array.Empty<byte>();
        public int SourceWidth { get; set; }
        public int SourceHeight { get; set; }
        public string SourceHash { get; set; }
        public byte[] SourcePng { get; set; }
        // 2026-10-09 Steve Peng：保存同次取樣重複確認的熄滅背景；原尺度匹配亮起原圖後才可還原。
        // 背景與 SourcePng 共用完整原框尺寸，不保存畫面位置，也不作為獨立搜尋模板。
        public byte[] BackgroundPng { get; set; }
        public string BackgroundHash { get; set; }
        // 2026-10-09 Steve Peng：完整框選背景曾影響圖元身份；可靠平底樣本另存原尺度前景。
        // 缺省為 null 的舊資料仍可讀，複雜背景沿用完整 PNG；不是文字快取的相等條件。
        public byte[] ForegroundMask { get; set; }
        public int ForegroundThreshold { get; set; }
    }

    internal sealed class OverlayStyle
    {
        public int BackgroundArgb { get; set; } = Color.FromArgb(255, 246, 238, 214).ToArgb();
        public int ForegroundArgb { get; set; } = Color.Black.ToArgb();
        public float FontSize { get; set; } = 24;
        public float MinimumFontSize { get; set; } = 14;
        public int Padding { get; set; } = 6;
    }

    internal static class ProfileGeometry
    {
        // 2026-10-02 Steve Peng：將相對父區域的座標轉為螢幕像素；負螢幕原點有效。
        // 輸入必須位於父區域內；共用邊界採相同四捨五入，避免選單列間多蓋一列像素。
        public static Rectangle ToScreen(RectangleF relative, Rectangle parent)
        {
            ValidateRelative(relative);
            ValidateParent(parent);
            int left = checked(parent.X + (int)Math.Round((double)relative.X * parent.Width));
            int top = checked(parent.Y + (int)Math.Round((double)relative.Y * parent.Height));
            int right = checked(parent.X + (int)Math.Round((double)relative.Right * parent.Width));
            int bottom = checked(parent.Y + (int)Math.Round((double)relative.Bottom * parent.Height));
            if (right <= left || bottom <= top)
                throw new ArgumentException("翻譯區域換算後不足一個像素。");
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        // 2026-10-02 Steve Peng：保存區域比例，讓視窗移動或等比例縮放後可重新定位。
        // rect 和 parent 都是螢幕像素；不接受超出 parent 的選取範圍，也不默默裁切。
        public static RectangleF ToRelative(Rectangle rect, Rectangle parent)
        {
            ValidateParent(parent);
            if (rect.Width <= 0 || rect.Height <= 0 || rect.X < parent.X || rect.Y < parent.Y ||
                (long)rect.X + rect.Width > (long)parent.X + parent.Width ||
                (long)rect.Y + rect.Height > (long)parent.Y + parent.Height)
                throw new ArgumentException("選取區域必須完整位於遊戲畫面內。");
            return new RectangleF((float)(((double)rect.X - parent.X) / parent.Width),
                (float)(((double)rect.Y - parent.Y) / parent.Height),
                (float)((double)rect.Width / parent.Width), (float)((double)rect.Height / parent.Height));
        }

        internal static void ValidateRelative(RectangleF bounds)
        {
            if (!float.IsFinite(bounds.X) || !float.IsFinite(bounds.Y) ||
                !float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) ||
                bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0 ||
                bounds.Right > 1 || bounds.Bottom > 1)
                throw new ArgumentException("區域座標必須是 0 到 1 之間、具有寬度和高度的比例。");
        }

        private static void ValidateParent(Rectangle parent)
        {
            if (parent.Width <= 0 || parent.Height <= 0 ||
                (long)parent.X + parent.Width > int.MaxValue || (long)parent.Y + parent.Height > int.MaxValue)
                throw new ArgumentException("遊戲畫面範圍無效。");
        }
    }
}
