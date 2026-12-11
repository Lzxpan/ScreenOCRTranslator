using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static GeminiClient;

namespace ScreenOCRTranslator
{
    public enum LlmProvider
    {
        Gemini,
        MistralPixtral,
        GroqLlama4,
        OpenRouter,
        // 2026-10-05 Steve Peng：末尾追加 Cloud，保留既有四家的數值與設定識別。
        OllamaCloud,
        OpenAI
    }

    public sealed class LlmCredential
    {
        public LlmProvider Provider { get; set; }
        public string ApiKey { get; set; }
        public string Model { get; set; }
        public string BaseUrl { get; set; }
        public string DisplayName { get; set; }
    }

    public static class LlmErrorPolicy
    {
        public static bool ShouldSwitchProvider(GeminiResult r)
        {
            if (r == null) return false;
            if (r.HttpStatus == 0) return true;
            if (r.HttpStatus == 402 || r.HttpStatus == 408 || r.HttpStatus == 410 || r.HttpStatus == 429) return true;
            if (r.HttpStatus >= 500 && r.HttpStatus <= 599) return true;
            if (r.HttpStatus == 400 || r.HttpStatus == 401 || r.HttpStatus == 403 || r.HttpStatus == 404) return true;
            if (r.HttpStatus == 200) return !string.IsNullOrWhiteSpace(r.Error);
            if (IsQuotaOrRateLimit(r)) return true;

            string text = (r.Error ?? "") + " " + (r.Text ?? "");
            if (string.IsNullOrWhiteSpace(text)) return false;

            return Regex.IsMatch(text,
                "model.*not.*found|not.*found|unsupported|unauthorized|forbidden|permission|api.?key|invalid.?key|service unavailable|temporarily unavailable|server error",
                RegexOptions.IgnoreCase);
        }

        public static bool IsQuotaOrRateLimit(GeminiResult r)
        {
            if (r == null) return false;
            if (r.HttpStatus == 429 || r.IsDailyQuotaExceeded) return true;

            string text = (r.Error ?? "") + " " + (r.Text ?? "");
            if (string.IsNullOrWhiteSpace(text)) return false;

            return Regex.IsMatch(text,
                "quota|rate.?limit|insufficient_quota|exhausted|too many requests",
                RegexOptions.IgnoreCase);
        }

        public static bool IsRetryableNetworkError(Exception ex)
        {
            if (ex == null) return false;
            return ex is HttpRequestException || ex is TaskCanceledException || ex is IOException;
        }
    }

