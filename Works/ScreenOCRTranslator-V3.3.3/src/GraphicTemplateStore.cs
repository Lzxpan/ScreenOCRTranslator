using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace ScreenOCRTranslator
{
    // 2026-10-27 Steve Peng：新模板與既有 Profile 圖元學習分開保存；只保存使用者確認不含真文字的局部 PNG。
    internal enum GraphicExclusionMode { Off, Observe, Apply }
    internal enum GraphicBinaryMode { Fixed, Otsu, Adaptive }
    internal enum GraphicForegroundPolarity { Dark, Light }
    // 2026-11-03 Steve Peng：保留歷史 CCORR 的識別與門檻；零均值 NCC 另列，避免舊模板被換算法。
    internal enum GraphicTemplateMetric { BinaryForegroundIoU, GrayCorrelation, GrayAppearanceNcc }

    internal sealed class GraphicPipelineOptions
    {
        public const string CurrentSchemaVersion = "1";
        public string SchemaVersion { get; set; } = CurrentSchemaVersion;
        public GraphicExclusionMode Mode { get; set; } = GraphicExclusionMode.Observe;
        public string TemplateGroupRevision { get; set; } = "";
        public int LocalBudgetMs { get; set; } = 100;
        public int MaxTemplatesPerFrame { get; set; } = 12;
        [JsonIgnore] internal bool DiagnosticFixedWorkload { get; set; }
        // 0.85 是二值前景交並比，不是 PP-OCR 文字機率 thresh 或灰階相關係數。
        public double BinaryForegroundIoUThreshold { get; set; } = .85;
        public double GrayCorrelationThreshold { get; set; } = .93;
        internal void Validate()
        {
            if (SchemaVersion != CurrentSchemaVersion || !Enum.IsDefined(Mode) || LocalBudgetMs < 1 || LocalBudgetMs > 500 || MaxTemplatesPerFrame < 1 || MaxTemplatesPerFrame > 64 ||
                !double.IsFinite(BinaryForegroundIoUThreshold) || BinaryForegroundIoUThreshold <= 0 || BinaryForegroundIoUThreshold > 1 ||
                !double.IsFinite(GrayCorrelationThreshold) || GrayCorrelationThreshold < -1 || GrayCorrelationThreshold > 1)
                throw new InvalidDataException("圖元處理設定無效。");
        }
    }

    internal sealed class GraphicTemplateDefinition
    {
        public const string CurrentSchemaVersion = "1";
        public string SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Version { get; set; } = "1";
        public string Name { get; set; } = "未命名圖元";
        public string GameId { get; set; } = "";
        public string Type { get; set; } = "graphic";
        public int SourceWidth { get; set; }
        public int SourceHeight { get; set; }
        public int SourceViewportWidth { get; set; }
        public int SourceViewportHeight { get; set; }
        public List<double> AllowedScales { get; set; } = new List<double> { 1 };
        public List<int> AllowedRotations { get; set; } = new List<int> { 0 };
        public GraphicTemplateMetric Metric { get; set; } = GraphicTemplateMetric.BinaryForegroundIoU;
        public double MetricThreshold { get; set; } = .85;
        public GraphicBinaryMode BinaryMode { get; set; } = GraphicBinaryMode.Otsu;
        public int GrayThreshold { get; set; } = 128;
        public GraphicForegroundPolarity ForegroundPolarity { get; set; } = GraphicForegroundPolarity.Dark;
        public bool Confirmed { get; set; }
        public bool Enabled { get; set; } = true;
        public bool ValidatedForApply { get; set; }
        public bool HasExplicitUiScope { get; set; }
        public bool IsAmbiguousTextShape { get; set; }
        // 2026-11-03 Steve Peng：可在模板預覽標明應保留的字，隨模板相對座標保存。
        public RectangleF? ProtectedTextArea { get; set; }
        public bool HasViewportSearchBounds { get; set; }
        public RectangleF ViewportSearchBounds { get; set; }
        public string ImageFileName { get; set; } = "";
        public string ValidComparisonMaskFileName { get; set; } = "";
        public string ForegroundMaskFileName { get; set; } = "";
        public string ExclusionFootprintFileName { get; set; } = "";
        [JsonIgnore] public byte[] ImagePng { get; set; } = Array.Empty<byte>();
        [JsonIgnore] public byte[] ValidComparisonMaskPng { get; set; } = Array.Empty<byte>();
        [JsonIgnore] public byte[] ForegroundMaskPng { get; set; } = Array.Empty<byte>();
        [JsonIgnore] public byte[] ExclusionFootprintPng { get; set; } = Array.Empty<byte>();
        internal void Validate(string gameId)
        {
            if (ProtectedTextArea is RectangleF protectedText)
                try { ProfileGeometry.ValidateRelative(protectedText); }
                catch (ArgumentException ex) { throw new InvalidDataException("保字範圍無效。",ex); }
            if (SchemaVersion != CurrentSchemaVersion || string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(GameId) || !string.Equals(GameId, gameId, StringComparison.Ordinal) ||
                SourceWidth < 3 || SourceHeight < 3 || SourceWidth > 4096 || SourceHeight > 4096 || SourceViewportWidth < 0 || SourceViewportHeight < 0 || ImagePng == null || ImagePng.Length == 0 || ImagePng.Length > GraphicTemplateStore.MaximumFileBytes ||
                AllowedScales == null || AllowedScales.Count == 0 || AllowedScales.Count > 8 || AllowedScales.Any(x => !double.IsFinite(x) || x < .5 || x > 2) ||
                AllowedRotations == null || AllowedRotations.Count == 0 || AllowedRotations.Count > 4 || AllowedRotations.Any(x => x != 0) ||
                !Enum.IsDefined(Metric) || !Enum.IsDefined(BinaryMode) || BinaryMode == GraphicBinaryMode.Adaptive || !Enum.IsDefined(ForegroundPolarity) || !double.IsFinite(MetricThreshold) || MetricThreshold < -1 || MetricThreshold > 1 ||
                Metric == GraphicTemplateMetric.BinaryForegroundIoU && MetricThreshold <= 0 || GrayThreshold < 1 || GrayThreshold > 254)
                throw new InvalidDataException("圖元模板資料無效或不屬於目前遊戲。");
            if (HasViewportSearchBounds && (!float.IsFinite(ViewportSearchBounds.X) || !float.IsFinite(ViewportSearchBounds.Y) || !float.IsFinite(ViewportSearchBounds.Width) || !float.IsFinite(ViewportSearchBounds.Height) ||
                ViewportSearchBounds.X < 0 || ViewportSearchBounds.Y < 0 || ViewportSearchBounds.Width <= 0 || ViewportSearchBounds.Height <= 0 || ViewportSearchBounds.Right > 1 || ViewportSearchBounds.Bottom > 1))
                throw new InvalidDataException("圖元模板相對搜尋範圍無效。");
        }
    }

    internal sealed class GraphicTemplateSnapshot
    {
        public string GameId { get; init; }
        public string Revision { get; init; }
        public IReadOnlyList<GraphicTemplateDefinition> Templates { get; init; } = Array.Empty<GraphicTemplateDefinition>();
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    }

    internal sealed class GraphicTemplateStore
    {
        internal const int MaximumFileBytes = 4 * 1024 * 1024;
        internal const int MaximumTemplatesPerGame = 64;
        // 僅為新 NCC 模板的試驗起點；未經 Observe／文字反例驗證，不授予 Apply 資格。
        internal const double InitialGrayAppearanceNccThreshold = .90;
        public string Root { get; }
        public GraphicTemplateStore(string root = null) => Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenOCRTranslator", "GraphicTemplates");

        // 功能：建立使用者已確認的局部模板；輸入為原始彩色裁圖，輸出不含螢幕絕對座標的儲存資料。
        internal GraphicTemplateDefinition Create(Bitmap patch, string gameId, string name, Size viewport, RectangleF? uiSearch = null,
            GraphicTemplateMetric metric = GraphicTemplateMetric.BinaryForegroundIoU, GraphicBinaryMode binaryMode = GraphicBinaryMode.Otsu,
            int grayThreshold = 128, bool confirmedNoText = false)
        {
            if (patch == null || patch.Width < 3 || patch.Height < 3 || patch.Width > 4096 || patch.Height > 4096 || viewport.Width < patch.Width || viewport.Height < patch.Height)
                throw new ArgumentException("圖元模板或 viewport 尺寸無效。", nameof(patch));
            if (string.IsNullOrWhiteSpace(gameId) || !confirmedNoText) throw new ArgumentException("必須由使用者確認模板不含要翻譯的文字。", nameof(confirmedNoText));
            if (uiSearch.HasValue && (uiSearch.Value.X < 0 || uiSearch.Value.Y < 0 || uiSearch.Value.Width <= 0 || uiSearch.Value.Height <= 0 || uiSearch.Value.Right > 1 || uiSearch.Value.Bottom > 1))
                throw new ArgumentException("圖元搜尋範圍必須為 viewport 相對座標。", nameof(uiSearch));
            using var stream = new MemoryStream(); patch.Save(stream, ImageFormat.Png);
            return new GraphicTemplateDefinition { Id = Guid.NewGuid().ToString("N"), Name = string.IsNullOrWhiteSpace(name) ? "未命名圖元" : name.Trim(), GameId = gameId,
                SourceWidth = patch.Width, SourceHeight = patch.Height, SourceViewportWidth = viewport.Width, SourceViewportHeight = viewport.Height, ImagePng = stream.ToArray(), Confirmed = true, Metric = metric,
                MetricThreshold = metric == GraphicTemplateMetric.BinaryForegroundIoU ? .85 :
                    metric == GraphicTemplateMetric.GrayAppearanceNcc ? InitialGrayAppearanceNccThreshold : .93,
                BinaryMode = binaryMode, GrayThreshold = grayThreshold,
                HasViewportSearchBounds = uiSearch.HasValue, ViewportSearchBounds = uiSearch.GetValueOrDefault() };
        }

        internal void Save(GraphicTemplateDefinition template)
        {
            if (template == null || !template.Confirmed) throw new InvalidOperationException("只有使用者確認不含真文字的模板可以保存。");
            template.Validate(template.GameId); if (!SafeId(template.Id)) throw new InvalidDataException("圖元模板識別碼無效。");
            string directory = GameDirectory(template.GameId); Directory.CreateDirectory(directory);
            string metadataPath = Path.Combine(directory, template.Id + ".json");
            if (!File.Exists(metadataPath) && Directory.GetFiles(directory, "*.json").Length >= MaximumTemplatesPerGame) throw new InvalidOperationException("每個遊戲最多保存 64 個圖元模板。");
            // 2026-10-27 Steve Peng：內容定址 PNG 先完整落盤，最後才原子替換 JSON 指標；舊內容保留供既有快照安全讀完。
            template.ImageFileName = SaveContent(directory, template.Id, "image", template.ImagePng, template.SourceWidth, template.SourceHeight, required: true);
            template.ValidComparisonMaskFileName = SaveContent(directory, template.Id, "valid", template.ValidComparisonMaskPng, template.SourceWidth, template.SourceHeight, required: false);
            template.ForegroundMaskFileName = SaveContent(directory, template.Id, "foreground", template.ForegroundMaskPng, template.SourceWidth, template.SourceHeight, required: false);
            template.ExclusionFootprintFileName = SaveContent(directory, template.Id, "footprint", template.ExclusionFootprintPng, template.SourceWidth, template.SourceHeight, required: false);
            AtomicReplaceText(metadataPath, JsonConvert.SerializeObject(template, Formatting.Indented));
        }

        internal void SetEnabled(string gameId, string templateId, bool enabled) => Update(gameId, templateId, x => x.Enabled = enabled);
        internal void SetValidatedForApply(string gameId, string templateId, bool validatedForApply) => Update(gameId, templateId, x => x.ValidatedForApply = validatedForApply);
        // 功能：匯入同一遊戲的 PNG+JSON；不改寫 JSON 的確認或遊戲欄位，失敗時不建立模板。
        internal GraphicTemplateDefinition Import(string metadataPath, string gameId)
        {
            if (string.IsNullOrWhiteSpace(metadataPath) || string.IsNullOrWhiteSpace(gameId) || !File.Exists(metadataPath) || new FileInfo(metadataPath).Length > MaximumFileBytes)
                throw new InvalidDataException("模板 JSON 不存在或過大。");
            string folder = Path.GetDirectoryName(Path.GetFullPath(metadataPath));
            var item = JsonConvert.DeserializeObject<GraphicTemplateDefinition>(File.ReadAllText(metadataPath, Encoding.UTF8)) ?? throw new InvalidDataException("模板 JSON 格式無效。");
            if (!SafeId(item.Id) || !string.Equals(item.GameId, gameId, StringComparison.Ordinal)) throw new InvalidDataException("匯入模板不屬於目前遊戲。");
            item.ImagePng = ReadPng(folder, item.ImageFileName, item.SourceWidth, item.SourceHeight);
            item.ValidComparisonMaskPng = ReadOptionalPng(folder, item.ValidComparisonMaskFileName, item.SourceWidth, item.SourceHeight);
            item.ForegroundMaskPng = ReadOptionalPng(folder, item.ForegroundMaskFileName, item.SourceWidth, item.SourceHeight);
            item.ExclusionFootprintPng = ReadOptionalPng(folder, item.ExclusionFootprintFileName, item.SourceWidth, item.SourceHeight);
            item.Validate(gameId); return item;
        }
        private void Update(string gameId, string templateId, Action<GraphicTemplateDefinition> change)
        {
            var snapshot = Load(gameId); var item = snapshot.Templates.FirstOrDefault(x => x.Id == templateId) ?? throw new FileNotFoundException("找不到圖元模板。");
            change(item); Save(item);
        }

        internal GraphicTemplateSnapshot Load(string gameId)
        {
            var warnings = new List<string>(); var templates = new List<GraphicTemplateDefinition>();
            if (string.IsNullOrWhiteSpace(gameId)) return new GraphicTemplateSnapshot { GameId = gameId ?? "", Revision = "", Templates = templates, Warnings = warnings };
            string directory = GameDirectory(gameId); if (!Directory.Exists(directory)) return new GraphicTemplateSnapshot { GameId = gameId, Revision = "", Templates = templates, Warnings = warnings };
            foreach (var metadata in Directory.GetFiles(directory, "*.json").OrderBy(x => x, StringComparer.Ordinal).Take(MaximumTemplatesPerGame))
            {
                try
                {
                    if (new FileInfo(metadata).Length > MaximumFileBytes) throw new InvalidDataException("JSON 過大。");
                    var item = JsonConvert.DeserializeObject<GraphicTemplateDefinition>(File.ReadAllText(metadata, Encoding.UTF8));
                    if (item == null || !SafeId(item.Id)) throw new InvalidDataException("JSON 格式無效。");
                    item.ImagePng = ReadPng(directory, item.ImageFileName, item.SourceWidth, item.SourceHeight);
                    item.ValidComparisonMaskPng = ReadOptionalPng(directory, item.ValidComparisonMaskFileName, item.SourceWidth, item.SourceHeight);
                    item.ForegroundMaskPng = ReadOptionalPng(directory, item.ForegroundMaskFileName, item.SourceWidth, item.SourceHeight);
                    item.ExclusionFootprintPng = ReadOptionalPng(directory, item.ExclusionFootprintFileName, item.SourceWidth, item.SourceHeight);
                    item.Validate(gameId); templates.Add(item);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException || ex is InvalidDataException)
                { warnings.Add(Path.GetFileName(metadata) + "：已略過損壞或不相容模板。"); }
            }
            return new GraphicTemplateSnapshot { GameId = gameId, Revision = Fingerprint(templates), Templates = templates, Warnings = warnings };
        }

        private string GameDirectory(string gameId) => Path.Combine(Root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gameId))).Substring(0, 24));
        private static bool SafeId(string value) => value != null && value.Length == 32 && value.All(char.IsAsciiLetterOrDigit);
        private static string SaveContent(string folder, string id, string kind, byte[] bytes, int width, int height, bool required)
        {
            if (bytes == null || bytes.Length == 0) { if (required) throw new InvalidDataException("模板 PNG 內容無效。"); return ""; }
            ValidatePng(bytes, width, height); string name = id + "." + kind + "." + Hash(bytes) + ".png"; string path = Path.Combine(folder, name);
            if (!File.Exists(path)) AtomicReplace(path, bytes);
            return name;
        }
        private static byte[] ReadOptionalPng(string folder, string name, int width, int height) => string.IsNullOrWhiteSpace(name) ? Array.Empty<byte>() : ReadPng(folder, name, width, height);
        private static byte[] ReadPng(string folder, string name, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name) throw new InvalidDataException("PNG 檔名無效。");
            string path = Path.Combine(folder, name); if (!File.Exists(path) || new FileInfo(path).Length > MaximumFileBytes) throw new InvalidDataException("PNG 不存在或過大。");
            byte[] bytes = File.ReadAllBytes(path); ValidatePng(bytes, width, height); return bytes;
        }
        private static void ValidatePng(byte[] bytes, int width, int height)
        {
            // 2026-10-27 Steve Peng：原本先交給 GDI+ 解碼；先核對 PNG/IHDR 與尺寸，避免改名檔或超大影像先被配置。
            ReadOnlySpan<byte> signature = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
            if (bytes == null || bytes.Length < 33 || bytes.Length > MaximumFileBytes || !bytes.AsSpan(0, 8).SequenceEqual(signature) ||
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)) != 13 ||
                !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || width < 3 || height < 3 || width > 4096 || height > 4096 ||
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) != width ||
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) != height)
                throw new InvalidDataException("PNG 格式或尺寸無效。");
            using var stream = new MemoryStream(bytes, false); using var bitmap = new Bitmap(stream);
            if (bitmap.Width != width || bitmap.Height != height) throw new InvalidDataException("PNG 尺寸不符。");
        }
        private static void AtomicReplace(string path, byte[] bytes)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp"; File.WriteAllBytes(temporary, bytes);
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }
        private static void AtomicReplaceText(string path, string value) => AtomicReplace(path, new UTF8Encoding(false).GetBytes(value));
        private static string Fingerprint(IEnumerable<GraphicTemplateDefinition> values)
        {
            string text = string.Join("|", values.OrderBy(x => x.Id, StringComparer.Ordinal).Select(x => JsonConvert.SerializeObject(new
            {
                x.SchemaVersion, x.Id, x.Version, x.Name, x.GameId, x.Type, x.SourceWidth, x.SourceHeight, x.SourceViewportWidth, x.SourceViewportHeight, x.AllowedScales, x.AllowedRotations,
                x.Metric, x.MetricThreshold, x.BinaryMode, x.GrayThreshold, x.ForegroundPolarity, x.Confirmed, x.Enabled, x.ValidatedForApply,
                x.HasExplicitUiScope, x.IsAmbiguousTextShape, x.HasViewportSearchBounds, x.ViewportSearchBounds,
                image = Hash(x.ImagePng), valid = Hash(x.ValidComparisonMaskPng), foreground = Hash(x.ForegroundMaskPng), footprint = Hash(x.ExclusionFootprintPng)
            })));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        private static string Hash(byte[] bytes) => bytes == null ? "" : Convert.ToHexString(SHA256.HashData(bytes));
    }
}
