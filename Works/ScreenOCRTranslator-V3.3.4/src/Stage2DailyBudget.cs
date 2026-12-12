using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator
{
    // 2026-12-05 Steve Peng：同一臺灣日期、各候選共用帳本；HTTP前先保存，失敗與重試不退還次數。
    internal static class Stage2DailyBudget
    {
        private static readonly HttpRequestOptionsKey<string> Model = new("ScreenOCRTranslator.Model");
        private static readonly HttpRequestOptionsKey<string> Operation = new("ScreenOCRTranslator.Operation");
        internal static void Tag(HttpRequestMessage request, string model, string operation)
        { request.Options.Set(Model,model ?? ""); request.Options.Set(Operation,operation ?? ""); }

        // HTTP邊界共用：文字測試、模型清單、配額查詢及備援也計數；關閉隱藏重新導向。
        internal sealed class HttpHandler : DelegatingHandler
        {
            internal HttpHandler() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                request.Options.TryGetValue(Model,out string model); request.Options.TryGetValue(Operation,out string operation);
                Reserve(request.RequestUri?.Host ?? "unknown",model ?? "metadata",operation);
                return base.SendAsync(request,token);
            }
        }
        // 2026-12-12 Steve Peng：原下載版沿用研發300次上限；依使用者修訂，所有版本只計量，不設程式每日上限。
        private static bool SharedLedger => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SCREENOCR_DAILY_LEDGER"));
        internal static string Ledger => SharedLedger ? Environment.GetEnvironmentVariable("SCREENOCR_DAILY_LEDGER") :
            (TestServiceSettings.Root == null ? null : Path.Combine(TestServiceSettings.Root, "http-budget.json"));
        internal sealed record Snapshot(string Day, int? Used, string Reason);

        // 2026-12-10 Steve Peng：用量頁原讀模型Token統計，不能代表共用HTTP日帳。
        // 此入口只讀同一帳本與臺灣日期；不建立日期、不重設、不記錄憑證，讀取失敗明示未知。
        internal static Snapshot ReadSnapshot(DateTimeOffset? at = null)
        {
            string day = (at ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd");
            string path = Ledger;
            if (string.IsNullOrWhiteSpace(path)) return new(day, null, "ledger_not_configured");
            using var mutex = new Mutex(false, @"Local\ScreenOCRTranslator.ResearchDailyHttp");
            bool held = false;
            try
            {
                try { held = mutex.WaitOne(100); } catch (AbandonedMutexException) { held = true; }
                if (!held) return new(day, null, "ledger_busy");
                if (!File.Exists(path)) return new(day, 0, "new_usage_ledger");
                var ledger = JObject.Parse(File.ReadAllText(path));
                if (ledger[day] == null) return new(day, 0, "new_day");
                if (ledger[day] is not JObject row || row["attempts"] is not JArray attempts ||
                    row["external_confirmed"]?.Type != JTokenType.Integer || row.Value<int>("external_confirmed") < 0)
                    return new(day, null, "ledger_invalid");
                return new(day, checked(row.Value<int>("external_confirmed") + attempts.Count), "ok");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or OverflowException or FormatException)
            { return new(day, null, "ledger_unreadable"); }
            finally { if (held) mutex.ReleaseMutex(); }
        }

        internal static void Reserve(string provider, string model, string operation)
        {
            string path = Ledger;
            if (path == null) return; // 隔離受控／歷史回放不啟用真HTTP帳本。
            if (SharedLedger && Environment.GetEnvironmentVariable("SCREENOCR_OFFSCREEN_UNTIL") is string until &&
                (!DateTimeOffset.TryParse(until, out var end) || DateTimeOffset.UtcNow >= end))
                throw new InvalidOperationException("本輪API操作授權已到期，未送出請求。");
            using var mutex = new Mutex(false, @"Local\ScreenOCRTranslator.ResearchDailyHttp");
            bool held = false;
            try
            {
                try { held = mutex.WaitOne(3000); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("每日帳本使用中，未送出請求。");
                var ledger = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
                string day = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd");
                var row = ledger[day] as JObject;
                if (row == null) { row = new JObject { ["external_confirmed"] = 0, ["attempts"] = new JArray() }; ledger[day] = row; }
                if (row["attempts"] is not JArray attempts || row.Value<int?>("external_confirmed") is not int external || external < 0)
                    throw new IOException("每日帳本格式不符，未送出請求。");
                int total = checked(external + attempts.Count);
                attempts.Add(new JObject { ["attempt"] = total + 1, ["at"] = DateTimeOffset.Now.ToString("O"),
                    ["pid"] = Environment.ProcessId, ["run"] = "Stage2", ["provider"] = provider, ["model"] = model, ["operation"] = operation });
                TestServiceSettings.WriteAtomic(path, ledger.ToString(Formatting.Indented));
                DiagnosticLog.Write("http.budget_reserved", new { day, attempt = total + 1, provider, model }, operation);
            }
            finally { if (held) mutex.ReleaseMutex(); }
        }
    }
}
