using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using ScreenOCRTranslator.NumericPrototype;

namespace ScreenOCRTranslator
{
    // 2026-11-23 Steve Peng：戰鬥單句原先以完整數字作快取。只對已辨讀的傷害與恢復句，
    // 以當前兩側文字及已覆核數字字形核對同一事件。數字本身沒有繪製權。
    internal static class BattleDamage
    {
        // 2026-11-28 Steve Peng：傷害數字在行尾且後文換行時，仍先走原數值保護。
        private static readonly Regex Received = new(
            @"\A[^0-9\r\n]{2,40}は[ \t]*(?<value>[0-9]{1,5})[ \t]*の[ \t\r\n]*ダメージ(?:を(?:受けた|うけた))?[.!。…]{0,3}\z",
            RegexOptions.CultureInvariant);
        private static readonly Regex Recovered = new(
            @"\A(?:[^0-9\r\n]{2,40}は[ \t]*(?<value>[0-9]{1,5})[ \t]*のHPを|[^0-9\r\n]{1,40}のHPが[ \t\r\n]*(?<value>[0-9]{1,5})[ \t]*ポイント)(?:回復|かいふく)(?:した)?[.!。…]?\z",
            RegexOptions.CultureInvariant);
        private static readonly Regex DecimalRun = new("[0-9]+", RegexOptions.CultureInvariant);
        internal sealed record Template(MonitoredRowEvidence.Source Before, MonitoredRowEvidence.Source After,
            RectangleF Panel, string Left, string Right, Glyph[] LeftGlyphs, Glyph[] RightGlyphs);
        internal sealed record Split(Rectangle Before, Rectangle Number, Rectangle After, string Value,
            Glyph[] LeftGlyphs, Glyph[] RightGlyphs);
        internal readonly record struct Glyph(Rectangle Bounds, ulong Mask);

        // 2026-11-23 Steve Peng：恢復句原本沿一般正文繪製，會擦到已辨讀的數值。
        // 只讓完整符合傷害或 HP 恢復句的單一數值進入既有筆畫查核，其他句子維持原流程。
        private static (string Value, bool Recovery) ReadValue(IReadOnlyList<string> lines)
        {
            if (lines is not [string line]) return ("", false);
            var text = line.Trim().Normalize(NormalizationForm.FormKC);
            var damage = Received.Match(text);
            if (damage.Success) return (damage.Groups["value"].Value, false);
            var recovery = Recovered.Match(text);
            return (recovery.Groups["value"].Value, recovery.Success);
        }

        internal static bool HasProtectedValue(IReadOnlyList<string> lines) => ReadValue(lines).Value.Length != 0;

        // 回覆句型未成立時，仍以當幀已覆核字形確認是否有獨立數值。
        internal static bool HasVisibleValue(MonitoredRowEvidence.Source source, IReadOnlyDictionary<string, string> glyphs) =>
            FindSplits(source, glyphs).Any();

        internal static Template Create(MonitoredRowEvidence.Source origin, IReadOnlyList<string> source,
            IReadOnlyList<string> translated, RectangleF? panel, IReadOnlyDictionary<string, string> glyphs)
        {
            if (panel is not { IsEmpty: false } position || ReplyParts(source, translated) is not { } reply) return null;
            var (value, left, right) = reply;
            var splits = FindSplits(origin, glyphs).Where(split => split.Value == value).Take(2).ToArray();
            if (splits.Length != 1) return null;
            var before = MonitoredRowEvidence.ReadVisibleField(origin, splits[0].Before);
            var after = MonitoredRowEvidence.ReadVisibleField(origin, splits[0].After);
            return before == null || after == null ? null : new(before, after, position, left, right,
                splits[0].LeftGlyphs, splits[0].RightGlyphs);
        }

        private static (string Value, string Left, string Right)? ReplyParts(IReadOnlyList<string> source,
            IReadOnlyList<string> translated)
        {
            var (value, recovery) = ReadValue(source);
            if (value.Length == 0 || translated is not [string line]) return null;
            var normalized = line.Normalize(NormalizationForm.FormKC);
            var matches = DecimalRun.Matches(normalized);
            // 只為單一已對應的阿拉伯數值切分可畫譯文，完整回覆原樣留存。
            if (matches.Count != 1 || matches[0].Value != value) return null;
            var number = matches[0];
            var left = normalized[..number.Index].Trim();
            var right = normalized[(number.Index + number.Length)..].Trim();
            if (left.Length == 0 || right.Length == 0) return null;
            if (recovery ? !normalized.Contains("HP", StringComparison.OrdinalIgnoreCase) ||
                    !(normalized.Contains("恢復", StringComparison.Ordinal) || normalized.Contains("回復", StringComparison.Ordinal))
                : !right.Contains("傷害", StringComparison.Ordinal)) return null;
            return (value, left, right);
        }

