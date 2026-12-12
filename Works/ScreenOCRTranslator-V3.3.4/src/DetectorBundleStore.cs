using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator
{
    internal sealed class DetectorBundleStore(string root)
    {
        internal const string V3Family = "PP-OCRv3_mobile_det";
        internal const string V5Family = "PP-OCRv5_mobile_det";
        private const string V5ConfigHash = "4789c4c7b57c7b420cfb0dc4b2345353adc783dfe69f76d2a5762763d6a9ec3a";
        private const string V5BaseWeights = "7e2e3b0bd5bbdcb0b842cb92aaacc2852f80299a4858b8767a45bd0c6e955648";
        private const string V3ConfigHash = "fe506578bbc376921c0790093776e6e3222ab9e270c070919bd8b76944ea13dd";
        private const string V3BaseWeights = "cc258f00829af1e5aa565fe1369a28d3ce44b5ffd0ff4141de1ab0ffc5bfd716";
        private const string V3ReferenceOnnx = "2e40e3eff5362130afb658bcb40d046e3c0ef6772c5f7d5575f919fd61803915";
        private static readonly string[] Files = ["base/inference.json", "base/inference.pdiparams", "base/model.onnx",
            "candidate/inference.json", "candidate/inference.pdiparams", "candidate/model.onnx"];
        private static readonly JObject Preprocessing = JObject.Parse("""
            {"channels":"BGR","layout":"NCHW float32","scale":0.00392156862745098,"mean":[0.485,0.456,0.406],
             "std":[0.229,0.224,0.225],"max_side":960,"multiple":32,"resize":"linear","padding":"none"}
            """);
        private static readonly JObject Postprocessing = JObject.Parse("""
            {"name":"DBPostProcess","thresh":0.3,"box_thresh":0.6,"max_candidates":1000,"unclip_ratio":1.5,
             "score_mode":"fast","use_dilation":false,"box_type":"quad"}
            """);

        internal static string RootForProfile(string profileFile) => Path.Combine(Path.GetDirectoryName(profileFile)!, "DetectorModels");
        internal static bool IsGameId(string game) => game != null && Regex.IsMatch(game, @"\A[a-z0-9][a-z0-9_-]{0,79}\z");
        internal static string RootForGame(string root, string game)
        {
            if (game == null) return root;
            if (!IsGameId(game)) throw new InvalidDataException("遊戲 ID 須為作者指定的小寫識別碼。");
            return Path.Combine(root, "games", "g-" + game);
        }
        internal static string ModelPath(string modelRoot, string sha256) =>
            Path.Combine(modelRoot ?? throw new InvalidDataException("未指定匯入模型目錄。"), sha256, "candidate", "model.onnx");

        // 2026-11-17 Steve Peng：套件先在同磁碟暫存，逐檔核對並試跑，再發布完整資料夾。
        // 已有同權重版本時核對檔案後沿用，失敗不覆寫已使用的權重或遊戲設定。
        internal DetectorOptions Import(string bundle, string verifiedHash) =>
            Import(bundle, verifiedHash, null, out _);

        internal DetectorOptions Import(string bundle, string verifiedHash, string expectedGame, out string game)
        {
            var manifest = ReadManifest(bundle);
            game = ScopeGame(manifest);
            if (game != null && expectedGame != null && game != expectedGame)
                throw new InvalidDataException("模型套件屬於另一款遊戲。");
            string family = (string)manifest["model"];
            bool v3 = family == V3Family;
            var hashes = manifest["files"] as JObject;
            // 2026-11-18 Steve Peng：兩種套件採各自的官方設定及 ONNX 基準，V3 匯入使用原 OpenCV 路徑。
            if (family is not (V3Family or V5Family) || !SameHash((string)manifest["config_sha256"], v3 ? V3ConfigHash : V5ConfigHash) ||
                !SameHash((string)manifest["base_weight_sha256"], v3 ? V3BaseWeights : V5BaseWeights) ||
                (string)manifest["purpose"] is not ("GAME" or "SMOKE_ONLY") || (int?)manifest["step"] is not > 0 ||
                !JToken.DeepEquals(manifest["preprocessing"], Preprocessing) || !JToken.DeepEquals(manifest["postprocess"], Postprocessing) ||
                (string)manifest["output"] != (v3 ? "HW float32, single-image DB shrink probability"
                                                  : "NCHW float32, one channel DB shrink probability") ||
                hashes?.Count != Files.Length || !Files.All(file => IsHash((string)hashes[file])) ||
                !SameHash((string)hashes["base/model.onnx"], v3 ? V3ReferenceOnnx : CpuPpOcrV5Detector.HandoffModelHash) ||
                !SameHash((string)hashes["candidate/model.onnx"], verifiedHash))
                throw new InvalidDataException("套件不符合所標示的 V3／V5 部署契約或驗證雜湊。");

            string id = verifiedHash.ToUpperInvariant();
            var selected = ImportedOptions(family, id);
            string gameRoot = RootForGame(root, game);
            string target = Path.Combine(gameRoot, id);
            string stagingRoot = Path.Combine(gameRoot, ".import-" + Guid.NewGuid().ToString("N"));
            string staging = Path.Combine(stagingRoot, id);
            Directory.CreateDirectory(staging);
            try
            {
                foreach (string relative in Files)
                {
                    string input = Path.Combine(Path.GetDirectoryName(bundle)!, relative);
                    string output = Path.Combine(staging, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    File.Copy(input, output);
                    VerifyFile(output, (string)hashes[relative]);
                }
                File.WriteAllText(Path.Combine(staging, "bundle.json"), manifest.ToString());
                using (var detector = new TextRegionDetector(selected, stagingRoot)) { }
                try { Directory.Move(staging, target); }
                catch (IOException) when (Directory.Exists(target))
                {
                    var existing = ReadManifest(Path.Combine(target, "bundle.json"));
                    if (ScopeGame(existing) != game || (string)existing["model"] != family)
                        throw new InvalidDataException("已保存模型的適用範圍不一致。");
                    foreach (string relative in Files) VerifyFile(Path.Combine(target, relative), (string)hashes[relative]);
                }
                return selected;
            }
            finally
            {
                // Only this operation's GUID-named directory can be removed here.
                try { Directory.Delete(stagingRoot, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        internal DetectorOptions InstalledOptions(string sha256, string expectedGame = null)
        {
            if (!IsHash(sha256) || sha256 != sha256.ToUpperInvariant())
                throw new InvalidDataException("匯入模型目錄名稱無效。");
            var manifest = ReadManifest(Path.Combine(root, sha256, "bundle.json"));
            string game = ScopeGame(manifest);
            if (expectedGame != null && game != expectedGame)
                throw new InvalidDataException(game == null ? "舊模型的遊戲適用範圍待確認。" : "模型不適用目前遊戲。");
            if (!SameHash((string)manifest["files"]?["candidate/model.onnx"], sha256))
                throw new InvalidDataException("匯入模型清單與目錄不符。");
            return ImportedOptions((string)manifest["model"], sha256);
        }

        private static string ScopeGame(JObject manifest)
        {
            if (!new[] { "game_id", "compatibility_scope", "annotation_policy_version" }.Any(key => manifest.ContainsKey(key)))
                return null;
            string Text(string key) => manifest[key]?.Type == JTokenType.String ? (string)manifest[key] : null;
            string game = Text("game_id");
            if (!IsGameId(game) || Text("compatibility_scope") != "single-game" ||
                Text("annotation_policy_version") != "ocr-det-reviewed-v2")
                throw new InvalidDataException("模型套件的遊戲適用範圍或標註政策不符。");
            if (new[] { "training_contract_id", "base_train_state_hash", "round_id" }
                    .Any(key => manifest[key] is { Type: not JTokenType.Null }) &&
                (!IsHash(Text("training_contract_id")) || !IsHash(Text("base_train_state_hash")) ||
                 !Regex.IsMatch(Text("round_id") ?? "", @"\A[A-Za-z0-9_-]{1,80}\z")))
                throw new InvalidDataException("模型套件的訓練契約、共同起點或輪次不完整。");
            return game;
        }

        private static DetectorOptions ImportedOptions(string family, string sha256) => family switch
        {
            V3Family => DetectorOptions.Baseline() with { ImportedModelSha256 = sha256 },
            V5Family => DetectorOptions.Handoff() with { ImportedModelSha256 = sha256 },
            _ => throw new InvalidDataException("無法辨識匯入模型的型號。")
        };

        private static JObject ReadManifest(string file) => JObject.Parse(File.ReadAllText(file), new JsonLoadSettings
            { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });

        internal static bool IsHash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
        private static bool SameHash(string a, string b) => IsHash(a) && IsHash(b) && a.Equals(b, StringComparison.OrdinalIgnoreCase);
        private static void VerifyFile(string path, string expected)
        {
            using var stream = File.OpenRead(path);
            if (!SameHash(Convert.ToHexString(SHA256.HashData(stream)), expected))
                throw new InvalidDataException("套件檔案 SHA-256 不符 · " + Path.GetFileName(path));
        }
    }
}
