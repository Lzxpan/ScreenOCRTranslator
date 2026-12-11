using System;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator
{
    // 2026-12-05 Steve Peng：測試版原依EXE路徑保存設定，換版即遺失。
    // 共用既有DPAPI檔及非金鑰設定；遊戲資料仍隔離，不寫回舊版。
    internal static class TestServiceSettings
    {
        internal static string Root { get; private set; }
        internal static string ImportSource { get; private set; }
        private static string FilePath => Path.Combine(Root, "service-settings.json");
        private static bool Allowed(string name) => !name.StartsWith("ApiKey", StringComparison.Ordinal) && name != "UpgradeRequired";

        // 功能：預設測試版首次啟動唯讀匯入最新Stage1設定；診斷資料根不讀使用者憑證。
        internal static void Initialize(string root)
        {
            Root = Path.GetFullPath(root);
            Directory.CreateDirectory(Root);
            string parent = Path.GetDirectoryName(Root);
            string previous = Path.Combine(parent, "Stage1-Test-20261205");
            foreach (string name in new[] { "api-keys.dat", "openai-api-key.dat" })
            {
                string destination = Path.Combine(Root, name), source = Path.Combine(previous, name);
                // 只搬運原加密位元組；不解密再寫明文、不改舊檔。
                if (!File.Exists(destination) && File.Exists(source)) File.Copy(source, destination, false);
            }
            if (File.Exists(FilePath)) Apply(JObject.Parse(File.ReadAllText(FilePath, Encoding.UTF8)));
            else
            {
                var sources = Directory.GetDirectories(parent, "ScreenOCRTranslator_Url_*")
                    .Select(dir => Path.Combine(dir, "3.1.0.0", "user.config")).Where(File.Exists)
                    .OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
                if (sources.Length > 0)
                {
                    ImportSource = sources[0];
                    using var reader = XmlReader.Create(ImportSource, new XmlReaderSettings
                    { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 });
                    var section = XDocument.Load(reader).Element("configuration")?.Element("userSettings")
                        ?.Element("ScreenOCRTranslator.Properties.Settings");
                    var values = new JObject();
                    foreach (var setting in section?.Elements("setting") ?? Enumerable.Empty<XElement>())
                    {
                        string name = (string)setting.Attribute("name");
                        var property = Properties.Settings.Default.Properties[name ?? ""];
                        if (name == null || !Allowed(name) || property == null) continue;
                        var value = new SettingsPropertyValue(property) { SerializedValue = setting.Element("value")?.Value };
                        values[name] = JToken.FromObject(value.PropertyValue);
                    }
                    Apply(values);
                }
                // 本輪恢復一般Log；影像另以明確開關啟用。
                Properties.Settings.Default.EnableDiagnosticLog = true;
                Save();
            }
            Properties.Settings.Default.SettingsSaving += (_, _) => Save();
        }

        private static void Apply(JObject values)
        {
            foreach (var entry in values.Properties())
            {
                var property = Properties.Settings.Default.Properties[entry.Name];
                if (property != null && Allowed(entry.Name))
                    Properties.Settings.Default[entry.Name] = entry.Value.ToObject(property.PropertyType);
            }
        }

        internal static void Save()
        {
            if (Root == null) return;
            var values = new JObject();
            foreach (SettingsProperty property in Properties.Settings.Default.Properties)
                if (Allowed(property.Name)) values[property.Name] = JToken.FromObject(Properties.Settings.Default[property.Name]);
            WriteAtomic(FilePath, values.ToString(Newtonsoft.Json.Formatting.Indented));
        }

        internal static void ImportGameProfiles(string destination)
        {
            if (Root == null || File.Exists(Path.Combine(destination, "profiles.json"))) return;
            string source = Path.Combine(Path.GetDirectoryName(Root), "Stage1-Test-20261205");
            if (!File.Exists(Path.Combine(source, "profiles.json"))) return;
            Directory.CreateDirectory(destination);
            File.Copy(Path.Combine(source, "profiles.json"), Path.Combine(destination, "profiles.json"), false);
            string previews = Path.Combine(source, "region-previews");
            if (!Directory.Exists(previews)) return;
            foreach (string file in Directory.GetFiles(previews, "*.png", SearchOption.AllDirectories))
            {
                string target = Path.Combine(destination, "region-previews", Path.GetRelativePath(previews, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)); File.Copy(file, target, false);
            }
        }

        internal static void WriteAtomic(string path, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, contents, new UTF8Encoding(false));
                File.Move(temporary, path, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