        internal static LocalDigitReader LoadWrappedDigits()
        {
            using var stream = typeof(BattleDamage).Assembly.GetManifestResourceStream("ScreenOCRTranslator.BattleDigitsB8");
            if (stream == null) return null;
            using var contents = new System.IO.MemoryStream();
            stream.CopyTo(contents);
            var bytes = contents.ToArray();
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) !=
                "69A11DDBC715097BB0A267C7EB710A24688A750B812AB0CBF399221CA1605042") return null;
            try { return new LocalDigitReader(bytes, scaleContrast: true); }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException) { return null; }
        }

        // 2026-11-28 Steve Peng：跨列傷害原先缺少數字切分便撤掉整句。
        // 兩個分離文字區沿用當幀畫權。數值所在的完整原區留給遊戲，包含相連的助詞。
        // B8 僅辨讀經當幀色界分出的數值，不從回覆找座標，也不重畫原數字。
        internal static (Split Split, string Left, string Right)? FindWrapped(MonitoredRowEvidence.Source source,
            Bitmap image, Rectangle crop, IReadOnlyList<RectangleF> confirmed, IReadOnlyList<string> original,
            IReadOnlyList<string> translated, Lazy<LocalDigitReader> digits, int tolerance)
        {
            if (original is not [string line] || !line.Contains('\n') || ReplyParts(original, translated) is not { } reply)
                return null;
            var split = ReadWrappedSplit(source, image, crop, confirmed, digits, tolerance);
            return split?.Value == reply.Value ? (split, reply.Left, reply.Right) : null;
        }

        // 2026-11-29 Steve Peng：同列細窄數值與鄰字的留白可能超過普通組字間隔。
        // 回傳當幀有原筆畫證據的局部文字。相鄰未確認字、數值及圖元均留在遊戲畫面。
        internal static (Split Split, string Left, string Right)? FindInline(MonitoredRowEvidence.Source source,
            Bitmap image, Rectangle crop, IReadOnlyList<string> original, IReadOnlyList<string> translated,
            Lazy<LocalDigitReader> digits, int tolerance)
        {
            if (source is not { Rows.Length: 1 } || image == null || crop.Size != source.Domain.Size ||
                crop.Width is < 12 or > 800 || crop.Height is < 12 or > 75 ||
                !new Rectangle(Point.Empty,image.Size).Contains(crop) || original is not [string line] ||
                line.Contains('\n') || ReplyParts(original,translated) is not { } reply ||
                digits.Value is not { } reader) return null;
            var canvas=new Rectangle(Point.Empty,crop.Size);
            using var panel=image.Clone(crop,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var pixels=new TextPanelMap(panel,tolerance);
            var background=pixels.Background(canvas);
            Color foreground=Color.Empty;
            for (int y=0;y<canvas.Height;y++)
            for (int x=0;x<canvas.Width;x++)
            {
                var color=pixels.Pixel(x,y);
                if (color==background) continue;
                if (source.Excluded[y*canvas.Width+x] || !foreground.IsEmpty && foreground!=color) return null;
                foreground=color;
            }
            if (foreground.IsEmpty) return null;

            var row=reader.ReadInlineModelCrop(panel);
            var numbers=LocalDigitReader.Readouts(row).Take(2).ToArray();
            if (numbers.Length!=1 || numbers[0].Value!=reply.Value ||
                numbers[0].Glyphs.Length!=reply.Value.Length ||
                numbers[0].Glyphs.Any(g=>g.Confidence is not >=.97f)) return null;
            var number=numbers[0];
            var before=row.Candidates.Where(g=>g.Bounds.Right<=number.Bounds.Left).ToArray();
            var after=row.Candidates.Where(g=>g.Bounds.Left>=number.Bounds.Right).Reverse().ToArray();
            Rectangle ConfirmSpan(GlyphObservation[] ordered)
            {
                var visible=ordered.TakeWhile(g=>g is {RawClass:10,Confidence:>=.90f,Separated:true}).Take(32)
                    .OrderBy(g=>g.Bounds.Left).ToArray();
                if (visible.Length<3) return Rectangle.Empty;
                var height=visible.Select(g=>g.Bounds.Height).Order().ElementAt(visible.Length/2);
                if (visible.Any(g=>g.Bounds.Height<height*.80 || g.Bounds.Height>height*1.30 ||
                    g.Bounds.Top<=0 || g.Bounds.Bottom>=canvas.Bottom) ||
                    visible.Zip(visible.Skip(1),(a,b)=> b.Bounds.Left-a.Bounds.Right>height*.6).Any(gap=>gap))
                    return Rectangle.Empty;
                var area=visible.Select(g=>g.Bounds).Aggregate(Rectangle.Union);
                if (row.Candidates.Any(g=>!visible.Contains(g) && g.Bounds.IntersectsWith(area)))
                    return Rectangle.Empty;
                area.Offset(source.Domain.Location);
                return source.Graphics.Any(a=>a.IntersectsWith(area)) ? Rectangle.Empty : area;
            }
            var left=ConfirmSpan(before);
            var right=ConfirmSpan(after);
            if (left.IsEmpty && right.IsEmpty) return null;
            var protectedNumber=number.Bounds;
            protectedNumber.Offset(source.Domain.Location);
            return (new Split(left,protectedNumber,right,number.Value,Array.Empty<Glyph>(),Array.Empty<Glyph>()),
                reply.Left,reply.Right);
        }

        internal static bool MatchesWrappedReply(string value, IReadOnlyList<string> original, IReadOnlyList<string> translated) =>
            original is [string line] && line.Contains('\n') && ReplyParts(original, translated)?.Value == value;

        // 2026-11-28 Steve Peng：當幀雙列原圖可在送出前核對數字和字框。分離數字只提供來源證據。
        // 呼叫者仍須依本幀畫權及相符回覆決定能否繪製兩側。
        internal static Split ReadWrappedSplit(MonitoredRowEvidence.Source source, Bitmap image, Rectangle crop,
            IReadOnlyList<RectangleF> confirmed, Lazy<LocalDigitReader> digits, int tolerance)
        {
            if (source is not { Rows.Length: 2 } || image == null || crop.Size != source.Domain.Size ||
                crop.Width is < 12 or > 1600 || crop.Height is < 8 or > 120 ||
                !new Rectangle(Point.Empty,image.Size).Contains(crop) || confirmed.Count is not (2 or 3)) return null;

            var canvas = new Rectangle(Point.Empty,crop.Size);
            var boxes = confirmed.Select(area => ProfileGeometry.ToScreen(area,canvas)).ToArray();
            if (boxes.Any(box => box.IsEmpty || !canvas.Contains(box))) return null;
            if (boxes.Length == 2) return ReadLeadingWrappedSplit(source,image,crop,boxes,digits,tolerance);
            int boundary = source.Rows[0].Bottom - source.Domain.Top;
            var upper = boxes.Where(box => box.Bottom <= boundary).OrderBy(box => box.Left).ToArray();
            var lower = boxes.Where(box => box.Top >= boundary).ToArray();
            if (upper.Length != 2 || lower.Length != 1 || upper[0].Right >= upper[1].Left ||
                upper[0].Bottom <= upper[1].Top || upper[1].Bottom <= upper[0].Top) return null;

            Rectangle ToSource(Rectangle area) { area.Offset(source.Domain.Location); return area; }
            if (source.Graphics.Any(graphic => boxes.Any(box => graphic.IntersectsWith(ToSource(box))))) return null;
            using var panel = image.Clone(crop,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var colors = new TextPanelMap(panel,tolerance);
            var protectedBox = upper[1];
            var counts = new Dictionary<int,int>();
            for (int y = protectedBox.Top; y < protectedBox.Bottom; y++)
                for (int x = protectedBox.Left; x < protectedBox.Right; x++)
                {
                    int color = colors.Pixel(x,y).ToArgb();
                    counts[color] = counts.GetValueOrDefault(color) + 1;
                }
            // ponytail: only plain palette panels have enough color evidence for this cut.
            // Revisit graduated or translucent backgrounds when their current pixels support it.
            if (counts.Count != 3) return null;
            var tones = counts.OrderByDescending(item => item.Value).ToArray();
            if (tones[0].Value <= protectedBox.Width * protectedBox.Height / 2 ||
                tones[1].Value <= tones[2].Value) return null;
            (int background,int primary,int accent) = (tones[0].Key,tones[1].Key,tones[2].Key);
            int edge = protectedBox.Left;
            int PrefixInk = 0, SuffixInk = 0;
            for (int y = 0; y < canvas.Height; y++)
                for (int x = 0; x < canvas.Width; x++)
                {
                    int color = colors.Pixel(x,y).ToArgb();
                    if (color == background) continue;
                    if (source.Excluded[y * canvas.Width + x]) return null;
                    if (protectedBox.Contains(x,y))
                    {
                        if (color == accent) edge = Math.Max(edge,x+1);
                    }
                    else if (color != primary) return null;
                    else if (upper[0].Contains(x,y)) PrefixInk++;
                    else if (lower[0].Contains(x,y)) SuffixInk++;
                    else return null;
                }
            if (PrefixInk == 0 || SuffixInk == 0 || edge <= protectedBox.Left || edge >= protectedBox.Right) return null;

            bool contact = false;
            for (int y = protectedBox.Top; y < protectedBox.Bottom; y++)
            {
                int left = colors.Pixel(edge-1,y).ToArgb();
                if (left == background) continue;
                for (int near = Math.Max(protectedBox.Top,y-1); near < Math.Min(protectedBox.Bottom,y+2); near++)
                {
                    int right = colors.Pixel(edge,near).ToArgb();
                    if (right == background) continue;
                    if (left != accent || right != primary) return null;
                    contact = true;
                }
            }
            if (!contact || digits.Value is not { } reader) return null;

            var valueCrop = Rectangle.FromLTRB(protectedBox.Left,protectedBox.Top,edge,protectedBox.Bottom);
            using var valueImage = panel.Clone(valueCrop,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var modelInput = new Bitmap(valueCrop.Width+2,valueCrop.Height+2,
                System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var drawing = Graphics.FromImage(modelInput))
            {
                drawing.Clear(Color.FromArgb(background));
                drawing.DrawImageUnscaled(valueImage,1,1);
            }
            var value = reader.ReadCompleteModelCrop(modelInput);
            return string.IsNullOrEmpty(value) ? null : new Split(ToSource(upper[0]), ToSource(protectedBox),
                ToSource(lower[0]), value, Array.Empty<Glyph>(), Array.Empty<Glyph>());
        }

        // 2026-11-28 Steve Peng：續行行首的整數可能和日文同色，也可能以相同字距排列。
        // 只在當幀兩列皆完整、分界有留白且來源為純雙色時讀行首。數字仍在保護區，回覆須獨立核對同值。
        private static Split ReadLeadingWrappedSplit(MonitoredRowEvidence.Source source, Bitmap image, Rectangle crop,
            Rectangle[] boxes, Lazy<LocalDigitReader> digits, int tolerance)
        {
            var canvas = new Rectangle(Point.Empty,crop.Size);
            int boundary = source.Rows[0].Bottom-source.Domain.Top;
            if (boundary<=1 || boundary>=canvas.Height-1 || source.Graphics.Length!=0) return null;
            var ordered = boxes.OrderBy(box=>box.Top).ToArray();
            var upper = Rectangle.Intersect(ordered[0],Rectangle.FromLTRB(0,0,canvas.Right,boundary));
            var lower = Rectangle.Intersect(ordered[1],Rectangle.FromLTRB(0,boundary,canvas.Right,canvas.Bottom));
            if (upper.Width<=0 || lower.Width<=0 || upper.Height<=0 || lower.Height<=0 ||
                upper.Width<upper.Height*2 || lower.Width<lower.Height*2 ||
                Math.Abs(upper.Left-lower.Left)>Math.Min(upper.Height,lower.Height)/3) return null;
            using var panel = image.Clone(crop,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var pixels = new TextPanelMap(panel,tolerance);
            var background = pixels.Background(canvas);
            // 分列座標可落在底色或次列首筆。鄰接的原圖仍須有一條完整空白列。
            bool Blank(int y)
            {
                for (int x=0; x<canvas.Width; x++) if (pixels.Pixel(x,y)!=background) return false;
                return true;
            }
            if (!Blank(boundary-1) && !Blank(boundary)) return null;
            Color foreground = Color.Empty;
            for (int y=0; y<canvas.Height; y++)
                for (int x=0; x<canvas.Width; x++)
                {
                    var color = pixels.Pixel(x,y);
                    if (color==background) continue;
                    // 首列框外的上緣保留原筆畫。下列仍須完整落在已確認範圍。
                    if (y<upper.Top && upper.Top-y<=Math.Max(1,upper.Height/8) &&
                        x>=upper.Left && x<upper.Right) continue;
                    if ((!upper.Contains(x,y) && !lower.Contains(x,y)) ||
                        source.Excluded[y*canvas.Width+x] || (!foreground.IsEmpty && color!=foreground)) return null;
                    foreground=color;
                }
            if (foreground.IsEmpty || digits.Value is not { } reader) return null;
            var sample = Rectangle.Intersect(Rectangle.Inflate(lower,1,1),canvas);
            using var line = panel.Clone(sample,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var prefix = reader.ReadLeadingModelCrop(line);
            if (prefix==null) return null;
            var protectedNumber = prefix.Bounds;
            protectedNumber.Offset(sample.Location);
            if (!lower.Contains(protectedNumber) || protectedNumber.Right>=lower.Right) return null;
            var after = Rectangle.FromLTRB(protectedNumber.Right,lower.Top,lower.Right,lower.Bottom);
            upper.Offset(source.Domain.Location);
            protectedNumber.Offset(source.Domain.Location);
            after.Offset(source.Domain.Location);
            return new Split(upper,protectedNumber,after,prefix.Value,Array.Empty<Glyph>(),Array.Empty<Glyph>());
        }

        internal static Split Match(Template template, MonitoredRowEvidence.Source current, RectangleF? panel,
            IReadOnlyDictionary<string, string> glyphs, double tolerance)
        {
            if (template == null || panel is not { IsEmpty: false } position ||
                Math.Abs(template.Panel.Left - position.Left) > .02f || Math.Abs(template.Panel.Top - position.Top) > .02f ||
                Math.Abs(template.Panel.Height - position.Height) > .02f) return null;
            // 沿用既有原尺寸筆畫對齊、雙向分數及局部字形檢查。前、後文各須完整成立。
            bool Same(MonitoredRowEvidence.Source saved, Rectangle field)
            {
                var visible = MonitoredRowEvidence.ReadVisibleField(current, field);
                if (visible == null || Math.Abs(saved.Domain.Height - field.Height) > 2 ||
                    Math.Abs(saved.Domain.Width - field.Width) > 2) return false;
                var proof = MonitoredRowEvidence.CompareForReuse(saved, visible, Math.Min(tolerance, .025));
                return proof.Content == MonitoredRowEvidence.Content.Same && !proof.Occluded &&
                    proof.Rows.Any(row => row.InkBefore > 0 && row.InkAfter > 0) &&
                    proof.Rows.All(row => row.LocalGlyphBounds.IsEmpty);
            }
            var matched = FindSplits(current, glyphs).Where(split =>
                SameGlyphs(template.LeftGlyphs, split.LeftGlyphs) && SameGlyphs(template.RightGlyphs, split.RightGlyphs) &&
                Same(template.Before, split.Before) && Same(template.After, split.After)).Take(2).ToArray();
            return matched.Length == 1 ? matched[0] : null;
        }

        // 長句整體分數可能掩蓋單字改變。每個分離筆畫帶也保留自身幾何與前景分數。
        private static bool SameGlyphs(Glyph[] saved, Glyph[] current) => saved.Length == current.Length &&
            saved.Zip(current).All(pair =>
                Math.Abs(pair.First.Bounds.Width - pair.Second.Bounds.Width) <= 1 &&
                Math.Abs(pair.First.Bounds.Height - pair.Second.Bounds.Height) <= 1 &&
                BitOperations.PopCount(pair.First.Mask ^ pair.Second.Mask) <= 1);

        private static IEnumerable<Split> FindSplits(MonitoredRowEvidence.Source source, IReadOnlyDictionary<string, string> glyphs)
        {
            if (source is not { Rows.Length: 1 } || glyphs == null || glyphs.Count is < 2 or > 10) yield break;
            var domain = source.Domain;
            if (domain.Width is < 12 or > 1600 || domain.Height is < 8 or > 120) yield break;
            var prototypes = new List<(char Digit, ulong[] Masks)>();
            foreach (var pair in glyphs)
            {
                if (pair.Key is not { Length: 1 } || !char.IsAsciiDigit(pair.Key[0]) ||
                    pair.Value is not { Length: <= 67 }) continue;
                // 2026-11-23 Steve Peng：原尺寸及放大後同一數字的取樣不同。只納入各尺寸已覆核輪廓，
                // 同一數字多樣本合併取最小距離，再與第二個不同數字比較，維持原接受與差距門檻。
                var masks = pair.Value.Split(';',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Where(value=>value.Length==16)
                    .Select(value=>ulong.TryParse(value,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out var mask) ? mask : 0UL)
                    .Where(mask=>mask!=0).Distinct().ToArray();
                if (masks.Length>0) prototypes.Add((pair.Key[0],masks));
            }
            if (prototypes.Count < 2) yield break;

            var runs = new List<Rectangle>();
            var ink = source.Ink;
            var excluded = source.Excluded;
            int left = -1, top = domain.Height, bottom = 0;
            for (int x = 0; x <= domain.Width; x++)
            {
                int first = domain.Height, last = -1;
                if (x < domain.Width)
                    for (int y = 0, index = x; y < domain.Height; y++, index += domain.Width)
                        if (!excluded[index] && Math.Abs((int)ink[index]) >= source.Contrast * 2)
                        {
                            first = Math.Min(first, y);
                            last = y;
                        }
                if (last >= 0)
                {
                    if (left < 0) left = x;
                    top = Math.Min(top, first);
                    bottom = Math.Max(bottom, last + 1);
                }
                else if (left >= 0)
                {
                    runs.Add(new Rectangle(left + domain.X, top + domain.Y, x - left, bottom - top));
                    left = -1;
                    top = domain.Height;
                    bottom = 0;
                }
            }
            if (runs.Count is < 5 or > 70) yield break;

            ulong NormalizedInk(Rectangle glyph)
            {
                ulong pattern = 0;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int at = (glyph.Top - domain.Top + (2 * y + 1) * glyph.Height / 16) * domain.Width +
                            glyph.Left - domain.Left + (2 * x + 1) * glyph.Width / 16;
                        if (Math.Abs((int)ink[at]) >= source.Contrast * 2) pattern |= 1UL << (8 * y + x);
                    }
                return pattern;
            }

            var signatures = runs.Select(box => new Glyph(box, NormalizedInk(box))).ToArray();
            char Classify(Glyph glyph)
            {
                var box = glyph.Bounds;
                if (box.Width < 3 || box.Height < 7 || box.Width > box.Height * 1.25 ||
                    source.Graphics.Any(box.IntersectsWith)) return '\0';
                var rank = prototypes.Select(p => (p.Digit, Distance: p.Masks.Min(mask=>BitOperations.PopCount(mask ^ glyph.Mask))))
                    .OrderBy(p => p.Distance).Take(2).ToArray();
                return rank[0].Distance <= 3 && rank[1].Distance >= rank[0].Distance + 3 ? rank[0].Digit : '\0';
            }

            var digits = signatures.Select(Classify).ToArray();
            for (int start = 1; start < runs.Count - 1; start++)
            {
                if (digits[start] == '\0' || digits[start - 1] != '\0') continue;
                int end = start + 1;
                while (end < runs.Count && digits[end] != '\0' &&
                    runs[end].Left - runs[end - 1].Right <= Math.Max(runs[end].Height, runs[end - 1].Height) / 2) end++;
                if (end >= runs.Count || end - start > 5) continue;

                var before = runs.Take(start).Aggregate(Rectangle.Union);
                var after = runs.Skip(end).Aggregate(Rectangle.Union);
                var number = Rectangle.FromLTRB(runs[start].Left - 1, domain.Top, runs[end - 1].Right + 1, domain.Bottom);
                if (before.Right > number.Left || after.Left < number.Right || source.Graphics.Any(number.IntersectsWith)) continue;
                yield return new(before, number, after, new string(digits, start, end - start), signatures[..start], signatures[end..]);
                start = end - 1;
            }
        }
    }
}
