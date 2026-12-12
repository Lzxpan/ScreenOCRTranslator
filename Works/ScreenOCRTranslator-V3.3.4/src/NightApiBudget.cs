using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator
{
    // 2026-11-23 Steve Peng：隔離試驗的上限以同一份帳本核發。先鎖定、保留並落盤，才允許實際 HTTP。
    internal static class NightApiBudget
    {
        internal const string LedgerEnvironment = "SCREENOCR_HTTP_BUDGET_LEDGER";
        internal static bool Active => Environment.GetEnvironmentVariable(LedgerEnvironment) != null;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly object Gate = new();

        internal static string Reserve(string baseUrl, string model, string body, string operation)
        {
            var ledger = Environment.GetEnvironmentVariable(LedgerEnvironment);
            if (ledger == null) return null;
            if (!string.Equals(baseUrl, OpenAiCompatibleClient.OpenAiApiBaseUrl, StringComparison.OrdinalIgnoreCase) ||
                model != "gpt-6.2-sol")
                return "provider_or_model_not_allowed";
            if (string.IsNullOrWhiteSpace(ledger) || !Path.IsPathFullyQualified(ledger))
                return "invalid_ledger_path";

            try
            {
                var payload = JObject.Parse(body);
                if (payload.Value<string>("model") != model ||
                    payload.Value<int?>("max_completion_tokens") is not int outputLimit ||
                    outputLimit is < 1 or > DialogueTrialTranslation.OutputLimit ||
                    payload.SelectToken("$.messages[0].role") == null)
                    return "unpriced_request";
                // 輸入採 UTF-8 請求位元組加一張圖的餘裕估計。輸出按請求上限。未知結果保留原預算。
                long cost = (Encoding.UTF8.GetByteCount(body) + 8192L) * 2 + outputLimit * 10L;
                lock (Gate)
                {
                    using var file = new FileStream(ledger, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    if (file.Length is <= 0 or > 128 * 1024) return "invalid_ledger";
                    using var reader = new StreamReader(file, Utf8, false, 4096, leaveOpen: true);
                    var headerLine = reader.ReadLine();
                    if (headerLine == null) return "invalid_ledger";
                    var header = JObject.Parse(headerLine);
                    int limit = header.Value<int>("limit");
                    long ceiling = header.Value<long>("ceiling_micro_usd");
                    if (limit is < 1 or > 200 || ceiling is < 1 or > 2_000_000 ||
                        !DateTimeOffset.TryParse(header.Value<string>("allow_until"), out var end))
                        return "invalid_ledger";
                    int attempts = 0;
                    long reserved = 0;
                    while (reader.ReadLine() is string line)
                    {
                        var item = JObject.Parse(line);
                        long rowCost = item.Value<long>("reserved_micro_usd");
                        if (item.Value<int>("attempt") != ++attempts || rowCost is < 1 or > 2_000_000)
                            return "invalid_ledger";
                        reserved += rowCost;
                    }
                    var now = DateTimeOffset.UtcNow;
                    if (now >= end) return "deadline";
                    if (attempts >= limit) return "attempt_limit";
                    if (cost > ceiling - reserved) return "estimated_cost_limit";

                    var row = Utf8.GetBytes(JsonConvert.SerializeObject(new
                    {
                        attempt = attempts + 1, utc = now.ToString("O"), model, reserved_micro_usd = cost,
                        operation, pid = Environment.ProcessId
                    }) + "\n");
                    file.Seek(0, SeekOrigin.End);
                    file.Write(row);
                    file.Flush(flushToDisk: true);
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is JsonException || ex is FormatException || ex is ArgumentException || ex is OverflowException)
            {
                return "ledger_unavailable";
            }
        }
    }
}

