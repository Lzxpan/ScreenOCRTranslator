using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ScreenOCRTranslator
{
    internal sealed class ProviderModelDefinition
    {
        internal string Id;
        internal bool? SupportsVision;
        internal string QuotaNote, Description, Source;
        internal ModelAvailability Availability = ModelAvailability.Unknown; // 官網收錄不代表此 API key 已取得存取權。
    }

    // 2026-10-05 Steve Peng：擴充同一模型集合，保留舊 ID、使用者模型、順序及已刪除意圖。
    // 官方資料核對日期 2026-10-05；額度與帳號可用性仍須由帳號/實際請求確認。
    internal static class ProviderModels
    {
        internal const string OpenAiDefaultModel = "gpt-4.1";
        // 2026-11-04 Steve Peng：官方模型規格同時支援圖片輸入、文字輸出及 Chat Completions。
        // 已公告但尚未停止的型號仍可選，快照逐一列出供固定模型使用。
        private static readonly string[] OpenAiVisionModels =
        {
            OpenAiDefaultModel, "gpt-4.1-mini", "gpt-6.2-sol",
            "gpt-6-astra", "gpt-6.1-sol", "gpt-6.1-terra", "gpt-6-luna", "gpt-6-sol",
            "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna",
            "gpt-5.5", "gpt-5.5-2026-04-23",
            "gpt-5.4", "gpt-5.4-2026-03-05",
            "gpt-5.4-mini", "gpt-5.4-mini-2026-03-17",
            "gpt-5.4-nano", "gpt-5.4-nano-2026-03-17",
            "gpt-5.2", "gpt-5.2-2025-12-11",
            "gpt-5.1", "gpt-5.1-2025-11-13",
            "gpt-5", "gpt-5-2025-08-07", "gpt-5-mini", "gpt-5-mini-2025-08-07", "gpt-5-nano", "gpt-5-nano-2025-08-07",
            "o3", "o3-2025-04-16",
            "gpt-4.1-2025-04-14", "gpt-4.1-mini-2025-04-14",
            "gpt-4o", "gpt-4o-2024-11-20", "gpt-4o-2024-08-06",
            "gpt-4o-mini", "gpt-4o-mini-2024-07-18",
            "chat-latest"
        };
        private const string BaselinePrefix = "__builtins_v1_";
        internal const string UnselectedKey = "__unselected_providers";
        private static readonly Dictionary<string, string[]> Legacy = new Dictionary<string, string[]>
        {
            ["Gemini"] = new[] { "gemini-3.1-flash-lite", "gemini-3-flash-preview", "gemini-2.5-flash-lite", "gemini-2.5-flash" },
            ["MistralPixtral"] = new[] { "ministral-8b-2512" },
            ["GroqLlama4"] = new[] { "qwen/qwen3.8-27b" },
            ["OpenRouter"] = new[] { "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free" },
            ["OpenAI"] = new[] { "gpt-4.1-mini" }
        };

        internal static List<ProviderModelDefinition> BuiltIns(LlmProvider provider)
        {
            var ids = provider switch
            {
                LlmProvider.Gemini => new[] { "gemini-3.1-flash-lite", "gemini-3-flash-preview", "gemini-2.5-flash-lite", "gemini-2.5-flash", "gemini-3.5-flash-lite", "gemini-3.8-flash" },
                LlmProvider.MistralPixtral => new[] { "ministral-8b-2512", "ministral-3b-2512", "ministral-14b-2512", "mistral-small-2603", "mistral-medium-3-5", "mistral-large-2512" },
                LlmProvider.GroqLlama4 => new[] { "qwen/qwen3.8-27b" },
                LlmProvider.OpenRouter => new[] { "nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free", "google/gemma-4-26b-a4b-it:free", "google/gemma-4-31b-it:free", "qwen/qwen3.8-27b:free" },
                LlmProvider.OpenAI => OpenAiVisionModels,
                _ => Array.Empty<string>()
            };
            string source = provider switch
            {
                LlmProvider.Gemini => "https://ai.google.dev/gemini-api/docs/models",
                LlmProvider.MistralPixtral => "https://docs.mistral.ai/models",
                LlmProvider.GroqLlama4 => "https://console.groq.com/docs/model/qwen/qwen3.8-27b",
                LlmProvider.OpenAI => "https://developers.openai.com/api/docs/models/all",
                _ => "https://openrouter.ai/api/v1/models"
            };
            string quota = provider switch
            {
                LlmProvider.OpenRouter => "免費模型；日請求額度以官方帳號回報為準",
                LlmProvider.GroqLlama4 => "Free Plan 有限制；帳號額度以官方回報為準",
                LlmProvider.Gemini => "免費層/帳號額度需至官網確認",
                LlmProvider.OpenAI => "OpenAI API 帳號計費與額度以官方控制台為準",
                _ => "可能需要 credits；免費額度需至官網確認"
            };
            return ids.Select(id => new ProviderModelDefinition { Id = id, SupportsVision = true, QuotaNote = quota, Source = source,
                Description = provider == LlmProvider.GroqLlama4 ? "Preview；圖片輸入；此版本尚在預覽。" :
                    // 2026-10-05 Steve Peng：文件支援不代表帳號可用；本次模型 API 未列出此 ID，保留且不推定全域退役。
                    provider == LlmProvider.MistralPixtral && id == "mistral-large-2512" ? "官方文件支援圖片；2026-10-05 本次模型 API 未列出，帳號可用性待測試確認" :
                    provider == LlmProvider.Gemini && id.StartsWith("gemini-2.5-", StringComparison.Ordinal) ? "舊版；官網目前限制新專案存取，既有設定保留。" : "圖片輸入；帳號模型存取權尚未確認。" }).ToList();
        }

        // 輸入為原有 Dictionary<string,List<string>> JSON；reserved arrays 讓舊版本仍可讀取。
        // 保存的 baseline 用來識別日後新增模型。舊清單缺少已知內建 ID 視為已移除；空清單保留空值。
        internal static Dictionary<string, List<string>> ReadCatalog(string json)
        {
            var saved = string.IsNullOrWhiteSpace(json) ? null : JsonConvert.DeserializeObject<Dictionary<string, List<string>>>(json);
            var result = new Dictionary<string, List<string>>();
            foreach (var provider in Legacy.Keys)
            {
                var defaults = BuiltIns(Enum.Parse<LlmProvider>(provider)).Select(m => m.Id).ToList();
                if (saved == null || !saved.TryGetValue(provider, out var values) || values == null) { result[provider] = defaults; continue; }
                var names = values.Where(OllamaModels.ValidId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (names.Count > 0)
                {
                    var baseline = saved.TryGetValue(BaselinePrefix + provider, out var prior) && prior != null ? prior : Legacy[provider].ToList();
                    foreach (string id in defaults.Where(id => !baseline.Contains(id, StringComparer.OrdinalIgnoreCase)))
                        if (!names.Contains(id, StringComparer.OrdinalIgnoreCase)) names.Add(id);
                }
                result[provider] = names;
            }
            return result;
        }

        internal static HashSet<string> ReadUnselected(string json)
        {
            var saved = string.IsNullOrWhiteSpace(json) ? null : JsonConvert.DeserializeObject<Dictionary<string, List<string>>>(json);
            return new HashSet<string>(saved != null && saved.TryGetValue(UnselectedKey, out var values) && values != null ? values.Where(Legacy.ContainsKey) : Array.Empty<string>());
        }

        internal static string Serialize(Dictionary<string, List<string>> catalog, IEnumerable<string> unselected)
        {
            var saved = catalog.ToDictionary(p => p.Key, p => p.Value.ToList());
            foreach (string provider in Legacy.Keys) saved[BaselinePrefix + provider] = BuiltIns(Enum.Parse<LlmProvider>(provider)).Select(m => m.Id).ToList();
            saved[UnselectedKey] = unselected.Where(Legacy.ContainsKey).Distinct().ToList();
            return JsonConvert.SerializeObject(saved);
        }

        internal static string Hint(LlmProvider provider, string id)
        {
            if (string.IsNullOrEmpty(id)) return "尚未選取模型；請選擇模型後儲存設定。";
            var model = BuiltIns(provider).FirstOrDefault(m => m.Id == id);
            return model == null ? "自訂模型；圖片支援與帳號額度需以「測試翻譯」確認。" :
                "Vision · " + model.QuotaNote + " · " + model.Description;
        }
    }
}
