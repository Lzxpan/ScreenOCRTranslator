using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator
{
    internal static class Program
    {
        internal static bool ManualTestOnly => true;
        private const string InstanceMutexName = @"Local\ScreenOCRTranslator.SingleInstance";
        private const string InstanceActivationName = @"Local\ScreenOCRTranslator.Activate";

        /// <summary>
        /// 應用程式的主要進入點。
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--det-training")
            {
                MessageBox.Show("本測試版只開放完整面板翻譯，不包含模型訓練。", "隔離測試版本");
                return;
            }
            if (args.Length is >= 2 and <= 4 && args[0] == "--det-training")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string modelRoot = System.IO.Path.Combine(System.IO.Path.GetFullPath(args[1]), "DetectorModels");
                using var training = new DetectionTraining.TrainingWindow(modelRoot, args.ElementAtOrDefault(2), args.ElementAtOrDefault(3));
                Application.Run(training);
                return;
            }
            if (args.Length == 2 && args[0] == "--local-vision-ui-preview")
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                using var dialog = new LocalVisionOptionsForm(new GameProfile { Name = "V2.3.2 本機診斷（不保存遊戲設定）" }, null);
                dialog.ShowDialog();
                System.IO.File.WriteAllText(args[1], Newtonsoft.Json.JsonConvert.SerializeObject(new {
                    version = typeof(Program).Assembly.GetName().Version.ToString(), dialog.DeviceDpi, dialog.ClientSize,
                    selected = dialog.Detector, result = dialog.DialogResult.ToString(), production_settings_loaded = false
                }, Newtonsoft.Json.Formatting.Indented));
                return;
            }
            // 2026-10-27 Steve Peng：明確的離線診斷入口；不進主窗、不讀憑證、不呼叫雲端。
            if (args.Length == 3 && args[0] == "--local-vision-replay")
            {
                try { LocalVisionReplay.Run(args[1], args[2]); }
                catch (Exception ex)
                {
                    Environment.ExitCode = 1;
                    System.IO.File.WriteAllText(args[2] + "-error.txt", ex.ToString(), new System.Text.UTF8Encoding(false));
                }
                return;
            }
            // 2026-10-07 Steve Peng：明確命令才保存單張本機診斷影像；不載入設定、讀取金鑰或呼叫雲端。
            if(args.Length==3&&args[0]=="--text-first-diagnostic")
            {
                try {ExportTextDiagnostic(args[1],args[2]);}
                catch {Environment.ExitCode=1;}
                return;
            }
            // 2026-10-06 Steve Peng：正式單檔的本機偵測驗證，不初始化使用者設定或呼叫雲端。
            if (args.Length == 3 && args[0] == "--detector-smoke")
            {
                try
                {
                    using var detector = new TextRegionDetector();
                    using var image = new System.Drawing.Bitmap(args[1]);
                    var boxes = detector.Detect(image);
                    double firstDetectMs=detector.PreprocessMs+detector.InferenceAndPostprocessMs+detector.RestoreCoordinatesMs;
                    var warm=new List<double>();
                    for(int i=0;i<20;i++){detector.Detect(image);warm.Add(detector.PreprocessMs+detector.InferenceAndPostprocessMs+detector.RestoreCoordinatesMs);}
                    // 2026-12-02 Steve Peng：同一單檔實際載入內嵌B8及原有讀取器，驗證managed/native ORT可共同開啟模型。
                    using var digitResource=typeof(Program).Assembly.GetManifestResourceStream("ScreenOCRTranslator.BattleDigitsB8");
                    using var digitBytes=new System.IO.MemoryStream();
                    digitResource.CopyTo(digitBytes);
                    using var digitReader=new NumericPrototype.LocalDigitReader(digitBytes.ToArray());
                    using var process=System.Diagnostics.Process.GetCurrentProcess();
                    using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();
                    System.IO.File.WriteAllText(args[2], Newtonsoft.Json.JsonConvert.SerializeObject(new {
                        model = "PP-OCRv3-cn", backend = "OpenCV-CPU", model_hash = TextRegionDetector.ModelHash,
                        detector.LoadMs, detector.InputSize, detector.PreprocessMs, detector.InferenceAndPostprocessMs,
                        detector.RestoreCoordinatesMs, firstDetectMs, warm_reused_ms=warm,
                        elevated=new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator),
                        b8_sha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(digitBytes.ToArray())),
                        onnx_managed=typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly.GetName().Version.ToString(),
                        onnx_native=process.Modules.Cast<System.Diagnostics.ProcessModule>().Where(m=>m.ModuleName=="onnxruntime.dll")
                            .Select(m=>new {m.FileName,m.FileVersionInfo.ProductVersion}).ToArray(),
                        resources=typeof(Program).Assembly.GetManifestResourceNames(),
                        loaded_modules=process.Modules.Cast<System.Diagnostics.ProcessModule>().Select(m=>m.ModuleName).Order().ToArray(), boxes }, Newtonsoft.Json.Formatting.Indented));
                }
                catch (Exception ex) { Environment.ExitCode = 1; System.IO.File.WriteAllText(args[2], ex.GetType().Name + ": " + ex.Message); }
                return;
            }
            if(args.Length==2&&args[0]=="--licenses")
            {
                using var output=new System.IO.StreamWriter(args[1],false,new System.Text.UTF8Encoding(false));
                foreach(var name in typeof(Program).Assembly.GetManifestResourceNames().Where(n=>n.EndsWith("-LICENSE.txt",StringComparison.Ordinal)))
                {
                    output.WriteLine(name);using var stream=typeof(Program).Assembly.GetManifestResourceStream(name);
                    using var text=new System.IO.StreamReader(stream);output.WriteLine(text.ReadToEnd());
                }
                return;
            }
            // 2026-10-03 Steve Peng：供獨立候選版核對設定位置，不載入視窗或輸出設定值。
            if (args.Length == 1 && args[0] == "--settings-path")
            {
                foreach (System.Configuration.SettingsProperty property in Properties.Settings.Default.Properties)
                    _ = Properties.Settings.Default[property.Name];
                Console.WriteLine(System.Configuration.ConfigurationManager.OpenExeConfiguration(
                    System.Configuration.ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath);
                return;
            }

            // 2026-10-30 Steve Peng：實際程式驗證改用明確指定的資料副本；不碰正式 profiles、金鑰或快取。
            // 未提供參數時維持原路徑與單一程序；隔離程序依資料目錄取得獨立鎖，仍走相同主窗／Provider。
            string diagnosticRoot = args.Length == 2 && args[0] == "--diagnostic-data-root" ? System.IO.Path.GetFullPath(args[1]) : null;
            bool defaultTestRoot = diagnosticRoot == null;
            // 2026-12-05 Steve Peng：雙擊使用Stage2遊戲資料；服務設定與DPAPI金鑰沿用Test-Shared。
            // 第一階段設定只讀匯入，正式版本與舊資料不覆寫。
            diagnosticRoot ??= System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenOCRTranslator", "Stage2-Test");
            Properties.Settings.Default.UpgradeRequired = false;
            if (!System.IO.File.Exists(System.Configuration.ConfigurationManager.OpenExeConfiguration(
                System.Configuration.ConfigurationUserLevel.PerUserRoamingAndLocal).FilePath))
            {
                Properties.Settings.Default.PreferredProvider = "OpenAI";
                Properties.Settings.Default.EnabledProviders = "OpenAI";
                Properties.Settings.Default.ModelName_OpenAI = "gpt-6.2-sol";
                Properties.Settings.Default.TargetLanguage = "zh-TW";
            }
            if (defaultTestRoot)
            {
                try { TestServiceSettings.Initialize(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(diagnosticRoot), "Test-Shared")); TestServiceSettings.ImportGameProfiles(diagnosticRoot); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException || ex is System.Xml.XmlException || ex is ArgumentException)
                { MessageBox.Show("共用設定未載入，原檔已保留。請先確認LLM設定再翻譯。\r\n" + ex.GetType().Name, "設定需要確認"); return; }
            }
            string instanceSuffix = diagnosticRoot == null ? "" : "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(diagnosticRoot.ToUpperInvariant()))).Substring(0,16);
            if (diagnosticRoot != null)
            {
                DiagnosticLog.Current = new DiagnosticLog(System.IO.Path.Combine(diagnosticRoot,"logs"));
                ImageTranslationService.EncodedImageDirectory=System.IO.Path.Combine(diagnosticRoot,"actual-uploads");
            }
            // 2026-10-15 Steve Peng：原本啟動事件固定寫入；建立視窗前先套用保存的 log 開關。
            DiagnosticLog.Current.Enabled = Properties.Settings.Default.EnableDiagnosticLog;
            using var activationSignal = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceActivationName + instanceSuffix);
            if (!TryAcquirePrimaryInstance(InstanceMutexName + instanceSuffix, out var primaryMutex))
            {
                SignalExistingInstance(InstanceActivationName + instanceSuffix);
                return;
            }

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 2026-10-05 Steve Peng：只觀察啟動、結束及未處理例外，不更換 WinForms 的例外處理方式。
            DiagnosticLog.Write("app.start", new { version = typeof(Program).Assembly.GetName().Version.ToString(),
                os = Environment.OSVersion.VersionString, runtime = Environment.Version.ToString(), is_64bit = Environment.Is64BitProcess });
            AppDomain.CurrentDomain.UnhandledException += (_, e) => DiagnosticLog.Write("app.unhandled_exception",
                new { exception_type = e.ExceptionObject?.GetType().Name, terminating = e.IsTerminating });
            using var mainForm = new Form1(diagnosticRoot);
            // 隔離試用先開在右側螢幕；不移動使用者其他程式，不修改正式版本設定。
            // 2026-12-06 Steve Peng：DISPLAY編號會隨配置改變；隔離版依桌面位置選右側，避免占用左側工作。
            var testScreen = Screen.AllScreens.OrderByDescending(screen => screen.Bounds.Left).FirstOrDefault();
            if (testScreen != null)
            {
                mainForm.StartPosition = FormStartPosition.Manual;
                mainForm.Location = new System.Drawing.Point(testScreen.WorkingArea.Right - mainForm.Width - 24, testScreen.WorkingArea.Top + 24);
            }
            _ = mainForm.Handle;
            using var stopActivationListener = new ManualResetEvent(false);
            var activationListener = StartActivationListener(mainForm, activationSignal, stopActivationListener);
            try { Application.Run(mainForm); }
            finally
            {
                stopActivationListener.Set();
                activationSignal.Set();
                activationListener.Join();
                DiagnosticLog.Write("app.end");
                primaryMutex.ReleaseMutex();
                primaryMutex.Dispose();
            }
        }

        // 功能：取得本登入工作階段的唯一啟動鎖。輸入為命名 Mutex；只有首次建立者持有鎖。
        // 輸出為持鎖物件；若已有程序，輸出 null。第二次啟動不等待鎖，避免再建立主視窗。
        internal static bool TryAcquirePrimaryInstance(string mutexName, out Mutex mutex)
        {
            mutex = new Mutex(false, mutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                return false;
            }

            if (mutex.WaitOne(0)) return true;
            mutex.Dispose();
            mutex = null;
            return false;
        }

        // 功能：通知既有程序還原主視窗。找不到命名事件時回傳 false，不建立替代程序。
        internal static bool SignalExistingInstance(string eventName)
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(eventName);
                return signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { return false; }
        }

        // 功能：在背景等待第二次啟動，並把系統匣還原工作交回 WinForms UI 執行緒。
        internal static Thread StartActivationListener(Form1 form, WaitHandle activation, WaitHandle stop)
        {
            var listener = new Thread(() =>
            {
                var waits = new[] { stop, activation };
                while (WaitHandle.WaitAny(waits) == 1)
                {
                    try
                    {
                        if (!form.IsDisposed && form.IsHandleCreated)
                            form.BeginInvoke(new Action(form.ActivateFromSecondaryLaunch));
                    }
                    catch (InvalidOperationException) { }
                }
            }) { IsBackground = true, Name = "SingleInstanceActivation" };
            listener.Start();
            return listener;
        }

        private static void ExportTextDiagnostic(string imagePath,string directory)
        {
            if(System.IO.Directory.Exists(directory)&&System.IO.Directory.EnumerateFileSystemEntries(directory).Any())
                throw new ArgumentException("診斷輸出必須使用新的空目錄。");
            System.IO.Directory.CreateDirectory(directory);
            using var image=new System.Drawing.Bitmap(imagePath);
            using var detector=new TextRegionDetector();var boxes=detector.Detect(image);
            var regions=SceneRegionDetector.FromDetections(image,boxes);
            image.Save(System.IO.Path.Combine(directory,"source.png"));var mapping=new List<object>();
            foreach(var region in regions.Take(SceneRegionDetector.MaximumDetectedRegions))
            {
                var sourceDomain=new System.Drawing.Rectangle(System.Drawing.Point.Empty,image.Size);
                var outer=ProfileGeometry.ToScreen(region.Bounds,sourceDomain);
                var inner=ProfileGeometry.ToScreen(region.TextBounds,outer);
                using var crop=image.Clone(inner,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var feature=TextRegionMap.SelectDetected(RegionChangeDetector.Analyze(crop,region),region);
                var metrics=TextRegionMap.MeasureSourceText(crop,region,feature,0);
                var evidence=TextRegionMap.SourceEvidence(crop,region,feature,feature);
                crop.Save(System.IO.Path.Combine(directory,region.Id+"-crop.png"));
                // 2026-10-11 Steve Peng：診斷沿用完整原圖與等比例縮圖；取消舊遮罩、ID側欄及重拼，與單區正式送圖一致。
                using var prepared=Form1.DownscaleForAi(crop,targetLinePx:28,minLinePx:24,cropToInk:false,
                    maxWidth:crop.Width,maxHeight:crop.Height,maxPixels:int.MaxValue,minScaleHard:region.Kind==RegionKind.Menu?1:.5f).Image;
                prepared.Save(System.IO.Path.Combine(directory,region.Id+"-request.png"));
                var upload=ImageTranslationService.EncodeForUpload(prepared,true);
                using var encoded=new System.IO.MemoryStream(upload.Bytes);
                using var sent=System.Drawing.Image.FromStream(encoded);
                mapping.Add(new {region_id=region.Id,capture_id=0,outer,inner,region.Kind,region.TextOnlyDetection,region.RowEdges,region.ColumnEdges,
                    logical_areas=feature.TextAreas,safe_overlay_areas=feature.SafeAreas,source_metrics=metrics,
                    ink_evidence=evidence.Ink,row_mapping_evidence=evidence.Mapping,request_width=prepared.Width,request_height=prepared.Height,
                    upload_width=sent.Width,upload_height=sent.Height,upload_bytes=upload.Bytes.Length,
                    members=boxes.Select((b,i)=>new {line_id="line_"+(i+1),b.Bounds,b.Score,b.Polygon}).Where(b=>outer.Contains(new System.Drawing.Point(b.Bounds.Left+b.Bounds.Width/2,b.Bounds.Top+b.Bounds.Height/2))).ToArray()});
            }
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory,"mapping.json"),Newtonsoft.Json.JsonConvert.SerializeObject(new {
                source="explicit local file, not automatically a raw capture or ground truth",capture_id=0,
                model="PP-OCRv3-cn",backend="OpenCV-CPU",model_hash=TextRegionDetector.ModelHash,image.Width,image.Height,
                detector.InputSize,detector.PreprocessMs,detector.InferenceAndPostprocessMs,detector.RestoreCoordinatesMs,
                raw_boxes=boxes.Select((b,i)=>new {line_id="line_"+(i+1),b.Bounds,b.Score,b.Polygon}),groups=mapping,
                verified=false,cloud_requests=0},Newtonsoft.Json.Formatting.Indented),new System.Text.UTF8Encoding(false));
        }
    }
}
