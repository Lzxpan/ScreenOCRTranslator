using System.Drawing;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using ScreenOCRTranslator;

internal static class ReaderColorChecks
{
    [STAThread] static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        var checks = new List<object>();
        void Check(string name, bool pass) { checks.Add(new { name, pass }); Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}"); }
        IEnumerable<Control> All(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(All(c)));
        var reader = new TranslationReaderForm();
        var blue = Color.FromArgb(66, 165, 255);
        reader.SetContent("中文譯文", true);
        var body = All(reader).OfType<TextBox>().Single(t => t.AccessibleName == "完整繁體中文譯文");
        Check("plain_text_blue_and_12pt", body.ForeColor == blue && body.Font.Size == 12);
        var entry = new TranslationReaderState.Entry("owner", "對話01", 1, 1, 1, 1, new Rectangle(0, 0, 400, 100), new[] { "中文譯文" }, null, true, true, false);
        reader.SetEntries(new[] { entry });
        var paragraph = All(reader).OfType<TextBox>().Single(t => t.AccessibleName == "第1項完整繁體中文，可選取與複製");
        Check("paragraph_blue_and_13pt", paragraph.ForeColor == blue && paragraph.Font.Size == 13);
        var items = new[] { new TranslationReaderState.Item("a", 1, RectangleF.Empty, null, "藥草", true), new TranslationReaderState.Item("b", 2, RectangleF.Empty, null, "道具", true) };
        var menu = entry with { Revision = 2, Lines = new[] { "藥草", "道具" }, Items = items, SelectedItemId = "a" };
        reader.SetEntries(new[] { menu }); reader.SetEntries(new[] { menu with { SelectedItemId = "b" } });
        Check("menu_blue_and_13pt_after_selection", All(reader).OfType<Button>().Where(b => b.Name.StartsWith("translation:")).All(b => b.ForeColor == Color.FromArgb(0, 102, 204) && b.Font.Size == 13));
        reader.SetMessageJournal(new[] { new MessageJournalRow(1, "row", "對話", DateTimeOffset.Now, DateTimeOffset.Now, "source", null, Rectangle.Empty, "中文譯文", "成功") });
        reader.SelectMessageJournalCategory("對話");
        Check("journal_translation_blue", All(reader).OfType<TextBox>().Any(t => t.Text.Contains("#1") && t.Text.Contains("中文譯文") && t.ForeColor == blue));
        double L(Color c) { double V(byte b) { double v = b / 255d; return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4); } return .2126 * V(c.R) + .7152 * V(c.G) + .0722 * V(c.B); }
        Check("dark_translation_contrast_at_least_4_5", (L(blue) + .05) / (L(Color.FromArgb(34, 38, 45)) + .05) >= 4.5);
        Check("native_button_contrast_at_least_4_5", (L(SystemColors.Control) + .05) / (L(Color.FromArgb(0, 102, 204)) + .05) >= 4.5);
        File.WriteAllText(args[0], JsonSerializer.Serialize(new { scope = "Actual Reader WinForms controls; not final EXE GUI or physical controller", dll_sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Form1).Assembly.Location))), checks }, new JsonSerializerOptions { WriteIndented = true }));
        return checks.Any(c => !(bool)c.GetType().GetProperty("pass").GetValue(c)) ? 1 : 0;
    }
}
