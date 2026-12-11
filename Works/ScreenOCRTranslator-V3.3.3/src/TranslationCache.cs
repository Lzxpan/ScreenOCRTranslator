using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ScreenOCRTranslator
{
    // 2026-10-03 Steve Peng：原本快取只存在記憶體，關閉後須重送；現在按遊戲保存成功截圖與譯文。
    // 不保存 API Key，不刪除既有紀錄；只有相同翻譯條件及完全相同筆畫特徵才可取用。
    internal sealed class TranslationCache
    {
        private readonly string folder, context;
        private readonly Action<string> report;
        private readonly bool perRegion;
        private readonly string legacyContext;
        internal sealed record EffectiveReply(string Text, string Provider, string Model);
        private sealed record EffectiveEntry(string Key, string RecordName, string RecordVersion, string ReplyDigest, EffectiveReply Reply);
        internal TranslationCache(string gameId, string context, Action<string> report = null, string root = null, bool perRegion = false, string legacyContext = null)
        {
            if (string.IsNullOrEmpty(gameId) || gameId.Length > 100 || gameId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new ArgumentException("遊戲快取識別碼無效。");
            if (context == null || context.Length != 64 || context.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("翻譯快取條件無效。");
            folder = Path.GetFullPath(Path.Combine(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenOCRTranslator", "translation-cache"), gameId));
            this.context = context;
            this.report = report;
            this.perRegion = perRegion;
            this.legacyContext = legacyContext;
        }

        internal AutoTranslationController.CacheItem Read(TranslationRegion region, RegionChangeDetector.Feature feature,
            string sourceInk = null, string sourceMapping = null, string operation = null, MonitoredRowEvidence.Source currentRows = null,
            Func<AutoTranslationController.CacheItem, bool> matchDamage = null)
        {
            try
            {
                // 2026-10-13 Steve Peng：自動候選原本可沿用缺來源證據的舊快取，繞過目前分數與區域上限。
                // 自動區域只接受當次 policy 及完整原尺度來源；手動區域保留原有相容讀取。
                if (region.AutomaticallyDetected && (string.IsNullOrWhiteSpace(region.AutomaticCachePolicy) ||
                    feature?.HasText != true || currentRows == null && (sourceInk == null || sourceMapping == null)))
                    return null;
                if (currentRows != null) return ReadRowsInScope(region, feature, currentRows, sourceInk, sourceMapping, operation, matchDamage);
                // 2026-10-09 Steve Peng：空白列界與裁切尺寸不再是正文身份；使用完整原尺度 RGB 及 row_ID 證據。
                // 不採近似 hash；舊紀錄仍走原嚴格路徑，不刪除。未知筆畫、色彩、列序變動仍 miss。
                if(sourceInk!=null&&sourceMapping!=null)
                {
                    string scope=SourceContextFor(region);
                    string path=RecordPath("source-content",SourceKey(sourceInk,sourceMapping),scope);
                    bool exists = File.Exists(path);
                    string reason = "entry_missing";
                    double? comparedDifference = null;
                    AutoTranslationController.CacheItem match = null;
                    if(exists)
                    {
                        var record=ReadRecord(path);
                        if (record.Context != scope || record.Kind != region.Kind || record.SourcePolicy != SourcePolicyFor(region))
                            reason = "source_contract_mismatch";
                        else if (record.SourceInk != sourceInk || record.SourceMapping != sourceMapping)
                            reason = "source_key_mismatch";
                        else if (!SameColumns(record.ColumnEdges, region.ColumnEdges) || !record.MatchesReplyCount(region, feature.TextAreas))
                            reason = "reply_mapping_mismatch";
                        else
                        {
                            if (SourceFeaturesMatch(record.Feature, RegionChangeDetector.WithoutKnownCursors(feature, region),
                                region.SmallChangeFraction, out double difference)) match = record;
                            comparedDifference = difference;
                            reason = match == null ? "local_features_mismatch" : "hit";
                        }
                    }
                    // 2026-11-09 Steve Peng：保留現有精確索引與接受條件，分開查找不到、契約和筆畫覆核。
                    // 只記原有摘要，不寫圖像、提示內容或憑證。
                    DiagnosticLog.Write("cache.source_lookup", new { region_id = region.Id, lookup_id = Path.GetFileNameWithoutExtension(path),
                        scope, exists, reason, source_ink=sourceInk, source_mapping=sourceMapping, kind=region.Kind.ToString(),
                        columns=region.ColumnEdges?.Count, rows=region.RowEdges?.Count, compared_difference=comparedDifference,
                        tolerance=region.SmallChangeFraction }, operation);
                    if (match != null) return match;
                    // 自動區域不跨出當次翻譯與來源契約讀舊格式。
                    if (region.AutomaticallyDetected) return null;
                    // 新學到的游標可重算已保存的原圖。只讀本次相同條件的至多 300 筆，不掃舊格式或重寫使用者資料。
                    if(region.CursorFeatures.Count>0&&Directory.Exists(folder))
                    foreach(string candidate in Directory.EnumerateFiles(folder,scope+"-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(300))
                    {
                        var record=ReadRecord(candidate);
                        if(record.SourceInk==null||record.Context!=scope||record.SourcePolicy!=SourcePolicyFor(region)||record.Kind!=region.Kind||!SameColumns(record.ColumnEdges,region.ColumnEdges)||record.Lines.Count!=TextRegionMap.ReplyCount(region,feature.TextAreas))continue;
                        var proof=RecalculateSource(record,region);
                        if(proof.Ink==sourceInk&&proof.Mapping==sourceMapping)return record;
                    }
                }
                // 2026-10-24 Steve Peng：選單整欄契約不讀回舊假空格或逐字帶譯文；保留舊檔，只接受新 exact policy。
                if(region.Kind==RegionKind.Menu)return null;
                foreach (string scope in new[] { ContextFor(region), ShapeContextFor(region), PreviousContextFor(region), legacyContext }.Where(c => c != null).Distinct())
                {
                    string path = RecordPath(feature.ExactContentHash != null ? "detector-content" : region.Id, feature.ExactContentHash ?? feature.Hash, scope);
                    if (!File.Exists(path)) continue;
                    var record = ReadRecord(path);
                    if(record.SourcePolicy!=SourcePolicyFor(region))continue;
                    if (record.Context == scope && SameColumns(record.ColumnEdges,region.ColumnEdges) && (record.RegionId == region.Id || feature.ExactContentHash != null && record.Kind == region.Kind) && RegionChangeDetector.Same(feature, RegionChangeDetector.WithoutKnownCursors(record.Feature, region)) &&
                        record.Lines.Count == TextRegionMap.ReplyCount(region, feature.TextAreas) &&
                        (record.Feature.TextAreas == null || TextRegionMap.SameAreas(record.Feature.TextAreas, feature.TextAreas))) return record;
                }
                // 新模型的原像素 key 與舊二值快取不同；直接 miss，避免逐張重讀無法相容的舊原圖。
                if(feature.ExactContentHash!=null)return null;
                // 2026-10-04 Steve Peng：改用去條紋／去游標特徵後，舊 hash 不再相同。
                // 僅重算相同翻譯條件及區域的原截圖；不刪除舊紀錄，也不以近似文字取用。
                if (!Directory.Exists(folder)) return null;
                foreach (string scope in new[] { ContextFor(region), ShapeContextFor(region), PreviousContextFor(region), legacyContext }.Where(c => c != null).Distinct())
                    foreach (string path in Directory.EnumerateFiles(folder, scope + "-*.json"))
                    {
                        var record = ReadRecord(path);
                        if(record.SourcePolicy!=SourcePolicyFor(region))continue;
                        if (record.Context != scope || record.RegionId != region.Id || !SameColumns(record.ColumnEdges,region.ColumnEdges) ||
                            record.Lines.Count != TextRegionMap.ReplyCount(region, feature.TextAreas)) continue;
                        string png = Path.ChangeExtension(path, ".png");
                        if (!File.Exists(png)) continue;
                        using var source = new Bitmap(png);
                        if (!RegionBorderDetector.TryLocate(source, region, out _, out var textBounds, out _)) continue;
                        using var text = source.Clone(textBounds, PixelFormat.Format24bppRgb);
                        var raw = RegionChangeDetector.WithoutKnownCursors(RegionChangeDetector.Analyze(text, region, monitored:true), region);
                        var recalculated = TextRegionMap.Select(raw, region, monitoredImage:text);
                        // 2026-10-05 Steve Peng：舊回覆沒有文字群位置，只有未排除額外圖像的單段回覆可相容。
                        // 多群回覆或含舊頭像筆畫的紀錄保留在磁碟，但本次重新翻譯，避免把舊譯文放錯群。
                        if (record.Feature.TextAreas == null && !RegionChangeDetector.Same(raw, recalculated)) continue;
                        if (!recalculated.HasText || !RegionChangeDetector.Same(feature, recalculated)) continue;
                        record.Feature = recalculated;
                        record.TextAreas = recalculated.TextAreas;
                        return record;
                    }
                return null;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException)
            { DiagnosticLog.Write("cache.read_failed", new { region_id = region.Id, exception_type = ex.GetType().Name }); report?.Invoke("[快取] 無法讀取已存翻譯；本次重新翻譯：" + ex.GetType().Name); return null; }
        }

        // Keep the existing disk format. Check a bounded set of images under the same language,
        // model, prompt and reply contract. Older records remain available to the exact path.
        private AutoTranslationController.CacheItem ReadRowsInScope(TranslationRegion region, RegionChangeDetector.Feature feature,
            MonitoredRowEvidence.Source current,string sourceInk,string sourceMapping,string operation, Func<AutoTranslationController.CacheItem, bool> matchDamage)
        {
            if (!Directory.Exists(folder)) return null;
            var scopes=new[]{SourceContextFor(region), SourceContextFor(region, legacyColumnGeometry:true)}.Distinct().ToArray();
            var exact=sourceInk!=null && sourceMapping!=null
                ? scopes.Select(scope=>RecordPath("source-content",SourceKey(sourceInk,sourceMapping),scope)).Where(File.Exists)
                : Enumerable.Empty<string>();
            var recent=scopes.SelectMany(scope=>Directory.EnumerateFiles(folder,scope+"-*.json"))
                .OrderByDescending(File.GetLastWriteTimeUtc);
            int checkedImages=0;
            string policy=SourcePolicyFor(region);
            try
            {
                foreach (var path in exact.Concat(recent).Distinct(StringComparer.OrdinalIgnoreCase).Take(32))
                {
                    try
                    {
                        var record=ReadRecord(ValidateRecordPath(path));
                        if (!scopes.Contains(record.Context) || !CompatibleRows(record,region,feature,policy)) continue;
                        var prior=ReadSavedRows(record,region);
                        if (prior==null) continue;
                        checkedImages++;
                        record.SourceRows = prior;
                        if (matchDamage != null)
                        {
                            record.SourceLines = ReadSourceLines(record);
                            if (record.BattlePanel.HasValue)
                            {
                                if (matchDamage(record)) return record;
                                continue;
                            }
                        }
                        if (MatchRows(prior,current,region,"disk",operation)) return record;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                        JsonException or ArgumentException or System.Runtime.InteropServices.ExternalException)
                    {
                        DiagnosticLog.Write("cache.row_candidate_unavailable",new {region_id=region.Id,exception_type=ex.GetType().Name},operation);
                    }
                }
                return null;
            }
            finally { DiagnosticLog.Write("cache.row_candidates",new {region_id=region.Id,scopes,checked_images=checkedImages},operation); }
        }

        // 使用同一遊戲、語言、提示及舊兩欄契約內已驗證的轉寫和原圖。最多讀取現有款式的有限記錄。
        internal IEnumerable<AutoTranslationController.CacheItem> ReadAssociatedFieldRecords(TranslationRegion region)
        {
            if (!Directory.Exists(folder)) yield break;
            var scope=SourceContextFor(region);
            var policy=SourcePolicyFor(region);
            string[] paths;
            try
            {
                paths=Directory.EnumerateFiles(folder,scope+"-*.json")
                    .OrderByDescending(File.GetLastWriteTimeUtc).Take(32).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DiagnosticLog.Current?.Enabled==true)
                    DiagnosticLog.Write("cache.associated_fields_unavailable",new {exception_type=ex.GetType().Name});
                yield break;
            }
            foreach (var path in paths)
            {
                AutoTranslationController.CacheItem accepted=null;
                try
                {
                    var record=ReadRecord(ValidateRecordPath(path));
                    if (record.Context==scope && record.SourcePolicy==policy && record.Kind==RegionKind.Dialogue &&
                        record.Lines?.Count==2 && record.Feature?.SafeAreas?.Count==2)
                    {
                        record.SourceLines=ReadSourceLines(record);
                        if (AutoTranslationController.HasAssociatedFieldTranscription(record))
                        {
                            record.SourceRows=ReadSavedRows(record,region);
                            if (record.SourceRows!=null) accepted=record;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                    JsonException or ArgumentException or System.Runtime.InteropServices.ExternalException)
                {
                    if (DiagnosticLog.Current?.Enabled==true)
                        DiagnosticLog.Write("cache.associated_fields_unavailable",new {exception_type=ex.GetType().Name});
                }
                if (accepted!=null) yield return accepted;
            }
        }

        private MonitoredRowEvidence.Source ReadSavedRows(AutoTranslationController.CacheItem record, TranslationRegion region)
        {
            if (record.SourceCrop.Width<2 || record.SourceCrop.Height<2 || !File.Exists(record.ImagePath)) return null;
            using var stream = File.OpenRead(ValidateRecordPath(record.ImagePath, ".png"));
            using var original = new Bitmap(stream);
            var local=new Rectangle(Point.Empty,record.SourceCrop.Size);
            var items=(record.Feature.SafeAreas??record.Feature.TextAreas??Array.Empty<RectangleF>())
                .Where(area=>!area.IsEmpty).Select(area=>ProfileGeometry.ToScreen(area,local)).ToArray();
            var graphics=region.IgnoreAreas.Concat(record.Feature.GraphicAreas??Array.Empty<RectangleF>())
                .Where(area=>!area.IsEmpty).Select(area=>ProfileGeometry.ToScreen(area,local)).ToArray();
            var rows=MonitoredRowEvidence.Read(original,record.SourceCrop,Point.Empty,items,graphics,region.BackgroundTolerance);
            return region.Kind==RegionKind.Menu ? MonitoredRowEvidence.WithCurrentMenuSelector(rows,1) : rows;
        }

        internal static bool CompatibleRows(AutoTranslationController.CacheItem record,TranslationRegion region,
            RegionChangeDetector.Feature feature,string policy) =>
            record.Kind==region.Kind && record.SourcePolicy==policy &&
            (region.Kind!=RegionKind.Menu || record.RowEdges?.Count==region.RowEdges.Count &&
                (record.ColumnEdges?.Count??2)==(region.ColumnEdges?.Count??2)) &&
            record.MatchesReplyCount(region,feature.TextAreas);

        internal static bool MatchRows(MonitoredRowEvidence.Source saved,MonitoredRowEvidence.Source current,
            TranslationRegion region,string layer,string operation)
        {
            if (saved==null || current==null) return false;
            bool verifyRightEdge = region is { AutomaticallyDetected: true, Kind: RegionKind.Dialogue,
                VerifiedPanelRole: PanelFieldRole.None };
            var result=MonitoredRowEvidence.CompareForReuse(saved,current,region.SmallChangeFraction,verifyRightEdge);
            // 2026-11-28 Steve Peng：同一狀態文字的回頁及重啟快取以保存原圖複核。只對齊比較座標。
            if (result.Content == MonitoredRowEvidence.Content.Changed && layer != "cache_management" &&
                region is { AutomaticallyDetected: true, VerifiedPanelRole: PanelFieldRole.StatusColumn } &&
                saved.Domain.Size == current.Domain.Size)
            {
                int dx = saved.Domain.X - current.Domain.X, dy = saved.Domain.Y - current.Domain.Y;
                Rectangle AlignCrop(Rectangle box) { box.Offset(dx, dy); return box; }
                var aligned = dx == 0 && dy == 0 ? current : current with
                {
                    Domain = saved.Domain, Rows = current.Rows.Select(AlignCrop).ToArray(),
                    Items = current.Items.Select(AlignCrop).ToArray()
                };
                result = AutoTranslationController.CompareStatusValueChange(saved, aligned, result,
                    region.ConfirmedPaintAreas, region.SmallChangeFraction);
            }
            if (DiagnosticLog.Current?.Enabled==true)
                DiagnosticLog.Write("cache.row_score",new {region_id=region.Id,layer,reason=result.Reason,
                    compared_difference=result.Difference, rows=result.Rows.Select(row=>row.TextDifference),
                    tolerance=region.SmallChangeFraction, result=result.Content.ToString()},operation);
            return result.Content==MonitoredRowEvidence.Content.Same;
        }

        internal static bool SourceFeaturesMatch(RegionChangeDetector.Feature saved, RegionChangeDetector.Feature current,
            double limit, out double difference)
        {
            difference = 1;
            if (saved?.HasText != true || current?.HasText != true ||
                Math.Abs(saved.Width-current.Width)>1 || Math.Abs(saved.Height-current.Height)>1)
                return false;
            difference = RegionChangeDetector.TextChangeFraction(saved, current,
                new Rectangle(0, 0, saved.Width, saved.Height), new Rectangle(0, 0, current.Width, current.Height));
            return difference <= limit;
        }

        internal GeminiClient.GeminiResult ReadEffective(string key, RegionChangeDetector.Feature proof, TranslationRegion region, string operation)
        {
            if (key?.Length != 64 || key.Any(c => !Uri.IsHexDigit(c))) return null;
            string entryId = null, reason = "entry_missing";
            double? difference = null;
            try
            {
                string path = EffectivePath(key);
                if (!File.Exists(path)) return null;
                var entry = ReadEffectiveEntry(path);
                entryId = entry?.RecordName;
                if (entryId == null || entryId != Path.GetFileName(entryId) || entry.Key != key || entry.Reply?.Text == null ||
                    string.IsNullOrWhiteSpace(entry.Reply.Text) || entry.Reply.Text.Length > 128_000 ||
                    entry.ReplyDigest != EffectiveReplyDigest(entry.Reply))
                { reason = "invalid_entry"; return null; }
                string recordPath = ValidateRecordPath(Path.Combine(folder, entryId));
                if (!File.Exists(recordPath)) { reason = "record_removed"; return null; }
                var record = ReadRecord(recordPath);
                if (record.TranslationOrigin != "llm" || EffectiveRecordVersion(record) != entry.RecordVersion)
                { reason = "record_revised"; return null; }
                if (record.Kind != region.Kind || !SameColumns(record.ColumnEdges, region.ColumnEdges))
                { reason = "layout_mismatch"; return null; }
                bool matches = SourceFeaturesMatch(record.Feature, proof, region.SmallChangeFraction, out var score);
                difference = score;
                if (!matches) { reason = "source_feature_mismatch"; return null; }
                reason = "hit";
                return new GeminiClient.GeminiResult { Text = entry.Reply.Text, ProviderName = entry.Reply.Provider,
                    ModelName = entry.Reply.Model, HttpStatus = 200, EffectiveRequestKey = key, ReusedEffectiveRequest = true };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            { reason = ex.GetType().Name; return null; }
            finally
            {
                DiagnosticLog.Write("cache.effective_lookup", new { lookup_id = key, entry_id = entryId, region_id = region.Id,
                    reason, difference, tolerance = region.SmallChangeFraction, result_origin = "completed_disk" }, operation);
            }
        }

        private string EffectivePath(string key) => Path.Combine(folder, "wire-" + key + ".reply");
        private static string EffectiveReplyDigest(EffectiveReply reply) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(reply))));
        private static string EffectiveRecordVersion(AutoTranslationController.CacheItem record) => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(record.SavedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" +
                JsonConvert.SerializeObject(record.Lines))));
        private static string SourceRecordVersion(AutoTranslationController.CacheItem record) =>
            EffectiveRecordVersion(record.OriginalLlmLines == null ? record :
                new AutoTranslationController.CacheItem { SavedAt = record.SavedAt, Lines = record.OriginalLlmLines });

        private sealed record SavedSource(string Version, string[] Lines, RectangleF? BattlePanel = null);

        // 2026-11-13 Steve Peng：原文是選用資料，獨立保存讓舊版仍可讀原有快取 JSON。
        // 即使讀取或寫入原文失敗，已保存譯文及其畫權仍照原契約。
        internal IReadOnlyList<string> ReadSourceLines(AutoTranslationController.CacheItem record, bool includeLegacyReplies = false)
        {
            if (record?.RecordPath == null) return null;
            try
            {
                string path = Path.ChangeExtension(record.RecordPath, ".source");
                if (File.Exists(path) && new FileInfo(ValidateRecordPath(path, ".source")).Length <= 1024 * 1024)
                {
                    var saved = JsonConvert.DeserializeObject<SavedSource>(File.ReadAllText(path), new JsonSerializerSettings { MaxDepth = 4 });
                    if (saved?.Version == SourceRecordVersion(record) && saved.Lines?.Length == record.Lines.Count &&
                        saved.Lines.All(line => line == null || line.Length <= 16000))
                    {
                        record.BattlePanel = saved.BattlePanel;
                        return saved.Lines;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
            { DiagnosticLog.Write("cache.source_text_unavailable", new { exception_type = ex.GetType().Name }); }
            if (!includeLegacyReplies || record.TranslationOrigin == "human") return null;

            var originals = new string[record.Lines.Count];
            var conflicting = new bool[originals.Length];
            int columns = Math.Max(1, (record.ColumnEdges?.Count ?? 2) - 1);
            try
            {
                // ponytail: only inspect a bounded set when the user opens an old record; no monitor scan.
                foreach (string path in Directory.EnumerateFiles(folder, "wire-*.reply").Take(300))
                {
                    try
                    {
                        var entry = ReadEffectiveEntry(ValidateRecordPath(path, ".reply"));
                        if (entry?.RecordName != Path.GetFileName(record.RecordPath) ||
                            entry.RecordVersion != EffectiveRecordVersion(record) || entry.Reply?.Text == null ||
                            entry.ReplyDigest != EffectiveReplyDigest(entry.Reply)) continue;
                        var layout = MenuTranslation.ParseLayout(entry.Reply.Text, record.Lines.Count, maximumCount: 100);
                        if (layout.SourceLines == null) continue;
                        var present = Enumerable.Range(0, originals.Length).Where(i => !string.IsNullOrWhiteSpace(layout.Lines[i])).ToArray();
                        if (present.Any(i => layout.Lines[i] != record.Lines[i]) ||
                            !layout.Lines.SequenceEqual(record.Lines) && (record.Kind != RegionKind.Menu || present.Length == 0 ||
                                present.Any(i => i % columns != present[0] % columns))) continue;
                        foreach (int i in present.Where(i => layout.SourceLines[i] != null))
                        {
                            conflicting[i] |= originals[i] != null && originals[i] != layout.SourceLines[i];
                            originals[i] = layout.SourceLines[i];
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or FormatException)
                    { DiagnosticLog.Write("cache.source_text_reply_skipped", new { exception_type = ex.GetType().Name }); }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            for (int i = 0; i < originals.Length; i++) if (conflicting[i]) originals[i] = null;
            return originals.Any(line => line != null) ? originals : null;
        }

        private void SaveSourceLines(AutoTranslationController.CacheItem record, AutoTranslationController.CacheItem saved)
        {
            if (record.SourceLines?.Count != saved.Lines.Count || !record.SourceLines.Any(line => line != null) ||
                !record.Lines.SequenceEqual(saved.Lines) || record.SourceCrop != saved.SourceCrop ||
                record.SourceInk != saved.SourceInk || record.SourceMapping != saved.SourceMapping) return;
            string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                string path = Path.ChangeExtension(saved.RecordPath, ".source");
                if (File.Exists(path)) ValidateRecordPath(path, ".source");
                string json = JsonConvert.SerializeObject(new SavedSource(SourceRecordVersion(saved), record.SourceLines.ToArray(), record.BattlePanel));
                if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024) return;
                File.WriteAllText(temporary, json, new UTF8Encoding(false));
                File.Move(temporary, path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { DiagnosticLog.Write("cache.source_text_save_failed", new { exception_type = ex.GetType().Name }); }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        private static EffectiveEntry ReadEffectiveEntry(string path)
        {
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("有效請求快取紀錄過大。");
            return JsonConvert.DeserializeObject<EffectiveEntry>(File.ReadAllText(path), new JsonSerializerSettings { MaxDepth = 8 });
        }

        // 新索引附在既有完成紀錄旁。刪除、人工改字或舊版改寫該紀錄後，舊請求回覆不能取得使用資格。
        private void SaveEffectiveReplies(AutoTranslationController.CacheItem record, AutoTranslationController.CacheItem saved)
        {
            if (record.EffectiveReplies?.Count is not > 0 || saved.TranslationOrigin != "llm" ||
                !record.Lines.SequenceEqual(saved.Lines)) return;
            string name = Path.GetFileName(saved.RecordPath);
            string version = EffectiveRecordVersion(saved);
            foreach (var (key, reply) in record.EffectiveReplies)
            {
                if (key.Length != 64 || key.Any(c => !Uri.IsHexDigit(c)) || reply.Text.Length > 128_000) continue;
                string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllText(temporary, JsonConvert.SerializeObject(new EffectiveEntry(key, name, version,
                        EffectiveReplyDigest(reply), reply)), new UTF8Encoding(false));
                    File.Move(temporary, EffectivePath(key), overwrite: true);
                    DiagnosticLog.Write("cache.effective_saved", new { lookup_id = key, entry_id = name });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                { DiagnosticLog.Write("cache.effective_save_failed", new { lookup_id = key, exception_type = ex.GetType().Name }); }
                finally
                {
                    try { File.Delete(temporary); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        // 輸入是已確認成功的請求譯文與該請求完整外框原圖；換頁後只保存，不顯示舊譯文。
        // 2026-10-11 Steve Peng：原本重翻先刪舊紀錄，後續寫入失敗會失去原資料。
        // 只有 replaceExisting 才原子替換 JSON；同名舊 PNG 保留，磁碟用複本保存其來源位置，不改記憶體 record。
        internal bool Save(AutoTranslationController.CacheItem record, Bitmap image, TranslationRegion region = null, bool replaceExisting = false)
        {
            string temporaryImage = null, temporaryRecord = null;
            try
            {
                Directory.CreateDirectory(folder);
                bool hasSource=record.SourceCrop.Width>1 && region!=null || record.SourceInk!=null && record.SourceMapping!=null;
                record.Context=hasSource ? SourceContextFor(region) : ContextFor(region);
                record.ColumnEdges ??= region?.ColumnEdges?.ToArray();
                record.SavedAt = DateTimeOffset.Now;
                record.TranslationOrigin ??= "llm";
                if (region != null) record.SourcePolicy ??= SourcePolicyFor(region);
                string path = record.SourceInk!=null&&record.SourceMapping!=null
                    ?RecordPath("source-content",SourceKey(record.SourceInk,record.SourceMapping),record.Context)
                    :RecordPath(record.Feature.ExactContentHash != null ? "detector-content" : record.RegionId, record.Feature.ExactContentHash ?? record.Feature.Hash, record.Context);
                record.RecordPath = path;
                record.ImagePath = Path.ChangeExtension(path, ".png");
                if (File.Exists(path) && !replaceExisting)
                {
                    if (record.EffectiveReplies?.Count > 0 || record.SourceLines != null)
                    {
                        var previous = ReadRecord(ValidateRecordPath(path));
                        SaveEffectiveReplies(record, previous);
                        SaveSourceLines(record, previous);
                    }
                    return true;
                }
                temporaryImage = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp.png");
                temporaryRecord = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                image.Save(temporaryImage, ImageFormat.Png);
                string imagePath = Path.ChangeExtension(path, ".png");
                var diskRecord = record;
                if (replaceExisting && File.Exists(path) && File.Exists(imagePath))
                {
                    ValidateRecordPath(imagePath, ".png");
                    var previous = ReadRecord(ValidateRecordPath(path));
                    diskRecord = JsonConvert.DeserializeObject<AutoTranslationController.CacheItem>(JsonConvert.SerializeObject(record));
                    bool sameGeometry = previous.SourceCrop == record.SourceCrop &&
                        TextRegionMap.SameAreas(previous.Feature.TextAreas, record.Feature.TextAreas) &&
                        TextRegionMap.SameAreas(previous.TextAreas, record.TextAreas)&&
                        (record.PanelParts==null||RegionChangeDetector.Same(previous.Feature,record.Feature));
                    // ponytail: 同 key 的異位置分片保留舊 PNG，新頁只留記憶體；需要磁碟多位置共存時再加入幾何 key。
                    if(record.PanelParts!=null&&!sameGeometry)return false;
                    diskRecord.Feature = previous.Feature;
                    diskRecord.TextAreas = previous.TextAreas;
                    diskRecord.SourceCrop = previous.SourceCrop;
                    diskRecord.RowEdges = previous.RowEdges;
                    diskRecord.ColumnEdges = previous.ColumnEdges;
                    if (!sameGeometry) { diskRecord.TranslationAreas = null; diskRecord.LlmMetrics = null; }
                }
                string json = JsonConvert.SerializeObject(diskRecord);
                if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024) throw new InvalidDataException("快取紀錄不能超過 1 MiB。");
                File.WriteAllText(temporaryRecord, json, new UTF8Encoding(false));
                if (!File.Exists(imagePath)) File.Move(temporaryImage, imagePath);
                File.Move(temporaryRecord, path, replaceExisting);
                diskRecord.RecordPath = path;
                SaveEffectiveReplies(record, diskRecord);
                SaveSourceLines(record, diskRecord);
                DiagnosticLog.Write("cache.saved", new { region_id = record.RegionId, rows = record.Lines.Count,
                    entry_id = Path.GetFileNameWithoutExtension(path), scope = record.Context,
                    source_ink=record.SourceInk,source_mapping=record.SourceMapping,source_policy=record.SourcePolicy,
                    columns=record.ColumnEdges?.Count,source_crop=record.SourceCrop });
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.ExternalException || ex is JsonException || ex is ArgumentException)
            { DiagnosticLog.Write("cache.save_failed", new { exception_type = ex.GetType().Name }); report?.Invoke("[快取] 本次譯文成功，但截圖或紀錄未保存：" + ex.GetType().Name); return false; }
            finally
            {
                foreach (string path in new[] { temporaryImage, temporaryRecord })
                    if (path != null) try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // 2026-10-05 Steve Peng：原本只有翻譯成功才保存原圖，未送出／取消時預覽退回 96×64 樣本。
        // 2026-10-15 Steve Peng：監控後續截圖原會覆寫登錄原圖；登錄區只有明確重新框選才可取代，自動區維持更新預覽。
        // 輸入為已確認區域與原始裁切；輸出表示是否保存成功，寫入失敗不影響翻譯。
        internal bool SavePreview(TranslationRegion region, Bitmap image, bool replaceExisting = false)
        {
            string path = PreviewPath(region.Id), temporary = null;
            bool replacePreview = replaceExisting || region.AutomaticallyDetected;
            try
            {
                if (!replacePreview && File.Exists(path)) return false;
                Directory.CreateDirectory(folder);
                temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".preview.tmp.png");
                image.Save(temporary, ImageFormat.Png);
                File.Move(temporary, path, replacePreview);
                DiagnosticLog.Write("region.preview_saved", new { region_id = region.Id, width = image.Width, height = image.Height });
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.ExternalException)
            {
                DiagnosticLog.Write("region.preview_failed", new { region_id = region.Id, exception_type = ex.GetType().Name });
                report?.Invoke("[原圖] 本次預覽未保存：" + ex.GetType().Name);
                return false;
            }
            finally
            {
                if (temporary != null) try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        internal string PreviewPath(string regionId)
        {
            if (string.IsNullOrWhiteSpace(regionId) || regionId.Length > 100)
                throw new ArgumentException("區域預覽識別碼無效。");
            return Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(regionId))) + ".preview.png");
        }

        internal List<AutoTranslationController.CacheItem> ListRecords()
        {
            var records = new List<AutoTranslationController.CacheItem>();
            if (!Directory.Exists(folder)) return records;
            foreach (string path in Directory.EnumerateFiles(folder, "*.json"))
                try
                {
                    var record = ReadRecord(path);
                    record.ImagePath = Path.ChangeExtension(path, ".png");
                    record.Feature = null; // 瀏覽不持有全部遮罩；管理操作必須由 RecordPath 重新讀取完整紀錄。
                    records.Add(record);
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException)
                { DiagnosticLog.Write("cache.record_skipped", new { exception_type = ex.GetType().Name }); report?.Invoke("[快取] 略過無法讀取的紀錄：" + ex.GetType().Name); }
            return records.OrderByDescending(r => r.SavedAt).ToList();
        }

        // 2026-10-11 Steve Peng：原本只能瀏覽已存翻譯，無法修正錯譯。重新讀取完整紀錄後只改 Lines。
        // 輸入是目前遊戲內的紀錄路徑與固定段落／格子的譯文；每筆同目錄原子替換，失敗拋回操作介面。
        internal bool UpdateRecord(string recordPath, IReadOnlyList<string> lines, TranslationRegion sourceRegion = null,
            bool manualOverride = true)
        {
            var selected = ReadRecord(ValidateRecordPath(recordPath));
            if (lines == null || lines.Count != selected.Lines.Count || lines.Any(s => s == null || s.Length > 32000))
                throw new ArgumentException("請保留原有段落與選單格子數量，每格譯文最多 32000 字。");
            foreach (var record in MatchingRecords(selected, sourceRegion))
            {
                var originalParts = record.PanelParts?.Select(part =>
                    new TranslationPanel { Row = part.Row, Area = part.Area, Text = part.Text }).ToArray();
                if(record.PanelParts!=null)
                {
                    var replacements=new Dictionary<int,string[]>();
                    foreach(var group in record.PanelParts.GroupBy(part=>part.Row))
                    {
                        if(lines[group.Key]==record.Lines[group.Key])continue;
                        var parts=lines[group.Key].Split('\n');
                        int expected=group.Where(part=>!string.IsNullOrWhiteSpace(part.Text)).Sum(part=>part.Text.Split('\n').Length);
                        if(parts.Length!=expected)throw new ArgumentException("分面板譯文請保留原有換行數，避免將文字移到另一面板。");
                        replacements[group.Key]=parts;
                    }
                    var offsets=new int[lines.Count];
                    record.PanelParts=record.PanelParts.Select(part=>
                    {
                        string text=part.Text;
                        if(replacements.TryGetValue(part.Row,out var parts)&&!string.IsNullOrWhiteSpace(text))
                        {
                            int count=text.Split('\n').Length;
                            text=string.Join("\n",parts.Skip(offsets[part.Row]).Take(count));offsets[part.Row]+=count;
                        }
                        return new TranslationPanel {Row=part.Row,Area=part.Area,Text=text};
                    }).ToArray();
                }
                string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    // 2026-11-03 Steve Peng：原人工改字直接覆蓋 Lines，無法追查 LLM 原文及人工版次。
                    // 本區同來源別名各自保存原回覆；重翻更新由明確的非人工呼叫撤回覆寫，不波及其他遊戲。
                    if (manualOverride)
                    {
                        record.OriginalLlmLines ??= record.Lines.ToArray();
                        record.OriginalLlmPanelParts ??= originalParts;
                        record.TranslationOrigin = "human";
                        record.HumanRevision = checked(record.HumanRevision + 1);
                        record.HumanUpdatedAt = DateTimeOffset.UtcNow;
                    }
                    else
                    {
                        record.OriginalLlmLines = null;
                        record.OriginalLlmPanelParts = null;
                        record.TranslationOrigin = "llm";
                        record.HumanRevision = 0;
                        record.HumanUpdatedAt = null;
                    }
                    record.Lines = lines.ToArray();
                    string json = JsonConvert.SerializeObject(record);
                    if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024) throw new InvalidDataException("快取紀錄不能超過 1 MiB，請縮短譯文。");
                    File.WriteAllText(temporary, json, new UTF8Encoding(false));
                    File.Move(temporary, record.RecordPath, true);
                }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            DiagnosticLog.Write("cache.updated", new { region_id = selected.RegionId, rows = lines.Count,
                origin = manualOverride ? "human" : "llm" });
            return true;
        }

        // 2026-10-11 Steve Peng：只刪除選取紀錄及有完整同來源／同條件證據的別名；不掃除整個遊戲。
        // 磁碟操作前由呼叫端暫停並等待請求；成功後清除記憶體，PNG 路徑從已驗證 JSON 路徑取得。
        internal bool DeleteRecord(string recordPath, TranslationRegion sourceRegion = null)
        {
            var selected = ReadRecord(ValidateRecordPath(recordPath));
            var records = MatchingRecords(selected, sourceRegion);
            foreach (var record in records)
            {
                string imagePath = Path.ChangeExtension(record.RecordPath, ".png");
                if (File.Exists(imagePath)) ValidateRecordPath(imagePath, ".png");
            }
            foreach (var record in records)
                DeleteRecordFiles(record.RecordPath);
            DiagnosticLog.Write("cache.deleted", new { region_id = selected.RegionId, records = records.Count });
            return true;
        }

        // 2026-10-11 Steve Peng：原本逐筆刪除會重複處理相容別名，且第一筆失敗就停止後續操作。
        // 輸入為一次選取的路徑快照與目前區域；合併經既有來源驗證的路徑，只保留路徑而不持有整批筆畫遮罩。
        // 輸出是實際完成／失敗筆數與錯誤，含相容紀錄；部分完成不回復已刪資料，失敗 JSON 保留供重試。
        internal (int Deleted, int Failed, string Details) DeleteRecords(IReadOnlyList<string> recordPaths,
            IReadOnlyList<TranslationRegion> sourceRegions = null)
        {
            if (recordPaths == null) throw new ArgumentNullException(nameof(recordPaths));
            var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var records = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in recordPaths)
            {
                string fullPath = path ?? "";
                try
                {
                    fullPath = ValidateRecordPath(path);
                    if (!requested.Add(fullPath) || records.Contains(fullPath)) continue;
                    var selected = ReadRecord(fullPath);
                    var region = sourceRegions?.FirstOrDefault(item => item.Id == selected.RegionId);
                    foreach (var record in MatchingRecords(selected, region)) records.Add(record.RecordPath);
                }
                // 2026-10-12 Steve Peng：清單載入後才變成超大或欄位無效的紀錄，改為逐筆失敗，不中斷其餘選取。
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException ||
                    ex is System.Runtime.InteropServices.ExternalException)
                { failures[fullPath] = ex.Message; }
            }
            int deleted = 0;
            foreach (string path in records)
                try { DeleteRecordFiles(path); deleted++; failures.Remove(path); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
                { failures[path] = ex.Message; }
            DiagnosticLog.Write("cache.batch_deleted", new { selected_records = requested.Count, deleted_records = deleted, failed_records = failures.Count });
            string details = string.Join(Environment.NewLine, failures.Select(item => Path.GetFileName(item.Key) + "：" + item.Value));
            return (deleted, failures.Count, details);
        }

        // 2026-10-11 Steve Peng：原先先刪 JSON，若 PNG 被占用就無法再從清單重試。
        // 單筆操作期間確認兩個檔案可寫且持有刪除共享權；先刪 PNG 再刪 JSON，異常不承諾整批回復。
        private void DeleteRecordFiles(string recordPath)
        {
            string path = ValidateRecordPath(recordPath), imagePath = Path.ChangeExtension(path, ".png");
            string sourcePath = Path.ChangeExtension(path, ".source");
            bool hasImage = File.Exists(imagePath);
            if (hasImage) ValidateRecordPath(imagePath, ".png");
            if (File.Exists(sourcePath)) ValidateRecordPath(sourcePath, ".source");
            using var recordFile = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete);
            using var imageFile = hasImage ? new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete) : null;
            using var sourceFile = File.Exists(sourcePath) ? new FileStream(sourcePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete) : null;
            File.Delete(sourcePath);
            File.Delete(imagePath);
            File.Delete(path);
            foreach (string entryPath in Directory.EnumerateFiles(folder, "wire-*.reply"))
            {
                try { if (ReadEffectiveEntry(entryPath)?.RecordName == Path.GetFileName(path)) File.Delete(entryPath); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                { DiagnosticLog.Write("cache.effective_delete_failed", new { exception_type = ex.GetType().Name }); }
            }
        }

        private List<AutoTranslationController.CacheItem> MatchingRecords(AutoTranslationController.CacheItem selected, TranslationRegion sourceRegion)
        {
            var records = new List<AutoTranslationController.CacheItem> { selected };
            if (selected.SourcePolicy==null || selected.Kind==null || selected.RowEdges==null) return records;
            (string Ink, string Mapping) selectedProof=default;
            MonitoredRowEvidence.Source selectedRows=null;
            if (sourceRegion!=null && sourceRegion.Kind==selected.Kind && SourcePolicyFor(sourceRegion)==selected.SourcePolicy &&
                sourceRegion.RowEdges.Count==selected.RowEdges.Count && (sourceRegion.ColumnEdges?.Count??2)==(selected.ColumnEdges?.Count??2))
                try
                {
                    selectedRows=ReadSavedRows(selected,sourceRegion);
                    if (selectedRows==null) selectedProof=RecalculateSource(selected,sourceRegion);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException)
                { DiagnosticLog.Write("cache.source_proof_failed", new { exception_type = ex.GetType().Name }); }
            foreach (string path in Directory.EnumerateFiles(folder, selected.Context + "-*.json"))
            {
                if (string.Equals(path, selected.RecordPath, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var record = ReadRecord(ValidateRecordPath(path));
                    if (record.Context!=selected.Context || record.Kind!=selected.Kind || record.SourcePolicy!=selected.SourcePolicy ||
                        record.RowEdges?.Count!=selected.RowEdges.Count || (record.ColumnEdges?.Count??2)!=(selected.ColumnEdges?.Count??2) ||
                        record.Lines.Count!=selected.Lines.Count) continue;
                    bool same=selected.SourceInk!=null && selected.SourceMapping!=null &&
                        record.SourceInk==selected.SourceInk && record.SourceMapping==selected.SourceMapping;
                    if (!same && selectedRows!=null)
                        same=MatchRows(selectedRows,ReadSavedRows(record,sourceRegion),sourceRegion,"cache_management",null);
                    if (!same && selectedProof.Ink != null && selectedProof.Mapping != null)
                    {
                        var proof = RecalculateSource(record, sourceRegion);
                        same = proof.Ink == selectedProof.Ink && proof.Mapping == selectedProof.Mapping;
                    }
                    if (same) records.Add(record);
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException || ex is JsonException || ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException)
                { DiagnosticLog.Write("cache.alias_skipped", new { exception_type = ex.GetType().Name }); }
            }
            return records;
        }

        // 2026-10-11 Steve Peng：舊游標原圖曾可重算命中，單刪一個 key 會讓錯譯再次出現。
        // 讀取與管理共用原尺度來源證明；只使用已確認區域的游標與舊原圖的固定圖元位置，不猜別名。
        private static (string Ink, string Mapping) RecalculateSource(AutoTranslationController.CacheItem record, TranslationRegion region)
        {
            string png = Path.ChangeExtension(record.RecordPath, ".png");
            if (!File.Exists(png)) return default;
            using var stream = File.OpenRead(png);
            using var original = new Bitmap(stream);
            if (record.SourceCrop.Width <= 0 || record.SourceCrop.Height <= 0 || !new Rectangle(Point.Empty, original.Size).Contains(record.SourceCrop)) return default;
            using var text = original.Clone(record.SourceCrop, PixelFormat.Format24bppRgb);
            var snapshot = JsonConvert.DeserializeObject<TranslationRegion>(JsonConvert.SerializeObject(region),
                new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace });
            snapshot.AutomaticCachePolicy = region.AutomaticCachePolicy;
            snapshot.RowEdges = record.RowEdges?.ToList() ?? snapshot.RowEdges;
            snapshot.ColumnEdges = record.ColumnEdges?.ToList() ?? new List<float> { 0, 1 };
            snapshot.MatchedGraphics = record.Feature.GraphicAreas?.ToArray();
            var raw = RegionChangeDetector.Analyze(text, snapshot, monitored:true);
            return TextRegionMap.SourceEvidence(text, snapshot, record.Feature, raw);
        }

        // 2026-11-13 Steve Peng：長快取檔名超過 GDI+ 的原生路徑限制；用 .NET 開檔再解碼。
        // 回傳獨立圖像，呼叫端在換紀錄或關窗時釋放。
        internal Bitmap LoadRecordPreview(AutoTranslationController.CacheItem record)
        {
            if (!File.Exists(record.ImagePath)) return null;
            using var stream = File.OpenRead(ValidateRecordPath(record.ImagePath, ".png"));
            using var original = Image.FromStream(stream);
            return new Bitmap(original);
        }

        private string ValidateRecordPath(string path, string extension = ".json")
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("請先選取已存翻譯。");
            string fullPath = Path.GetFullPath(path);
            if (!string.Equals(Path.GetDirectoryName(fullPath), folder, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(fullPath), extension, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("只能管理目前遊戲的已存翻譯。");
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不能透過連結修改已存翻譯。");
            return fullPath;
        }

        internal static bool SameColumns(IReadOnlyList<float> left, IReadOnlyList<float> right) =>
            (left ?? new float[] { 0, 1 }).SequenceEqual(right ?? new float[] { 0, 1 });

        // 舊單欄雜湊原樣保留；多欄才加入欄界，避免列數相同但格子不同的快取命中。
        private static string LayoutContext(TranslationRegion region) => region.ColumnEdges?.Count > 2
            ? JsonConvert.SerializeObject(new { region.Kind, region.RowEdges, region.ColumnEdges })
            : JsonConvert.SerializeObject(new { region.Kind, region.RowEdges });

        // 當次自動選取條件只追加至自動區域；手動的既有字串與磁碟路徑保持原樣。
        private static string AutomaticPolicyContext(TranslationRegion region) => region?.AutomaticallyDetected == true
            ? "\nautomatic-region-v1:" + region.AutomaticCachePolicy : "";

        // 2026-10-03 Steve Peng：原本所有區域都放進同一 hash，新增區域會使舊快取無法命中。
        // 共用條件只含翻譯語言、提示與模型；本區的辨識與列槽設定單獨計算，不受其他區域影響。
        private string ContextFor(TranslationRegion region)
        {
            if (!perRegion && region?.AutomaticallyDetected != true) return context;
            if (region == null) throw new ArgumentNullException(nameof(region));
            // 外框／頭像／游標位置不改變譯文；只保留區域種類和選項順序，內容另由文字特徵嚴格比對。
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((region.DetectorTextAreas == null ? "text-groups-v2\n" : "detector-groups-v1:" + TextRegionDetector.ModelHash + "\n") + context + "\n" +
                LayoutContext(region) + AutomaticPolicyContext(region))));
        }

        private string SourceContextFor(TranslationRegion region, bool legacyColumnGeometry=false)
        {
            if (!perRegion && region?.AutomaticallyDetected!=true) return context;
            var shape=new {region.Kind,ReplyCount=TextRegionMap.ReplyCount(region,region.DetectorTextAreas),Policy=SourcePolicyFor(region)};
            string layout=region.ColumnEdges?.Count>2
                ? legacyColumnGeometry
                    ? JsonConvert.SerializeObject(new {shape.Kind,shape.ReplyCount,shape.Policy,region.ColumnEdges})
                    : JsonConvert.SerializeObject(new {shape.Kind,shape.ReplyCount,shape.Policy,ColumnCount=region.ColumnEdges.Count-1})
                : JsonConvert.SerializeObject(shape);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("source-row-content-v2:"+
                TextRegionDetector.ModelHash+"\n"+context+"\n"+layout)));
        }

        // 游標輪廓可在相同非文字排除設定下重驗證；變更排除範圍不能把舊完整譯文當成新裁切結果。
        // 2026-10-18 Steve Peng：自動取樣底色原隨框邊界微變而改寫來源契約，造成同版撤譯重送。
        // 自動底色只供當次分析與顯示，不參與設定身份；手動設定的序列化內容維持原樣。
        internal static string SourcePolicyFor(TranslationRegion region) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonConvert.SerializeObject(new{region.IgnoreAreas,region.CursorWidth,PanelColorArgb=region.AutomaticallyDetected?0:region.RegisteredPanelColorArgb??region.PanelColorArgb,region.BackgroundTolerance,region.MinimumBackgroundFraction}) +
            // 2026-11-03 Steve Peng：來源 RGB 與實際上傳灰階是不同身分；舊 RGB 送圖紀錄保留但不命中新契約。
            "\npanel-boundaries-v215\nsource-original-rgb-v1\nupload-gray-png-original-size-rgb77-150-29-round128-v1\nsource-qualification-v1:"+(region.UnconfirmedSourceAreas?.Count>0?"pending":"confirmed") +
            (region.Kind==RegionKind.Menu?"\nmenu-validated-items-v2":"") +
            (region.ShopItemNames?"\n"+MenuTranslation.ShopItemPromptVersion:"") +
            (region.AssociatedNameOnly?"\nassociated-name-unit-v1":"") +
            // 2026-11-05 Steve Peng：整段送圖不可沿用舊逐行翻譯快取；舊紀錄保留，選單契約不變。
            (region.Kind==RegionKind.Dialogue?"\ndialogue-whole-image-graphics-allowed-v1":"") +
            (region.ManualSourceBounds.HasValue?"\nmanual-source:"+JsonConvert.SerializeObject(region.ManualSourceBounds.Value):"") +
            (region.ManualSourceFragments?.Count>0?"\nmanual-source-fragments-v1:"+JsonConvert.SerializeObject(region.ManualSourceFragments):"") +
            // 2026-10-31 Steve Peng：登錄對話的前置圖形來源契約變更，舊裁圖不可沿用；舊檔保留，選單不受影響。
            (region.Kind==RegionKind.Dialogue&&!region.AutomaticallyDetected&&region.BorderTemplate.Length>0?"\ndialogue-source-graphics-v223":"") +
            (region.GraphicPolicy == null ? "" : "\ngraphic-v1:" + region.GraphicPolicy) + AutomaticPolicyContext(region))));

        private static string SourceKey(string ink,string mapping) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ink+"\n"+mapping)));

        private string ShapeContextFor(TranslationRegion region)
            => !perRegion && region?.AutomaticallyDetected != true ? context : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("shape-v1\n" + context + "\n" +
                LayoutContext(region) + AutomaticPolicyContext(region))));

        private string PreviousContextFor(TranslationRegion region)
        {
            if (!perRegion && region?.AutomaticallyDetected != true) return context;
            if (region == null) throw new ArgumentNullException(nameof(region));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context + "\n" + JsonConvert.SerializeObject(new
            {
                region.Kind, region.IgnoreAreas, region.RowEdges, region.CursorWidth, region.PanelColorArgb,
                region.BackgroundTolerance, region.MinimumBackgroundFraction, region.TextBounds, region.BorderTemplate
            }) + (region.ColumnEdges?.Count > 2 ? "\ncolumns:" + JsonConvert.SerializeObject(region.ColumnEdges) : "") +
                AutomaticPolicyContext(region))));
        }

        private string RecordPath(string regionId, string hash, string scope) => Path.Combine(folder, scope + "-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(regionId + "\n" + hash))) + ".json");

        private static AutoTranslationController.CacheItem ReadRecord(string path)
        {
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("快取紀錄過大。");
            var serializer = JsonSerializer.Create(new JsonSerializerSettings { MaxDepth = 16, MissingMemberHandling = MissingMemberHandling.Error });
            var json = JsonConvert.DeserializeObject<Newtonsoft.Json.Linq.JObject>(File.ReadAllText(path),
                new JsonSerializerSettings { MaxDepth = 16, DateParseHandling = DateParseHandling.None });
            var savedAreas = json?["TranslationAreas"];
            var savedMetrics = json?["LlmMetrics"];
            json?.Remove("TranslationAreas"); json?.Remove("LlmMetrics");
            var record = json?.ToObject<AutoTranslationController.CacheItem>(serializer);
            var feature = record?.Feature;
            foreach(var hash in new[]{record?.SourceInk,record?.SourceMapping,record?.SourcePolicy})
                if(hash!=null&&(hash.Length!=64||hash.Any(c=>!Uri.IsHexDigit(c))))throw new InvalidDataException("快取來源證據無效。");
            if (feature?.ExactContentHash != null && (feature.ExactContentHash.Length != 64 || feature.ExactContentHash.Any(c => !Uri.IsHexDigit(c))))
                throw new InvalidDataException("快取原圖特徵無效。");
            if (record?.Version != 1 || feature == null || feature.Width < 1 || feature.Width > 960 || feature.Height < 1 || feature.Height > 512 ||
                feature.Pixels == null || feature.Pixels.Length != feature.Width * feature.Height || !feature.HasText || feature.Pixels.Any(p => p > 1) ||
                feature.Hash != Convert.ToHexString(SHA256.HashData(feature.Pixels)) || record.Context == null || record.Context.Length != 64 ||
                record.Context.Any(c => !Uri.IsHexDigit(c)) || string.IsNullOrWhiteSpace(record.RegionId) || record.RegionId.Length > 100 ||
                record.RegionName == null || record.RegionName.Length > 80 || record.Lines == null || record.Lines.Count < 1 || record.Lines.Count > (record.Kind==RegionKind.Menu?100:24) ||
                record.Lines.Any(s => s == null || s.Length > 32000) || record.ProviderName?.Length > 256 || record.ModelName?.Length > 256)
                throw new InvalidDataException("快取紀錄無效。");
            // 舊紀錄沒有人工欄位時仍可讀；有人工來源時必須同時具有原回覆及有效修訂資訊。
            if (record.TranslationOrigin is not (null or "llm" or "human") || record.HumanRevision < 0 || record.HumanRevision == int.MaxValue ||
                record.OriginalLlmLines != null && (record.OriginalLlmLines.Count != record.Lines.Count ||
                    record.OriginalLlmLines.Any(line => line == null || line.Length > 32000)) ||
                record.TranslationOrigin == "human" && (record.OriginalLlmLines == null || record.HumanRevision < 1 || !record.HumanUpdatedAt.HasValue) ||
                record.TranslationOrigin != "human" && (record.HumanRevision != 0 || record.HumanUpdatedAt.HasValue ||
                    record.OriginalLlmLines != null || record.OriginalLlmPanelParts != null))
                throw new InvalidDataException("快取人工譯文來源無效。");
            if (record.OriginalLlmPanelParts != null)
            {
                if (record.OriginalLlmLines == null || record.OriginalLlmPanelParts.Count is < 2 or > 576 ||
                    record.OriginalLlmPanelParts.Any(part => part == null || part.Row < 0 || part.Row >= record.OriginalLlmLines.Count ||
                        part.Text == null || part.Text.Length > 32000 || part.Area.IsEmpty))
                    throw new InvalidDataException("快取原始 LLM 面板資料無效。");
                foreach (var part in record.OriginalLlmPanelParts) ProfileGeometry.ValidateRelative(part.Area);
                foreach (var group in record.OriginalLlmPanelParts.GroupBy(part => part.Row))
                    if (string.Join("\n", group.Where(part => !string.IsNullOrWhiteSpace(part.Text)).Select(part => part.Text)) !=
                        (string.IsNullOrWhiteSpace(record.OriginalLlmLines[group.Key]) ? "" : record.OriginalLlmLines[group.Key]))
                        throw new InvalidDataException("快取原始 LLM 面板譯文不符。");
            }
            if (feature.TextAreas != null)
            {
                if (feature.TextAreas.Count < 1 || feature.TextAreas.Count > (record.Kind==RegionKind.Menu?100:24)) throw new InvalidDataException("快取文字群數量無效。");
                foreach (var area in feature.TextAreas) ProfileGeometry.ValidateRelative(area);
                if (record.TextAreas != null && !TextRegionMap.SameAreas(record.TextAreas, feature.TextAreas))
                    throw new InvalidDataException("快取文字群位置不符。");
            }
            if (record.ColumnEdges != null && (record.ColumnEdges.Count < 2 || record.ColumnEdges.Count > 11 ||
                record.ColumnEdges[0] != 0 || record.ColumnEdges[record.ColumnEdges.Count - 1] != 1 ||
                record.ColumnEdges.Where((n, i) => !float.IsFinite(n) || i > 0 && n <= record.ColumnEdges[i - 1]).Any()))
                throw new InvalidDataException("快取選單欄界無效。");
            // 2026-10-24 Steve Peng：分片位置也是快取輸入；損毀紀錄在讀取邊界作 miss，避免到浮窗才停監看。
            if(record.PanelParts!=null)
            {
                if(record.PanelParts.Count<2||record.PanelParts.Count>24*24||record.PanelParts.Any(part=>part==null||
                    part.Row<0||part.Row>=record.Lines.Count||part.Text==null||part.Text.Length>32000||part.Area.IsEmpty))
                    throw new InvalidDataException("快取面板資料無效。");
                foreach(var part in record.PanelParts)ProfileGeometry.ValidateRelative(part.Area);
                foreach(var group in record.PanelParts.GroupBy(part=>part.Row))
                    if(string.Join("\n",group.Where(part=>!string.IsNullOrWhiteSpace(part.Text)).Select(part=>part.Text))!=
                        (string.IsNullOrWhiteSpace(record.Lines[group.Key])?"":record.Lines[group.Key]))
                        throw new InvalidDataException("快取面板譯文不符。");
                if(Enumerable.Range(0,record.Lines.Count).Any(row=>!string.IsNullOrWhiteSpace(record.Lines[row])&&
                    !record.PanelParts.Any(part=>part.Row==row)))throw new InvalidDataException("快取面板譯文不完整。");
            }
            // 2026-10-11 Steve Peng：原本磁碟讀回直接採用額外排版資料，損毀數值可能使位置／字型計算失敗。
            // 額外欄位分開解析及驗證；無效只捨棄位置或字高，不影響已驗證譯文與既有 Feature。
            try
            {
                var areas = savedAreas?.ToObject<IReadOnlyList<RectangleF>>(serializer);
                if (areas?.Count == record.Lines.Count)
                {
                    foreach (var area in areas) ProfileGeometry.ValidateRelative(area);
                    record.TranslationAreas = areas;
                }
            }
            catch (JsonException) { } catch (ArgumentException) { }
            try
            {
                var metrics = savedMetrics?.ToObject<SourceTextMetrics>(serializer);
                bool valid = metrics?.Version == 1 && metrics.SourceWidth > 0 && metrics.SourceHeight > 0 &&
                    float.IsFinite(metrics.Confidence) && metrics.Confidence >= 0 && metrics.Confidence <= 1 &&
                    metrics.VisibleGlyphHeights?.Count == record.Lines.Count && metrics.LinePitches?.Count == record.Lines.Count;
                for (int i = 0; valid && i < record.Lines.Count; i++)
                {
                    float height = metrics.VisibleGlyphHeights[i], pitch = metrics.LinePitches[i];
                    valid = float.IsFinite(height) && height >= 0 && height <= metrics.SourceHeight &&
                        float.IsFinite(pitch) && pitch >= 0 && pitch <= metrics.SourceHeight && (pitch == 0 || pitch >= height);
                }
                if (valid) record.LlmMetrics = metrics;
            }
            catch (JsonException) { } catch (ArgumentException) { }
            record.RecordPath = Path.GetFullPath(path);
            record.ImagePath = Path.ChangeExtension(record.RecordPath, ".png");
            return record;
        }
    }
}
