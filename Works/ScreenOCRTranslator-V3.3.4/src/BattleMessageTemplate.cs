using System;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ScreenOCRTranslator.NumericPrototype;

namespace ScreenOCRTranslator
{
    // 2026-12-08 Steve Peng：舊面板快取無法證明戰鬥數值以外正文相同。
    // 2026-12-08 Steve Peng：改用既有數字範圍證據與完整正文核對，衍生XXX模板，不要求讀準新值。
    // 不修改原圖、原始API回覆、精確快取或歷史；來源、遊戲、區域及設定由呼叫者先核對。
    internal static class BattleMessageTemplate
    {
        internal sealed record Derived(string Text, string Action, string PreviousValue, string CurrentValue,
            Rectangle PreviousNumber, Rectangle CurrentNumber, Point Alignment, float? MinimumDigitConfidence);

        private static readonly Regex NumberSpan = new("[+＋−－-]?[0-9０-９]+(?:[,，][0-9０-９]{3})*(?:[.．][0-9０-９]+)?", RegexOptions.CultureInvariant);
        private static readonly Regex SpelledNumber = new(@"[零〇一二兩三四五六七八九十百千萬億壹貳參肆伍陸柒捌玖拾佰仟]|\b(?:zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|thousand|million)\b", RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);
        // 單一凍結模型供本程序重用；不保存Bitmap，模型資源隨程序結束釋放。
        private static readonly Lazy<LocalDigitReader> Digits = new(BattleDamage.LoadWrappedDigits);

        // 功能：核對同一來源戰鬥面板的非數字正文，以分離數字glyph範圍衍生XXX模板，不要求讀準數值。
        // 輸入：完整原彩圖兩張、原始中文回覆、呼叫者允許的0至5像素幾何差。
        // 輸出：衍生文字及數字／對齊證據；未確認、固定數字歧義、裁缺或正文改變時回傳null。
        // 2026-12-08 Steve Peng：譯文可有多組或沒有阿拉伯數字；只在原圖非數字正文通過後衍生XXX。
        // 不要求中日數字一對一；不辨認動作日文、不回填當前數值、不授予原位畫權。
        internal static Derived TryDerive(Bitmap before, Bitmap current, string raw, int geometryTolerancePx,
            out string reason)
            => TryDeriveAt(before, current, raw, geometryTolerancePx, Point.Empty, Point.Empty, out reason);

