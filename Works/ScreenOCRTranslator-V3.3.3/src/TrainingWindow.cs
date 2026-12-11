using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator.DetectionTraining;

// 2026-11-17 Steve Peng：原訓練工作流程接到 WinForms。訓練視窗擁有自己的程序和資料，監看不等待此視窗。
internal sealed partial class TrainingWindow : Form
{
    private readonly string modelRoot;
    private readonly Func<IntPtr, bool> monitoringTarget;
    private readonly Func<string, Task<string>> scheduleTrial;
    private readonly Func<string> selectedModelGame;
    private readonly Func<Task> prepareManualTraining;
    private readonly string backend = Path.Combine(AppContext.BaseDirectory, "TrainingBackend", "det_tool.py");
    private readonly TabControl tabs = new() { Dock = DockStyle.Fill };
    private readonly ListBox images = new() { Name = "trainingImages", Dock = DockStyle.Left, Width = 190, DisplayMember = nameof(TrainingImage.Label) };
    private readonly AnnotationCanvas canvas = new() { Name = "annotationCanvas" };
    private readonly TextBox game = new() { Width = 105 }, scene = new() { Width = 105 }, language = new() { Width = 80 };
    private readonly ComboBox review = Choice("待覆核", "已覆核有字", "已覆核無字");
    private readonly ComboBox split = Choice("auto", "train", "val", "test");
    private readonly CheckBox clean = new() { Text = "確認原圖無回貼", AutoSize = true };
    private readonly string environment;
    private readonly Label recipeLine = Line(30), recipePolicy = Line(30), recipeStart = Line(30), projectCounts = Line();
    private Button beginTraining, continueTraining;
    private TrainingRecipe recipe;
    private readonly string projectHistory;
    private readonly string gameScope, defaultModel;
    private readonly Func<AnnotationDetector> suggestDetector;
    private readonly ComboBox evalSplit = Choice("val", "test"), previewKind = Choice("套件基準預測", "訓練後預測", "原圖", "覆核標註");
    private readonly PictureBox preview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    private readonly Label comparisonLine = Line();
    private readonly Label projectLine = Line(), datasetLine = Line(), checkpointLine = Line(), bundleLine = Line(), evaluationLine = Line();
    private readonly Label status = Line(36);
    private readonly TextBox output = new() { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Bottom, Height = 144 };
    private readonly Button stop = new() { Text = "停止並保存", AutoSize = true, Enabled = false },
        kill = new() { Text = "強制停止", AutoSize = true, Enabled = false };
    private TrainingProject project;
    private TrainingImage current;
    private TrainingJob active;
    private string dataset, checkpoint, bundle, trainingRun, comparison, comparisonSource;
    private string latestEvaluation, evaluatedCheckpointSha, evaluatedBundle;
    private bool dirty, busy, choosingImage;

