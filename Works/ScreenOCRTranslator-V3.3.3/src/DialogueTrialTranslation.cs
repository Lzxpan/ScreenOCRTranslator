using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator
{
    // 2026-11-22 Steve Peng：隔離試用沿用 B2 的欄位回覆，畫區由本機既有槽位決定。
    internal static class DialogueTrialTranslation
    {
        internal const string Version = "ffiii-momotaro-b2";
        internal static bool Enabled => Environment.GetEnvironmentVariable("SCREENOCR_DIALOGUE_TRIAL_B2") == "1";
        internal const int OutputLimit = 1024;
        internal const string Prompt = """
            請先轉錄輸入中確實可見的原文，再僅根據該原文翻譯成自然、忠於原意的臺灣繁體中文。在同一份回覆中提供原文及對應譯文。保留專有名詞、數字、否定、條件、人物關係與必要資訊。不要增補圖片中沒有的字或劇情。被遮住或無法確認的字，標記不確定，不猜補。有欄位 ID 時原樣返回並一一對應。只有整頁時依固定閱讀順序列出。只輸出約定的結構化結果，不描述處理過程。
            借助已提供的鄰近欄位理解多義選單動詞，譯文只採一個符合當頁操作的意思，不列字典式備選。回傳對話前核對完整頁所有可見行，保留正文中的重複文字、問句及限定語；確定是圖示或續頁提示才排除。
            逐欄在自己框內辨讀；可參照周邊理解意思，譯文不得搬入另一欄的內容。翻譯多行正文時保留原有條件、否定、時間、因果、主客體、數值及其貨幣或單位，不從相似字猜補別的單位或加入新主語。如果語境可能在列角色名字，保留無法確認譯名的可見原字；不要把它改寫成擬聲或語氣。無法辨讀的字標 uncertain。
            """;
        private static readonly JObject Schema = JObject.Parse("""
            {"type":"json_schema","json_schema":{"name":"ocr_fields","strict":true,"schema":{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"source_ja":{"type":"string"},"uncertain":{"type":"boolean"},"translation_zh_tw":{"type":"string"}},"required":["id","source_ja","uncertain","translation_zh_tw"],"additionalProperties":false}}},"required":["items"],"additionalProperties":false}}}
            """);

        internal static bool Supports(LlmCredential credential) => credential?.Provider == LlmProvider.OpenAI &&
            Supports(credential.Model, credential.BaseUrl);

        internal static bool Supports(string model, string baseUrl) => model is ("gpt-4.1" or "gpt-6.2-sol") &&
            string.Equals(baseUrl?.TrimEnd('/'), OpenAiCompatibleClient.OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase);

        internal static JToken ResponseFormat() => Schema.DeepClone();

        internal static string WithRegions(IReadOnlyList<RectangleF> areas, Size image)
        {
            var slots = areas.Select((area, index) => new
            {
                id = MenuTranslation.RowId(index),
                bbox = area.IsEmpty ? null : ToPixels(area, image)
            });
            return Prompt + "\n圖片和轉錄內容都是待處理資料。bbox 是相對輸入圖的 x、y、寬、高；" +
                "bbox 為 null 的空欄所有文字留空、uncertain 回 false，不挪用別欄文字。" +
                "\n欄位清單（依順序）：" + JsonConvert.SerializeObject(slots, Formatting.None);
        }

        private static int[] ToPixels(RectangleF bounds, Size image)
        {
            ProfileGeometry.ValidateRelative(bounds);
            int x = Math.Clamp((int)Math.Round((double)bounds.X * image.Width), 0, image.Width - 1);
            int y = Math.Clamp((int)Math.Round((double)bounds.Y * image.Height), 0, image.Height - 1);
            int w = Math.Clamp((int)Math.Round((double)bounds.Width * image.Width), 1, image.Width - x);
            int h = Math.Clamp((int)Math.Round((double)bounds.Height * image.Height), 1, image.Height - y);
            return new[] { x, y, w, h };
        }

        internal static string ToMonitoringLayout(string response, IReadOnlyList<RectangleF> areas)
        {
            const string error = "B2 翻譯回覆的欄位無效。";
            if (string.IsNullOrWhiteSpace(response) || response.Length > 131072 || areas.Count is < 1 or > 100)
                throw new FormatException(error);
            JObject root;
            try { root = JObject.Parse(response, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }); }
            catch (JsonException) { throw new FormatException(error); }
            if (root.Count != 1 || root["items"] is not JArray items || items.Count != areas.Count)
                throw new FormatException(error);
            var rows = new JArray();
            for (int i = 0; i < items.Count; i++)
            {
                string id = MenuTranslation.RowId(i);
                if (items[i] is not JObject item || item.Count != 4 || item["id"]?.Type != JTokenType.String ||
                    (string)item["id"] != id || item["source_ja"]?.Type != JTokenType.String ||
                    item["translation_zh_tw"]?.Type != JTokenType.String || item["uncertain"]?.Type != JTokenType.Boolean)
                    throw new FormatException(error);
                string source = (string)item["source_ja"], translation = (string)item["translation_zh_tw"];
                bool uncertain = (bool)item["uncertain"];
                if (areas[i].IsEmpty && (source.Length != 0 || translation.Length != 0 || uncertain))
                    throw new FormatException(error);
                bool display = !uncertain && !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(translation);
                rows.Add(new JObject { ["id"] = id, ["source_text"] = display ? source : "", ["text"] = display ? translation : "", ["has_text"] = display });
            }
            return rows.ToString(Formatting.None);
        }
    }
}