        // 捕獲起點與局部正文位移合併在同一client座標核對，不允許兩層容差累積。
        // 回傳的數字Bounds屬真實client座標；相同影像但遠離原位置仍須拒用。
        internal static Derived TryDeriveAt(Bitmap before, Bitmap current, string raw, int geometryTolerancePx,
            Point previousClientOrigin, Point currentClientOrigin, out string reason)
        {
            reason = "battle_template_unconfirmed";
            if (before == null || current == null || string.IsNullOrWhiteSpace(raw) ||
                geometryTolerancePx < 0 || geometryTolerancePx > RememberedDialogueMonitor.MaxGeometryTolerancePx ||
                (long)before.Width * before.Height > 2_000_000 ||
                (long)current.Width * current.Height > 2_000_000)
            { reason = "battle_source_unavailable"; return null; }
            if (Math.Abs(before.Width - current.Width) > geometryTolerancePx ||
                Math.Abs(before.Height - current.Height) > geometryTolerancePx)
            { reason = "battle_geometry_uncomparable"; return null; }
            // 不把「十五」或fifteen當成沒有數值；不增加數字語言解析器，疑似拼寫數值交回API。
            if(SpelledNumber.IsMatch(NumberSpan.Replace(raw,"")))
            {reason="battle_spelled_numeric_value_unconfirmed";return null;}

            try
            {
                lock (Digits)
                {
                    var reader = Digits.Value;
                    if (reader == null) { reason = "battle_digit_model_unavailable"; return null; }
                    var oldBands = ReadNumberBands(reader, before);
                    var newBands = ReadNumberBands(reader, current);
                    if (oldBands.Length == 0 || newBands.Length == 0)
                    { reason = "battle_numeric_band_unconfirmed"; return null; }
                    var oldNumber=oldBands.Aggregate(Rectangle.Union);var newNumber=newBands.Aggregate(Rectangle.Union);
                    var first = Body(before, oldBands, previousClientOrigin);
                    var second = Body(current, newBands, currentClientOrigin);
                    if (first == null || second == null)
                    { reason = "battle_body_unavailable"; return null; }
                    // 與L2及監看共用同一完整正文對齊；只在分析副本清除已證明的數字範圍。
                    var proof = RememberedDialogueMonitor.CompareBody(first, second, geometryTolerancePx);
                    if (proof.Content != MonitoredRowEvidence.Content.Same || proof.Occluded || proof.Rows.Length == 0 ||
                        proof.Rows.Any(row => !row.LocalGlyphBounds.IsEmpty || row.Alignment != proof.Rows[0].Alignment))
                    { reason = "battle_non_numeric_body_changed_or_clipped"; return null; }
                    Point alignment = proof.Rows[0].Alignment;
                    // 數字自身墨跡寬度不等於面板幾何；真圖10→20的1/2寬差7px不能重設正文。
                    // 只限同一行、同一合理數字位置；其餘正文仍由上方原完整筆畫守門核對。
                    if(Math.Abs(oldNumber.Top-newNumber.Top)>geometryTolerancePx+2 ||
                       Math.Abs(oldNumber.Left-newNumber.Left)>Math.Max(oldNumber.Height,newNumber.Height)*2)
                    {reason="battle_numeric_band_position_changed";return null;}
                    string text=NumberSpan.Replace(raw,"XXX");
                    reason = "numeric_band_and_complete_body_XXX_template";
                    var oldClientNumber = oldNumber; oldClientNumber.Offset(previousClientOrigin);
                    var newClientNumber = newNumber; newClientNumber.Offset(currentClientOrigin);
                    return new(text,"battle_numeric_template",string.Join("|",NumberSpan.Matches(raw).Select(m=>m.Value)),null,
                        oldClientNumber,newClientNumber,alignment,null);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException or InvalidOperationException or
                System.Runtime.InteropServices.ExternalException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            { reason = "battle_source_evidence_unavailable:" + ex.GetType().Name; return null; }
        }

        // 沿既有數字候選定位；不讀取Value、不改B8或原數值畫權門檻。
        // NumericPaintHoles可含待保護的非數字，不能拿來忽略正文；遮罩只涵蓋分離數字glyph。
        private static Rectangle[] ReadNumberBands(LocalDigitReader reader, Bitmap image)
        {
            Rectangle[] Read(Bitmap crop,Point offset) => reader.ReadInlineModelCrop(crop).Candidates
                .Where(g=>g.Separated && g.Candidate.HasValue).GroupBy(g=>g.Row)
                .Where(row=>row.Any(g=>g.Confidence>=.97f))
                .SelectMany(row=>row.Select(g=>{var b=g.Bounds;b.Offset(offset);return b;}))
                .Where(b=>b.Left>0 && b.Top>0 && b.Right<image.Width && b.Bottom<image.Height && b.Width<image.Width/3).Take(17).ToArray();
            var bands=Read(image,Point.Empty);
            if(bands.Length==0 && RememberedDialogueMonitor.Read(image) is {} body)
            {
                // 完整外框使整圖投影黏連；重用既有文字列，保留少量空白邊界供數字隔離，不改原送圖。
                var found=new System.Collections.Generic.List<Rectangle>();
                foreach(var row in body.Items.Take(8))
                {
                    var area=row;area.Inflate(0,Math.Max(2,row.Height/8));area.Intersect(new Rectangle(Point.Empty,image.Size));
                    using var crop=image.Clone(area,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                    found.AddRange(Read(crop,area.Location));
                }
                bands=found.Distinct().Take(17).ToArray();
            }
            return bands.Length is >0 and <=16?bands:Array.Empty<Rectangle>();
        }

        private static MonitoredRowEvidence.Source Body(Bitmap image, Rectangle[] numbers, Point capturedClientOrigin)
        {
            var box = new Rectangle(Point.Empty, image.Size);
            var domain = new Rectangle(capturedClientOrigin, image.Size);
            var source = MonitoredRowEvidence.Read(image, box, capturedClientOrigin, new[] { domain }, null, 48);
            if (source == null) return null;
            foreach(var number in numbers)
            for (int y = number.Top; y < number.Bottom; y++)
            for (int x = number.Left; x < number.Right; x++)
            {
                int index = y * image.Width + x;
                source.Ink[index] = 0;
                source.Gray[index] = source.Background[((x + capturedClientOrigin.X) & 1) |
                    (((y + capturedClientOrigin.Y) & 1) << 1)];
            }
            return source with { OriginalInk = source.Ink };
        }
    }
}