    internal TrainingWindow(string modelRoot, string trainingHome = null, string projectFile = null,
        WindowCaptureSource.Target initialWindow = null, string initialGameId = null, Func<IntPtr, bool> monitoringTarget = null,
        Func<string, Task<string>> scheduleTrial = null, Func<string> selectedModelGame = null,
        Func<Task> prepareManualTraining = null, Func<AnnotationDetector> suggestDetector = null,
        string initialModel = DetectorBundleStore.V3Family)
    {
        this.modelRoot = modelRoot;
        this.monitoringTarget = monitoringTarget;
        this.scheduleTrial = scheduleTrial;
        this.selectedModelGame = selectedModelGame;
        this.prepareManualTraining = prepareManualTraining;
        this.suggestDetector = suggestDetector;
        gameScope = initialGameId;
        defaultModel = initialModel;
        var scope = DetectorBundleStore.IsGameId(gameScope) ? gameScope : "local";
        projectHistory = Path.Combine(Path.GetDirectoryName(modelRoot), $"last-training-project-{scope}.txt");
        recipe = TrainingRecipe.Default(defaultModel, gameScope);
        Text = "文字偵測器訓練";
        Name = "detectorTraining";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1100, 740);
        MinimumSize = new Size(880, 640);
        environment = trainingHome ?? Environment.GetEnvironmentVariable("SCREENOCR_DET_TRAINING_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenOCRTranslator", "det-training");
        if (!string.IsNullOrWhiteSpace(initialGameId)) game.ReadOnly = true;
        tabs.TabPages.Add(BuildDataPage());
        tabs.TabPages.Add(BuildCapturePage(initialWindow, initialGameId));
        tabs.TabPages.Add(BuildTrainingPage());
        tabs.TabPages.Add(BuildModelPage());
        stop.Click += (_, _) => TryLocal(StopTraining);
        kill.Click += (_, _) => TryLocal(KillTraining);
        var progress = Bar(40, stop, kill, stopCapture, status);
        status.Width = 760;
        progress.Dock = DockStyle.Bottom;
        Controls.Add(tabs);
        Controls.Add(progress);
        Controls.Add(output);
        images.SelectedIndexChanged += (_, _) => TryLocal(ChooseImage);
        canvas.Changed += () =>
        {
            current.AnnotationVersion++;
            current.Review = "pending";
            review.SelectedIndex = 0;
            dirty = true;
            RefreshPaths();
        };
        previewKind.SelectedIndexChanged += (_, _) => TryLocal(ShowComparison);
        FormClosing += (_, e) =>
        {
            if (trainingRun != null)
            {
                e.Cancel = true;
                CloseTrainingAfterSave(null);
            }
            else if (busy) { status.Text = "請先等作業完成。"; e.Cancel = true; }
            else
            {
                e.Cancel = !ConfirmLeave();
                if (!e.Cancel) StopCapture("已結束遊戲取樣。");
            }
        };
        RefreshPaths();
        status.Text = "待命 · 請選擇資料與訓練操作。";
        if (projectFile != null) TryLocal(() => SetProject(TrainingProject.Open(projectFile)));
        else if (File.Exists(projectHistory)) TryLocal(RestoreRecentProject);
    }

    private TabPage BuildDataPage()
    {
        var page = new TabPage("資料與標註");
        var draw = Choice("矩形", "四邊形", "選取／調整");
        var role = Choice("文字", "忽略", "保護圖元");
        draw.SelectedIndexChanged += (_, _) => canvas.Mode = (string)draw.SelectedItem;
        role.SelectedIndexChanged += (_, _) => canvas.Role = new[] { "text", "ignore", "guard" }[role.SelectedIndex];
        var fileActions = Bar(38, Button("新增專案", NewProject), Button("開啟專案", OpenProject), Button("匯入原圖", ImportImages),
            Button("儲存專案", Save), Work("建立資料集切分", BuildDataset));
        var drawing = Bar(40, draw, role, Button("放大", () => canvas.Zoom(1)), Button("縮小", () => canvas.Zoom(-1)),
            Button("刪除選取框", canvas.DeleteSelection), Button("復原", () => canvas.Undo(false)), Button("重做", () => canvas.Undo(true)),
            Work("產生建議框", Prelabel));
        var metadata = Bar(70, Caption("遊戲"), game, Caption("場景群"), scene, Caption("原文語言"), language,
            review, split, clean, Button("套用中繼資料", ApplyMetadata),
            Caption("切分 auto：按場景分組 · train：學習 · val：挑選模型 · test：最後驗收"));
        metadata.Controls.Add(Caption("同場景使用同組。保護圖元保留原畫面，忽略框排除該區訓練，不標框的已確認背景可供學習。"));
        page.Controls.Add(projectCounts);
        page.Controls.Add(canvas);
        page.Controls.Add(images);
        page.Controls.Add(drawing);
        page.Controls.Add(metadata);
        page.Controls.Add(projectLine);
        page.Controls.Add(fileActions);
        return page;
    }

    private TabPage BuildTrainingPage()
    {
        var page = new TabPage("訓練");
        var host = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        host.SuspendLayout();
        host.Controls.Add(recipeLine);
        host.Controls.Add(recipeStart);
        host.Controls.Add(recipePolicy);
        bool envReady = File.Exists(Path.Combine(environment, "venv", "Scripts", "python.exe")) && File.Exists(backend);
        host.Controls.Add(Bar(38, Caption(envReady ? "CPU 訓練環境可用" : "缺少 CPU 訓練環境 · 請使用原安裝入口修復。"),
            Work("檢查環境", async () =>
            {
                string file = NewOutput("environment") + ".json";
                await Run(file, ["check", "--output", file, "--model", recipe.Model]);
            })));
        host.Controls.Add(Bar(38, Button("載入遊戲配方", LoadRecipe), Button("儲存目前配方", Save),
            Button("選擇資料快照", () =>
            {
                string file = SelectFile("封存清單|sealed.json");
                if (file != null) { dataset = Path.GetDirectoryName(file); RememberPaths(); }
            }), Button("開啟訓練結果", OpenResults)));
        host.Controls.Add(datasetLine);
        host.Controls.Add(checkpointLine);
        beginTraining = Work("開始訓練", () => Train(smoke: false, resume: false));
        continueTraining = Work("繼續訓練", () => Train(smoke: false, resume: true));
        host.Controls.Add(Bar(38, beginTraining, continueTraining, Button("進階操作", ShowTrainingOptions)));
        foreach (Control row in host.Controls) row.Dock = DockStyle.None;
        host.ResumeLayout();
        page.Controls.Add(host);
        return page;
    }

    private TabPage BuildModelPage()
    {
        var page = new TabPage("評估與模型");
        previewKind.SelectedIndex = 1;
        var actions = Bar(38, Work("匯出選定 checkpoint", ExportModel), Button("載入模型套件", () =>
        {
            string file = SelectFile("模型套件|bundle.json");
            if (file != null) LoadBundle(file);
        }), Work("比較選取圖片", CompareImage), previewKind, evalSplit, Work("評估切分", Evaluate), Work("匯入即時偵測器", ImportModel));
        page.Controls.Add(preview);
        page.Controls.Add(comparisonLine);
        page.Controls.Add(evaluationLine);
        page.Controls.Add(bundleLine);
        if (scheduleTrial != null)
            page.Controls.Add(Bar(38, Work("下次監看試用", async () =>
            {
                string receipt = SelectFile("V3 試用驗收|trial-ready.json");
                if (receipt != null) status.Text = await scheduleTrial(receipt);
            }), Work("回到上次可用模型", async () => status.Text = await scheduleTrial(null))));
        page.Controls.Add(Bar(38, Work("準備貢獻包", PrepareContribution)));
        page.Controls.Add(actions);
        return page;
    }

    private Button Button(string name, Action action)
    {
        var button = new Button { Text = name, AutoSize = true, Height = 29 };
        button.Click += (_, _) => TryLocal(action);
        return button;
    }

    private Button Work(string name, Func<Task> action)
    {
        var button = new Button { Text = name, AutoSize = true, Height = 29 };
        button.Click += async (_, _) => await PerformTrainingWork(action);
        return button;
    }

    private static FlowLayoutPanel Bar(int height, params Control[] controls)
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = height, Width = 1020 };
        bar.Controls.AddRange(controls);
        return bar;
    }

    private static Label Line(int height = 24) => new() { Dock = DockStyle.Top, Height = height, Width = 1010, AutoEllipsis = true };
    private static Label Caption(string text) => new() { AutoSize = true, Text = text, Padding = new Padding(0, 5, 0, 0) };
    private static ComboBox Choice(params string[] values)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 125 };
        box.Items.AddRange(values);
        box.SelectedIndex = 0;
        return box;
    }

    private void TryLocal(Action action)
    {
        try { action(); }
        catch (Exception ex) { status.Text = ex.Message; output.AppendText(ex.Message + Environment.NewLine); }
    }

    private bool ConfirmLeave()
    {
        if (!dirty && !HasMetadataChanges()) return true;
        var choice = MessageBox.Show(this, "要儲存目前的資料與標註嗎？", "偵測器訓練", MessageBoxButtons.YesNoCancel);
        if (choice == DialogResult.Cancel) return false;
        if (choice == DialogResult.No) return true;
        TryLocal(Save);
        return !dirty;
    }

    private string SelectFile(string filter)
    {
        using var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
    }

    private void NewProject()
    {
        RequireCaptureStopped();
        if (!ConfirmLeave()) return;
        using var dialog = new FolderBrowserDialog { Description = "選擇新訓練專案的資料夾" };
        if (dialog.ShowDialog(this) == DialogResult.OK) SetProject(TrainingProject.New(dialog.SelectedPath));
    }

    private void OpenProject()
    {
        RequireCaptureStopped();
        if (!ConfirmLeave()) return;
        string file = SelectFile("標註專案|project.json");
        if (file != null) SetProject(TrainingProject.Open(file));
    }

    private void SetProject(TrainingProject value)
    {
        var settings = value.Recipe ?? TrainingRecipe.Default(defaultModel, gameScope);
        settings.Validate();
        ValidateRecipeGame(settings, value);
        recipe = settings;
        project = value;
        dataset = FindExisting(project.Resolve(project.LastDataset), Directory.Exists);
        checkpoint = FindExisting(project.Resolve(project.LastCheckpoint), File.Exists);
        bundle = FindExisting(project.Resolve(project.LastBundle), File.Exists);
        current = null;
        canvas.ShowImage(null, null);
        dirty = false;
        choosingImage = true;
        images.Items.Clear();
        images.Items.AddRange(project.Images.Cast<object>().ToArray());
        choosingImage = false;
        if (images.Items.Count > 0) images.SelectedIndex = 0;
        if (checkpoint != null)
        {
            try { SelectCheckpoint(checkpoint, remember: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or KeyNotFoundException)
            {
                checkpoint = null;
                status.Text = "待命 · 最近的 checkpoint 無法驗證，請選擇完整保存點。";
            }
        }
        RefreshPaths();
        Directory.CreateDirectory(Path.GetDirectoryName(projectHistory));
        File.WriteAllText(projectHistory, project.ProjectFile);
    }

    private static string FindExisting(string path, Func<string, bool> exists) => path != null && exists(path) ? path : null;

    private void ImportImages()
    {
        RequireProject();
        using var dialog = new OpenFileDialog { Filter = "原圖|*.png;*.jpg;*.jpeg;*.bmp", Multiselect = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        int count = 0;
        foreach (string path in dialog.FileNames)
        {
            if (project.Import(path) is not { } item) continue;
            dirty = true;
            images.Items.Add(item);
            count++;
        }
        if (images.SelectedIndex < 0 && images.Items.Count > 0) images.SelectedIndex = 0;
        status.Text = $"已匯入 {count} 張原圖。";
    }

    private void ChooseImage()
    {
        if (choosingImage || images.SelectedItem is not TrainingImage next || ReferenceEquals(current, next)) return;
        try
        {
            ApplyMetadata();
            var bitmap = project.LoadImage(next);
            current = next;
            canvas.ShowImage(next, bitmap);
            game.Text = string.IsNullOrWhiteSpace(next.GameId) ? gameScope ?? recipe.GameId ?? "" : next.GameId;
            scene.Text = next.SceneGroupId;
            language.Text = string.IsNullOrWhiteSpace(next.Language) ? "ja" : next.Language;
            review.SelectedIndex = next.Review == "text" ? 1 : next.Review == "empty" ? 2 : 0;
            split.SelectedItem = next.Split;
            clean.Checked = next.CleanSource;
        }
        catch
        {
            choosingImage = true;
            images.SelectedItem = current;
            choosingImage = false;
            throw;
        }
    }

    private void ApplyMetadata()
    {
        if (current == null) return;
        string reviewed = new[] { "pending", "text", "empty" }[review.SelectedIndex];
        if (reviewed == "text" && !current.Regions.Any(r => r.Role == "text") ||
            reviewed == "empty" && current.Regions.Any(r => r.Role != "guard"))
            throw new InvalidDataException("覆核狀態與畫面標註不符。請修正框或覆核狀態。");
        if (!HasMetadataChanges()) return;
        (current.GameId, current.SceneGroupId, current.Language, current.Review, current.Split, current.CleanSource) =
            (game.Text.Trim(), scene.Text.Trim(), language.Text.Trim(), reviewed, (string)split.SelectedItem, clean.Checked);
        current.AnnotationVersion++;
        dirty = true;
        RefreshPaths();
        choosingImage = true;
        int index = images.Items.IndexOf(current);
        if (index >= 0) images.Items[index] = current;
        choosingImage = false;
    }

    private bool HasMetadataChanges() => current != null &&
        (game.Text.Trim(), scene.Text.Trim(), language.Text.Trim(), review.SelectedIndex, (string)split.SelectedItem, clean.Checked) !=
        (current.GameId, current.SceneGroupId, current.Language, current.Review == "text" ? 1 : current.Review == "empty" ? 2 : 0,
            current.Split, current.CleanSource);

    private void RequireProject()
    {
        if (project == null) throw new InvalidOperationException("先新增或開啟標註專案。");
    }

    private TrainingImage RequireImage() => current ?? throw new InvalidOperationException("先在資料頁選取原圖。");

    private void Save()
    {
        RequireProject();
        ApplyMetadata();
        project.Recipe = recipe;
        project.Save();
        dirty = false;
        status.Text = "已儲存 · " + project.ProjectFile;
    }

    private void RefreshPaths()
    {
        projectLine.Text = project?.ProjectFile ?? "先新增或開啟標註專案。";
        datasetLine.Text = dataset ?? "尚未選擇資料快照。";
        checkpointLine.Text = checkpoint == null ? "尚無續訓保存點。" : "續訓保存點 · " + checkpoint;
        projectCounts.Text = project == null ? "" : $"待覆核 {project.Images.Count(i => i.Review == "pending")} 張 · 已覆核 {project.Images.Count(i => i.Review != "pending")} 張";
        recipeLine.Text = $"配方 {recipe.Id} · v{recipe.Version} · {recipe.Model} · {recipe.GameId ?? "由快照確認遊戲"}";
        recipeStart.Text = recipe.InitialCheckpoint == null ? "開始訓練 · 官方可訓練原始權重；使用新 Adam。" :
            $"開始訓練 · {Path.GetFileName(Path.GetDirectoryName(recipe.InitialCheckpoint))} 的已核對權重；使用新 Adam。";
        recipePolicy.Text = $"總輪數 {recipe.Epochs} · 批次 {recipe.BatchSize} · 學習率 {recipe.LearningRate:G} · 邊長 {recipe.Side} · " +
            (recipe.FreezeBnStatistics ? "固定 BN 統計，更新 affine" : "按該配方更新 BN 統計") +
            (recipe.ReplayWeight > 0 ? $" · 舊樣本回放 {recipe.ReplayWeight:G}" : "");
        bool hasDataset = dataset != null && File.Exists(Path.Combine(dataset, "sealed.json"));
        if (beginTraining != null) beginTraining.Enabled = hasDataset;
        if (continueTraining != null) continueTraining.Enabled = hasDataset && checkpoint != null;
        bundleLine.Text = bundle ?? "尚未載入模型套件。";
    }

    private void RememberPaths()
    {
        if (project != null)
        {
            project.LastDataset = dataset == null ? null : project.Remember(dataset);
            project.LastCheckpoint = checkpoint == null ? null : project.Remember(checkpoint);
            project.LastBundle = bundle == null ? null : project.Remember(bundle);
            dirty = true;
        }
        RefreshPaths();
    }

    private string NewOutput(string kind, string gameId = null)
    {
        string dir = project == null ? Path.Combine(Path.GetDirectoryName(modelRoot), "DetectorTrainingRuns") : Path.Combine(project.Root, "runs");
        dir = DetectorBundleStore.RootForGame(dir, gameId);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{kind}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
    }

    private async Task<bool> Run(string path, string[] args, bool train = false)
    {
        string logs = path + ".logs";
        string env = environment.Trim();
        if (env.Length == 0) throw new InvalidOperationException("請選擇已安裝的隔離 CPU 訓練環境。");
        if (!File.Exists(Path.Combine(env, "venv", "Scripts", "python.exe")))
            throw new FileNotFoundException("找不到 venv 的 Python。請執行交付包 Setup，或選擇現有訓練環境。");
        var job = new TrainingJob(Path.GetFullPath(env), backend, logs, args);
        active = job;
        trainingRun = train ? path : null;
        stop.Enabled = kill.Enabled = train;
        output.Clear();
        status.Text = "執行中 · " + logs;
        try
        {
            if (train)
            {
                // 2026-11-21 Steve Peng：訓練只從按鈕進入。先停止取樣與監看，再執行既有 worker。
                manualTrainingActive = true;
                trainingStopRequested = false;
                StopCapture("訓練期間已停止遊戲取樣。");
                status.Text = "正在暫停監看並等候已送的翻譯完成。";
                if (prepareManualTraining != null) await prepareManualTraining();
                if (trainingStopRequested)
                {
                    status.Text = "待命 · 已停止，本次尚未開始更新。";
                    return false;
                }
                status.Text = "訓練中 · " + logs;
            }
            int code = await job.RunAsync(WriteJobLine);
            if (IsDisposed || Disposing) return false;
            if (!train || code != 0)
                status.Text = (train ? "待命 · 訓練未完整結束 · " : "") + $"{args[0]} · exit {code} · {logs}";
            return code == 0;
        }
        finally
        {
            active = null; trainingRun = null;
            if (!IsDisposed && !Disposing) stop.Enabled = kill.Enabled = false;
        }
    }

    private void WriteJobLine(string line, bool error)
    {
        if (IsDisposed || Disposing) return;
        if (output.TextLength > 24000) output.Clear();
        output.AppendText(line + Environment.NewLine);
        if (error || !line.StartsWith('{')) return;
        try
        {
            using var json = JsonDocument.Parse(line);
            if (!trainingStopRequested && json.RootElement.TryGetProperty("event", out var kind) && kind.GetString() == "step")
                status.Text = $"Epoch {json.RootElement.GetProperty("epoch")} · Step {json.RootElement.GetProperty("step")} · Loss {json.RootElement.GetProperty("loss")}";
        }
        catch (JsonException) { }
    }

    private async Task Prelabel()
    {
        RequireCaptureStopped();
        var item = RequireImage();
        if (item.Regions.Any(r => r.Role == "text") && MessageBox.Show(this,
            "要以新建議框取代目前的文字框嗎？可用「復原」取回。圖元和忽略框會保留。",
            "產生建議框", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        string outputFile = NewOutput("suggestions") + ".json";
        if (suggestDetector == null)
        {
            if (!await Run(outputFile, ["prelabel", "--image", project.ImagePath(item), "--output", outputFile,
                "--model", recipe.Model])) return;
        }
        else
        {
            using var opened = suggestDetector();
            if (!string.IsNullOrEmpty(item.GameId) && opened.GameId != null && item.GameId != opened.GameId)
                throw new InvalidOperationException("圖片與主窗的遊戲設定不同。請切回圖片所屬遊戲再產生建議。");
            var owner = project;
            var raw = await Task.Run(() =>
            {
                using var bitmap = owner.LoadImage(item);
                var boxes = opened.Detector.Detect(bitmap, true);
                if (opened.Detector.LastExecutionState == DetectorExecutionState.EngineFailure)
                    throw new InvalidOperationException("偵測器無法產生建議框。");
                return boxes.Select(box => new {
                    points = box.Polygon.Select(p => new[] {
                        Math.Clamp((int)Math.Round(p.X), 0, item.Width - 1), Math.Clamp((int)Math.Round(p.Y), 0, item.Height - 1)
                    }).ToArray(), score = box.Score
                }).ToArray();
            });
            var detector = opened.Detector.EffectiveOptions;
            TrainingProject.SaveJson(outputFile, new { image_id = item.ImageId, source_sha256 = item.Sha256,
                model = detector.ModelIdentity, model_sha256 = detector.ModelSha256, options = detector.Fingerprint,
                fallback = opened.Fallback, review = "pending", boxes = raw });
        }
        var result = TrainingProject.Read<JsonElement>(outputFile);
        if (result.GetProperty("source_sha256").GetString() != item.Sha256) throw new InvalidDataException("原圖已變更，未套用建議框。");
        var boxes = result.GetProperty("boxes").EnumerateArray()
            .Select(b => new TrainingRegion("text", "", b.GetProperty("points").Deserialize<int[][]>()))
            .Where(r => TrainingProject.ValidRegion(r, item.Width, item.Height)).ToList();
        canvas.Replace(item.Regions.Where(r => r.Role != "text").Concat(boxes).ToList());
        status.Text = $"已產生 {boxes.Count} 個可編輯建議框 · 待覆核 · {outputFile}";
    }

    private async Task BuildDataset()
    {
        Save();
        string path = NewOutput("dataset");
        string input = Path.Combine(project.Root, $".dataset-input-{Guid.NewGuid():N}.json");
        File.Copy(project.ProjectFile, input);
        try
        {
            if (!await Run(path, ["dataset", "--project", input, "--output", path])) return;
            dataset = path;
            RememberPaths();
            Save();
            status.Text = "封存完成 · " + path;
        }
        finally
        {
            if (Directory.Exists(path + ".logs")) File.Move(input, Path.Combine(path + ".logs", "project-input.json"));
            else File.Delete(input);
        }
    }

    private static JsonElement ReadCompleteCheckpoint(string path)
    {
        var record = TrainingProject.Read<JsonElement>(path);
        _ = ModelFamily(record);
        var files = record.GetProperty("files");
        foreach (string name in new[] { "model.pdparams", "optimizer.pdopt" })
            CheckHash(Path.Combine(Path.GetDirectoryName(path), name), files.GetProperty(name).GetString());
        return record;
    }

    private void SelectCheckpoint(string path, bool remember = true)
    {
        var record = ReadCompleteCheckpoint(path);
        var saved = TrainingRecipe.FromCheckpoint(record);
        saved.Validate();
        ValidateRecipeGame(saved, project);
        checkpoint = path;
        if (remember) RememberPaths();
        else RefreshPaths();
    }

    private async Task Train(bool smoke, bool resume)
    {
        if (dataset == null || resume && checkpoint == null) throw new InvalidOperationException("先選擇封存資料快照。續訓時也須選擇 checkpoint。");
        var checkpointRecord = resume ? ReadCompleteCheckpoint(checkpoint) : default;
        var recipeForThisRun = resume ? TrainingRecipe.FromCheckpoint(checkpointRecord) : recipe;
        recipeForThisRun.Validate();
        var job = resume ? checkpointRecord.GetProperty("job") : default;
        if (resume && job.TryGetProperty("collaboration", out var collaboration) && collaboration.ValueKind != JsonValueKind.Null)
            throw new InvalidOperationException("此保存點須從「作者共同任務」續訓。");
        string snapshot = Path.Combine(dataset, "snapshot.json");
        if (resume) CheckHash(snapshot, job.GetProperty("dataset_sha256").GetString());
        var games = TrainingProject.Read<JsonElement>(snapshot).GetProperty("images").EnumerateArray()
            .Where(row => row.GetProperty("train_eligible").GetBoolean())
            .Select(row => row.GetProperty("game_id").GetString()).Distinct().ToArray();
        string trainingGameId = games.Length == 1 && DetectorBundleStore.IsGameId(games[0]) ? games[0] : null;
        if (recipeForThisRun.GameId != null && recipeForThisRun.GameId != trainingGameId)
            throw new InvalidDataException("封存資料的遊戲與配方不符。");
        string path = NewOutput("train", trainingGameId);
        var args = new List<string> { "train", "--dataset", dataset, "--run", path, "--device", "cpu",
            "--epochs", recipeForThisRun.Epochs.ToString(CultureInfo.InvariantCulture),
            "--batch-size", recipeForThisRun.BatchSize.ToString(CultureInfo.InvariantCulture),
            "--learning-rate", recipeForThisRun.LearningRate.ToString("R", CultureInfo.InvariantCulture),
            "--side", recipeForThisRun.Side.ToString(CultureInfo.InvariantCulture), "--model", recipeForThisRun.Model, "--managed" };
        if (recipeForThisRun.FreezeBnStatistics) args.Add("--freeze-bn-statistics");
        if (resume) smoke = job.TryGetProperty("smoke", out var value) && value.GetBoolean();
        if (smoke) args.AddRange(["--smoke", "--max-steps",
            resume ? job.GetProperty("max_steps").GetRawText() : "2", "--seconds",
            resume ? job.GetProperty("seconds").GetRawText() : "120"]);
        if (resume)
        {
            var cursor = checkpointRecord.GetProperty("cursor").GetProperty("epoch").GetInt32();
            if (cursor >= recipeForThisRun.Epochs)
                throw new InvalidOperationException("保存點已完成配方的總輪數。若需以這份權重學習更多資料，請另建配方與新工作。");
            args.AddRange(["--resume", checkpoint]);
        }
        if (!resume || job.TryGetProperty("training_recipe", out _))
        {
            string jobRecipe = path + ".recipe.json";
            TrainingProject.SaveJson(jobRecipe, recipeForThisRun);
            args.AddRange(["--training-recipe", jobRecipe]);
        }
        bool completed = await Run(path, args.ToArray(), train: true);
        string result = Path.Combine(path, "result.json");
        if (completed && File.Exists(result))
        {
            var info = TrainingProject.Read<JsonElement>(result);
            if (info.GetProperty("checkpoint").GetString() is { } file)
            {
                RememberLatestCheckpoint(file, trainingGameId);
                string outcome = info.GetProperty("state").GetString() == "stopped" ? "已停止並保存" : "訓練完成，已保存";
                status.Text = $"待命 · {outcome} · 有效更新 {info.GetProperty("effective_updates")} 次";
            }
            else status.Text = "待命 · 本次尚未產生新的完整 checkpoint。";
        }
        else if (File.Exists(Path.Combine(path, "latest.json")))
        {
            string relative = TrainingProject.Read<JsonElement>(Path.Combine(path, "latest.json")).GetProperty("checkpoint").GetString();
            RememberLatestCheckpoint(Path.Combine(path, relative), trainingGameId);
            status.Text = "待命 · 本次作業未完整結束，已保留最近的完整 checkpoint · " + checkpoint;
        }
    }

    private void RememberLatestCheckpoint(string file, string gameId, string task = null)
    {
        var record = ReadCompleteCheckpoint(file);
        if (project != null)
        {
            // 已驗證權重及 Adam 後才原子保存 latest。另讀已存專案，保留編輯器尚未保存的標註。
            var saved = TrainingProject.Open(project.ProjectFile);
            saved.LastCheckpoint = saved.Remember(file);
            saved.LastDataset = saved.Remember(dataset);
            if (gameId != null)
            {
                saved.LatestCheckpointByGame[gameId] = saved.LastCheckpoint;
                if (task != null) saved.CollaborationTaskByGame[gameId] = saved.Remember(task);
            }
            saved.Save();
            project.LastCheckpoint = saved.LastCheckpoint;
            project.LastDataset = saved.LastDataset;
            if (gameId != null)
            {
                project.LatestCheckpointByGame[gameId] = saved.LastCheckpoint;
                if (task != null) project.CollaborationTaskByGame[gameId] = saved.CollaborationTaskByGame[gameId];
            }
        }
        checkpoint = file;
        RefreshPaths();
    }

    private void StopTraining()
    {
        if (trainingRun == null || active == null || trainingStopRequested) return;
        using (File.Create(trainingRun + ".stop")) { }
        trainingStopRequested = true;
        stop.Enabled = false;
        status.Text = "正在停止並保存 · 完成本次更新後停止。";
    }

    private void KillTraining()
    {
        if (trainingRun == null || active is not { } job) return;
        if (MessageBox.Show(this, "立即停止本次 Python 訓練？已完成的 checkpoint 仍可使用。", "強制停止", MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;
        if (active == job && job.Kill()) { stop.Enabled = kill.Enabled = false; status.Text = "已要求強制停止。"; }
    }

    private async Task ExportModel()
    {
        var item = RequireImage();
        if (checkpoint == null) throw new InvalidOperationException("先選擇可信 checkpoint。");
        string path = NewOutput("export");
        if (await Run(path, ["export", "--checkpoint", checkpoint, "--image", project.ImagePath(item), "--output", path]))
            LoadBundle(Path.Combine(path, "bundle.json"));
    }

    private void LoadBundle(string file)
    {
        var manifest = TrainingProject.Read<JsonElement>(file);
        string family = ModelFamily(manifest);
        foreach (string name in new[] { "base/model.onnx", "candidate/model.onnx" })
            CheckHash(Path.Combine(Path.GetDirectoryName(file), name), manifest.GetProperty("files").GetProperty(name).GetString());
        bundle = file;
        RememberPaths();
        comparison = comparisonSource = null;
        comparisonLine.Text = "試用模型由主窗選定。比較結果不會套用模型。";
        ShowComparison();
        string game = manifest.TryGetProperty("game_id", out var scoped) ? scoped.GetString() : "遊戲適用範圍待確認";
        status.Text = $"{family} · step {manifest.GetProperty("step")} · {game} · {file}";
    }

    private static string ModelFamily(JsonElement record)
    {
        string family = record.GetProperty("model").GetString();
        return family is DetectorBundleStore.V3Family or DetectorBundleStore.V5Family
            ? family : throw new InvalidDataException("請選擇 PP-OCRv3 或 PP-OCRv5 mobile det。");
    }

    private static void CheckHash(string path, string expected)
    {
        using var input = File.OpenRead(path);
        if (!Convert.ToHexString(SHA256.HashData(input)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 不符 · " + path);
    }

    private async Task CompareImage()
    {
        var item = RequireImage();
        ApplyMetadata();
        if (bundle == null) throw new InvalidOperationException("先載入模型套件。");
        string path = NewOutput("compare"), labels = path + ".labels.json";
        TrainingProject.SaveJson(labels, item.Regions);
        string original = project.ImagePath(item);
        var args = new List<string> { "compare", "--image", original, "--bundle", bundle, "--output", path, "--labels", labels };
        if (item.Review != "pending") args.Add("--reviewed");
        if (!await Run(path, args.ToArray())) return;
        comparison = path;
        comparisonSource = original;
        var report = TrainingProject.Read<JsonElement>(Path.Combine(path, "comparison.json"));
        if (report.TryGetProperty("field_changes", out var fields))
        {
            comparisonLine.Text = $"本圖覆核框 · 補回 {fields.GetProperty("recovered")} · 仍漏 {fields.GetProperty("still_missing")} · 新漏 {fields.GetProperty("regressed")}。";
        }
        else
        {
            comparisonLine.Text = "本圖尚未覆核，僅比較預測框。";
        }
        ShowComparison();
    }

    private async Task Evaluate()
    {
        if (dataset == null || bundle == null) throw new InvalidOperationException("先選擇封存資料快照及模型套件。");
        string path = NewOutput("evaluate");
        if (!await Run(path, ["evaluate", "--dataset", dataset, "--bundle", bundle, "--split", (string)evalSplit.SelectedItem, "--output", path])) return;
        latestEvaluation = Path.Combine(path, "evaluation.json");
        evaluatedCheckpointSha = TrainingProject.Read<JsonElement>(bundle).GetProperty("checkpoint_sha256").GetString();
        evaluatedBundle = bundle;
        var report = TrainingProject.Read<JsonElement>(latestEvaluation);
        var metrics = report.GetProperty("metrics");
        string Stats(string name)
        {
            var value = metrics.GetProperty(name);
            return $"precision {value.GetProperty("precision")}／recall {value.GetProperty("recall")}／Hmean {value.GetProperty("hmean")}";
        }
        evaluationLine.Text = $"{report.GetProperty("model")} · {report.GetProperty("split")} · 原模型 {Stats("base")} · 候選 {Stats("candidate")}";
    }

    private void MarkBestCheckpoint()
    {
        RequireProject();
        if (checkpoint == null || latestEvaluation == null || TrainingProject.Read<JsonElement>(latestEvaluation)
                .GetProperty("split").GetString() != "val")
            throw new InvalidOperationException("先以所選 checkpoint 匯出並完成開發集評估。");
        CheckHash(checkpoint, evaluatedCheckpointSha);
        if (MessageBox.Show(this, "按本輪事前選取規則，確認這份 checkpoint 為開發集最佳？", "另記開發最佳",
            MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        project.BestCheckpoint = project.Remember(checkpoint);
        project.BestEvaluation = project.Remember(latestEvaluation);
        Save();
        status.Text = "已另記開發最佳。";
    }

    private void ShowComparison()
    {
        var old = preview.Image;
        preview.Image = null;
        old?.Dispose();
        if (comparison == null) return;
        string file = previewKind.SelectedIndex == 2 ? comparisonSource : Path.Combine(comparison,
            previewKind.SelectedIndex == 0 ? "base.png" : previewKind.SelectedIndex == 1 ? "candidate.png" : "labels.png");
        using var image = Image.FromFile(file);
        preview.Image = new Bitmap(image);
    }

    private async Task ImportModel()
    {
        string file = bundle ?? throw new InvalidOperationException("先載入要匯入的模型套件。");
        string path = NewOutput("verify-bundle") + ".json";
        if (!await Run(path, ["verify-bundle", "--bundle", file, "--output", path])) return;
        string sha = TrainingProject.Read<JsonElement>(path).GetProperty("candidate").GetProperty("sha256").GetString();
        string expectedGame = selectedModelGame?.Invoke();
        var installed = await Task.Run(() =>
        {
            var options = new DetectorBundleStore(modelRoot).Import(file, sha, expectedGame, out string game);
            return (options, game);
        });
        status.Text = installed.game == null ? "已保存舊模型 · 遊戲適用範圍待確認。" :
            $"已匯入 {installed.game} 的候選模型 · 完成該遊戲驗收後可安排試用。";
        output.AppendText(installed.options.ModelSource(DetectorBundleStore.RootForGame(modelRoot, installed.game)) +
            Environment.NewLine + installed.options.ModelSha256 + Environment.NewLine);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            captureSession = null;
            captureTimer.Dispose();
            try { active?.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            preview.Image?.Dispose();
        }
        base.Dispose(disposing);
    }
}
