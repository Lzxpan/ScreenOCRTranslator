using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public class GeminiClient
{
    private string _apiKey;
    private string _modelName;

    // ✅ 重用 HttpClient（避免每次 new 造成抖動/連線成本）
    private static readonly HttpClient _http = new HttpClient(new ScreenOCRTranslator.Stage2DailyBudget.HttpHandler());
    private readonly HttpClient http;

    public GeminiClient(string apiKey, string modelName) : this(apiKey, modelName, _http) { }

    // 2026-10-05 Steve Peng：沿用共用 HttpClient；測試可注入 Mock，不產生真實雲端請求。
    internal GeminiClient(string apiKey, string modelName, HttpClient http)
    {
        _apiKey = apiKey;
        _modelName = modelName;
        this.http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public void UpdateSettings(string apiKey, string modelName)
    {
        _apiKey = apiKey;
        _modelName = modelName;
    }

    public async Task<string> SendImageForOCRAndTranslate(Bitmap image)
    {
        var r = await SendImageForOCRAndTranslateEx(image);
        return r.Text;
    }

    public async Task<string> TranslateText(string inputText)
    {
        var r = await TranslateTextEx(inputText);
        return r.Text;
    }

    public async Task<GeminiResult> SendImageForOCRAndTranslateEx(Bitmap image, CancellationToken cancellationToken = default, string prompt = null, bool preserveResolution = false, bool optimizeImage = false, Action<string> imageLog = null, string diagnosticOperation = null, int? outputTokenLimit = null,Action beforeSend=null,bool requestJson=false,bool preserveOriginalRgb=false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_modelName}:generateContent?key={_apiKey}";

        var encoded = ScreenOCRTranslator.ImageTranslationService.EncodeForUpload(image, optimizeImage, imageLog, diagnosticOperation, preserveOriginalRgb);
        string base64Image = Convert.ToBase64String(encoded.Bytes);
        string imagePrompt = prompt ?? "擷取圖片中所有可見文字並翻譯成繁體中文，只輸出譯文。";
        var generationConfig = GenerationConfig(outputTokenLimit ?? (preserveResolution ? 4096 : 512),
            preserveResolution ? "MEDIA_RESOLUTION_HIGH" : "MEDIA_RESOLUTION_LOW", requestJson);

        var payload = new
        {
            contents = new[]
            {
                new
                {
                    parts = new object[]
                    {
                        // ✅ 縮短 prompt：少 prompt tokens，並要求只輸出譯文避免多餘 output tokens
                        new { text = imagePrompt },
                        new
                        {
                            inlineData = new
                            {
                                mimeType = encoded.MimeType,
                                data = base64Image
                            }
                        }
                    }
                }
            },

            generationConfig
        };

        using var jsonContent = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json");
        // 2026-10-05 Steve Peng：在原 HTTP 邊界旁記錄嘗試及狀態；不保存含金鑰的 URL 或送圖內容。
        ScreenOCRTranslator.DiagnosticLog.RegisterSecrets(new[] { _apiKey });
        cancellationToken.ThrowIfCancellationRequested();
        beforeSend?.Invoke();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        ScreenOCRTranslator.DiagnosticLog.Write("llm.http_send", new { provider = "Gemini", model = _modelName, kind = "image",
            width = image.Width, height = image.Height, mime = encoded.MimeType, bytes = encoded.Bytes.Length }, diagnosticOperation);
        using var request=new HttpRequestMessage(HttpMethod.Post,url){Content=jsonContent};
        using var bodyTimeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyTimeout.CancelAfter(http.Timeout);
        try
        {
            ScreenOCRTranslator.Stage2DailyBudget.Tag(request, _modelName, diagnosticOperation);
            var send = http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bodyTimeout.Token);
            ScreenOCRTranslator.DiagnosticLog.SaveUpload(encoded.Bytes, "Gemini", _modelName, imagePrompt,
            new { width = image.Width, height = image.Height, grayscale = true, generationConfig }, diagnosticOperation);
            using var response = await send;
            ScreenOCRTranslator.DiagnosticLog.Write("llm.http_response", new { provider = "Gemini", model = _modelName,
                http_status = (int)response.StatusCode, elapsed_ms = timer.ElapsedMilliseconds }, diagnosticOperation);
            double headersMs=timer.Elapsed.TotalMilliseconds;
            var responseBody = await response.Content.ReadAsStringAsync(bodyTimeout.Token);
            ScreenOCRTranslator.DiagnosticLog.Write("llm.http_body",new {provider="Gemini",model=_modelName,headers_ms=headersMs,
                body_read_ms=timer.Elapsed.TotalMilliseconds-headersMs,http_total_ms=timer.Elapsed.TotalMilliseconds,
                response_bytes=Encoding.UTF8.GetByteCount(responseBody)},diagnosticOperation);
            cancellationToken.ThrowIfCancellationRequested();

            timer.Restart();
            var result=response.IsSuccessStatusCode?ParseGenerateContentResponse(responseBody):BuildErrorResult(response,responseBody);
            ScreenOCRTranslator.DiagnosticLog.Write("llm.parse",new {provider="Gemini",model=_modelName,parse_ms=timer.Elapsed.TotalMilliseconds},diagnosticOperation);
            return result;
        }
        // 2026-10-11 Steve Peng：原本 HTTP 自身逾時也拋出取消而停止 fallback。
        // 只把確認的 HTTP/body timeout 轉成失敗；caller 或模型 token 取消及未知取消仍向上傳遞。
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested &&
            (bodyTimeout.IsCancellationRequested || ex.InnerException is TimeoutException))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenOCRTranslator.DiagnosticLog.Write("llm.http_timeout", new { provider = "Gemini", model = _modelName,
                elapsed_ms = timer.ElapsedMilliseconds }, diagnosticOperation);
            return new GeminiResult { HttpStatus = 0, Error = "Gemini 回應逾時，請稍後重試。", Text = "錯誤：Gemini 回應逾時，請稍後重試。" };
        }
    }

    public async Task<GeminiResult> TranslateTextEx(string inputText, CancellationToken cancellationToken = default, string diagnosticOperation = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_modelName}:generateContent?key={_apiKey}";

        var payload = new
        {
            contents = new[]
            {
                new
                {
                    parts = new[]
                    {
                        new { text = inputText }
                    }
                }
            },

            generationConfig = GenerationConfig(256)
        };

        using var jsonContent = new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json");
        ScreenOCRTranslator.DiagnosticLog.RegisterSecrets(new[] { _apiKey });
        var timer = System.Diagnostics.Stopwatch.StartNew();
        ScreenOCRTranslator.DiagnosticLog.Write("llm.http_send", new { provider = "Gemini", model = _modelName, kind = "text_test" }, diagnosticOperation);
        using var response = await http.PostAsync(url, jsonContent, cancellationToken);
        ScreenOCRTranslator.DiagnosticLog.Write("llm.http_response", new { provider = "Gemini", model = _modelName,
            http_status = (int)response.StatusCode, elapsed_ms = timer.ElapsedMilliseconds }, diagnosticOperation);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!response.IsSuccessStatusCode)
            return BuildErrorResult(response, responseBody);

        return ParseGenerateContentResponse(responseBody);
    }

    // 2026-10-05 Steve Peng：原本所有模型送 thinkingBudget=0；改用官方已確認的最低推理設定。
    // Gemini 3 以上只送 thinkingLevel，2.5 Flash 保留 budget=0、2.5 Pro 使用其最低 128；未知模型不猜參數。
    // 圖片解析度與輸出上限維持原值，避免細字遺漏或選單 JSON 截斷。
    private JObject GenerationConfig(int outputLimit, string resolution = null, bool requestJson = false)
    {
        var config = new JObject { ["candidateCount"] = 1, ["temperature"] = 0.0,
            ["maxOutputTokens"] = outputLimit, ["responseMimeType"] = requestJson ? "application/json" : "text/plain" };
        if (resolution != null) config["mediaResolution"] = resolution;
        string model = (_modelName ?? "").ToLowerInvariant();
        string level = model switch
        {
            "gemini-3.1-flash-lite" or "gemini-3.1-flash-lite-preview" or "gemini-3.5-flash-lite" or
                "gemini-3-flash-preview" or "gemini-3.5-flash" or "gemini-3.6-flash" => "MINIMAL",
            "gemini-3.8-flash" or "gemini-3.7-flash" or "gemini-3.1-pro-preview" or "gemini-3-pro-preview" => "LOW",
            _ => null
        };
        if (level != null) config["thinkingConfig"] = new JObject { ["thinkingLevel"] = level };
        else if (model.StartsWith("gemini-2.5-flash"))
            config["thinkingConfig"] = new JObject { ["thinkingBudget"] = 0 };
        else if (model.StartsWith("gemini-2.5-pro"))
            config["thinkingConfig"] = new JObject { ["thinkingBudget"] = 128 };
        return config;
    }

    public sealed class GeminiUsage
    {
        public int? PromptTokenCount { get; set; }

        // 有些模型回 candidatesTokenCount，有些回 responseTokenCount：我們在解析時會擇一
        public int? CandidatesTokenCount { get; set; }

        // 這些欄位「有就顯示」，沒有就維持 null
        public int? ThoughtsTokenCount { get; set; }
        public int? ToolUsePromptTokenCount { get; set; }
        public int? CachedContentTokenCount { get; set; }

        public int? TotalTokenCount { get; set; }
    }

    public sealed class GeminiResult
    {
        public string Text { get; set; }
        public GeminiUsage Usage { get; set; }
        public string Error { get; set; }
        public string ProviderName { get; set; }
        public string ModelName { get; set; }

        // ✅ 讓 UI 可以顯示「多久後再試」
        public int? RetryAfterSeconds { get; set; }

        // ✅ 讓 UI 一眼判斷「是否為日配額打滿」
        public bool IsDailyQuotaExceeded { get; set; }

        public int HttpStatus { get; set; }
        internal bool AutomaticProviderRoundFailed { get; set; }
        internal string EffectiveRequestKey { get; set; }
        internal bool ReusedEffectiveRequest { get; set; }
        // 2026-12-08 Steve Peng：快取層級與API原回覆分開；L3的Text是去數值衍生稿，原回覆不可覆寫。
        internal string PanelCacheLayer { get; set; } = "API";
        internal string PanelCacheSourceKey { get; set; }
        internal string PanelCacheSourceRequestId { get; set; }
        internal string PanelCacheOriginalText { get; set; }
        internal string PanelCacheEvidence { get; set; }
    }

    private static GeminiResult BuildErrorResult(HttpResponseMessage response, string responseBody)
    {
        var r = new GeminiResult
        {
            HttpStatus = (int)response.StatusCode,
            Text = $"錯誤：{(int)response.StatusCode} {response.StatusCode}",
            Usage = null,
            Error = $"HTTP {(int)response.StatusCode} {response.StatusCode}"
        };

        try
        {
            // 解析標準 error payload
            var root = JObject.Parse(responseBody);
            var msg = root["error"]?["message"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(msg))
                r.Error = msg;

            // Retry-After header（若有）
            if (response.Headers.TryGetValues("Retry-After", out var vals))
            {
                foreach (var v in vals)
                {
                    if (int.TryParse(v, out int sec))
                    {
                        r.RetryAfterSeconds = sec;
                        break;
                    }
                }
            }

            // RetryInfo.retryDelay（常見 "37s"）
            var details = root["error"]?["details"] as JArray;
            if (details != null)
            {
                foreach (var d in details)
                {
                    var type = d?["@type"]?.Value<string>() ?? "";
                    if (type.EndsWith("RetryInfo", StringComparison.OrdinalIgnoreCase))
                    {
                        var delay = d["retryDelay"]?.Value<string>(); // e.g. "37s"
                        if (!string.IsNullOrWhiteSpace(delay))
                        {
                            var m = Regex.Match(delay, @"(\d+)");
                            if (m.Success && int.TryParse(m.Groups[1].Value, out int sec))
                                r.RetryAfterSeconds = sec;
                        }
                    }

                    // QuotaFailure.quotaId（判斷是否 PerDay）
                    if (type.EndsWith("QuotaFailure", StringComparison.OrdinalIgnoreCase))
                    {
                        var violations = d["violations"] as JArray;
                        if (violations != null)
                        {
                            foreach (var v in violations)
                            {
                                var quotaId = v["quotaId"]?.Value<string>() ?? "";
                                if (quotaId.IndexOf("PerDay", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    r.IsDailyQuotaExceeded = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // 兜底：從 message 抓 "Please retry in XXs"
            if (!r.RetryAfterSeconds.HasValue && !string.IsNullOrWhiteSpace(r.Error))
            {
                var m2 = Regex.Match(r.Error, @"Please\s+retry\s+in\s+([\d\.]+)s", RegexOptions.IgnoreCase);
                if (m2.Success && double.TryParse(m2.Groups[1].Value, out double ds))
                    r.RetryAfterSeconds = (int)Math.Ceiling(ds);
            }

            // 若 message 直接包含 PerDay quotaId 字樣（有些回應會放在 message）
            if (!r.IsDailyQuotaExceeded && !string.IsNullOrWhiteSpace(r.Error) &&
                r.Error.IndexOf("GenerateRequestsPerDayPerProjectPerModel-FreeTier", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                r.IsDailyQuotaExceeded = true;
            }
        }
        catch
        {
            // 不可解析就保留最基本錯誤
        }

        // UI 想直接顯示完整 server message：放 Text 也可以（你目前習慣用 Text 顯示）
        if (!string.IsNullOrWhiteSpace(r.Error))
            r.Text = $"錯誤：{r.Error}";

        return r;
    }

    private static GeminiResult ParseGenerateContentResponse(string responseBody)
    {
        try
        {
            var root = JObject.Parse(responseBody);

            var parts = root["candidates"]?[0]?["content"]?["parts"] as JArray;
            string text = parts == null ? "" : string.Concat(parts
                .Where(part => part["thought"]?.Value<bool?>() != true)
                .Select(part => part["text"]?.Value<string>() ?? ""));

            var usage = root["usageMetadata"];
            var u = new GeminiUsage
            {
                PromptTokenCount = usage?["promptTokenCount"]?.Value<int?>(),

                // candidatesTokenCount / responseTokenCount 擇一
                CandidatesTokenCount =
                    usage?["candidatesTokenCount"]?.Value<int?>()
                    ?? usage?["responseTokenCount"]?.Value<int?>(),

                // 可能出現的附加 token（有就抓）
                ThoughtsTokenCount = usage?["thoughtsTokenCount"]?.Value<int?>(),
                ToolUsePromptTokenCount = usage?["toolUsePromptTokenCount"]?.Value<int?>(),
                CachedContentTokenCount = usage?["cachedContentTokenCount"]?.Value<int?>(),

                TotalTokenCount = usage?["totalTokenCount"]?.Value<int?>()
            };

            bool hasAny =
                u.PromptTokenCount.HasValue ||
                u.CandidatesTokenCount.HasValue ||
                u.TotalTokenCount.HasValue ||
                u.ThoughtsTokenCount.HasValue ||
                u.ToolUsePromptTokenCount.HasValue ||
                u.CachedContentTokenCount.HasValue;

            return new GeminiResult
            {
                HttpStatus = 200,
                Text = text,
                Error = string.IsNullOrWhiteSpace(text) ? "模型未回傳翻譯文字" : null,
                Usage = hasAny ? u : null
            };
        }
        catch (Exception ex)
        {
            return new GeminiResult
            {
                HttpStatus = 200,
                Text = "無法解析回應",
                Usage = null,
                Error = ex.Message
            };
        }
    }
}
