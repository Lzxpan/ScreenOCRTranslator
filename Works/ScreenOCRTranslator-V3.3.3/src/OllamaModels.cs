using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ScreenOCRTranslator
{
    [JsonConverter(typeof(StringEnumConverter))]
    internal enum ModelAvailability { Unknown, Available, Unavailable }
    [JsonConverter(typeof(StringEnumConverter))]
    internal enum ModelFreeTierStatus { FreeStarter, CreditsRequiredOrUnknownStarter }

    internal sealed class OllamaModelDefinition
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public bool SupportsVision { get; set; }
        public bool Recommended { get; set; }
        public bool BuiltIn { get; set; }
        public ModelAvailability Availability { get; set; }
        public ModelFreeTierStatus FreeTierStatus { get; set; } = ModelFreeTierStatus.CreditsRequiredOrUnknownStarter;
        public string Description { get; set; }
        public bool Disabled { get; set; }
        [JsonIgnore] public string SelectionLabel => DisplayName + (Availability == ModelAvailability.Unavailable ? "（目前不可用）" : "");
    }

    // 2026-10-05 Steve Peng：既有模型清單只保存 ID。Ollama 在同一 user.config 保存名稱、能力與使用者模型。
    // 內建資料每次由程式載入，只合併保存的隱藏與可用狀態；更新不會覆蓋自訂模型。
    internal static class OllamaModels
    {
        internal const string DefaultModelId = "gemma4:31b";
        internal static List<OllamaModelDefinition> BuiltIns() => new List<OllamaModelDefinition>
        {
            BuiltIn(DefaultModelId, "Gemma 4 31B", true, ModelFreeTierStatus.FreeStarter, "Vision；Free Starter 有用量限制，以帳號額度為準。"),
            BuiltIn("glm-5.3-flash", "GLM-5.3-Flash", true, ModelFreeTierStatus.CreditsRequiredOrUnknownStarter, "Vision；截圖、UI、文件與圖片理解；可能需要 credits。"),
            BuiltIn("mistral-large-3:675b", "Mistral Large 3", false, ModelFreeTierStatus.CreditsRequiredOrUnknownStarter, "Vision；多語言圖片翻譯；可能需要 credits。"),
            BuiltIn("deepseek-v4.1-flash", "DeepSeek V4.1 Flash", false, ModelFreeTierStatus.CreditsRequiredOrUnknownStarter, "Vision 備選模型；可能需要 credits。")
        };

        private static OllamaModelDefinition BuiltIn(string id, string name, bool recommended, ModelFreeTierStatus free, string description)
            => new OllamaModelDefinition { Id = id, DisplayName = name, SupportsVision = true, BuiltIn = true,
                Recommended = recommended, FreeTierStatus = free, Description = description };

        internal static bool ValidId(string id) => id != null && id.Length <= 160 && Regex.IsMatch(id, @"\A[a-zA-Z0-9][a-zA-Z0-9._:/-]*\z");
        internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 80 && !name.Any(char.IsControl);

        // 輸入：保存的 JSON；輸出：內建加自訂模型。限制 100 筆與 64 KiB，拒絕重複 ID 及控制字元。
        internal static List<OllamaModelDefinition> Read(string json)
        {
            var models = BuiltIns();
            if (string.IsNullOrWhiteSpace(json)) return models;
            if (json.Length > 65536) throw new ArgumentException("模型清單過長");
            var saved = JsonConvert.DeserializeObject<List<OllamaModelDefinition>>(json);
            if (saved == null || saved.Count > 100) throw new ArgumentException("模型清單格式不正確");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in saved)
            {
                if (item == null || !ValidId(item.Id) || !ValidName(item.DisplayName) || !seen.Add(item.Id) ||
                    !Enum.IsDefined(item.Availability) || !Enum.IsDefined(item.FreeTierStatus)) throw new ArgumentException("模型清單格式不正確");
                var builtIn = models.FirstOrDefault(m => string.Equals(m.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                if (builtIn != null) { builtIn.Disabled = item.Disabled; builtIn.Availability = item.Availability; }
                else
                {
                    item.BuiltIn = false; item.Recommended = false;
                    item.FreeTierStatus = ModelFreeTierStatus.CreditsRequiredOrUnknownStarter;
                    item.Description = "使用者新增；圖片支援需以「測試翻譯」確認，額度以帳號為準。";
                    models.Add(item);
                }
            }
            return models;
        }

        internal static string Serialize(IEnumerable<OllamaModelDefinition> models) => JsonConvert.SerializeObject(models);

        internal static void AddOrEdit(List<OllamaModelDefinition> models, string previousId, string name, string id, bool supportsVision = true)
        {
            if (!ValidName(name) || !ValidId(id)) throw new ArgumentException("請輸入顯示名稱及正確的模型 ID");
            var previous = previousId == null ? null : models.SingleOrDefault(m => string.Equals(m.Id, previousId, StringComparison.OrdinalIgnoreCase));
            if (previousId != null && (previous == null || previous.BuiltIn)) throw new ArgumentException("只能編輯使用者新增的模型");
            if (models.Any(m => m != previous && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("模型 ID 已存在");
            if (previous == null)
            {
                if (models.Count >= 100) throw new ArgumentException("模型清單最多 100 筆");
                previous = new OllamaModelDefinition { Description = "使用者新增；圖片支援需以「測試翻譯」確認，額度以帳號為準。" };
                models.Add(previous);
            }
            previous.DisplayName = name.Trim(); previous.Id = id; previous.SupportsVision = supportsVision;
            previous.Availability = ModelAvailability.Unknown;
        }

        internal static void Remove(List<OllamaModelDefinition> models, string id)
        {
            var model = models.Single(m => m.Id == id);
            if (model.BuiltIn) model.Disabled = true;
            else models.Remove(model);
        }

        // /api/tags 只確認 ID 是否存在，不推定圖片能力或免費額度，也不自動加入未知模型。
        internal static void ApplyAvailability(List<OllamaModelDefinition> models, IEnumerable<string> ids)
        {
            var available = new HashSet<string>(ids, StringComparer.Ordinal);
            foreach (var model in models) model.Availability = available.Contains(model.Id) ? ModelAvailability.Available : ModelAvailability.Unavailable;
        }
    }
}
