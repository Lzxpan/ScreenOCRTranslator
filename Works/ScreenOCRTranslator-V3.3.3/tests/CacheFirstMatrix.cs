// 2026-12-10 Steve Peng：真正HWND擷取、產品快取／人工佇列及Reader整合測試；HTTP僅使用受控transport。
// 本工具會開啟右側測試視窗；不是自然遊玩、實體控制器或真實API驗收。不可用直接cache.Put播種。
using System.Collections;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using ScreenOCRTranslator;

internal static class CacheFirstMatrix
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly Size ImageSize = new(730, 205);
    private static readonly Rectangle Roi = new(10, 10, 730, 205);
    private const string NaturalRoot = @"C:\ScreenOCRTranslator\Works\ScreenOCRTranslator-V5-det-20261117\verification\c124-gray-corpus-20261123-213302\native\necros\character-to-story";
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);

    [STAThread] private static int Main(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("CacheFirstMatrix <product-bin> <new-evidence-directory> [all|cache|auto]"); return 2; }
        Directory.CreateDirectory(args[1]);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles();
        var screen = Screen.AllScreens.OrderByDescending(s => s.Bounds.Left).First();
        int exit = 2;
        using var driver = new Form { Opacity = 0, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = screen.WorkingArea.Location };
        driver.Shown += (_, _) => driver.BeginInvoke((Action)(() =>
        {
            try { exit = Run(args); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(args[1], "host-error.txt"), ex.ToString()); Console.Error.WriteLine(ex); }
            finally { driver.Close(); }
        }));
        Application.Run(driver); return exit;
    }

    private static int Run(string[] args)
    {
        string bin = Path.GetFullPath(args[0]), output = Path.GetFullPath(args[1]);
        string mode = args.Length > 2 ? args[2] : "all";
        string expectedSha = HashFile(Path.Combine(bin, "ScreenOCRTranslator.dll"));
        if (HashFile(typeof(Form1).Assembly.Location) != expectedSha) throw new InvalidOperationException("INVALID TEST: wrong loaded product DLL");
        if (!DateTimeOffset.TryParse(Environment.GetEnvironmentVariable("SCREENOCR_OFFSCREEN_UNTIL"), out var deadline) || DateTimeOffset.Now >= deadline)
            throw new InvalidOperationException("INVALID TEST: current PC deadline required");
        NativeLibrary.Load(Path.Combine(bin, "onnxruntime.dll"));
        DiagnosticLog.Current = new DiagnosticLog(Path.Combine(output, "logs"));
        var checks = new List<CheckRow>(); var wires = new List<WireRow>();
        var fixtureList = new List<Fixture>();
        int fakeCalls = 0, activeHttp = 0, maxHttp = 0;
        TaskCompletionSource? nextHold = null;
        string? nextFault = null;
        var screen = Screen.AllScreens.OrderByDescending(s => s.Bounds.Left).First();
        using var source = new Source { Text = "ScreenOCR V330 cache-first controlled source", StartPosition = FormStartPosition.Manual,
            Location = new Point(screen.WorkingArea.Left + 15, screen.WorkingArea.Top + 15), ClientSize = new Size(820, 300) };
        source.Show(); Application.DoEvents();
        using var form = new Form1(Path.Combine(output, "isolated-data")) { StartPosition = FormStartPosition.Manual };
        form.Location = new Point(Math.Max(screen.WorkingArea.Left, screen.WorkingArea.Right - form.Width - 10), screen.WorkingArea.Top + 20);
        form.Show(); Application.DoEvents();
        object? Get(string name) => typeof(Form1).GetField(name, Hidden)!.GetValue(form);
        void Set(string name, object? value) => typeof(Form1).GetField(name, Hidden)!.SetValue(form, value);
        object? Call(string name, params object?[] values) => typeof(Form1).GetMethod(name, Hidden)!.Invoke(form, values);
        void Check(string name, bool pass, string evidence = "", string kind = "controlled_product_integration")
        {
            if (HashFile(typeof(Form1).Assembly.Location) != expectedSha) throw new InvalidOperationException("Loaded DLL changed during test");
            checks.Add(new(name, pass, kind, evidence, expectedSha)); Console.WriteLine((pass ? "PASS " : "FAIL ") + name + " " + evidence);
        }
        void Pump(Func<bool> done, int milliseconds = 7000)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.ElapsedMilliseconds < milliseconds)
            {
                if (DateTimeOffset.Now >= deadline) throw new OperationCanceledException("PC deadline reached; no new work");
                Application.DoEvents(); Thread.Sleep(10);
            }
            Application.DoEvents();
        }
        bool Idle() => !(bool)Get("savedWorkDraining")!;
        int Pending() => ((ICollection)Get("savedManualWorks")!).Count;
        string Raw() => (string?)Get("gameTranslationRaw") ?? "";
        string Layer() => (string?)Get("gameTranslationCacheLayer") ?? "";
        TranslationReaderForm? Reader() => Get("translationReader") as TranslationReaderForm;
        string ReaderText() => Reader() is { } reader ? ((TextBox)typeof(TranslationReaderForm).GetField("body", Hidden)!.GetValue(reader)!).Text : "";
        MessageJournalRow[] Journal() => ((IDictionary)Get("messageJournal")!).Values.Cast<MessageJournalRow>().OrderBy(row => row.Number).ToArray();
        string VisibleReaderText()
        {
            var reader = Reader(); if (reader == null) return "";
            var panel = (Control)typeof(TranslationReaderForm).GetField("currentPanel", Hidden)!.GetValue(reader)!;
            return string.Join("|", Descendants(panel).Where(c => c.Visible && c is TextBoxBase).Select(c => c.Text));
        }
        void FocusSource()
        {
            source.Activate(); SetForegroundWindow(source.Handle); Pump(() => GetForegroundWindow() == source.Handle, 30000);
            if (GetForegroundWindow() != source.Handle) throw new InvalidOperationException("INVALID TEST: controlled source did not receive foreground");
        }
        bool Capture(Fixture fixture, string trigger, bool force = false)
        {
            source.Image = fixture.Image; source.Refresh(); FocusSource();
            return (bool)Call("CaptureSavedWork", trigger, force)!;
        }
        Fixture Add(string name, Bitmap image, string reply)
        {
            // Fixture配對可重用產品encoding；真正wire的灰階與尺寸另以獨立逐像素oracle驗證。
            var encoded = ImageTranslationService.EncodeForUpload(image, false);
            using var stream = new MemoryStream(encoded.Bytes); using var wire = new Bitmap(stream);
            var fixture = new Fixture(name, image, reply, PixelIdentity(wire)); fixtureList.Add(fixture); return fixture;
        }
        Fixture Text(string name, string text, string reply, int shiftY = 0) => Add(name, Render(text, shiftY), reply);
        var b = Text("B-L1", "這是可重用的完整人工訊息甲", "人工甲完整譯文");
        var c0 = Text("C-original", "測試對話 HP 80 不是", "測試譯文 HP 80 不是");
        var c2 = Text("C-shift2", "測試對話 HP 80 不是", "測試譯文 HP 80 不是", 2);
        var d10 = Add("Necros10", Natural("at-010.png"), "尼克羅斯受到10點傷害。");
        var d15 = Add("Necros15", Natural("at-016.png"), "尼克羅斯受到15點傷害。");
        var a = Text("A-held", "完全不同的先前人工訊息乙", "先前乙有效譯文");
        var e = Text("E-queued", "後續獨立排隊訊息丙丁", "排隊丙丁譯文");
        var q = new[] {
            Text("Q1", "商店出售藥草與聖水", "商店商品譯文"),
            Text("Q2", "村莊東方山洞封閉", "山洞封閉譯文"),
            Text("Q3", "旅人請小心巨大怪物", "旅人提醒譯文"),
            Text("Q4", "魔法學徒開始祈禱", "學徒祈禱譯文"),
            Text("Q5-reject", "國王禁止陌生人進入城堡", "城堡限制譯文") };

        ((CheckBox)Get("automaticHints")!).Checked = false;
        Call("LoadModelOptions");
        foreach (DictionaryEntry item in (IDictionary)Get("providerEnabled")!) ((CheckBox)item.Value!).Checked = item.Key.ToString() == "OpenAI";
        ((TextBox)Get("txtApiKey_OpenAI")!).Text = "controlled-only";
        var models = (ComboBox)Get("cmbModel_OpenAI")!; models.Items.Add("controlled"); models.SelectedItem = "controlled";
        Call("LoadGameProfiles"); var document = (ProfileDocument)Get("profileDocument")!;
        var game = new GameProfile { Name = "V330 controlled cache-first matrix" };
        uint dpi = (uint)typeof(WindowCaptureSource).GetMethod("GetDpiForWindow", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { source.Handle })!;
        TranslationRegion Region(string name) => new() { Name = name, ManualContentType = "戰鬥", Enabled = true,
            Bounds = ProfileGeometry.ToRelative(Roi, source.ClientRectangle), ManualClientWidth = 820, ManualClientHeight = 300,
            ManualSelectionWidth = Roi.Width, ManualSelectionHeight = Roi.Height, ManualDpi = dpi };
        var primary = Region("戰鬥01"); var other = Region("戰鬥02");
        game.Regions.AddRange(new[] { primary, other }); document.Profiles.Add(game);
        Call("RefreshSavedGames", game.Id, primary.Id);
        Set("boundGameWindow", WindowCaptureSource.Describe(source.Handle)); Set("boundGameId", game.Id);
        long processStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
        Set("boundGameStarted", processStarted); Call("ActivateSavedRegion");
        string originalSource = $"window:{source.Handle.ToInt64()}:{Environment.ProcessId}:{processStarted}";
        var fixtureMap = fixtureList.GroupBy(f => f.WireIdentity).ToDictionary(group => group.Key, group => group.First());
        using var http = new HttpClient(new Fake(async (request, token) =>
        {
            var json = JObject.Parse(await request.Content!.ReadAsStringAsync(token));
            string url = json.Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.String).Select(v => (string)v!).Single(v => v.StartsWith("data:image/", StringComparison.Ordinal));
            byte[] bytes = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]);
            using var data = new MemoryStream(bytes); using var wire = new Bitmap(data);
            bool gray = Gray(wire), dimensions = wire.Size == ImageSize;
            string identity = PixelIdentity(wire);
            if (!fixtureMap.TryGetValue(identity, out var fixture))
            {
                File.WriteAllBytes(Path.Combine(output, "INVALID-unmapped-wire.png"), bytes);
                throw new InvalidOperationException("INVALID TEST: actual captured wire does not match registered fixture; inspect INVALID-unmapped-wire.png");
            }
            int number = ++fakeCalls; maxHttp = Math.Max(maxHttp, ++activeHttp);
            var gate = nextHold; nextHold = null; var fault=nextFault;nextFault=null;
            wires.Add(new(number, fixture.Name, identity, gray, dimensions, DateTimeOffset.Now));
            File.WriteAllBytes(Path.Combine(output, $"wire-{number:00}-{fixture.Name}.png"), bytes);
            try
            {
                if (gate != null) await gate.Task.WaitAsync(token);
                if(fault=="500")return new HttpResponseMessage(HttpStatusCode.InternalServerError){Content=new StringContent("controlled failure")};
                if(fault=="empty")return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"message\":{\"content\":\"\"},\"finish_reason\":\"stop\"}]}",Encoding.UTF8,"application/json")};
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = fixture.Reply }, finish_reason = "stop" } } }), Encoding.UTF8, "application/json") };
            }
            finally { --activeHttp; }
        }));
        Set("imageTranslationService", new ImageTranslationService(openAiHttp: http));
        var gates = new List<TaskCompletionSource>();
        TaskCompletionSource HoldNext() { var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); gates.Add(gate); nextHold = gate; return gate; }
        void Select(TranslationRegion region) { ((ComboBox)Get("savedRegions")!).SelectedItem = region; Application.DoEvents(); FocusSource(); }
        void Seed(Fixture fixture)
        {
            int before = fakeCalls; bool accepted = Capture(fixture, "matrix-seed-" + fixture.Name); Pump(Idle);
            Check("seed_" + fixture.Name + "_via_CaptureSavedWork_API", accepted && Idle() && fakeCalls == before + 1 && Raw() == fixture.Reply,
                $"calls_delta={fakeCalls - before}; layer={Layer()}; raw={Raw()}");
        }
        void Immediate(Fixture fixture, string expectedLayer, string expectedText, string name)
        {
            int before = fakeCalls; var timer = Stopwatch.StartNew(); bool accepted = Capture(fixture, name);
            Pump(() => Raw() == expectedText && Layer() == expectedLayer, 1800);
            Check(name, accepted && fakeCalls == before && Raw() == expectedText && Layer() == expectedLayer && ReaderText().Contains(expectedText),
                $"cache={Layer()}; fake_http_delta={fakeCalls - before}; elapsed_ms={timer.Elapsed.TotalMilliseconds:F1}; pending={Pending()}; raw={Raw()}");
        }
        void ToggleFreeze() => typeof(TranslationReaderForm).GetMethod("ToggleDisplayPause", Hidden)!.Invoke(Reader(), null);
        object WorkOrigin(object work) => work.GetType().GetProperty("Origin")!.GetValue(work)!;
        string StringProperty(object value, string property) => (string)value.GetType().GetProperty(property)!.GetValue(value)!;
        string WorkCapture(object work) => StringProperty(WorkOrigin(work), "CaptureId");
        object[] PendingWorks() => ((IEnumerable)Get("savedManualWorks")!).Cast<object>().ToArray();

        try
        {
            FocusSource();
            Check("right_physical_monitor", screen.Bounds.Contains(source.Bounds) && screen.Bounds.Contains(form.Bounds));
            if(mode=="faults")
            {
                Seed(b);
                foreach(string fault in new[]{"500","empty","cancel"})
                {
                    nextFault=fault;var gate=HoldNext();int before=fakeCalls;
                    Check(fault+"_A_accepted",Capture(a,"matrix-fault-A",true));Pump(()=>fakeCalls==before+1);
                    Immediate(b,"L1",b.Reply,fault+"_B_cache_owns_reader");
                    var reader=Reader()!;var state=(Label)typeof(TranslationReaderForm).GetField("state",Hidden)!.GetValue(reader)!;
                    string readerState=state.Text,gameState=((Label)Get("gameTranslationInfo")!).Text;
                    if(fault=="cancel")((CancellationTokenSource)Get("requestCancellation")!).Cancel();else gate.TrySetResult();
                    Pump(Idle);
                    Check(fault+"_late_A_does_not_relabel_B",Raw()==b.Reply&&ReaderText().Contains(b.Reply)&&state.Text==readerState&&((Label)Get("gameTranslationInfo")!).Text==gameState,
                        "reader="+state.Text+";game="+((Label)Get("gameTranslationInfo")!).Text);
                    gate.TrySetResult();
                }
                nextFault="500";Check("current_failed_work_accepted",Capture(a,"matrix-current-fault",true));Pump(Idle);
                Check("current_failed_work_keeps_its_failure_feedback",((Label)typeof(TranslationReaderForm).GetField("state",Hidden)!.GetValue(Reader())!).Text.Contains("失敗"));
            }
            if (mode is "all" or "cache")
            {
                Seed(b); Seed(c0); Seed(d10);
                var gate = HoldNext(); int beforeA = fakeCalls;
                Check("held_A_accepted", Capture(a, "matrix-held-A", true)); Pump(() => fakeCalls == beforeA + 1);
                Check("A_API_is_held", activeHttp == 1 && !gate.Task.IsCompleted);
                Immediate(b, "L1", b.Reply, "L1_is_displayed_before_A_reply");
                Immediate(c2, "L2", c2.Reply, "L2_is_displayed_before_A_reply");
                Immediate(d15, "L3", "尼克羅斯受到XXX點傷害。", "L3_is_displayed_before_A_reply");
                Check("all_hits_bypass_held_API", activeHttp == 1 && !gate.Task.IsCompleted && fakeCalls == beforeA + 1 && Pending() == 0);
                int forceBefore = fakeCalls;
                Check("new_miss_is_queued", Capture(e, "matrix-queued-E") && Pending() == 1 && fakeCalls == forceBefore);
                Check("Force_known_L1_still_queues", Capture(b, "matrix-force-B", true) && Pending() == 2 && fakeCalls == forceBefore);
                gate.TrySetResult(); Pump(Idle, 20000);
                Check("Force_dispatches_after_A_with_serial_API", Idle() && fakeCalls == forceBefore + 2 && maxHttp == 1 && Raw() == b.Reply,
                    $"fake_http={fakeCalls}; max_http={maxHttp}; raw={Raw()}");
                Check("late_A_preserved_in_original_history", Journal().Any(row => row.Text == a.Reply && row.GameId == game.Id && row.RegionId == primary.Id && row.SourceId == originalSource));
                Immediate(a, "L1", a.Reply, "late_A_can_reuse_its_original_cache");

                // 滿載前命中B不佔人工等待容量；第5個新影像必須明確拒絕。
                var fullGate = HoldNext(); int fullBefore = fakeCalls;
                Check("full_case_active_A_accepted", Capture(a, "matrix-full-held-A", true)); Pump(() => fakeCalls == fullBefore + 1);
                for (int i = 0; i < 4; i++) Check("queue_slot_" + (i + 1) + "_accepted", Capture(q[i], "matrix-queue-" + i) && Pending() == i + 1);
                Check("queue_has_exactly_four_waiting", Pending() == 4 && activeHttp == 1);
                Immediate(b, "L1", b.Reply, "queue_full_L1_hit_still_displays");
                Check("queue_full_hit_does_not_consume_slot", Pending() == 4 && !fullGate.Task.IsCompleted);
                long latestBeforeReject = (long)Get("latestManualSequence")!;
                bool fifth = Capture(q[4], "matrix-fifth-miss");
                Check("fifth_miss_refused_without_revoking_last_hit", !fifth && Pending() == 4 && (long)Get("latestManualSequence")! == latestBeforeReject && Raw() == b.Reply);
                fullGate.TrySetResult(); Pump(Idle, 25000);
                Check("four_accepted_jobs_all_saved", Idle() && fakeCalls == fullBefore + 5 && q.Take(4).All(f => Journal().Any(row => row.Text == f.Reply && row.RegionId == primary.Id && row.SourceId == originalSource)));
                Check("older_queued_jobs_do_not_replace_latest_manual_hit", Raw() == b.Reply, "Reader keeps newest manual reading intent while older jobs complete into history/cache");

                // 全部來自真擷取，不從目前選區反推完成工作的來源。
                var abcGate = HoldNext(); int abcCalls = fakeCalls;
                Check("ABC_A_capture_accepted", Capture(a, "matrix-ABC-A", true)); Pump(() => fakeCalls == abcCalls + 1);
                var workA = Get("activeSavedWork")!;
                Check("ABC_B_capture_accepted", Capture(q[0], "matrix-ABC-B", true));
                Check("ABC_C_capture_accepted", Capture(q[1], "matrix-ABC-C", true));
                var workB = PendingWorks()[0]; var workC = PendingWorks()[1];
                string[] abcCaptures = { WorkCapture(workA), WorkCapture(workB), WorkCapture(workC) };
                var capturedAt = new[] { workA, workB, workC }.Select(work => (DateTimeOffset)WorkOrigin(work).GetType().GetProperty("CapturedAt")!.GetValue(WorkOrigin(work))!).ToArray();
                Check("ABC_have_independent_capture_identity_and_time", abcCaptures.Distinct().Count() == 3 && capturedAt.SequenceEqual(capturedAt.OrderBy(at => at)));
                Select(other); abcGate.TrySetResult(); Pump(Idle, 20000);
                // Journal ID使用RequestId，原CaptureId在Log；此處以API順序、內容和capturedAt核對，不猜ID。
                var abcExpected = new[] { a, q[0], q[1] };
                var abcRows = Journal().Where(row => capturedAt.Contains(row.CapturedAt)).ToArray();
                Check("ABC_late_replies_keep_original_game_region_source", Idle() && abcRows.Length == 3 && abcRows.All(row => row.GameId == game.Id && row.RegionId == primary.Id && row.SourceId == originalSource) && abcExpected.All(f => abcRows.Any(row => row.Text == f.Reply)));
                Check("ABC_wire_uses_button_time_snapshots", wires.Skip(abcCalls).Take(3).Select(w => w.Fixture).SequenceEqual(abcExpected.Select(f => f.Name)));
                Check("ABC_history_source_images_keep_original_snapshots", abcRows.All(row => File.Exists(row.SourceImage)) && abcRows.All(row =>
                {
                    using var im = new Bitmap(row.SourceImage); var encoded = ImageTranslationService.EncodeForUpload(im, false);
                    using var ms = new MemoryStream(encoded.Bytes); using var normalized = new Bitmap(ms);
                    return abcExpected.Any(f => f.Reply == row.Text && f.WireIdentity == PixelIdentity(normalized));
                }));
                Select(primary);
                Immediate(q[0], "L1", q[0].Reply, "ABC_B_result_reuses_original_cache_after_switch_back");
                Immediate(q[1], "L1", q[1].Reply, "ABC_C_result_reuses_original_cache_after_switch_back");

                Immediate(b, "L1", b.Reply, "freeze_setup_manual_snapshot");
                var reader = Reader()!; IntPtr hwnd = reader.Handle; string beforeFreeze = VisibleReaderText();
                int renderBefore = reader.RenderCount; ToggleFreeze();
                int callsBeforeFreeze = fakeCalls;
                Check("freeze_cache_hit_is_accepted", Capture(c2, "matrix-freeze-hit")); Application.DoEvents();
                Check("freeze_retains_visible_manual_reading", (bool)typeof(TranslationReaderForm).GetField("paused", Hidden)!.GetValue(reader)! && beforeFreeze == VisibleReaderText() && reader.RenderCount == renderBefore && reader.Handle == hwnd && IsWindowVisible(hwnd),
                    "Checks rendered text/control render count, not CurrentEntries which legitimately stores pending latest data");
                ToggleFreeze();
                Check("resume_renders_latest_without_HTTP", ReaderText().Contains(c2.Reply) && fakeCalls == callsBeforeFreeze && reader.Handle == hwnd && IsWindowVisible(hwnd));
            }

            if (mode is "all" or "auto")
            {
                // 以真正HWND擷取的Battle ROI建立工作，再走同一EnqueueSavedWork；不寫入cache、答案或顯示欄位。
                if (!Journal().Any(row => row.Text == d10.Reply)) Seed(d10);
                var autoCheck = (CheckBox)Get("rememberedAuto")!;
                // 正常CheckedChanged會立刻發起Observe；本項測試控制排程而非觀察Timer，先用其現有busy守門隔離一次回呼。
                Set("rememberedAutoBusy", true); autoCheck.Checked = true;
                ((System.Windows.Forms.Timer)Get("rememberedAutoTimer")!).Stop(); Set("rememberedAutoBusy", false);
                Set("rememberedPlans", new[] { new Form1.RememberedPanelPlan(primary.Id, primary.Name, Roi, Roi.Size, false, Array.Empty<Form1.RememberedPanelFrame>()) { ContentType = "戰鬥" } });
                object AutoWork(Fixture fixture, string trigger)
                {
                    source.Image = fixture.Image; source.Refresh(); FocusSource();
                    var resolved = ((WindowCaptureSource Source, Rectangle Client, Rectangle Area))Call("ResolveSavedRegion")!;
                    var image = (Bitmap)Call("CaptureGameWindow", resolved.Source, resolved.Area)!;
                    var type = typeof(Form1).GetNestedType("ManualCaptureOrigin", BindingFlags.NonPublic)!;
                    object origin = Activator.CreateInstance(type, DateTimeOffset.Now, game.Id, game.Name, primary.Id, originalSource, resolved.Area)!;
                    type.GetProperty("ClientRegion")!.SetValue(origin, Roi);
                    return Call("FreezeSavedWork", image, origin, "戰鬥", trigger, false)!;
                }
                // A先開始，接B/C人工；晚捕獲的自動候選不可撤銷人工C的讀取意圖。
                var manualGate = HoldNext(); int start = fakeCalls;
                Check("auto_case_A_manual_accepted", Capture(a, "matrix-auto-held-A", true)); Pump(() => fakeCalls == start + 1);
                Check("auto_case_B_manual_accepted", Capture(q[2], "matrix-auto-manual-B", true));
                Check("auto_case_C_manual_accepted", Capture(q[3], "matrix-auto-manual-C", true));
                var oldAuto = AutoWork(d10, "automatic_battle_matrix_before_clear");
                var cWork = PendingWorks().Last();
                Check("new_auto_does_not_revoke_latest_manual_C", (bool)Call("EnqueueSavedWork", oldAuto, true)! && !(bool)Call("SavedWorkCanPresent", oldAuto)! && (bool)Call("SavedWorkCanPresent", cWork)!);
                manualGate.TrySetResult(); Pump(Idle, 25000);
                Check("manual_C_survives_auto_captured_before_queue_clear", Idle() && Raw() == q[3].Reply && ReaderText().Contains(q[3].Reply), "old auto may build history, cannot take Reader");
                var freshAuto = AutoWork(d10, "automatic_battle_matrix_after_clear");
                bool qualified = (bool)Call("SavedWorkCanPresent", freshAuto)!;
                bool acceptedAuto = (bool)Call("EnqueueSavedWork", freshAuto, true)!;
                Pump(() => Raw() == d10.Reply, 5000);
                Check("new_auto_after_manual_clear_may_resume_Reader", qualified && acceptedAuto && Raw() == d10.Reply && ReaderText().Contains(d10.Reply),
                    $"eligibility={qualified}; accepted={acceptedAuto}; layer={Layer()}; raw={Raw()}");
                Immediate(b, "L1", b.Reply, "auto_freeze_setup_manual_reading");
                var pausedReader = Reader()!; IntPtr pausedHwnd = pausedReader.Handle;
                string frozenVisible = VisibleReaderText(); int frozenRenders = pausedReader.RenderCount;
                ToggleFreeze(); int autoFreezeCalls = fakeCalls;
                var frozenAuto = AutoWork(d10, "automatic_battle_matrix_while_frozen");
                bool frozenAccepted = (bool)Call("EnqueueSavedWork", frozenAuto, true)!;
                Pump(() => Raw() == d10.Reply, 5000);
                Check("freeze_keeps_manual_reading_when_new_auto_arrives", frozenAccepted && Raw() == d10.Reply && VisibleReaderText() == frozenVisible &&
                    pausedReader.RenderCount == frozenRenders && pausedReader.Handle == pausedHwnd && IsWindowVisible(pausedHwnd) && fakeCalls == autoFreezeCalls,
                    "New eligible auto is received, rendered manual text stays frozen; no API");
                ToggleFreeze();
                Check("unfreeze_can_show_new_auto_without_HTTP", ReaderText().Contains(d10.Reply) && fakeCalls == autoFreezeCalls && pausedReader.Handle == pausedHwnd);
                autoCheck.Checked = false; ((System.Windows.Forms.Timer)Get("rememberedAutoTimer")!).Stop();
            }
            Check("wire_always_native_size_gray", wires.Count > 0 && wires.All(w => w.Gray && w.NativeSize), "Independent R=G=B and dimensions check on each actual transport payload");
            Check("API_execution_stays_serial", maxHttp == 1 && activeHttp == 0);
            Check("all_work_drained_at_end", Idle() && Pending() == 0 && Get("savedAutomaticWork") == null);
        }
        finally
        {
            foreach (var gate in gates) gate.TrySetResult(); Pump(Idle, 8000);
            File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new
            {
                scope = "Actual HWND CaptureSavedWork, real product queue/cache/Reader, controlled HTTP transport; NOT natural game/controller/provider acceptance",
                mode, dll_sha256 = expectedSha, loaded_dll = typeof(Form1).Assembly.Location,
                checks, fake_http = fakeCalls, real_http = 0, max_inflight_http = maxHttp, final_inflight_http = activeHttp,
                final_manual_pending = Pending(), wires, finished_at = DateTimeOffset.Now
            }, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(output, "journal-summary.json"), JsonSerializer.Serialize(Journal(), new JsonSerializerOptions { WriteIndented = true }));
            if (Reader() is { } reader) reader.Close(); source.Close();
            foreach (var fixture in fixtureList) fixture.Image.Dispose();
        }
        return checks.All(row => row.Pass) ? 0 : 1;
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls) { yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }
    private static string HashFile(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    private static Bitmap Render(string text, int shiftY)
    {
        var image = new Bitmap(ImageSize.Width, ImageSize.Height, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(image); g.Clear(Color.Black);
        using var font = new Font("Microsoft JhengHei UI", 14, GraphicsUnit.Pixel);
        g.DrawString(text, font, Brushes.White, 14, 14 + shiftY); return image;
    }
    private static Bitmap Natural(string name)
    {
        using var frame = new Bitmap(Path.Combine(NaturalRoot, name));
        return frame.Clone(new Rectangle(70, 420, 730, 205), PixelFormat.Format24bppRgb);
    }
    private static string PixelIdentity(Bitmap input)
    {
        using var copy = new Bitmap(input.Width, input.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(copy)) { g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy; g.DrawImageUnscaled(input, 0, 0); }
        var locked = copy.LockBits(new Rectangle(Point.Empty, copy.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] data = new byte[copy.Width * copy.Height * 3], row = new byte[Math.Abs(locked.Stride)];
        try
        {
            for (int y = 0; y < copy.Height; y++)
            {
                Marshal.Copy(IntPtr.Add(locked.Scan0, y * locked.Stride), row, 0, row.Length);
                for (int x = 0; x < copy.Width; x++) { int at = (y * copy.Width + x) * 3; data[at] = row[x * 4]; data[at + 1] = row[x * 4 + 1]; data[at + 2] = row[x * 4 + 2]; }
            }
        }
        finally { copy.UnlockBits(locked); }
        return Convert.ToHexString(SHA256.HashData(data));
    }
    private static bool Gray(Bitmap input)
    {
        for (int y = 0; y < input.Height; y++) for (int x = 0; x < input.Width; x++)
        { var c = input.GetPixel(x, y); if (c.R != c.G || c.G != c.B) return false; }
        return true;
    }
    private sealed class Source : Form
    {
        internal Bitmap? Image;
        protected override void OnPaint(PaintEventArgs e) { e.Graphics.Clear(Color.Black); if (Image != null) e.Graphics.DrawImageUnscaled(Image, Roi.Location); }
    }
    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
    private sealed record Fixture(string Name, Bitmap Image, string Reply, string WireIdentity);
    private sealed record CheckRow(string Name, bool Pass, string Kind, string Evidence, string ProductDllSha256);
    private sealed record WireRow(int Number, string Fixture, string PixelIdentity, bool Gray, bool NativeSize, DateTimeOffset SentAt);
}
