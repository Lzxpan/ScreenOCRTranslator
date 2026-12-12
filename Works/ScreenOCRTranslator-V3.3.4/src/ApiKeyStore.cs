using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator
{
    internal sealed class ApiKeyStore
    {
        internal static readonly string[] KeyNames =
        {
            "ApiKey", "ApiKey_MistralPixtral", "ApiKey_Llama4", "ApiKey_OpenRouter", "ApiKey_OllamaCloud"
        };
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal const string OpenAiKeyName = "ApiKey_OpenAI";
        private readonly string legacyDirectory;
        private readonly string[] keyNames;
        private bool loadFailed;
        public string FilePath { get; }

        public ApiKeyStore(string path = null, string legacyDirectory = null)
            : this(path, legacyDirectory, KeyNames) { }

        private ApiKeyStore(string path, string legacyDirectory, string[] keyNames)
        {
            this.keyNames = keyNames;
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenOCRTranslator");
            FilePath = Path.GetFullPath(path ?? Path.Combine(root, "api-keys.dat"));
            this.legacyDirectory = Path.GetFullPath(legacyDirectory ?? root);
        }

        // 2026-11-04 Steve Peng：OpenAI 另存同格式的加密檔，舊版仍可讀取原五家金鑰。
        internal ApiKeyStore OpenAiStore() =>
            new ApiKeyStore(Path.Combine(Path.GetDirectoryName(FilePath), "openai-api-key.dat"), legacyDirectory, new[] { OpenAiKeyName });

        // 2026-10-15 Steve Peng：原先金鑰隨 EXE 路徑與版號保存；改用固定檔且只在缺檔時唯讀遷移。
        // 輸入目前 Settings 的五種金鑰，輸出完整金鑰集合；有效空值不補回舊值，未知格式保留原檔。
        public Dictionary<string, string> Load(IReadOnlyDictionary<string, string> currentSettings, bool migrateMissing = true)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    if (new FileInfo(FilePath).Length > 256 * 1024) throw new InvalidDataException();
                    byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
                    try
                    {
                        var document = JObject.Parse(Utf8.GetString(bytes));
                        if (document["Version"]?.Type != JTokenType.Integer || document["Version"].Value<long>() != 1 ||
                            document["Keys"] is not JObject keys || keys.Count != keyNames.Length)
                            throw new InvalidDataException();
                        var result = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (string name in keyNames)
                        {
                            if (keys[name]?.Type != JTokenType.String || !ValidKey(keys[name].Value<string>()))
                                throw new InvalidDataException();
                            result.Add(name, keys[name].Value<string>());
                        }
                        loadFailed = false;
                        return result;
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }

                var migrated = keyNames.ToDictionary(name => name, _ => "", StringComparer.Ordinal);
                if (!migrateMissing) return migrated;
                foreach (string name in keyNames)
                    if (currentSettings != null && currentSettings.TryGetValue(name, out string value) && ValidKey(value?.Trim()))
                        migrated[name] = value.Trim();
                foreach (string file in keyNames.Length == 1 ? Array.Empty<string>() : LegacyFiles())
                {
                    Dictionary<string, string> previous = ReadLegacy(file);
                    foreach (string name in KeyNames)
                        if (migrated[name].Length == 0 && previous.TryGetValue(name, out string value)) migrated[name] = value;
                }
                Save(migrated);
                return migrated;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
                ex is CryptographicException || ex is JsonException || ex is ArgumentException || ex is OverflowException)
            {
                loadFailed = true;
                // JSON 與加解密例外可能含有敏感內容，不保留原始訊息或 InnerException。
                throw new InvalidDataException("固定金鑰檔無法讀取或格式不相容，已停止覆寫原檔。");
            }
        }

        // 2026-10-15 Steve Peng：五種金鑰先以目前 Windows 使用者加密，再於同目錄原子替換。
        // 輸入必須包含完整五個欄位；載入失敗後須明確輸入非空金鑰才能修復，成功後仍可正常清空。
        public void Save(IReadOnlyDictionary<string, string> keys)
        {
            if (keys == null || keys.Count != keyNames.Length || keyNames.Any(name =>
                !keys.TryGetValue(name, out string value) || !ValidKey(value)))
                throw new ArgumentException("API key 欄位不完整、包含無效字元或長度超出限制，請檢查後重新儲存。");
            if (loadFailed && keys.Values.All(value => value.Length == 0))
                throw new ArgumentException("固定金鑰檔未載入，已停止覆寫。請重新輸入需要使用的 API key 後儲存。");

            byte[] plain = Utf8.GetBytes(JsonConvert.SerializeObject(new { Version = 1, Keys = keys }));
            string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(encrypted, 0, encrypted.Length);
                    stream.Flush(true);
                }
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
                loadFailed = false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private IEnumerable<string> LegacyFiles()
        {
            if (!Directory.Exists(legacyDirectory)) return Array.Empty<string>();
            // 僅正式程式的兩層版本路徑，不遞迴搜尋，也不讀取 ScreenOCRTranslator.Checks 的設定。
            return new[] { "ScreenOCRTranslator_Url_*", "ScreenOCRTranslator.exe_Url_*" }
                .SelectMany(pattern => Directory.GetDirectories(legacyDirectory, pattern))
                .SelectMany(directory => Directory.GetDirectories(directory))
                .Where(directory => Version.TryParse(Path.GetFileName(directory), out _))
                .Select(directory => Path.Combine(directory, "user.config"))
                .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
        }

        private static Dictionary<string, string> ReadLegacy(string path)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
                var section = XDocument.Load(reader).Element("configuration")?.Element("userSettings")
                    ?.Element("ScreenOCRTranslator.Properties.Settings");
                if (section == null) return result;
                foreach (string name in KeyNames)
                {
                    var entries = section.Elements("setting").Where(setting => (string)setting.Attribute("name") == name).ToArray();
                    if (entries.Length != 1 || (string)entries[0].Attribute("serializeAs") != "String") continue;
                    string value = entries[0].Element("value")?.Value.Trim();
                    if (!string.IsNullOrEmpty(value) && ValidKey(value)) result.Add(name, value);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is XmlException) { }
            return result;
        }

        private static bool ValidKey(string value) =>
            value != null && value.Length <= 8192 && value == value.Trim() && !value.Any(char.IsControl);
    }
}
