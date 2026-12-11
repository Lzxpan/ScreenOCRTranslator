using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenOCRTranslator
{
    internal sealed class OfficialQuotaSnapshot
    {
        internal DateTimeOffset? UpdatedAt, RequestResetAt, TokenResetAt;
        internal DateTimeOffset? ProjectTokenResetAt;
        internal decimal? RequestLimit, RequestRemaining, RequestUsed, TokenLimit, TokenRemaining, BudgetRemainingUsd;
        internal decimal? ProjectTokenLimit, ProjectTokenRemaining;
        internal string RequestUnit, TokenUnit, BudgetReset, Error, Scope;
        internal bool UtcDailyReset;
        internal OfficialQuotaSnapshot Copy() => (OfficialQuotaSnapshot)MemberwiseClone();
    }

    // 2026-10-05 Steve Peng：官方回報與 usage_daily.json 的本機紀錄分開，不推算缺少的官方數值。
    // 只在記憶體保存最近 64 組 credential/model；金鑰以 SHA-256 隔離帳號，不入 UI/log/設定。
    internal static class OfficialQuota
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<string, OfficialQuotaSnapshot> Values = new Dictionary<string, OfficialQuotaSnapshot>();
        private static string Key(LlmProvider provider, string model, string key) => provider + "|" + (provider == LlmProvider.OpenRouter ? "" : model) + "|" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key ?? "")));
        internal static OfficialQuotaSnapshot Get(LlmCredential credential)
        {
            lock (Sync) return credential != null && Values.TryGetValue(Key(credential.Provider, credential.Model, credential.ApiKey), out var value) ? value.Copy() : null;
        }
        internal static void Store(LlmCredential credential, OfficialQuotaSnapshot value)
        {
            if (credential == null || value == null) return;
            lock (Sync)
            {
                string key = Key(credential.Provider, credential.Model, credential.ApiKey);
                // ponytail: bounded global lock; replace with per-account storage only if 64 active credentials are insufficient.
                if (!Values.ContainsKey(key) && Values.Count >= 64) Values.Remove(Values.Keys.First());
                if (value.Error != null && Values.TryGetValue(key, out var previous)) { var stale = previous.Copy(); stale.Error = value.Error; Values[key] = stale; }
                else Values[key] = value.Copy();
            }
        }
        private static decimal? Number(JToken value) => value != null && (value.Type is JTokenType.Integer or JTokenType.Float) &&
            decimal.TryParse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed) && parsed >= 0 ? parsed : null;

        internal static OfficialQuotaSnapshot ParseOpenRouter(string body, DateTimeOffset now)
        {
            var data = JObject.Parse(body)["data"] as JObject ?? throw new JsonException("missing quota data");
            var requests = data["free_model_daily_requests"] as JObject;
            string reset = (string)data["limit_reset"];
            var quota = new OfficialQuotaSnapshot { UpdatedAt = now, RequestLimit = Number(requests?["limit"]), RequestRemaining = Number(requests?["remaining"]),
                RequestUsed = Number(requests?["used"]), RequestUnit = "UTC 日請求（免費模型）", Scope = "免費日請求為帳號範圍；支出上限為此 API key",
                BudgetRemainingUsd = Number(data["limit_remaining"]), BudgetReset = reset is "daily" or "weekly" or "monthly" ? reset : null };
            if (quota.RequestLimit.HasValue || quota.RequestRemaining.HasValue || quota.RequestUsed.HasValue)
            {
                quota.RequestResetAt = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
                quota.UtcDailyReset = true;
            }
            return quota;
        }

        // 功能：使用既有 shared HttpClient，只查 /key，不送圖片或翻譯。輸入 key；輸出安全數值/錯誤。
        // HTTP/timeout/network/parse 失敗只回傳固定訊息；不輸出 raw JSON、金鑰或 exception message。
        internal static async Task<OfficialQuotaSnapshot> FetchOpenRouterAsync(HttpClient http, string key, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(key)) return new OfficialQuotaSnapshot { Error = "未設定 API key" };
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/key");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key.Trim());
            try
            {
                using var response = await http.SendAsync(request, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return new OfficialQuotaSnapshot { Error = "官方用量查詢失敗（HTTP " + (int)response.StatusCode + "）" };
                return ParseOpenRouter(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), DateTimeOffset.Now);
            }
            catch (OperationCanceledException) { return new OfficialQuotaSnapshot { Error = token.IsCancellationRequested ? "官方用量查詢已取消" : "官方用量查詢逾時" }; }
            catch (HttpRequestException) { return new OfficialQuotaSnapshot { Error = "官方用量連線失敗" }; }
            catch (Exception ex) when (ex is JsonException || ex is ArgumentException || ex is System.IO.IOException)
            { return new OfficialQuotaSnapshot { Error = "官方用量回覆無法讀取" }; }
        }

        private static decimal? HeaderNumber(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values) &&
            decimal.TryParse(values.FirstOrDefault(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) && number >= 0 ? number : null;
        private static DateTimeOffset? HeaderReset(HttpResponseMessage response, string name, DateTimeOffset now)
        {
            if (!response.Headers.TryGetValues(name, out var values)) return null;
            string value = values.FirstOrDefault();
            if (value == null || value.Length > 80 || !Regex.IsMatch(value, @"\A(?:\d+(?:\.\d+)?(?:ms|s|m|h|d))+\z")) return null;
            double seconds = 0;
            foreach (Match part in Regex.Matches(value, @"(\d+(?:\.\d+)?)(ms|s|m|h|d)"))
            {
                if (!double.TryParse(part.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return null;
                seconds += number * (part.Groups[2].Value switch { "ms" => .001, "m" => 60, "h" => 3600, "d" => 86400, _ => 1 });
            }
            return double.IsFinite(seconds) && seconds <= 31 * 86400 ? now.AddSeconds(seconds) : null;
        }

        internal static OfficialQuotaSnapshot ParseGroqHeaders(HttpResponseMessage response, DateTimeOffset now)
        {
            var quota = new OfficialQuotaSnapshot { UpdatedAt = now, RequestUnit = "RPD（日請求）", TokenUnit = "TPM（每分鐘 Tokens）", Scope = "組織範圍（此模型的官方回覆）",
                RequestLimit = HeaderNumber(response, "x-ratelimit-limit-requests"), RequestRemaining = HeaderNumber(response, "x-ratelimit-remaining-requests"),
                TokenLimit = HeaderNumber(response, "x-ratelimit-limit-tokens"), TokenRemaining = HeaderNumber(response, "x-ratelimit-remaining-tokens"),
                RequestResetAt = HeaderReset(response, "x-ratelimit-reset-requests", now), TokenResetAt = HeaderReset(response, "x-ratelimit-reset-tokens", now) };
            return quota.RequestRemaining == null && quota.TokenRemaining == null && quota.RequestLimit == null && quota.TokenLimit == null ? null : quota;
        }

        internal static OfficialQuotaSnapshot ParseOpenAiHeaders(HttpResponseMessage response, DateTimeOffset now)
        {
            var quota = ParseGroqHeaders(response, now) ?? new OfficialQuotaSnapshot { UpdatedAt = now };
            quota.RequestUnit = "RPM（每分鐘請求）";
            quota.TokenUnit = "TPM（每分鐘 Tokens）";
            quota.Scope = "OpenAI 回報的模型／組織限制，可能由多個模型共用";
            quota.ProjectTokenLimit = HeaderNumber(response, "x-ratelimit-limit-project-tokens");
            quota.ProjectTokenRemaining = HeaderNumber(response, "x-ratelimit-remaining-project-tokens");
            quota.ProjectTokenResetAt = HeaderReset(response, "x-ratelimit-reset-project-tokens", now);
            return quota.RequestRemaining.HasValue || quota.RequestLimit.HasValue || quota.TokenRemaining.HasValue ||
                quota.TokenLimit.HasValue || quota.ProjectTokenRemaining.HasValue || quota.ProjectTokenLimit.HasValue ? quota : null;
        }

        // 2026-11-04 Steve Peng：管理金鑰只供這次唯讀查詢。每次最多查三頁，避免無界請求。
        internal static async Task<OfficialQuotaSnapshot> FetchOpenAiProjectLimitsAsync(HttpClient http, string project,
            string adminKey, string model, CancellationToken token)
        {
            OfficialQuotaSnapshot Error(string message) => new OfficialQuotaSnapshot { Error = message };
            if (!Regex.IsMatch(project ?? "", @"\Aproj_[A-Za-z0-9_-]{1,120}\z") ||
                string.IsNullOrWhiteSpace(adminKey) || adminKey.Length > 8192 || adminKey.Any(char.IsControl))
                return Error("請輸入有效的 Project ID 與 Admin API Key。");

            string url = OpenAiCompatibleClient.OpenAiApiBaseUrl + "/organization/projects/" + project + "/rate_limits?limit=100";
            string after = "";
            try
            {
                for (int page = 0; page < 3; page++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url + after);
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", adminKey);
                    using var response = await http.SendAsync(request, token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        return Error("OpenAI 專案查詢失敗（HTTP " + (int)response.StatusCode + "）。");
                    var list = JObject.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                    if (list["data"] is not JArray rows) return Error("OpenAI 專案額度格式無法辨識。");
                    var selected = rows.OfType<JObject>().FirstOrDefault(row => (string)row["model"] == model);
                    if (selected != null)
                    {
                        var rpm = Number(selected["max_requests_per_1_minute"]);
                        var tpm = Number(selected["max_tokens_per_1_minute"]);
                        if (rpm == null && tpm == null) return Error("此模型未回報可讀取的專案上限。");
                        return new OfficialQuotaSnapshot { UpdatedAt = DateTimeOffset.Now,
                            RequestLimit = rpm, TokenLimit = tpm, RequestUnit = "專案每分鐘請求", TokenUnit = "專案每分鐘 Tokens",
                            Scope = "專案設定的上限，剩餘量請看最近一筆翻譯回報" };
                    }
                    if ((bool?)list["has_more"] != true) return Error("此專案的官方回覆未列出所選模型。");
                    string last = (string)list["last_id"];
                    if (string.IsNullOrEmpty(last) || last.Length > 256) break;
                    string next = "&after=" + Uri.EscapeDataString(last);
                    if (next == after) break;
                    after = next;
                }
                return Error("已達本次查詢頁數上限，請到 OpenAI Limits 查看。");
            }
            catch (OperationCanceledException) { return Error("OpenAI 專案查詢已取消或逾時。"); }
            catch (Exception ex) when (ex is JsonException || ex is HttpRequestException || ex is ArgumentException ||
                ex is InvalidCastException || ex is System.IO.IOException)
            { return Error("OpenAI 專案額度無法讀取。"); }
        }

        internal static string Details(OfficialQuotaSnapshot value, DateTimeOffset now)
        {
            if (value == null) return "";
            var lines = new List<string>();
            string N(decimal number) => number.ToString("0.####", CultureInfo.InvariantCulture);
            var requests = new List<string>();
            if (value.RequestRemaining.HasValue) requests.Add("剩餘 " + N(value.RequestRemaining.Value));
            if (value.RequestLimit.HasValue) requests.Add("上限 " + N(value.RequestLimit.Value));
            if (value.RequestUsed.HasValue) requests.Add("已用 " + N(value.RequestUsed.Value));
            if (requests.Count > 0) lines.Add("官方 " + value.RequestUnit + "：" + string.Join(" / ", requests));
            var tokens = new List<string>();
            if (value.TokenRemaining.HasValue) tokens.Add("剩餘 " + N(value.TokenRemaining.Value));
            if (value.TokenLimit.HasValue) tokens.Add("上限 " + N(value.TokenLimit.Value));
            if (tokens.Count > 0) lines.Add("官方 " + value.TokenUnit + "：" + string.Join(" / ", tokens));
            if (value.ProjectTokenRemaining.HasValue || value.ProjectTokenLimit.HasValue)
            {
                var projectTokens = new List<string>();
                if (value.ProjectTokenRemaining.HasValue) projectTokens.Add("剩餘 " + N(value.ProjectTokenRemaining.Value));
                if (value.ProjectTokenLimit.HasValue) projectTokens.Add("上限 " + N(value.ProjectTokenLimit.Value));
                lines.Add("官方專案 TPM：" + string.Join(" / ", projectTokens));
            }
            if (value.BudgetRemainingUsd != null) lines.Add("此 API key 支出上限剩額：USD " + N(value.BudgetRemainingUsd.Value) + "（不是帳號餘額或免費日請求額度）" +
                (value.BudgetReset == null ? "" : "；重設週期 " + value.BudgetReset));
            // 2026-10-05 Steve Peng：只在有官方數值時註明限制範圍，不把帳號/組織上限顯示成單一模型的獨立配額。
            if (lines.Count > 0 && !string.IsNullOrEmpty(value.Scope)) lines.Add("限制範圍：" + value.Scope);
            if (value.RequestResetAt != null) lines.Add(value.UtcDailyReset ?
                "日界線 UTC 00:00（依官方日計數定義）：" + value.RequestResetAt.Value.UtcDateTime.ToString("yyyy-MM-dd") :
                "請求額度重設：" + value.RequestResetAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") + "（依回應時間及官方剩餘等待時間換算）");
            if (value.TokenResetAt != null) lines.Add("Token 額度重設：" + value.TokenResetAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") + "（依回應時間及官方剩餘等待時間換算）");
            if (value.ProjectTokenResetAt != null) lines.Add("專案 Token 額度重設：" + value.ProjectTokenResetAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz"));
            if (value.UpdatedAt != null && lines.Count > 0) lines.Add("官方資料更新：" + value.UpdatedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz") +
                (value.Error != null || now - value.UpdatedAt.Value > TimeSpan.FromMinutes(5) || value.TokenResetAt <= now ||
                value.RequestResetAt <= now || value.ProjectTokenResetAt <= now ? "（舊資料；請重新整理或等待下一次供應商回覆）" : "（最近回報；其他程式用量可能已改變）"));
            if (value.Error != null) lines.Add(value.Error + "；翻譯與本機紀錄不受影響。");
            return string.Join("\r\n", lines);
        }

        // 官網連結使用既有開瀏覽器事件；需要登入的網頁由供應商處理，不讀網頁或帳號資料。
        internal static string WebUrl(string provider) => provider?.ToLowerInvariant() switch
        {
            "gemini" => "https://aistudio.google.com/usage",
            "mistral" => "https://console.mistral.ai/",
            "groq" => "https://console.groq.com/",
            "openrouter" => "https://openrouter.ai/settings/credits",
            "ollama" => "https://ollama.com/settings",
            "openai" => "https://platform.openai.com/usage",
            _ => null
        };
    }
}
