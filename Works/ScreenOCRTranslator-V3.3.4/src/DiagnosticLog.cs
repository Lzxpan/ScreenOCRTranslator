using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenOCRTranslator
{
    // 2026-10-05 Steve Peng：原本處理訊息只在視窗中，關閉後無法分析。
    // 改為在實際 EXE 同層保存有限數量的 UTF-8 JSON 行；失敗只停止記錄，不改翻譯流程。
    // 2026-11-04 Steve Peng：啟用紀錄時另存 HTTP 實際送圖。提示詞只記雜湊，憑證與譯文不寫入。
    internal sealed class DiagnosticLog
    {
        internal static DiagnosticLog Current { get; set; } = new DiagnosticLog(
            Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "log"));
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Regex OwnedFile = new Regex(@"^ScreenOCRTranslator-\d{8}-\d{6}-\d+-[a-f0-9]{8}-\d{3,}\.log$", RegexOptions.CultureInvariant);
        private readonly object sync = new object();
        private readonly HashSet<string> secrets = new HashSet<string>(StringComparer.Ordinal);
        private readonly string directory, session = Guid.NewGuid().ToString("N");
        private readonly string prefix;
        private readonly int maxFiles;
        private readonly long maxBytes;
        private string path;
        private int part;
        private bool enabled = true;
        internal bool CaptureUploads { get; set; }
        private DateTimeOffset retryAt;
        internal string LastWriteErrorType { get; private set; }
        internal string DirectoryPath => directory;
        // 2026-10-15 Steve Peng：原本無法停止寫入；開關與寫檔共用鎖，關閉完成後不再建立、追加或輪替檔案。
        internal bool Enabled { get { lock (sync) return enabled; } set { lock (sync) enabled = value; } }

        // 功能：建立獨立記錄器；輸入為輸出目錄、單檔位元組上限及保留份數。
        // 使用 Record 寫入一個事件，回傳成功與否；同一實例序列化寫入，無背景佇列。
        // 只輪替符合專用檔名的 log；目錄不可寫時不改用其他位置，也不拋出寫入例外。
        internal DiagnosticLog(string directory, long maxBytes = 5 * 1024 * 1024, int maxFiles = 10)
        {
            this.directory = Path.GetFullPath(directory);
            if (maxBytes < 1024 || maxFiles < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            this.maxBytes = maxBytes;
            this.maxFiles = maxFiles;
            prefix = $"ScreenOCRTranslator-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}-{session.Substring(0, 8)}-";
        }

        internal static Action<string, object, string> ObserveBuffer;

        internal static void Write(string eventName, object data = null, string operation = null)
        {
            try
            {
                if (ObserveBuffer is { } append) append(eventName, data, operation);
                else Current?.Record(eventName, data, operation);
            }
            catch { }
        }

        // 使用供應商實際送出的 PNG 位元組。與開關共用鎖，關閉完成後不會繼續存圖。
        internal static void SaveUpload(byte[] png, string provider, string model, string prompt, object settings, string operation)
        {
            var logger = Current;
            if (logger == null) return;
            lock (logger.sync)
            {
                if (!logger.enabled || !logger.CaptureUploads) return;
                try
                {
                    string folder = ImageTranslationService.EncodedImageDirectory ?? Path.Combine(logger.directory, "actual-uploads");
                    Directory.CreateDirectory(folder);
                    // 2026-12-05 Steve Peng：一般事件不再存圖；顯式影像診斷滿額後停止保存，不刪歷史證據。
                    var images = new DirectoryInfo(folder).EnumerateFiles("*.png").ToArray();
                    if (images.Length >= 20 || images.Sum(file => file.Length) + png.LongLength > 20 * 1024 * 1024)
                    { logger.Record("image.actual_upload_not_saved", new { reason = "diagnostic_image_cap" }, operation); return; }
                    string name = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}-{Guid.NewGuid():N}.png";
                    using (var file = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write))
                        file.Write(png);
                    logger.Record("image.actual_upload_saved", new { file = name, provider, model, bytes = png.Length,
                        sha256 = Convert.ToHexString(SHA256.HashData(png)),
                        prompt_sha256 = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(prompt))), settings }, operation);
                }
                catch (Exception ex) { logger.Record("image.actual_upload_save_failed", new { provider, model, exception_type = ex.GetType().Name }, operation); }
            }
        }

        internal static void RegisterSecrets(IEnumerable<string> values)
        {
            try
            {
                var logger = Current;
                if (logger == null || values == null) return;
                lock (logger.sync)
                    foreach (var value in values.Where(v => !string.IsNullOrEmpty(v))) logger.secrets.Add(value);
            }
            catch { }
        }

        internal bool Record(string eventName, object data = null, string operation = null)
        {
            long requested = FinalHourProbe.Enabled ? Stopwatch.GetTimestamp() : 0;
            lock (sync)
            {
                long acquired = requested == 0 ? 0 : Stopwatch.GetTimestamp();
                long fileStarted = 0;
                if (!enabled) return false;
                if (DateTimeOffset.UtcNow < retryAt) return false;
                try
                {
                    var record = new JObject
                    {
                        ["schema"] = 1, ["time"] = DateTimeOffset.Now.ToString("O"), ["session"] = session,
                        ["app_version"] = typeof(DiagnosticLog).Assembly.GetName().Version.ToString(),
                        ["build"] = typeof(DiagnosticLog).Module.ModuleVersionId.ToString("N"),
                        ["pid"] = Environment.ProcessId, ["thread"] = Environment.CurrentManagedThreadId,
                        ["event"] = eventName, ["operation"] = operation,
                        ["data"] = data == null ? null : JToken.FromObject(data)
                    };
                    Sanitize(record);
                    byte[] bytes = Utf8.GetBytes(record.ToString(Formatting.None) + Environment.NewLine);
                    if (bytes.LongLength > maxBytes)
                    {
                        record["data"] = new JObject { ["omitted"] = "event_too_large" };
                        bytes = Utf8.GetBytes(record.ToString(Formatting.None) + Environment.NewLine);
                    }
                    if (requested != 0) fileStarted = Stopwatch.GetTimestamp();
                    System.IO.Directory.CreateDirectory(directory);
                    if (path == null || !File.Exists(path) || new FileInfo(path).Length + bytes.LongLength > maxBytes)
                    {
                        path = Path.Combine(directory, prefix + (++part).ToString("D3") + ".log");
                        using (var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
                        Prune();
                    }
                    using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                        file.Write(bytes, 0, bytes.Length);
                    LastWriteErrorType = null;
                    return true;
                }
                catch (Exception ex)
                {
                    LastWriteErrorType = ex.GetType().Name;
                    retryAt = DateTimeOffset.UtcNow.AddSeconds(30);
                    Debug.WriteLine("Diagnostic log unavailable: " + LastWriteErrorType);
                    return false;
                }
                finally
                {
                    if (requested != 0) FinalHourProbe.LogRecord(requested, acquired, fileStarted);
                }
            }
        }

        private void Sanitize(JToken token)
        {
            if (token is JObject obj)
                foreach (var property in obj.Properties().ToArray())
                {
                    string name = property.Name.Replace("_", "").ToLowerInvariant();
                    if (name.Contains("apikey") || name.Contains("password") || name.Contains("authorization") ||
                        name == "prompt" || name == "text" || name == "translation" || name == "image" ||
                        name == "requestbody" || name == "responsebody" || name == "token" || name == "secret")
                        property.Value = "[omitted]";
                    else Sanitize(property.Value);
                }
            else if (token is JArray array) foreach (var child in array) Sanitize(child);
            else if (token is JValue value && value.Type == JTokenType.String)
            {
                string text = (string)value.Value;
                if (text == null) return;
                foreach (string secret in secrets.OrderByDescending(s => s.Length))
                    text = text.Replace(secret, "[redacted]", StringComparison.Ordinal)
                        .Replace(Uri.EscapeDataString(secret), "[redacted]", StringComparison.Ordinal);
                value.Value = text.Length > 512 ? text.Substring(0, 512) : text;
            }
        }

        private void Prune()
        {
            var files = new DirectoryInfo(directory).EnumerateFiles("ScreenOCRTranslator-*.log", SearchOption.TopDirectoryOnly)
                .Where(f => OwnedFile.IsMatch(f.Name)).OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name).ToArray();
            foreach (var file in files.Where(f => f.FullName != path).Where((file, index) => index >= maxFiles - 1 || file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-14)))
                try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
