using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator
{
    internal sealed class ProfileStore
    {
        // 2026-10-04 Steve Peng：自動保存外框後可能超過原 1 MiB；仍限制輸入大小並保留原子保存。
        internal const int MaximumBytes = 8 * 1024 * 1024;
        // 2026-10-05 Steve Peng：原本三個入口各限制 8 筆；新增、轉手動與保存共用 32 筆上限。
        internal const int MaximumManualRegions = 32;
        // 2026-10-08 Steve Peng：原本局部排除限制 16 筆；介面與保存驗證共用 32 筆上限。
        internal const int MaximumIgnoreAreas = 32;
        private readonly object sync = new object();
        private bool loaded;
        private bool writeProtected;
        private byte[] originalHash;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            MissingMemberHandling = MissingMemberHandling.Error,
            ObjectCreationHandling = ObjectCreationHandling.Replace,
            MaxDepth = 32,
            Culture = CultureInfo.InvariantCulture,
            Converters = { new RectangleConverter() }
        };

        public string FilePath { get; }

        internal static ProfileDocument Copy(ProfileDocument document) =>
            JsonConvert.DeserializeObject<ProfileDocument>(JsonConvert.SerializeObject(document, JsonSettings), JsonSettings);

        public ProfileStore(string path = null)
        {
            FilePath = Path.GetFullPath(path ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenOCRTranslator", "profiles.json"));
        }

        // 2026-10-02 Steve Peng：載入每個遊戲的區域設定；檔案不存在時回傳空清單。
        // 格式錯誤或未知版本會保留原檔並鎖住此物件的寫入，不以空設定蓋掉原資料。
        public ProfileDocument Load()
        {
            lock (sync)
            {
                RequireWritable();
                try
                {
                    byte[] bytes = ReadCurrent();
                    ProfileDocument document = bytes == null ? new ProfileDocument() : Parse(bytes);
                    originalHash = bytes == null ? null : SHA256.HashData(bytes);
                    loaded = true;
                    return document;
                }
                catch (Exception ex) when (ex is JsonException || ex is InvalidDataException ||
                    ex is DecoderFallbackException || ex is ArgumentException || ex is OverflowException)
                {
                    writeProtected = true;
                    throw new InvalidDataException("遊戲設定檔無效，已保留原檔並停止寫入：" + FilePath, ex);
                }
            }
        }

        // 2026-10-02 Steve Peng：先完整檢查，再寫同目錄暫存檔並原子替換。
        // .previous 保留上一份有效設定；載入後外部若改檔，必須重新載入再保存。
        public void Save(ProfileDocument document)
        {
            lock (sync)
            {
                RequireWritable();
                Validate(document);
                if (!loaded)
                {
                    if (File.Exists(FilePath))
                        throw new InvalidOperationException("請先載入現有遊戲設定，再保存修改。");
                    Load();
                }
                byte[] bytes = Utf8.GetBytes(JsonConvert.SerializeObject(document, Formatting.Indented, JsonSettings));
                if (bytes.Length > MaximumBytes)
                    throw new InvalidDataException("遊戲設定檔不能超過 8 MiB。");
                EnsureUnchanged();
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    EnsureUnchanged();
                    if (originalHash == null)
                        File.Move(temporary, FilePath);
                    else
                        File.Replace(temporary, FilePath, FilePath + ".previous", true);
                    originalHash = SHA256.HashData(bytes);
                }
                finally
                {
                    // 只清除此輪自己建立的檔案，刪除失敗不掩蓋原始保存錯誤。
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        // 2026-10-02 Steve Peng：保存與載入共用相同邊界檢查；不修補或猜測錯誤欄位。
        public static void Validate(ProfileDocument document)
            => Validate(document, allowManualFontRange: false);

        // 2026-10-11 Steve Peng：原顯示也套用設定檔字級範圍，拒絕手動介面既有的 6–128。
        // 顯示時接受原介面範圍；保存與載入仍保留 8–96，其餘欄位沿用同一檢查。
        internal static void Validate(ProfileDocument document, bool allowManualFontRange)
        {
            Require(document != null && document.Version == 1, "不支援此遊戲設定版本。");
            Require(document.Profiles != null && document.Profiles.Count <= 32, "最多可保存 32 個遊戲。");
            var profileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var regionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (GameProfile profile in document.Profiles)
            {
                Require(profile != null, "遊戲設定不能是空值。");
                ValidateId(profile.Id, profileIds);
                ValidateText(profile.Name, 80, false, "遊戲名稱");
                ValidateText(profile.WindowProcessName, 128, true, "程式名稱");
                ValidateText(profile.WindowTitleHint, 256, true, "視窗名稱");
                Require(profile.WindowProcessName.IndexOfAny(new[] { '/', '\\', ':' }) < 0, "程式名稱不能包含路徑。");
                ValidateBounds(profile.Viewport);
                Require(double.IsFinite(profile.ClientAspectRatio) && (profile.ClientAspectRatio == 0 ||
                    (profile.ClientAspectRatio >= 0.2 && profile.ClientAspectRatio <= 8)), "遊戲畫面比例無效。");
                Require(profile.Regions != null && profile.Regions.Count <= MaximumManualRegions, $"每個遊戲最多可保存 {MaximumManualRegions} 個手動翻譯區域。");
                Require(profile.DetectedRegions != null && profile.DetectedRegions.Count <= 64, "每個遊戲最多可保存 64 個自動辨識區域。");
                Require(profile.ExcludedGraphics != null && profile.ExcludedGraphics.Count <= GraphicExclusion.MaximumTemplates, "圖元特徵組數無效。");
                Require(profile.Detector != null && profile.GraphicProcessing != null, "本機偵測設定不能為空值。");
                profile.Detector.Validate();
                Require(profile.DetectorGameId == null || DetectorBundleStore.IsGameId(profile.DetectorGameId), "協作遊戲 ID 無效。");
                Require(profile.ApprovedDetectorSha256 == null || DetectorBundleStore.IsHash(profile.ApprovedDetectorSha256), "已驗收模型身分無效。");
                profile.PreviousGoodDetector?.Validate();
                profile.GraphicProcessing.Validate();
                Require(profile.AutomaticRegionPolicyVersion is >= 0 and <= 2, "自動文字策略版本無效。");
                Require(Enum.IsDefined(profile.MenuTransport), "選單傳輸模式無效。");
                // 2026-10-11 Steve Peng：保存與載入時限制全畫面容差，與設定頁 0–20% 範圍一致。
                Range(profile.ScreenChangeFraction, 0, 0.2, "全畫面變動容許比例");
                Range(profile.TextMergeDistanceCharacters, 0, 20, "文字框合併間距");
                // 2026-10-13 Steve Peng：原設定未限制自動排除分數與區塊數；載入／保存均採用設定頁相同範圍。
                Range(profile.AutoTextExcludeScore, 0, 10000, "自動翻譯排除分數");
                Range(profile.MaxAutoTextRegions, 1, SceneRegionDetector.MaximumDetectedRegions, "自動區塊上限");
                foreach (var graphic in profile.ExcludedGraphics)
                {
                    Require(graphic?.Samples != null && graphic.Samples.Count >= 1 && graphic.Samples.Count <= GraphicExclusion.MaximumSamples, "圖元樣本數量無效。");
                    foreach (var sample in graphic.Samples)
                    {
                        Require(sample != null && sample.Width >= 1 && sample.Width <= GraphicExclusion.SampleLongEdge &&
                            sample.Height >= 1 && sample.Height <= GraphicExclusion.SampleLongEdge, "圖元樣本尺寸無效。");
                        Range(sample.RelativeWidth, .0001, 1, "圖元寬度"); Range(sample.RelativeHeight, .0001, 1, "圖元高度");
                        Require(sample.Bgr != null && sample.Bgr.Length == sample.Width * sample.Height * 3, "圖元樣本資料無效。");
                        Require(sample.SourceHash == null || sample.SourceWidth >= 5 && sample.SourceHeight >= 5 &&
                            sample.SourceWidth <= 4096 && sample.SourceHeight <= 4096 && sample.SourceHash.Length == 64 &&
                            sample.SourceHash.All(Uri.IsHexDigit), "圖元原圖證據無效。");
                        Require(sample.SourcePng == null || sample.SourceHash != null && sample.SourcePng.Length > 0 &&
                            sample.SourcePng.Length <= 1024*1024, "圖元原圖過大或證據不完整。");
                        Require((sample.BackgroundPng==null)==(sample.BackgroundHash==null) &&
                            (sample.BackgroundPng==null || sample.SourcePng!=null && sample.ForegroundMask==null &&
                            sample.BackgroundPng.Length>0 && sample.BackgroundPng.Length<=1024*1024 &&
                            sample.BackgroundHash.Length==64 && sample.BackgroundHash.All(Uri.IsHexDigit) &&
                            sample.BackgroundHash!=sample.SourceHash), "圖元背景證據無效。");
                        Require(sample.ForegroundMask == null || sample.SourcePng != null &&
                            sample.ForegroundMask.Length == (long)sample.SourceWidth * sample.SourceHeight &&
                            sample.ForegroundMask.Length <= 65536 && sample.ForegroundMask.All(b=>b<=1) &&
                            sample.ForegroundMask.Count(b=>b!=0)>=12 && sample.ForegroundThreshold>=24 && sample.ForegroundThreshold<=80,
                            "圖元前景證據無效。");
                        if(sample.SourcePng!=null)
                        {
                            var png=sample.SourcePng;
                            Require(png.Length>=24&&png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})&&
                                png.AsSpan(12,4).SequenceEqual(new byte[]{73,72,68,82})&&
                                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16,4))==sample.SourceWidth&&
                                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20,4))==sample.SourceHeight,"圖元原圖尺寸不符。");
                        }
                        if(sample.BackgroundPng!=null)
                        {
                            var png=sample.BackgroundPng;
                            Require(png.Length>=24&&png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})&&
                                png.AsSpan(12,4).SequenceEqual(new byte[]{73,72,68,82})&&
                                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16,4))==sample.SourceWidth&&
                                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20,4))==sample.SourceHeight,"圖元背景尺寸不符。");
                        }
                    }
                }
                Range(profile.PollIntervalMs, 100, 2000, "擷取間隔");
                Range(profile.FullDiscoveryIntervalMs, 250, 10000, "全畫面重新尋找間隔");
                Range(profile.StableMs, 100, 10000, "畫面穩定時間");
                Range(profile.FrameConfirmMs, 100, 10000, "新外框確認時間");
                Range(profile.DisappearMs, 100, 10000, "外框消失確認時間");
                Range(profile.RequestBudgetMs, 1000, 120000, "請求等待時間");
                Range(profile.MinRequestIntervalMs, 250, 60000, "最短請求間隔");
                Range(profile.RequestsPerMinute, 1, 120, "每分鐘請求上限");
                foreach (TranslationRegion region in profile.Regions.Concat(profile.DetectedRegions))
                {
                    Require(region != null, "翻譯區域不能是空值。");
                    ValidateId(region.Id, regionIds);
                    ValidateText(region.Name, 80, false, "區域名稱");
                    Require(Enum.IsDefined(typeof(RegionKind), region.Kind), "未知的翻譯區域種類。");
                    // 2026-12-05 Steve Peng：舊區域缺省零；具名完整面板需保存完整、有限的客戶區／DPI證據。
                    Require(region.ManualClientWidth == 0 && region.ManualClientHeight == 0 && region.ManualDpi == 0 && region.ManualContentType == null ||
                        region.ManualClientWidth >= 8 && region.ManualClientHeight >= 8 && (long)region.ManualClientWidth * region.ManualClientHeight <= 16000000 &&
                        region.ManualDpi >= 48 && region.ManualDpi <= 768 && region.ManualSelectionWidth >= 5 && region.ManualSelectionHeight >= 5 &&
                        region.ManualSelectionWidth <= region.ManualClientWidth && region.ManualSelectionHeight <= region.ManualClientHeight &&
                        Form1.MessageCategories.Contains(region.ManualContentType), "手動面板的來源尺寸、DPI或內容類型無效。");
                    ValidateBounds(region.Bounds);
                    if(region.ManualSourceBounds is RectangleF manualSource)
                    {
                        Require(!region.AutomaticallyDetected&&region.Kind==RegionKind.Dialogue,"文字子區只適用手動對話。");
                        ValidateBounds(manualSource);
                    }
                    Require(region.ManualSourceFragments!=null && region.ManualSourceFragments.Count<=24,"對話文字子區最多可指定 24 個。");
                    if(region.ManualSourceFragments.Count>0)
                    {
                        Require(!region.AutomaticallyDetected && region.Kind==RegionKind.Dialogue &&
                            !region.ManualSourceBounds.HasValue,"多個文字子區只適用手動對話，且不可與單一子區同時設定。");
                        for(int i=0;i<region.ManualSourceFragments.Count;i++)
                        {
                            var fragment=region.ManualSourceFragments[i];
                            ValidateBounds(fragment);
                            Require(!region.ManualSourceFragments.Take(i).Any(fragment.IntersectsWith),"對話文字子區不能互相重疊。");
                        }
                    }
                    Require(region.IgnoreAreas != null && region.IgnoreAreas.Count <= MaximumIgnoreAreas, $"每個區域最多可排除 {MaximumIgnoreAreas} 個範圍。");
                    foreach (RectangleF ignored in region.IgnoreAreas) ValidateBounds(ignored);
                    Require(region.RowEdges != null && region.RowEdges.Count >= 2 && region.RowEdges.Count <= 13,
                        "選單最多支援 12 列。");
                    // 2026-10-24 Steve Peng：新選單支援 1–10 列／欄；仍接受歷史 11／12 列，避免整份舊設定被鎖住。
                    Require(region.Kind != RegionKind.Dialogue || region.RowEdges.Count == 2, "對話區域不可設定選單分列。");
                    Require(region.RowEdges[0] == 0 && region.RowEdges[region.RowEdges.Count - 1] == 1,
                        "分列範圍必須由 0 開始，到 1 結束。");
                    for (int i = 1; i < region.RowEdges.Count; i++)
                        Require(float.IsFinite(region.RowEdges[i]) && region.RowEdges[i] > region.RowEdges[i - 1] &&
                            region.RowEdges[i] <= 1, "選單分列位置必須依序遞增。");
                    // 2026-10-11 Steve Peng：原設定只有列界；欄界預設單欄，載入舊 JSON 不改原列序。
                    Require(region.ColumnEdges != null && region.ColumnEdges.Count >= 2 && region.ColumnEdges.Count <= 11,
                        "選單欄數必須介於 1 到 10。");
                    Require(region.Kind!=RegionKind.Menu||(region.RowEdges.Count-1)*(region.ColumnEdges.Count-1)<=100,
                        "選單最多支援 100 格。");
                    Require(region.Kind != RegionKind.Dialogue || region.ColumnEdges.Count == 2, "對話區域不可設定選單分欄。");
                    Require(!region.ShopItemNames || !region.AutomaticallyDetected && region.Kind == RegionKind.Menu &&
                        region.ColumnEdges.Count == 2 && (region.TextOnlyDetection
                            ? region.TextBounds == new RectangleF(0, 0, 1, 1)
                            : region.BorderTemplate?.Length == RegionBorderDetector.TemplateLength),
                        "購物品名須為手動登錄的一欄文字區域或完整購物面板。");
                    Require(region.ColumnEdges[0] == 0 && region.ColumnEdges[region.ColumnEdges.Count - 1] == 1,
                        "分欄範圍必須由 0 開始，到 1 結束。");
                    for (int i = 1; i < region.ColumnEdges.Count; i++)
                        Require(float.IsFinite(region.ColumnEdges[i]) && region.ColumnEdges[i] > region.ColumnEdges[i - 1] &&
                            region.ColumnEdges[i] <= 1, "選單分欄位置必須依序遞增。");
                    Range(region.CursorWidth, 0, 0.5, "游標保留寬度");
                    Range(region.BackgroundTolerance, 0, 255, "底色容許差異");
                    Range(region.MinimumBackgroundFraction, 0.05, 1, "底色最小比例");
                    Range(region.SmallChangeFraction, 0, 0.2, "短暫小變動上限");
                    ValidateBounds(region.TextBounds);
                    Require(region.DetectorTextAreas == null || region.DetectorTextAreas.Count <= 200, "偵測文字區域數量無效。");
                    Require(region.GraphicPolicy == null || region.GraphicPolicy.Length == 64 && region.GraphicPolicy.All(Uri.IsHexDigit), "圖元排除版本無效。");
                    if (region.DetectorTextAreas != null) foreach (var area in region.DetectorTextAreas) ValidateBounds(area);
                    Require(region.DetectorSafeAreas == null || region.DetectorSafeAreas.Count <= 200,"安全文字區域數量無效。");
                    if(region.DetectorSafeAreas!=null)foreach(var area in region.DetectorSafeAreas)ValidateBounds(area);
                    // 2026-10-07 Steve Peng：來源與定位獨立；手動 ROI 不要求外框，定位模式不能含矛盾的樣本。
                    if (region.TextOnlyDetection && region.BorderTemplate?.Length > 0)
                    {
                        var error = new InvalidDataException("文字區域不能同時使用外框樣本，請重新框選。");
                        error.Data["rule_code"] = "text_only_border_conflict";
                        error.Data["game_id"] = profile.Id; error.Data["region_id"] = region.Id;
                        error.Data["mode"] = (region.AutomaticallyDetected ? "Auto/" : "Manual/") + "TextOnly";
                        throw error;
                    }
                    Require(region.CursorFeatures != null && region.CursorFeatures.Count <= 8, "每個區域最多可保存 8 種游標特徵。");
                    foreach (var cursor in region.CursorFeatures)
                    {
                        Require(cursor != null, "游標特徵不能是空值。");
                        Range(cursor.X, 0, 1, "游標位置");
                        Range(cursor.Y, 0, 1, "游標垂直位置");
                        Range(cursor.Width, .001, .5, "游標寬度");
                        Range(cursor.Height, .001, .5, "游標高度");
                        Range(cursor.ColorGroup, 0, 13, "游標顏色群");
                        Require(cursor.X + cursor.Width <= 1.001 && cursor.Y + cursor.Height <= 1.001 && cursor.Edges != null && cursor.Edges.Length == 24 &&
                            Enumerable.Range(0, 12).Count(i => cursor.Edges[i * 2] <= cursor.Edges[i * 2 + 1]) >= 4,
                            "游標輪廓資料無效。");
                    }
                    Require(region.BorderTemplate != null && (region.BorderTemplate.Length == 0 || region.BorderTemplate.Length == RegionBorderDetector.TemplateLength), "外框樣本無效。");
                    // 2026-10-24 Steve Peng：真標題可到選區頂端，原本一律 Top>0 會連保存與浮窗都拒收。
                    // 僅 Top=0 要額外證明四角與文字範圍三側相符；沿用三樣本框緣容差，左右及底部仍須完整。
                    // 先擋不足一模板像素的尺寸，避免座標換算例外；不改舊 Top>0 或無外框格式的接受路徑。
                    bool validTop = region.TextBounds.Top > 0;
                    if (!validTop && region.TextBounds.Top == 0 && region.BorderTemplate.Length == RegionBorderDetector.TemplateLength &&
                        region.TextBounds.Width * RegionBorderDetector.SampleWidth >= 1 && region.TextBounds.Height * RegionBorderDetector.SampleHeight >= 1)
                        validTop = RegionBorderDetector.TryGetTemplateCornerBounds(region, out var corners) &&
                            Math.Abs(region.TextBounds.Left * RegionBorderDetector.SampleWidth - corners.Left) <= 3 &&
                            Math.Abs(region.TextBounds.Right * RegionBorderDetector.SampleWidth - corners.Right) <= 3 &&
                            Math.Abs(region.TextBounds.Bottom * RegionBorderDetector.SampleHeight - corners.Bottom) <= 3;
                    Require(region.BorderTemplate.Length == 0 || (region.TextBounds.Left > 0 && validTop && region.TextBounds.Right < 1 && region.TextBounds.Bottom < 1), "外框四邊必須完整。");
                    Require(region.Style != null, "翻譯樣式不能是空值。");
                    Require(Color.FromArgb(region.PanelColorArgb).A == 255 &&
                        Color.FromArgb(region.Style.BackgroundArgb).A == 255, "翻譯底色必須完全不透明。");
                    Range(region.Style.FontSize, allowManualFontRange ? 6 : 8, allowManualFontRange ? 128 : 96, "字級");
                    Range(region.Style.MinimumFontSize, allowManualFontRange ? 6 : 8, region.Style.FontSize, "最小字級");
                    Range(region.Style.Padding, 0, 40, "文字內距");
                }
            }
        }

        private static ProfileDocument Parse(byte[] bytes)
        {
            string json = Utf8.GetString(bytes);
            if (json.Length > 0 && json[0] == '\uFEFF') json = json.Substring(1);
            using (var reader = new JsonTextReader(new StringReader(json)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None })
            {
                JObject root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw new InvalidDataException("遊戲設定檔包含多餘內容。");
                Require(root["Version"]?.Type == JTokenType.Integer && (long)root["Version"] == 1,
                    "遊戲設定版本缺漏或不受支援。");
                ProfileDocument document = root.ToObject<ProfileDocument>(JsonSerializer.Create(JsonSettings));
                Validate(document);
                return document;
            }
        }

        private byte[] ReadCurrent()
        {
            try
            {
                using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > MaximumBytes) throw new InvalidDataException("遊戲設定檔不能超過 8 MiB。");
                    byte[] bytes = new byte[(int)stream.Length];
                    stream.ReadExactly(bytes);
                    return bytes;
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private void EnsureUnchanged()
        {
            byte[] bytes = ReadCurrent();
            byte[] currentHash = bytes == null ? null : SHA256.HashData(bytes);
            if ((originalHash == null) != (currentHash == null) ||
                (originalHash != null && !originalHash.SequenceEqual(currentHash)))
                throw new IOException("遊戲設定已由其他程式修改；請重新載入後再保存。");
        }

        private void RequireWritable()
        {
            if (writeProtected) throw new InvalidDataException("遊戲設定曾載入失敗，已停止寫入；請修復原檔後重新開啟設定。");
        }

        private static void ValidateBounds(RectangleF value)
        {
            try { ProfileGeometry.ValidateRelative(value); }
            catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
        }

        private static void ValidateId(string value, HashSet<string> ids)
        {
            Require(Guid.TryParseExact(value, "N", out Guid parsed) && parsed != Guid.Empty && ids.Add(value),
                "遊戲或區域 ID 缺漏、無效或重複。");
        }

        private static void ValidateText(string value, int maximum, bool allowEmpty, string label)
        {
            Require(value != null && value.Length <= maximum && !value.Any(char.IsControl) &&
                (allowEmpty || !string.IsNullOrWhiteSpace(value)), label + "長度或內容無效。");
        }

        private static void Range(double value, double minimum, double maximum, string label)
        {
            Require(double.IsFinite(value) && value >= minimum && value <= maximum, label + "超出可用範圍。");
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }

        private sealed class RectangleConverter : JsonConverter<RectangleF>
        {
            public override void WriteJson(JsonWriter writer, RectangleF value, JsonSerializer serializer)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("X"); writer.WriteValue(value.X);
                writer.WritePropertyName("Y"); writer.WriteValue(value.Y);
                writer.WritePropertyName("Width"); writer.WriteValue(value.Width);
                writer.WritePropertyName("Height"); writer.WriteValue(value.Height);
                writer.WriteEndObject();
            }

            public override RectangleF ReadJson(JsonReader reader, Type objectType, RectangleF existingValue,
                bool hasExistingValue, JsonSerializer serializer)
            {
                JObject value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                string[] names = { "X", "Y", "Width", "Height" };
                Require(value.Count == 4 && names.All(name => value[name]?.Type == JTokenType.Integer ||
                    value[name]?.Type == JTokenType.Float), "區域座標格式無效。");
                return new RectangleF((float)value["X"], (float)value["Y"], (float)value["Width"], (float)value["Height"]);
            }
        }
    }
}
