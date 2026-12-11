using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator
{
    // 2026-11-02 Steve Peng：原流程只有正式分群，缺少 v0.3 S3/S4 可追查的幾何對照。
    // 本階段只計算座標與固定權重支持分；不持有 Bitmap、不改 Region、送圖或回貼。
    internal static class RegionGeometryDiagnostics
    {
        internal sealed record Feature(string Name, double Weight, double? Value, string Reason,
            long SourceFrameId, double CostMs)
        {
            public bool Available => Value.HasValue;
        }
        internal sealed record Score(string ScoreRoute, Feature[] Features)
        {
            public double Value => Features.Sum(f => f.Weight * (f.Value ?? 0));
            public double LowerBound => Value + Features.Where(f => !f.Available && f.Weight < 0).Sum(f => f.Weight);
            public double UpperBound => Value + Features.Where(f => !f.Available && f.Weight > 0).Sum(f => f.Weight);
            public string Status => Features.All(f => f.Available) ? "Complete" : "Incomplete";
        }
        internal sealed record Candidate(int CandidateId, Rectangle Bounds, float DetectorScore,
            float MinimumScore, string Disposition, string Reason, int? LineId, Score TextSupport);
        internal sealed record Join(int LeftId, int RightId, Score Support, bool ProposedMerge, string Reason);
        internal sealed record Line(int LineId, int ColumnId, int ItemId, Rectangle Bounds, int[] CandidateIds)
        {
            internal Rectangle? VerticalAnchor { get; init; }
            public Rectangle AnchorBounds => VerticalAnchor is { } band
                ? Rectangle.FromLTRB(Bounds.Left, band.Top, Bounds.Right, band.Bottom)
                : Bounds;
            public string ItemStatus => "Provisional_geometry_line_not_verified_complete_menu_item";
        }
        internal sealed record Region(string RegionId, Rectangle Bounds, bool ManualOverride, string GeometrySource,
            Candidate[] Candidates, Join[] Joins, Line[] Lines, Score Dialogue, Score Menu,
            string ProposedKind, string Decision, string Reason, bool AcceptedSourcesCovered,
            int ConfiguredColumns, int ConfiguredRows, double ElapsedMs)
        {
            public string CoverageScope => "geometry_lines_only_not_upload_crop_or_semantic_recall";
            public string MenuItemEvidence => "NOT_VERIFIED_complete_items_require_independent_review";
        }
        internal sealed record Observation(long SourceFrameId, string DetectorGeometrySource,
            Region[] Regions, Candidate[] UnassignedCandidates, double ElapsedMs);

        internal static double Near(double distance, double accept, double reject)
        {
            if (!double.IsFinite(distance) || distance < 0 || !double.IsFinite(accept) ||
                !double.IsFinite(reject) || accept < 0 || reject <= accept) throw new ArgumentOutOfRangeException(nameof(distance));
            return distance <= accept ? 1 : distance >= reject ? 0 : (reject - distance) / (reject - accept);
        }

        private static double Median(IEnumerable<double> values)
        {
            var ordered = values.Order().ToArray();
            return ordered.Length == 0 ? 0 : (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
        }
        private static Feature Measure(string name, double weight, Func<double?> read, string reason, long frameId)
        {
            long start = Stopwatch.GetTimestamp();
            double? value = read();
            if (value.HasValue && (!double.IsFinite(value.Value) || value < 0 || value > 1))
                throw new InvalidOperationException("geometry feature outside 0..1: " + name);
            return new(name, weight, value, reason, frameId, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        private static bool Valid(DetectedText d, Rectangle viewport) => d != null &&
            float.IsFinite(d.Score) && float.IsFinite(d.MinimumScore) && d.Score >= 0 && d.Score <= 1 &&
            d.MinimumScore >= 0 && d.MinimumScore <= 1 && d.Bounds.Width > 0 && d.Bounds.Height > 0 && viewport.Contains(d.Bounds);

        // 功能：由當幀既有模型框與已建立 Region 產生 S3/S4 診斷，保留每個候選的去向。
        // 輸入尺寸、FrameId、模型結果及手動／自動區域；輸出幾何觀察。不縮框、不讀像素、不呼叫補充模型。
        // previous 只可在 detector 確認來源未變、RegionId 及候選幾何相同時維持先前已確認類型。
        internal static Observation Analyze(Size size, long frameId, IReadOnlyList<DetectedText> detections,
            IReadOnlyList<TranslationRegion> regions, Observation previous = null, bool sourceUnchanged = false)
        {
            if (size.Width <= 0 || size.Height <= 0 || frameId <= 0) throw new ArgumentOutOfRangeException(nameof(size));
            long start = Stopwatch.GetTimestamp();
            var viewport = new Rectangle(Point.Empty, size);
            var entries = (detections ?? Array.Empty<DetectedText>()).Select((d, i) => (Detection: d, Id: i + 1)).ToArray();
            var available = regions.Where(r => r != null && r.Enabled).Select(r =>
                (Region: r, Bounds: ProfileGeometry.ToScreen(r.Bounds, viewport))).Where(r =>
                    r.Bounds.Width > 0 && r.Bounds.Height > 0 && viewport.Contains(r.Bounds)).ToArray();
            var owners = new Dictionary<int, string>();
            foreach (var e in entries.Where(e => Valid(e.Detection, viewport)))
            {
                var b = e.Detection.Bounds;
                var owner = available.Where(r => r.Bounds.Contains(b.Left + b.Width / 2, b.Top + b.Height / 2) &&
                    (!(r.Region.HasAssociatedShortText || r.Region.RecoveredDetectorText.HasValue) ||
                        r.Region.DetectorSafeAreas.Any(area => ProfileGeometry.ToScreen(area, r.Bounds).Contains(r.Region.EffectiveDetectorBounds(b)))))
                    .OrderBy(r => r.Region.AutomaticallyDetected).ThenBy(r => (long)r.Bounds.Width * r.Bounds.Height).FirstOrDefault();
                if (owner.Region != null) owners[e.Id] = owner.Region.Id;
            }
            var result = available.Select(item => AnalyzeRegion(item.Region, item.Bounds,
                entries.Where(e => owners.TryGetValue(e.Id, out var owner) && owner == item.Region.Id).Select(e =>
                {
                    var box = item.Region.EffectiveDetectorBounds(e.Detection.Bounds);
                    return box == e.Detection.Bounds ? e : (new DetectedText {
                        Bounds = box, Score = e.Detection.Score, MinimumScore = e.Detection.MinimumScore }, e.Id);
                }).ToArray(),
                frameId, previous?.Regions.FirstOrDefault(p => p.RegionId == item.Region.Id),
                sourceUnchanged && previous != null && previous.SourceFrameId < frameId)).ToArray();
            var unassigned = entries.Where(e => !owners.ContainsKey(e.Id)).Select(e => new Candidate(e.Id,
                e.Detection?.Bounds ?? Rectangle.Empty, e.Detection?.Score ?? float.NaN, e.Detection?.MinimumScore ?? float.NaN,
                Valid(e.Detection, viewport) ? "Uncertain" : "Excluded",
                Valid(e.Detection, viewport) ? "no_existing_region_owner_retained" : "invalid_geometry_or_score", null, null)).ToArray();
            return new(frameId, detections == null ? "UNKNOWN_detector_not_requested" :
                sourceUnchanged ? "reused_detector_result" : "current_detector_result", result, unassigned,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        // 暫不納入指標候選並以原公式評分。呼叫端須確認同幀圖元及全文範圍，才可採用結果。
        internal static Region WithoutSelectorCandidate(Region original, TranslationRegion region, int candidateId, long frameId) =>
            AnalyzeRegion(region, original.Bounds, original.Candidates.Where(candidate => candidate.CandidateId != candidateId)
                .Select(candidate => (new DetectedText { Bounds = candidate.Bounds, Score = candidate.DetectorScore, MinimumScore = candidate.MinimumScore },
                    candidate.CandidateId)).ToArray(), frameId, null, false);

        // 保留偵測框及原 ID。上游已從同幀像素驗證所有筆畫的歸屬，因此分類只重新量已確認的項目框。
        internal static Region WithConfirmedMenuItems(Region original, Rectangle[] items,
            IReadOnlyDictionary<int, int[]> owners, long frameId)
        {
            int rows = items.Length / 2;
            var lines = items.Select((item, i) => new Line(i + 1, i / rows + 1, i % rows + 1, item,
                owners.Where(owner => owner.Value.Contains(i)).Select(owner => owner.Key).ToArray()))
                .Where(line=>!line.Bounds.IsEmpty).ToArray();
            var candidates = original.Candidates.Select(candidate => owners.TryGetValue(candidate.CandidateId, out int[] slots)
                ? candidate with { LineId = slots.Length == 1 ? slots[0] + 1 : null,
                    Disposition = "PixelMapped", Reason = "complete_item_ink_verified" }
                : candidate.LineId.HasValue ? candidate with { LineId = null, Disposition = "Excluded", Reason = "confirmed_selector" }
                : candidate).ToArray();
            var menu = MeasureMenu(lines, frameId);
            return original with { Candidates = candidates, Lines = lines, Menu = menu, GeometrySource = "current_frame_menu_ink" };
        }

        // 上游已核對裁切差集與游標。只重算分類分數，候選與全幀座標仍保留來源稽核。
        internal static Region WithVerifiedSelectorRows(Region original, IReadOnlyList<Rectangle> items, long frameId)
        {
            var lines = original.Lines.Select((line, index) =>
            {
                var item = items[index];
                var anchor = line.VerticalAnchor;
                if (anchor.HasValue)
                {
                    var band = anchor.Value;
                    band.Offset(item.Left - line.Bounds.Left, item.Top - line.Bounds.Top);
                    anchor = band;
                }
                return line with { Bounds = item, VerticalAnchor = anchor };
            }).ToArray();
            return original with { Menu = MeasureMenu(lines, frameId) };
        }

        private static Score MeasureMenu(Line[] lines, long frameId)
        {
            var heights = lines.Select(line => (double)line.AnchorBounds.Height).ToArray();
            var gaps = lines.GroupBy(line => line.ColumnId).SelectMany(column =>
                column.Zip(column.Skip(1), (a, b) => (double)b.AnchorBounds.Top - a.AnchorBounds.Bottom)).ToArray();
            double height = Median(heights);
            var alignment = ColumnAlignment(lines, height);
            return MeasureMenu(alignment, heights, height, gaps, frameId);
        }

        private static double? ColumnAlignment(Line[] lines, double height) =>
            lines.Length >= 2 && height > 0 ? lines.GroupBy(line => line.ColumnId).Average(column =>
                Near(column.Average(line => Math.Abs(line.Bounds.Left - Median(column.Select(item => (double)item.Bounds.Left)))) / height, .1, .5)) : null;

        private static Score MeasureMenu(double? alignment, double[] heights, double height, double[] gaps, long frameId)
        {
            return new Score("MenuGeometry", new[] {
                Measure("column_start",30,()=>alignment,"within_column_start_deviation",frameId),
                Measure("item_height",25,()=>heights.Length>=2&&height>0?Near(heights.Average(x=>Math.Abs(x-height))/height,.1,.5):null,
                    "proposed_line_geometry_complete_menu_items_not_verified",frameId),
                Measure("regular_item_spacing",25,()=>gaps.Length>=2&&height>0?Near(gaps.Average(x=>Math.Abs(x-Median(gaps)))/height,.1,.5):null,
                    "needs_two_observed_gaps_not_one_assumed_regular_gap",frameId),
                Measure("selection_indicator",20,()=>null,"UNKNOWN_selection_indicator_not_evaluated_in_stage2",frameId) });
        }

        // 2026-11-20 Steve Peng：同幀分組已證實各欄位的來源畫權。只有每框各自落在互不相交的
        // 安全範圍才共用正文基線；多個短欄仍保留各自原子，不把分隔與重疊列入正文。
        private static bool IsVerifiedAssociatedRow(TranslationRegion region, Rectangle bounds, Rectangle[] boxes)
        {
            if (!region.AutomaticallyDetected || !region.TextOnlyDetection || !region.HasAssociatedShortText ||
                region.DetectorSafeAreas is not { Count: >= 2 } areas || region.UnconfirmedSourceAreas?.Count > 0 ||
                boxes.Length != areas.Count) return false;
            var fields = areas.Select(area => ProfileGeometry.ToScreen(area, bounds)).ToArray();
            for (int i = 0; i < fields.Length; i++)
                if (!fields[i].Contains(boxes[i]) || i > 0 && fields[i - 1].Right > fields[i].Left) return false;
            return true;
        }

        private static Region AnalyzeRegion(TranslationRegion region, Rectangle bounds,
            (DetectedText Detection, int Id)[] entries, long frameId, Region previous, bool sourceUnchanged)
        {
            long start = Stopwatch.GetTimestamp();
            bool manual = !region.AutomaticallyDetected;
            Feature F(string name, double weight, Func<double?> read, string why) => Measure(name, weight, read, why, frameId);
            var accepted = entries.Where(e => e.Detection.Score >= e.Detection.MinimumScore).ToArray();
            bool verifiedAssociatedRow = region.HasAssociatedShortText && IsVerifiedAssociatedRow(region, bounds,
                accepted.Select(entry => entry.Detection.Bounds).OrderBy(box => box.Left).ToArray());
            double height = Median(accepted.Select(e => (double)e.Detection.Bounds.Height));
            var joins = new List<Join>();
            var lines = new List<Line>();
            var gutters = new List<int>();
            // 只把整段留白且兩側各至少兩行的幾何視為欄界支持；不足時保留未知，不猜固定欄數。
            var intervals = new List<List<Rectangle>>();
            foreach (var box in accepted.Select(e => e.Detection.Bounds).OrderBy(b => b.Left))
            {
                if (intervals.Count == 0 || box.Left > intervals[^1].Max(b => b.Right)) intervals.Add(new() { box });
                else intervals[^1].Add(box);
            }
            for (int i = 1; i < intervals.Count; i++)
            {
                var left = intervals.Take(i).SelectMany(c => c).ToArray();
                var right = intervals.Skip(i).SelectMany(c => c).ToArray();
                int edge = left.Max(b => b.Right), next = right.Min(b => b.Left);
                // 游標可能讓其中一列的偵測框侵入留白。仍要求全區不相交，並以其他對齊列確認欄界。
                var repeatedGaps=left.Select(a=>right.Where(b=>Math.Abs(a.Top+a.Height*.5-b.Top-b.Height*.5)<=height*.4)
                    .Select(b=>b.Left-a.Right).DefaultIfEmpty(0).Max()).Where(gap=>gap>=height*.5).Count();
                if ((next - edge >= height * .5 || repeatedGaps>=3) && left.Any(a => left.Any(b => b.Top >= a.Bottom)) &&
                    right.Any(a => right.Any(b => b.Top >= a.Bottom))) gutters.Add((edge + next) / 2);
            }
            int Column(Rectangle b) => gutters.Count(g => b.Left + b.Width / 2 > g) + 1;
            // 相鄰垂直行帶內只比較左右近鄰；固定中位基線，避免 A-B-C 逐次漂移成跨行或跨欄鏈。
            var bands = new List<List<(DetectedText Detection, int Id)>>();
            var active = new List<List<(DetectedText Detection, int Id)>>();
            foreach (var entry in accepted.OrderBy(e => e.Detection.Bounds.Top).ThenBy(e => e.Detection.Bounds.Left))
            {
                var box = entry.Detection.Bounds;
                active.RemoveAll(b => b.Max(e => e.Detection.Bounds.Bottom) + height < box.Top);
                var band = active.Where(b => verifiedAssociatedRow ||
                        Math.Abs(Median(b.Select(e => (double)e.Detection.Bounds.Bottom)) - box.Bottom) <= height * .5 &&
                        Near(Math.Abs(Median(b.Select(e => (double)e.Detection.Bounds.Height)) - box.Height) / height, .15, .6) > 0)
                    .OrderBy(b => Math.Abs(Median(b.Select(e => (double)e.Detection.Bounds.Bottom)) - box.Bottom)).FirstOrDefault();
                if (band == null) { band = new(); bands.Add(band); active.Add(band); }
                band.Add(entry);
            }
            foreach (var band in bands)
            {
                var current = new List<(DetectedText Detection, int Id)>();
                Rectangle? verticalAnchor = null;
                void Emit()
                {
                    if (current.Count == 0) return;
                    var box = current.Select(e => e.Detection.Bounds).Aggregate(Rectangle.Union);
                    int column = Column(box);
                    lines.Add(new(lines.Count + 1, column, lines.Count(l => l.ColumnId == column) + 1,
                        box, current.Select(e => e.Id).ToArray()) { VerticalAnchor = verticalAnchor });
                    current.Clear();
                    verticalAnchor = null;
                }
                var orderedBand = band.OrderBy(e => e.Detection.Bounds.Left).ToArray();
                // 2026-11-07 Steve Peng：短碎框橫跨兩個正文框時，先讓正文套用既有同行條件。
                // 只有同一條已合併行完整包含碎框才附回；欄界或未合併的來源不丟失。
                int firstBandLine = lines.Count;
                var bridges = Enumerable.Range(1, Math.Max(0, orderedBand.Length - 2)).Where(i =>
                {
                    var a = orderedBand[i - 1].Detection.Bounds;
                    var b = orderedBand[i].Detection.Bounds;
                    var c = orderedBand[i + 1].Detection.Bounds;
                    return b.Height < height * .55 && Math.Min(a.Height, c.Height) >= height * .75 &&
                        Column(a) == Column(c) && a.IntersectsWith(b) && c.IntersectsWith(b) &&
                        Rectangle.Union(a, c).Contains(b);
                }).Select(i => orderedBand[i]).ToArray();
                foreach (var entry in orderedBand.Except(bridges))
                {
                    if (current.Count > 0)
                    {
                        var left = current[^1]; var a = left.Detection.Bounds; var b = entry.Detection.Bounds;
                        bool cross = Column(a) != Column(b);
                        double baseline = Near(Math.Abs(Median(current.Select(e => (double)e.Detection.Bounds.Bottom)) - b.Bottom) / height, .1, .5);
                        double compatible = Near(Math.Abs(a.Height - b.Height) / height, .15, .6);
                        double gap = Near(Math.Max(0, b.Left - a.Right) / height, .25, 1.5);
                        var score = new Score("JoinGeometry", new[] {
                            F("baseline_close",40,()=>baseline,"median_line_height_normalized"),
                            F("height_compatible",30,()=>compatible,"median_line_height_normalized"),
                            F("horizontal_gap",30,()=>gap,"median_line_height_normalized"),
                            F("known_cross_boundary",-60,()=>gutters.Count>0?(cross?1:0):null,
                                gutters.Count>0?"repeated_rows_and_empty_gutter":"UNKNOWN_panel_and_column_boundary") });
                        // 2026-11-18 Steve Peng：原欄距分數把已證實同列的兩個來源拆開，後段無法選用。
                        // 僅使用本幀已接收的兩個原子。行帶保留原正文高度，送出與繪製仍受各自來源框限制。
                        bool associated = region.HasAssociatedShortText && !cross && (verifiedAssociatedRow ||
                            accepted.Length == 2 && current.Count == 1 && baseline > 0 && compatible > 0);
                        bool merge = associated || !cross && baseline > 0 && compatible > 0 && gap > 0 && score.Value >= 80;
                        if (associated) verticalAnchor ??= a;
                        joins.Add(new(left.Id, entry.Id, score, merge, cross ? "split_supported_column_gutter" :
                            associated ? "joined_supported_short_text" :
                            merge ? "geometry_neighbour_proposal_boundary_not_fully_verified" : "split_geometry_support_insufficient"));
                        // 2026-11-13 Steve Peng：短重疊尾框與本列中心吻合時，沿用原 80 分及行高支持。
                        // 和原高尾框分支一樣，合併保留兩框的完整像素範圍，行帶只供評分及排列。
                        if (!merge && !cross && baseline > 0 && compatible > 0 && gap == 1 &&
                            entry.Id == orderedBand.Last(item => Column(item.Detection.Bounds) == Column(b)).Id)
                        {
                            var anchor = current.Select(item => item.Detection.Bounds).Aggregate(Rectangle.Union);
                            double centerDistance = Math.Abs(anchor.Top + anchor.Height * .5 - b.Top - b.Height * .5) / height;
                            bool tallTail = current.Count > 1 && b.Height > anchor.Height && b.Width < anchor.Width &&
                                b.Left >= anchor.Right && b.Top <= anchor.Top && b.Bottom >= anchor.Bottom &&
                                !gutters.Any(gutter => gutter > anchor.Left && gutter < b.Right);
                            bool overlappingTail = !manual && gutters.Count == 0 && b.Height < a.Height && b.Width < a.Width &&
                                a.IntersectsWith(b) && b.Top >= a.Top && b.Bottom <= a.Bottom;
                            if ((tallTail || overlappingTail) && centerDistance <= .1)
                            {
                                var centerSupport = new Score("JoinGeometryCenteredTail", score.Features.Select(feature =>
                                    feature.Name == "baseline_close"
                                        ? F("center_close", feature.Weight, () => Near(centerDistance, .1, .5),
                                            overlappingTail ? "overlapping_tail_within_established_row_band" :
                                                "adjacent_tail_covers_established_row_band")
                                        : feature).ToArray());
                                merge = centerSupport.Value >= 80;
                                joins.Add(new(left.Id, entry.Id, centerSupport, merge, merge
                                    ? overlappingTail ? "joined_centered_overlapping_tail" : "joined_centered_tall_tail"
                                    : "split_centered_tail_support_insufficient"));
                                if (merge) verticalAnchor = anchor;
                            }
                        }
                        if (!merge) Emit();
                    }
                    current.Add(entry);
                }
                Emit();
                foreach (var bridge in bridges)
                {
                    var box = bridge.Detection.Bounds;
                    int column = Column(box);
                    int owner = lines.FindIndex(firstBandLine, line => line.ColumnId == column && line.CandidateIds.Length > 1 &&
                        line.Bounds.Contains(box));
                    if (owner >= 0)
                        lines[owner] = lines[owner] with { CandidateIds = lines[owner].CandidateIds.Append(bridge.Id).ToArray() };
                    else
                        lines.Add(new(lines.Count + 1, column, lines.Count(line => line.ColumnId == column) + 1,
                            box, new[] { bridge.Id }));
                }
            }
            // 有欄界時可採用原重疊規則。無欄界時只合併完全包含的小框，避免吞掉相鄰文字。
            // 2026-11-20 Steve Peng：同列多個碎框可壓低群組中位字高。已成立的單欄正文有兩個橫向
            // 錨點夾住碎框時，改採該行的字高佐證。仍保留碎框及原始來源範圍。
            bool ShortWithin(Line fragment, Line body)
            {
                if (fragment.Bounds.Height < height * .55) return true;
                if (manual || !region.TextOnlyDetection || gutters.Count != 0 || fragment.CandidateIds.Length != 1 ||
                    fragment.Bounds.Height >= body.AnchorBounds.Height * .55) return false;
                var touching = accepted.Where(entry => body.CandidateIds.Contains(entry.Id))
                    .Select(entry => entry.Detection.Bounds)
                    .Where(atom => atom.Height >= body.AnchorBounds.Height * .75 && atom.IntersectsWith(fragment.Bounds)).ToArray();
                return touching.Any(atom => atom.Left < fragment.Bounds.Left) &&
                    touching.Any(atom => atom.Left >= fragment.Bounds.Left && atom.Right > fragment.Bounds.Right);
            }
            foreach(var fragment in lines.Where(line=>line.Bounds.Height<height*.55 ||
                !manual && region.TextOnlyDetection && gutters.Count==0 && line.CandidateIds.Length==1).ToArray())
            {
                var owners=lines.Where(line=>line.ColumnId==fragment.ColumnId&&line.Bounds.Height>=height*.75&&
                    (gutters.Count>0?line.Bounds.IntersectsWith(fragment.Bounds):line.Bounds.Contains(fragment.Bounds))&&
                    ShortWithin(fragment,line)&&
                    Math.Abs(line.Bounds.Top+line.Bounds.Height*.5-fragment.Bounds.Top-fragment.Bounds.Height*.5)<=height*.4).ToArray();
                if(owners.Length!=1)continue;
                var owner=owners[0];
                lines[lines.IndexOf(owner)]=owner with {Bounds=Rectangle.Union(owner.Bounds,fragment.Bounds),
                    CandidateIds=owner.CandidateIds.Concat(fragment.CandidateIds).ToArray()};
                lines.Remove(fragment);
            }
            var ordered = lines.OrderBy(l => l.ColumnId).ThenBy(l => l.AnchorBounds.Top).ThenBy(l => l.Bounds.Left).ToArray();
            // 已接受來源的完整矩形必須包含於其對應行，不用全圖聯集，也不裁掉淡字或標點外緣。
            bool covered = accepted.All(e => ordered.Any(l => l.CandidateIds.Contains(e.Id) && l.Bounds.Contains(e.Detection.Bounds)));
            var candidates = entries.Select(e => {
                var line = ordered.FirstOrDefault(l => l.CandidateIds.Contains(e.Id));
                var evidence = joins.Where(j => j.ProposedMerge && line?.CandidateIds.Contains(j.LeftId) == true &&
                    line.CandidateIds.Contains(j.RightId)).ToArray();
                var support = new Score(line?.CandidateIds.Length > 1 ? "TextLineGeometry" : "SingleCandidate", new[] {
                    F("detector_score",75,()=>e.Detection.Score,"original_model_score_not_accuracy"),
                    F("same_line_geometry",25,()=>evidence.Length>0?evidence.Average(j=>j.Support.Value/100):null,
                        evidence.Length>0?"adjacent_join_support":"no_same_line_neighbour_single_candidate_retained") });
                bool boundaryVerified = evidence.Length>0 && evidence.All(j=>j.Support.Status=="Complete");
                return new Candidate(e.Id,e.Detection.Bounds,e.Detection.Score,e.Detection.MinimumScore,
                    line == null ? "Excluded" : boundaryVerified ? "Kept" : "Uncertain",
                    line == null ? "below_original_detector_minimum" : line.CandidateIds.Length > 1 ?
                        "geometry_join_proposal_boundary_not_fully_verified" : "single_candidate_retained",line?.LineId,support);
            }).ToArray();
            var heights = ordered.Select(l => (double)l.AnchorBounds.Height).ToArray();
            var gaps = ordered.GroupBy(l => l.ColumnId).SelectMany(c =>
                c.Zip(c.Skip(1), (a,b) => (double)b.AnchorBounds.Top-a.AnchorBounds.Bottom)).ToArray();
            double h = Median(heights);
            double? alignment = ColumnAlignment(ordered, h);
            bool same = sourceUnchanged && previous?.Bounds == bounds && previous.Candidates.Select(c=>c.Bounds)
                .SequenceEqual(candidates.Select(c=>c.Bounds));
            bool confirmedDialogue = same && previous.ProposedKind == "Dialogue" && previous.Decision is "GeometryFast" or "RetainedValidType";
            var dialogue = new Score("DialogueGeometry", new[] {
                F("paragraph_start",35,()=>alignment,"within_column_start_deviation"),
                F("line_pitch_wrap",30,()=>gaps.Length>0&&h>0?gaps.Average(g=>Near(Math.Max(0,g)/h,.5,1.5)):null,"needs_two_complete_lines"),
                F("layout_continuity",25,()=>gaps.Length>0&&h>0?(gutters.Count==0?gaps.Average(g=>g>=0?Near(g/h,.5,1.5):0):0):null,
                    "single_paragraph_band_with_short_final_line_allowed"),
                F("recent_confirmed_dialogue",10,()=>confirmedDialogue?1:0,confirmedDialogue?"same_valid_source_and_geometry":"no_valid_recent_dialogue") });
            var menu = MeasureMenu(alignment, heights, h, gaps, frameId);
            string kind = null, decision = "ManualRequired", reason = "type_support_incomplete_or_margin_below_12";
            if (manual) { kind=region.Kind.ToString();decision="ManualOverride";reason="existing_saved_region_kind_and_slots_no_synthetic_100"; }
            else if (ordered.Length==1) { decision="SingleCandidate";reason="single_complete_line_retained_type_not_forced"; }
            else if (dialogue.Status=="Complete" && dialogue.Value>=80 && dialogue.Value-menu.UpperBound>=12)
            { kind="Dialogue";decision="GeometryFast";reason="trial_80_threshold_and_12_margin_even_against_missing_feature_upper_bound"; }
            else if (menu.Status=="Complete" && ordered.Length>=2 && menu.Value>=80 && menu.Value-dialogue.UpperBound>=12)
            { kind="Menu";decision="GeometryFast";reason="trial_80_threshold_and_12_margin"; }
            else if (confirmedDialogue && dialogue.Value>=70)
            { kind="Dialogue";decision="RetainedValidType";reason="same_source_type_only_content_revision_stays_independent"; }
            return new(region.Id,bounds,manual,manual?"existing_manual_kind_and_layout":"existing_region_and_detector_geometry",
                candidates,joins.ToArray(),ordered,dialogue,menu,kind,decision,reason,covered,
                manual?Math.Max(0,region.ColumnEdges.Count-1):0,manual?Math.Max(0,region.RowEdges.Count-1):0,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }
}
