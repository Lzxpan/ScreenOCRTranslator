using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    // 2026-10-05 Steve Peng：新增 Cloud API adapter，沿用共用圖片編碼、結果及記錄。
    // 不處理 UI、憑證儲存、重試或 fallback；正式請求只送往 Ollama Cloud。
    public sealed class OllamaCloudClient
    {
        public const string ApiBaseUrl = "https://ollama.com/api";
        public const string ApiKeyUrl = "https://ollama.com/settings/keys";
        private static readonly HttpClient SharedHttp = new HttpClient(new Stage2DailyBudget.HttpHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        private readonly HttpClient http;
        private readonly string apiKey, model;

        public OllamaCloudClient(string apiKey, string model) : this(apiKey, model, SharedHttp) { }

        // 輸入共用 HttpClient 供離線測試；client 由呼叫端持有，不在 adapter 中釋放。
        internal OllamaCloudClient(string apiKey, string model, HttpClient http)
        {
            this.apiKey = apiKey ?? "";
            this.model = model ?? "";
            this.http = http ?? throw new ArgumentNullException(nameof(http));
            DiagnosticLog.RegisterSecrets(new[] { this.apiKey });
        }

        public Task<GeminiResult> TranslateTextEx(string inputText, CancellationToken cancellationToken = default, string diagnosticOperation = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PostChatAsync(new { role = "user", content = inputText }, 512, cancellationToken, diagnosticOperation, "text_test");
        }

        // 功能：將呼叫端持有的圖片送至 Cloud；prompt、編碼與取消沿用既有 translation pipeline。
        // image 不修改、不釋放；回傳既有 GeminiResult，取消由呼叫端處理。
        public async Task<GeminiResult> SendImageForOCRAndTranslateEx(Bitmap image, CancellationToken cancellationToken = default,
            string prompt = null, bool optimizeImage = false, Action<string> imageLog = null, string diagnosticOperation = null, int? outputTokenLimit = null,Action beforeSend=null, bool preserveImageResolution = false,bool requestJson=false,bool preserveOriginalRgb=false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var encodeTimer = Stopwatch.StartNew();
            var encoded = ImageTranslationService.EncodeForUpload(image, optimizeImage, imageLog, diagnosticOperation, preserveOriginalRgb);
            DiagnosticLog.RegisterSecrets(new[] { apiKey });
            DiagnosticLog.Write("llm.image_encoded", new { provider = "Ollama Cloud", width = image.Width, height = image.Height,
                source_width = image.Width, source_height = image.Height, grayscale = true, binary = false, resized = false,
                mime = encoded.MimeType, bytes = encoded.Bytes.Length, encode_ms = encodeTimer.Elapsed.TotalMilliseconds }, diagnosticOperation);
            // 2026-10-15 Steve Peng：直接翻譯會把假名詞義帶偏；自動 JSON 先辨讀原文及還原拼寫，再輸出譯文。
            // source_text／normalized_source 僅協助同次辨讀，既有 parser 只取 text，不增加 HTTP 次數。
            int automaticStart = optimizeImage ? prompt?.IndexOf(MenuTranslation.AutomaticPromptMarker, StringComparison.Ordinal) ?? -1 : -1;
            string imagePrompt = automaticStart >= 0 ? BuildAutomaticColumnPrompt(prompt[..automaticStart])
                : optimizeImage && prompt != null ? prompt
                : (prompt ?? "Read all visible text in the image and translate it into Traditional Chinese. Output only the Traditional Chinese translation, not the original text or an explanation.") +
                "\nRead the actual glyphs carefully, including Japanese kana, small kana, and dakuten. Translate every visible sentence and menu item; do not summarize, omit, invent, or repeat content. " +
                "Use sentence context to resolve kana words. Preserve proper names consistently by transliteration unless the supplied glossary defines them; do not replace names with unrelated common nouns. " +
                "Preserve numbers, negation, speakers, and item order. Keep separate source lines or items separate. " +
                "Follow the caller's requested output language and exact output format, including JSON IDs and source fields when requested. Do not add explanations or decorative quotation marks outside that format." +
                (!optimizeImage && (prompt?.Contains("\"row_1\"", StringComparison.Ordinal) ?? false)
                    ? "\nBegin with [ and end with ]. Do not wrap the JSON array in code fences or Markdown." : "");
            var message = new { role = "user", content = imagePrompt,
                images = new[] { Convert.ToBase64String(encoded.Bytes) } };
            var result = await PostChatAsync(message, outputTokenLimit ?? 1024, cancellationToken, diagnosticOperation, "image", beforeSend, requestJson,
                effective => DiagnosticLog.SaveUpload(encoded.Bytes, "Ollama Cloud", model, imagePrompt,
                    new { width = image.Width, height = image.Height, grayscale = true,
                        options = effective["options"], format = effective["format"], stream = effective["stream"], think = effective["think"] },
                    diagnosticOperation)).ConfigureAwait(false);
            if (automaticStart >= 0 && result.Error == null)
            {
                try { result.Text = NormalizeAutomaticColumns(result.Text); }
                catch (FormatException) { result.Error = "Ollama Cloud 自動翻譯回應的列欄格式無效。"; }
            }
            return result;
        }

        // 2026-10-18 Steve Peng：原本逐格 xywh、完整句子及固定 ID 同時要求，造成重複文字與錯誤高度。
        // 自動專用提示只要求繪製實際使用的欄範圍與逐行譯文；手動兩條路徑及其他供應商不經此分支。
        private static string BuildAutomaticColumnPrompt(string basePrompt) => basePrompt +
            "\nReturn one valid JSON object only. Start with { and end with }. No Markdown or explanation." +
            "\nFormat: {\"columns\":[{\"left\":0,\"right\":1,\"lines\":[{\"source_text\":\"original line\",\"text\":\"translated line\"}]}]}." +
            "\nRead the image in its original language and identify the actual text columns. A paragraph is one column even when its lines contain spaces between words. Use multiple columns only for independent side-by-side entries. Do not duplicate any original words into a second column." +
            "\nFor each column, left and right are its horizontal edges divided by the whole image width, from 0 to 1. These are endpoints, not width. For one column spanning the text image, use left=0 and right=1. Do not return vertical coordinates or bounding boxes." +
            // 2026-10-19 Steve Peng：欄次及空行必須符合既有 normalizer 的索引契約，不另增加本機猜欄判斷。
            "\nReturn columns in left-to-right order. If a printed row has text in only one column, keep its matching empty cell in the other column with source_text and text both empty. The vertical gap between printed lines is not an additional row. The number of columns multiplied by the number of rows must not exceed 24." +
            "\nlines contains one object per physical text line, top to bottom. A sentence crossing three image lines must remain three lines. source_text copies only that line's visible original characters; text translates that line in the requested language using the whole paragraph for context. Preserve all words, numbers, names, negation, original line order, and blank row positions. Do not add empty columns, IDs, normalized_source, or a second copy of a phrase. For an unreadable image return columns as an empty array.";

        // 功能：將 Ollama 自動欄回覆等價映射成共用 rows；不猜種類、列數或文字位置，不新增 HTTP。
        // 輸入只容許 JSON 或完整成對的 JSON fence，輸出仍由既有自動 parser 驗證；最多 24 個格子。
        internal static string NormalizeAutomaticColumns(string response)
        {
            if (string.IsNullOrWhiteSpace(response) || response.Length > 131072) throw new FormatException("自動翻譯回應大小無效");
            string text = response.Trim();
            var fence = Regex.Match(text, @"\A```(?:json)?\s*\r?\n(?<json>[\s\S]*?)\r?\n```\z", RegexOptions.IgnoreCase);
            if (fence.Success) text = fence.Groups["json"].Value;
            JObject document;
            try { document = JObject.Parse(text, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }); }
            catch (JsonException) { throw new FormatException("自動翻譯回應不是 JSON"); }
            if (document["columns"] is not JArray columns || columns.Count > 24) throw new FormatException("自動翻譯欄數無效");
            if (columns.Count == 0) return "{\"rows\":[[{\"source_text\":\"\",\"text\":\"\",\"has_text\":false,\"bbox\":[0,0,1,1]}]]}";
            int rowCount = 0;
            foreach (var entry in columns)
            {
                if (entry is not JObject column || column["lines"] is not JArray lines || lines.Count is < 1 or > 24 ||
                    column["left"]?.Type is not (JTokenType.Float or JTokenType.Integer) || column["right"]?.Type is not (JTokenType.Float or JTokenType.Integer))
                    throw new FormatException("自動翻譯欄位無效");
                float left = (float)column["left"], right = (float)column["right"];
                if (!float.IsFinite(left) || !float.IsFinite(right) || left < 0 || right > 1 || right <= left ||
                    lines.Any(line => line is not JObject || line["source_text"]?.Type != JTokenType.String || line["text"]?.Type != JTokenType.String ||
                        ((string)line["source_text"]).Length > 16000 || ((string)line["text"]).Length > 16000))
                    throw new FormatException("自動翻譯範圍或文字無效");
                // 2026-10-25 Steve Peng：原按最長欄補空，後段已無法知道漏列；只接受各欄明確回傳相同列數。
                if(rowCount!=0&&lines.Count!=rowCount)throw new FormatException("自動翻譯原始各欄列數不一致");
                rowCount = lines.Count;
            }
            if (rowCount * columns.Count > 24) throw new FormatException("自動翻譯項目過多");
            var rows = new JArray();
            for (int row = 0; row < rowCount; row++)
            {
                var cells = new JArray();
                foreach (JObject column in columns)
                {
                    var lines = (JArray)column["lines"];
                    string source = (string)lines[row]["source_text"];
                    string value = (string)lines[row]["text"];
                    float left = (float)column["left"], right = (float)column["right"];
                    cells.Add(new JObject { ["source_text"] = source, ["text"] = value, ["has_text"] = !string.IsNullOrWhiteSpace(source),
                        ["bbox"] = new JArray(left, 0, right - left, 1) });
                }
                rows.Add(cells);
            }
            return new JObject { ["rows"] = rows }.ToString(Formatting.None);
        }

        private async Task<GeminiResult> PostChatAsync(object message, int outputLimit, CancellationToken token, string operation, string kind,
            Action beforeSend = null, bool jsonMode = false, Action<JObject> captureUpload = null)
        {
            var payload = new JObject { ["model"] = model, ["messages"] = JArray.FromObject(new[] { message }),
                ["stream"] = false, ["think"] = false, ["options"] = JObject.FromObject(new { temperature = 0.0, num_predict = outputLimit }) };
            if(jsonMode)payload["format"]="json";
            using var request = new HttpRequestMessage(HttpMethod.Post, ApiBaseUrl + "/chat")
            { Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json") };
            var response = await SendAsync(request, token, operation, kind, beforeSend,
                captureUpload == null ? null : () => captureUpload(payload)).ConfigureAwait(false);
            if (response.Error != null) return Failure(response.Status, response.Error);
            if (response.Status < 200 || response.Status >= 300) return ApiFailure(response.Status, response.Body, response.RetryAfter);
            try
            {
                var parseTimer=Stopwatch.StartNew();
                var root = JObject.Parse(response.Body);
                DiagnosticLog.Write("llm.response_parsed",new {provider="Ollama Cloud",model,parse_ms=parseTimer.Elapsed.TotalMilliseconds},operation);
                if (root["error"] != null && root["error"].Type != JTokenType.Null)
                    return ApiFailure(response.Status, response.Body, response.RetryAfter);
                if (root["done"]?.Type != JTokenType.Boolean || root["done"].Value<bool>() != true)
                    return Failure(response.Status, "Ollama Cloud 未完成翻譯，請重試。");
                var content = root["message"] is JObject messageObject ? messageObject["content"] : null;
                if (content?.Type != JTokenType.String || string.IsNullOrWhiteSpace(content.Value<string>()))
                    return Failure(response.Status, "模型未回傳翻譯文字。");
                int? input = TokenCount(root["prompt_eval_count"]), output = TokenCount(root["eval_count"]);
                return new GeminiResult { HttpStatus = response.Status, Text = content.Value<string>(),
                    Usage = input.HasValue || output.HasValue ? new GeminiUsage { PromptTokenCount = input, CandidatesTokenCount = output,
                        TotalTokenCount = input.HasValue && output.HasValue ? (int)Math.Min(int.MaxValue, (long)input.Value + output.Value) : null } : null };
            }
            catch (JsonException) { return Failure(response.Status, "無法解析 Ollama Cloud 回應，請重試。"); }
        }

        // 功能：讀取 Cloud model IDs；只表示可用性，不推定 Vision 或免費資格。
        // 成功包含空清單；失敗時 ModelIds 為 null，呼叫端不得覆蓋既有清單。
        public async Task<OllamaModelListResult> FetchModelsAsync(CancellationToken cancellationToken = default, string diagnosticOperation = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, ApiBaseUrl + "/tags");
            var response = await SendAsync(request, cancellationToken, diagnosticOperation, "models").ConfigureAwait(false);
            if (response.Error != null) return new OllamaModelListResult { HttpStatus = response.Status, Error = response.Error };
            if (response.Status < 200 || response.Status >= 300)
                return new OllamaModelListResult { HttpStatus = response.Status, Error = ApiFailure(response.Status, response.Body, response.RetryAfter).Error };
            try
            {
                var root = JObject.Parse(response.Body);
                if (root["error"] != null && root["error"].Type != JTokenType.Null)
                    return new OllamaModelListResult { HttpStatus = response.Status, Error = ApiFailure(response.Status, response.Body, response.RetryAfter).Error };
                if (root["models"] is not JArray models) throw new JsonException();
                var ids = new List<string>();
                foreach (var entry in models)
                {
                    if (entry is not JObject item) throw new JsonException();
                    var value = item["model"] ?? item["name"];
                    if (value?.Type != JTokenType.String || string.IsNullOrWhiteSpace(value.Value<string>())) throw new JsonException();
                    ids.Add(value.Value<string>().Trim());
                }
                return new OllamaModelListResult { HttpStatus = response.Status, ModelIds = ids.Distinct(StringComparer.Ordinal).ToArray() };
            }
            catch (JsonException) { return new OllamaModelListResult { HttpStatus = response.Status, Error = "無法解析 Ollama Cloud 模型清單，請重試。" }; }
        }

        private async Task<(int Status, string Body, int? RetryAfter, string Error)> SendAsync(HttpRequestMessage request,
            CancellationToken token, string operation, string kind, Action beforeSend = null, Action captureUpload = null)
        {
            token.ThrowIfCancellationRequested();
            beforeSend?.Invoke();
            DiagnosticLog.RegisterSecrets(new[] { apiKey });
            var timer = Stopwatch.StartNew();
            using var bodyTimeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            bodyTimeout.CancelAfter(http.Timeout);
            try
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                DiagnosticLog.Write("llm.http_send", new { provider = "Ollama Cloud", model, kind }, operation);
                Stage2DailyBudget.Tag(request, model, operation);
                var send = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bodyTimeout.Token);
                captureUpload?.Invoke();
                using var response = await send.ConfigureAwait(false);
                DiagnosticLog.Write("llm.http_response", new { provider = "Ollama Cloud", model, kind,
                    http_status = (int)response.StatusCode, elapsed_ms = timer.ElapsedMilliseconds }, operation);
                double headersMs=timer.Elapsed.TotalMilliseconds;
                string body = await response.Content.ReadAsStringAsync(bodyTimeout.Token).ConfigureAwait(false);
                DiagnosticLog.Write("llm.http_body",new {provider="Ollama Cloud",model,headers_ms=headersMs,
                    body_read_ms=timer.Elapsed.TotalMilliseconds-headersMs,http_total_ms=timer.Elapsed.TotalMilliseconds,
                    response_bytes=Encoding.UTF8.GetByteCount(body)},operation);
                token.ThrowIfCancellationRequested();
                int? retry = response.Headers.RetryAfter?.Delta is TimeSpan delta ? (int)Math.Min(int.MaxValue, Math.Max(0, Math.Ceiling(delta.TotalSeconds)))
                    : response.Headers.RetryAfter?.Date is DateTimeOffset date ? (int)Math.Min(int.MaxValue, Math.Max(0, Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds))) : null;
                return ((int)response.StatusCode, body, retry, null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                DiagnosticLog.Write("llm.http_cancelled", new { provider = "Ollama Cloud", elapsed_ms = timer.ElapsedMilliseconds }, operation);
                throw;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("llm.http_exception", new { provider = "Ollama Cloud", exception_type = ex.GetType().Name,
                    elapsed_ms = timer.ElapsedMilliseconds }, operation);
                string error = ex is OperationCanceledException ? "Ollama Cloud 回應逾時，請稍後重試。"
                    : ex is HttpRequestException || ex is IOException ? "無法連線至 Ollama Cloud，請檢查網路後重試。"
                    : "Ollama Cloud 請求未完成，請檢查設定後重試。";
                return (0, null, null, error);
            }
        }

        private static int? TokenCount(JToken token)
        {
            return token?.Type == JTokenType.Integer && int.TryParse(token.ToString(Formatting.None), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int value) && value >= 0 ? value : null;
        }

        private static GeminiResult Failure(int status, string message) => new GeminiResult { HttpStatus = status, Error = message, Text = "錯誤：" + message };

        private static GeminiResult ApiFailure(int status, string body, int? retryAfter)
        {
            string serverError = "";
            try
            {
                var root = JObject.Parse(body ?? "");
                var error = root["error"];
                serverError = error?.Type == JTokenType.String ? error.Value<string>() : error?.ToString(Formatting.None) ?? "";
            }
            catch (JsonException) { }
            // 只用伺服器內容分類；固定中文訊息不回傳原 JSON、金鑰或 exception message。
            bool quota = status == 402 || Regex.IsMatch(serverError, "quota|credit|insufficient[_ ]balance|usage[_ ]limit|monthly[_ ]limit|budget.*exhaust", RegexOptions.IgnoreCase);
            bool vision = Regex.IsMatch(serverError, "(vision|image).*(not support|unsupported)|(not support|unsupported).*(vision|image)", RegexOptions.IgnoreCase);
            string message = status == 401 ? "Ollama API Key 無效，請檢查或重新建立金鑰。"
                : quota ? "Ollama Cloud 額度或 credits 已用完，請至帳號頁面確認用量。"
                : status == 403 ? "目前帳號無權使用此 Ollama Cloud 模型，請檢查存取權限。"
                : status == 404 ? "Ollama Cloud 模型目前無法使用，請確認模型 ID 或改選其他模型。"
                : status == 429 ? "Ollama Cloud 請求過於頻繁，請稍後重試。"
                : vision ? "此 Ollama Cloud 模型不支援圖片，請選擇 Vision 模型。"
                : status == 408 || status == 504 ? "Ollama Cloud 回應逾時，請稍後重試。"
                : status >= 500 && status <= 599 ? "Ollama Cloud 服務暫時無法使用，請稍後重試。"
                : status == 400 ? "Ollama Cloud 無法接受此請求，請檢查模型設定。"
                : "Ollama Cloud 請求失敗，請檢查設定後重試。";
            var result = Failure(status, message);
            result.RetryAfterSeconds = retryAfter;
            result.IsDailyQuotaExceeded = quota;
            return result;
        }
    }

    public sealed class OllamaModelListResult
    {
        public IReadOnlyList<string> ModelIds { get; set; }
        public int HttpStatus { get; set; }
        public string Error { get; set; }
    }
}