    public sealed class OpenAiCompatibleClient
    {
        private readonly string _baseUrl;
        private readonly string _apiKey;
        private readonly string _model;
        private readonly string _providerName;
        internal const string OpenAiApiBaseUrl = "https://api.openai.com/v1";
        private static readonly HttpClient SharedHttp = new HttpClient(new Stage2DailyBudget.HttpHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        private readonly HttpClient _http;
        // 2026-10-04 Steve Peng：Groq 實際回報 OTPM 上限 1000，原 1024 單次請求會直接 429。
        // 僅降低 Groq 圖片回覆上限；其他供應商與文字翻譯原值保留。
        internal int ImageOutputTokenLimit => _baseUrl.StartsWith("https://api.groq.com/", StringComparison.OrdinalIgnoreCase) ? 1000 : 1024;

        public OpenAiCompatibleClient(string baseUrl, string apiKey, string model, string providerName)
            : this(baseUrl, apiKey, model, providerName, SharedHttp) { }

        internal OpenAiCompatibleClient(string baseUrl, string apiKey, string model, string providerName, HttpClient http)
        {
            _http = http;
            _baseUrl = (baseUrl ?? "").TrimEnd('/');
            _apiKey = apiKey ?? "";
            _model = model ?? "";
            _providerName = providerName ?? "LLM";
        }

        public async Task<GeminiResult> TranslateTextEx(string inputText, CancellationToken cancellationToken = default, string diagnosticOperation = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payload = new
            {
                model = _model,
                messages = new[]
                {
                    new
                    {
                        role = "user",
                        content = inputText
                    }
                },
                temperature = 0.0,
                max_tokens = 512,
                stream = false
            };

            return await PostChatCompletion(PrepareChat(payload), cancellationToken, diagnosticOperation, "text_test");
        }

        public async Task<GeminiResult> SendImageForOCRAndTranslateEx(Bitmap image, CancellationToken cancellationToken = default, string prompt = null, bool optimizeImage = false, Action<string> imageLog = null, string diagnosticOperation = null, int? outputTokenLimit = null,Action beforeSend=null,bool requestJson=false,bool preserveOriginalRgb=false,
            IReadOnlyList<RectangleF> fastJapaneseAreas = null)
        {
            var prepared = PrepareImage(image, cancellationToken, prompt, optimizeImage, imageLog, diagnosticOperation,
                outputTokenLimit, requestJson, preserveOriginalRgb, fastJapaneseAreas, identifyRequest: false);
            return await SendPreparedImageAsync(prepared, cancellationToken, diagnosticOperation, beforeSend, fastJapaneseAreas)
                .ConfigureAwait(false);
        }

        internal sealed record PreparedChat(string Body, string CacheKey, Action SaveUpload);

        // 監看用同一份序列化內容查完成結果與送出，避免重編碼或以其他圖片身分推估線上請求。
        internal PreparedChat PrepareImage(Bitmap image, CancellationToken cancellationToken, string prompt, bool optimizeImage,
            Action<string> imageLog, string diagnosticOperation, int? outputTokenLimit, bool requestJson, bool preserveOriginalRgb,
            IReadOnlyList<RectangleF> fastJapaneseAreas, bool identifyRequest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fastJapaneseAreas != null && (!_baseUrl.Equals(OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase) ||
                (_model != FastJapaneseTranslation.Model && !DialogueTrialTranslation.Supports(_model, _baseUrl)) || preserveOriginalRgb))
                throw new ArgumentException("快速翻譯只使用指定的 OpenAI 模型與灰階送圖。", nameof(fastJapaneseAreas));
            var encoded = ImageTranslationService.EncodeForUpload(image, optimizeImage, imageLog, diagnosticOperation, preserveOriginalRgb);
            DiagnosticLog.Write("llm.image_encoded", new { width = image.Width, height = image.Height, mime = encoded.MimeType, bytes = encoded.Bytes.Length }, diagnosticOperation);
            string dataUri = "data:" + encoded.MimeType + ";base64," + Convert.ToBase64String(encoded.Bytes);
            string imagePrompt = prompt ?? "Read all visible text in the image and translate it into Traditional Chinese. Output only the Traditional Chinese translation, not the original text or an explanation.";

            object payload = new
            {
                model = _model,
                messages = new[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = imagePrompt },
                            new { type = "image_url", image_url = new { url = dataUri } }
                        }
                    }
                },
                temperature = 0.0,
                max_tokens = _baseUrl.StartsWith("https://api.groq.com/", StringComparison.OrdinalIgnoreCase)
                    ? Math.Min(outputTokenLimit ?? ImageOutputTokenLimit, ImageOutputTokenLimit) : outputTokenLimit ?? ImageOutputTokenLimit,
                stream = false
            };

            if(requestJson && imagePrompt.Contains(MenuTranslation.AutomaticPromptMarker, StringComparison.Ordinal) &&
                (_baseUrl.StartsWith("https://api.mistral.ai/",StringComparison.OrdinalIgnoreCase) ||
                _baseUrl.StartsWith("https://api.groq.com/",StringComparison.OrdinalIgnoreCase) ||
                _baseUrl.StartsWith("https://openrouter.ai/api/v1",StringComparison.OrdinalIgnoreCase)))
            {
                var jsonPayload=JObject.FromObject(payload);
                jsonPayload["response_format"]=new JObject { ["type"]="json_object" };
                payload=jsonPayload;
            }

            return PrepareChat(payload, fastJapaneseAreas != null, identifyRequest,
                effective => DiagnosticLog.SaveUpload(encoded.Bytes, _providerName, _model, imagePrompt,
                    new { width = image.Width, height = image.Height, grayscale = true,
                        max_tokens = effective["max_tokens"], max_completion_tokens = effective["max_completion_tokens"],
                        temperature = effective["temperature"], reasoning_effort = effective["reasoning_effort"],
                        reasoning = effective["reasoning"], stream = effective["stream"],
                        response_format = effective["response_format"], image_detail = (string)effective["messages"]?[0]?["content"]?[1]?["image_url"]?["detail"] ?? "auto" },
                    diagnosticOperation));
        }

        internal async Task<GeminiResult> SendPreparedImageAsync(PreparedChat prepared, CancellationToken cancellationToken,
            string diagnosticOperation, Action beforeSend, IReadOnlyList<RectangleF> fastJapaneseAreas)
        {
            var result = await PostChatCompletion(prepared, cancellationToken, diagnosticOperation, "image", beforeSend).ConfigureAwait(false);
            if (fastJapaneseAreas != null && result.HttpStatus == 200 && result.Error == null)
            {
                bool dialogueTrial = DialogueTrialTranslation.Supports(_model, _baseUrl);
                try { result.Text = dialogueTrial ? DialogueTrialTranslation.ToMonitoringLayout(result.Text, fastJapaneseAreas) :
                    FastJapaneseTranslation.ToMonitoringLayout(result.Text, fastJapaneseAreas); }
                catch (FormatException ex)
                {
                    result.Error = ex.Message;
                    result.Text = "";
                    DiagnosticLog.Write("llm.response_rejected", new { reason = dialogueTrial ? "dialogue_b2_schema_invalid" : "jpq_b_schema_invalid" }, diagnosticOperation);
                }
            }
            return result;
        }

        internal static Task<OfficialQuotaSnapshot> FetchOpenRouterQuotaAsync(string apiKey, CancellationToken token = default)
            => NightApiBudget.Active ? Task.FromResult<OfficialQuotaSnapshot>(null) :
                OfficialQuota.FetchOpenRouterAsync(SharedHttp, apiKey, token);

        internal static Task<OfficialQuotaSnapshot> FetchOpenAiProjectLimitsAsync(string project, string adminKey, string model,
            CancellationToken token) => NightApiBudget.Active ? Task.FromResult<OfficialQuotaSnapshot>(null) :
                OfficialQuota.FetchOpenAiProjectLimitsAsync(SharedHttp, project, adminKey, model, token);

        // 查詢帳號可見的 ID。官方清單未回報輸入模態，呼叫端不得據此認定可做圖片翻譯。
        internal async Task<(string[] Ids, string Error)> FetchOpenAiModelsAsync(CancellationToken token)
        {
            if (NightApiBudget.Active) return (Array.Empty<string>(), "隔離試用僅開放已核發額度的翻譯請求。");
            if (string.IsNullOrWhiteSpace(_apiKey)) return (Array.Empty<string>(), "請輸入 OpenAI API key。");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, OpenAiApiBaseUrl + "/models");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
                using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return (Array.Empty<string>(), "OpenAI 模型查詢失敗（HTTP " + (int)response.StatusCode + "）。");
                var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                if (JObject.Parse(body)["data"] is not JArray rows)
                    return (Array.Empty<string>(), "OpenAI 模型清單格式無法辨識。");
                return (rows.OfType<JObject>().Select(row => row["id"]).Where(id => id?.Type == JTokenType.String)
                    .Select(id => (string)id).Where(OllamaModels.ValidId).Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal).ToArray(), null);
            }
            catch (OperationCanceledException) { return (Array.Empty<string>(), "OpenAI 模型查詢已取消或逾時。"); }
            catch (Exception ex) when (ex is HttpRequestException || ex is JsonException || ex is IOException || ex is FormatException)
            { return (Array.Empty<string>(), "OpenAI 模型清單無法讀取。"); }
        }

        // 2026-10-05 Steve Peng：原請求使用各模型的預設 reasoning；官方 Qwen3.8 預設可能增加等待。
        // 只對已確認支援的 Groq Qwen 關閉、OpenRouter Qwen 降為 low；其他模型不加入相容性未知參數。
        internal JObject PreparePayload(object payload)
        {
            var value = JObject.FromObject(payload);
            if (_baseUrl.Equals(OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                value["max_completion_tokens"] = value["max_tokens"];
                value.Remove("max_tokens");
                if (_model != "gpt-4.1-mini") value.Remove("temperature");
                // 既有監看有短請求期限。只對官方已確認接受的型號選低耗時推理設定。
                string effort = _model switch
                {
                    "gpt-6-astra" or "gpt-6.1-sol" => "low",
                    "gpt-6-sol" or "gpt-6.1-terra" or "gpt-6-luna" or
                    "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" or
                    "gpt-5.5" or "gpt-5.5-2026-04-23" => "none",
                    _ => null
                };
                if (effort != null) value["reasoning_effort"] = effort;
                // 監看與框選要求頂層 JSON 陣列，OpenAI 的 json_object 會改變回覆契約。
            }
            if (_baseUrl.StartsWith("https://api.groq.com/", StringComparison.OrdinalIgnoreCase) && _model == "qwen/qwen3.8-27b")
                value["reasoning_effort"] = "none";
            if (_baseUrl.Equals("https://openrouter.ai/api/v1", StringComparison.OrdinalIgnoreCase) && _model == "qwen/qwen3.8-27b:free")
                value["reasoning"] = new JObject { ["effort"] = "low", ["exclude"] = true };
            return value;
        }

        private PreparedChat PrepareChat(object payload, bool fastJapanese = false, bool identifyRequest = false,
            Action<JObject> captureUpload = null)
        {
            var effective = PreparePayload(payload);
            if (fastJapanese)
            {
                bool dialogueTrial = DialogueTrialTranslation.Supports(_model, _baseUrl);
                if (!dialogueTrial || _model == "gpt-6.2-sol") effective["reasoning_effort"] = "low";
                effective["max_completion_tokens"] = dialogueTrial ? DialogueTrialTranslation.OutputLimit : FastJapaneseTranslation.OutputLimit;
                effective["response_format"] = dialogueTrial ? DialogueTrialTranslation.ResponseFormat() : FastJapaneseTranslation.ResponseFormat();
            }
            string requestBody = effective.ToString(Formatting.None);
            string requestKey = identifyRequest && _baseUrl.Equals(OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase)
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    "monitor-openai-reply-v1\n" + _baseUrl + "/chat/completions\n" + _apiKey + "\n" + requestBody)))
                : null;
            return new PreparedChat(requestBody, requestKey, captureUpload == null ? null : () => captureUpload(effective));
        }

        private async Task<GeminiResult> PostChatCompletion(PreparedChat prepared, CancellationToken cancellationToken,
            string diagnosticOperation, string kind, Action beforeSend = null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/chat/completions");
            req.Content = new StringContent(prepared.Body, Encoding.UTF8, "application/json");

            if (!string.IsNullOrWhiteSpace(_apiKey))
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);

            HttpResponseMessage resp = null;
            string body = "";
            // 2026-10-05 Steve Peng：只記錄供應商、模型及 HTTP 結果；Authorization、URL 與 body 不入 log。
            DiagnosticLog.RegisterSecrets(new[] { _apiKey });
            cancellationToken.ThrowIfCancellationRequested();
            if (NightApiBudget.Reserve(_baseUrl, _model, prepared.Body, diagnosticOperation) is string denied)
            {
                DiagnosticLog.Write("llm.http_budget_blocked", new { provider = _providerName, model = _model, reason = denied },
                    diagnosticOperation);
                const string message = "隔離試用 API 額度未核發。";
                return new GeminiResult { HttpStatus = 0, Error = message, Text = "錯誤：" + message };
            }
            beforeSend?.Invoke();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            using var bodyTimeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bodyTimeout.CancelAfter(_http.Timeout);
            try
            {
                DiagnosticLog.Write("llm.http_send", new { provider = _providerName, model = _model, kind }, diagnosticOperation);
                Stage2DailyBudget.Tag(req, _model, diagnosticOperation);
                var send = _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, bodyTimeout.Token);
                prepared.SaveUpload?.Invoke();
                resp = await send;
                if (_baseUrl.Equals(OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    var quota = OfficialQuota.ParseOpenAiHeaders(resp, DateTimeOffset.Now);
                    OfficialQuota.Store(new LlmCredential { Provider = LlmProvider.OpenAI, Model = _model, ApiKey = _apiKey }, quota);
                }
                if (_baseUrl.StartsWith("https://api.groq.com/", StringComparison.OrdinalIgnoreCase))
                {
                    var quota = OfficialQuota.ParseGroqHeaders(resp, DateTimeOffset.Now);
                    if (quota != null) OfficialQuota.Store(new LlmCredential { Provider = LlmProvider.GroqLlama4, Model = _model, ApiKey = _apiKey }, quota);
                }
                DiagnosticLog.Write("llm.http_response", new { provider = _providerName, model = _model,
                    http_status = (int)resp.StatusCode, elapsed_ms = timer.ElapsedMilliseconds }, diagnosticOperation);
                double headersMs=timer.Elapsed.TotalMilliseconds;
                body = await resp.Content.ReadAsStringAsync(bodyTimeout.Token);
                DiagnosticLog.Write("llm.http_body",new {provider=_providerName,model=_model,headers_ms=headersMs,
                    body_read_ms=timer.Elapsed.TotalMilliseconds-headersMs,http_total_ms=timer.Elapsed.TotalMilliseconds,
                    response_bytes=Encoding.UTF8.GetByteCount(body)},diagnosticOperation);
                if (NightApiBudget.Active && body.Length <= 32_768)
                    DiagnosticLog.Write("llm.isolated_provider_reply", new { http_status = (int)resp.StatusCode, body }, diagnosticOperation);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DiagnosticLog.Write("llm.http_cancelled", new { provider = _providerName, elapsed_ms = timer.ElapsedMilliseconds }, diagnosticOperation);
                resp?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("llm.http_exception", new { provider = _providerName, exception_type = ex.GetType().Name, elapsed_ms = timer.ElapsedMilliseconds }, diagnosticOperation);
                resp?.Dispose();
                return new GeminiResult
                {
                    HttpStatus = 0,
                    Error = ex.Message,
                    Text = "錯誤：" + ex.Message
                };
            }

            using (resp)
            {
                cancellationToken.ThrowIfCancellationRequested();
                timer.Restart();
                var result=resp.IsSuccessStatusCode?ParseOpenAiChatResult(body):BuildErrorResult(resp,body);
                result.EffectiveRequestKey = prepared.CacheKey;
                DiagnosticLog.Write("llm.parse",new {provider=_providerName,model=_model,parse_ms=timer.Elapsed.TotalMilliseconds},diagnosticOperation);
                return result;
            }
        }

        private GeminiResult BuildErrorResult(HttpResponseMessage response, string responseBody)
        {
            string message = response.ReasonPhrase ?? "API request failed";
            try
            {
                var error = JObject.Parse(responseBody);
                message = (string)error["error"]?["message"] ?? (string)error["detail"] ?? message;
            }
            catch (JsonException) { }
            if (!string.IsNullOrEmpty(_apiKey)) message = message.Replace(_apiKey, "[redacted]");
            var r = new GeminiResult
            {
                HttpStatus = (int)response.StatusCode,
                Error = message,
                Text = $"錯誤：HTTP {(int)response.StatusCode} {message}"
            };

            if (response.StatusCode == (HttpStatusCode)429)
            {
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
            }
            return r;
        }

        private GeminiResult ParseOpenAiChatResult(string responseBody)
        {
            try
            {
                var root = JObject.Parse(responseBody);
                if (root["error"] is JObject)
                {
                    using (var response = new HttpResponseMessage(HttpStatusCode.OK))
                        return BuildErrorResult(response, responseBody);
                }
                var choice = root["choices"]?[0];
                var message = choice?["message"];
                var msg = message?["content"];
                string completionError = null;
                // 2026-11-06 Steve Peng：原先只檢查內容是否為空，合法 JSON 也可能是截斷或拒答。
                // OpenAI 明確回報未完成時保留 HTTP 狀態與用量，禁止把內容交給回貼或快取。
                if (_baseUrl.Equals(OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase))
                {
                    var reason = choice?["finish_reason"];
                    var refusal = message?["refusal"];
                    if (refusal != null && refusal.Type != JTokenType.Null &&
                        (refusal.Type != JTokenType.String || !string.IsNullOrWhiteSpace((string)refusal)))
                        completionError = "OpenAI 模型拒絕回覆";
                    else if (reason != null && (reason.Type != JTokenType.String || (string)reason != "stop"))
                        completionError = reason.Type == JTokenType.String && (string)reason == "length"
                            ? "OpenAI 回覆達到輸出上限，譯文不完整"
                            : "OpenAI 回覆未正常完成";
                }

                string text;
                if (msg == null || msg.Type == JTokenType.Null)
                {
                    text = "";
                }
                else if (msg.Type == JTokenType.String)
                {
                    text = msg.Value<string>();
                }
                else
                {
                    text = msg.ToString(Formatting.None);
                }

                var usage = root["usage"];
                GeminiUsage u = null;
                if (usage != null)
                {
                    u = new GeminiUsage
                    {
                        PromptTokenCount = usage["prompt_tokens"]?.Value<int?>(),
                        CandidatesTokenCount = usage["completion_tokens"]?.Value<int?>(),
                        TotalTokenCount = usage["total_tokens"]?.Value<int?>()
                    };
                }

                return new GeminiResult
                {
                    HttpStatus = 200,
                    Text = completionError == null ? text : "",
                    Error = completionError ?? (string.IsNullOrWhiteSpace(text) ? "模型未回傳翻譯文字" : null),
                    Usage = u
                };
            }
            catch (Exception ex)
            {
                return new GeminiResult
                {
                    HttpStatus = 200,
                    Text = "無法解析回應",
                    Error = ex.Message
                };
            }
        }
    }
}
