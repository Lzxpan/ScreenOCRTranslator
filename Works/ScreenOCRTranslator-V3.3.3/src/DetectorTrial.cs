using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;

namespace ScreenOCRTranslator;

// The saved Detector remains the incumbent. A per-game trial takes effect only at a new monitor session.
internal static class DetectorTrial
{
    internal static string ReadReady(string receipt, string game, string store)
    {
        if (!DetectorBundleStore.IsGameId(game))
            throw new InvalidDataException("請先在本機偵測設定填入作者指定的協作遊戲 ID。");
        if (new FileInfo(receipt).Length > 64 * 1024) throw new InvalidDataException("試用驗收檔案過大。");
        var proof = JObject.Parse(File.ReadAllText(receipt), new JsonLoadSettings
            { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        string sha = (string)proof["model_sha256"];
        string evidenceHash = (string)proof["evidence_sha256"];
        if ((int?)proof["schema_version"] != 1 || (string)proof["game_id"] != game ||
            (string)proof["model_family"] != DetectorBundleStore.V3Family || (string)proof["product_version"] != "3.0.0" ||
            (bool?)proof["quality_pass"] != true || (bool?)proof["performance_pass"] != true ||
            (bool?)proof["affected_flow_pass"] != true || !DetectorBundleStore.IsHash(sha) || !DetectorBundleStore.IsHash(evidenceHash))
            throw new InvalidDataException("試用驗收與遊戲、模型或必要驗收條件不符。");
        string evidence = Path.Combine(Path.GetDirectoryName(receipt)!, "trial-evidence.json");
        using var evidenceFile = File.OpenRead(evidence);
        if (evidenceFile.Length <= 0 || evidenceFile.Length > 8 * 1024 * 1024 ||
            !Convert.ToHexString(SHA256.HashData(evidenceFile)).Equals(evidenceHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("試用證據 SHA-256 不符。");
        sha = sha.ToUpperInvariant();
        var installed = new DetectorBundleStore(store).InstalledOptions(sha, game);
        if (installed.Backend != DetectorBackend.OpenCvPpOcrV3)
            throw new InvalidDataException("僅接受已安裝的 PP-OCRv3 試用模型。");
        using var model = File.OpenRead(installed.ModelSource(store));
        if (!Convert.ToHexString(SHA256.HashData(model)).Equals(sha, StringComparison.Ordinal))
            throw new InvalidDataException("已安裝的試用模型 SHA-256 不符。");
        return sha;
    }

    // 2026-11-19 Steve Peng：保存同遊戲的現役與上一可用選用狀態。未驗收案只留在模型庫。
    internal static void SaveSelection(GameProfile profile, DetectorOptions next, string game)
    {
        bool newGame = profile.DetectorGameId != game;
        string hash = next.ImportedModelSha256;
        if (hash != null && (newGame || !DetectorBundleStore.IsGameId(game) ||
            hash != profile.ApprovedDetectorSha256 && hash != profile.ValidatedDetectorTrial &&
            hash != profile.PreviousGoodDetector?.ImportedModelSha256))
            throw new InvalidDataException("請先使用目前遊戲已驗收的模型。新遊戲 ID 保存後須重新選用。");
        if (newGame)
        {
            profile.PreviousGoodDetector = null;
            profile.ValidatedDetectorTrial = null;
        }
        else if (profile.Detector.ModelSha256 != next.ModelSha256)
        {
            if (profile.Detector.ImportedModelSha256 == null || profile.Detector.ImportedModelSha256 == profile.ApprovedDetectorSha256)
                profile.PreviousGoodDetector = profile.Detector;
            profile.ValidatedDetectorTrial = null;
        }
        profile.DetectorGameId = game;
        profile.ApprovedDetectorSha256 = hash;
        profile.Detector = next;
    }

    internal static TextRegionDetector Load(GameProfile profile, string store, out string fallback)
    {
        var incumbent = profile.Detector;
        var options = new List<DetectorOptions>();
        var issues = new List<string>();
        if (profile.AutoDetectRegions && incumbent.Backend == DetectorBackend.OpenCvPpOcrV3 &&
            DetectorBundleStore.IsHash(profile.ValidatedDetectorTrial))
            options.Add(incumbent with { ImportedModelSha256 = profile.ValidatedDetectorTrial.ToUpperInvariant() });
        if (incumbent.ImportedModelSha256 == null || incumbent.ImportedModelSha256 == profile.ApprovedDetectorSha256)
            options.Add(incumbent);
        else
            issues.Add("已保存模型的遊戲適用範圍或驗收待確認。");
        if (profile.PreviousGoodDetector != null)
            options.Add(profile.PreviousGoodDetector);
        options.Add(DetectorOptions.Baseline());
        var bundles = new DetectorBundleStore(store);
        foreach (var option in options.Distinct())
        {
            try
            {
                if (option.ImportedModelSha256 is { } hash)
                {
                    if (!DetectorBundleStore.IsGameId(profile.DetectorGameId))
                        throw new InvalidDataException("匯入模型的遊戲適用範圍待確認。");
                    if (bundles.InstalledOptions(hash, profile.DetectorGameId).Backend != option.Backend)
                        throw new InvalidDataException("已安裝模型的偵測後端不符。");
                }
                var detector = TextRegionDetector.StartMonitoring(option, store, out var problem);
                if (problem == null)
                {
                    fallback = issues.Count == 0 ? null : string.Join(Environment.NewLine, issues);
                    return detector;
                }
                detector.Dispose();
                issues.Add(problem);
            }
            catch (Exception ex) when (option.ImportedModelSha256 != null &&
                ex is IOException or UnauthorizedAccessException or InvalidDataException or Newtonsoft.Json.JsonException)
            {
                issues.Add(ex.Message);
            }
        }
        throw new InvalidDataException(string.Join(Environment.NewLine, issues));
    }
}
