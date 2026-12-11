using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenOCRTranslator.DetectionTraining;

// 2026-11-21 Steve Peng：初訓配方可先保存。續訓由 checkpoint 帶回各欄，與新工作分開。
internal sealed record TrainingRecipe(
    string Id, int Version, string GameId, string Model, int Epochs, int BatchSize,
    double LearningRate, int Side, bool FreezeBnStatistics, string InitialCheckpoint = null,
    string InitialCheckpointSha256 = null, string ReplaySnapshot = null,
    string ReplaySnapshotSha256 = null, string[] ReplayImageIds = null, double ReplayWeight = 0, int? DefaultEpochs = null)
{
    internal static TrainingRecipe Default(string model, string game) => model == DetectorBundleStore.V5Family
        ? new("local-v5", 1, game, model, 2, 1, 0.0001, 320, false)
        : new("local-v3-fixed-bn", 1, game, DetectorBundleStore.V3Family, 2, 1, 0.00005, 640, true);

    internal static TrainingRecipe FromCheckpoint(JsonElement record)
    {
        var job = record.GetProperty("job");
        string model = record.GetProperty("model").GetString();
        var saved = job.TryGetProperty("training_recipe", out var data)
            ? data.Deserialize<TrainingRecipe>(TrainingProject.Json)
            : new TrainingRecipe("legacy-checkpoint", 1, null, model,
                job.GetProperty("epochs").GetInt32(), job.GetProperty("batch_size").GetInt32(),
                job.GetProperty("learning_rate").GetDouble(), job.GetProperty("side").GetInt32(),
                job.TryGetProperty("freeze_bn_statistics", out var bn) && bn.GetBoolean());
        if (saved == null || saved.Model != model || saved.Epochs != job.GetProperty("epochs").GetInt32()
            || saved.BatchSize != job.GetProperty("batch_size").GetInt32()
            || saved.LearningRate != job.GetProperty("learning_rate").GetDouble()
            || saved.Side != job.GetProperty("side").GetInt32()
            || saved.FreezeBnStatistics != (job.TryGetProperty("freeze_bn_statistics", out var fixedBn) && fixedBn.GetBoolean()))
            throw new InvalidDataException("保存點配方與實際工作欄位不符。");
        return saved;
    }

    internal int NominalEpochs() => DefaultEpochs ?? Epochs;

    internal void Validate()
    {
        if (Version != 1 || string.IsNullOrWhiteSpace(Id) ||
            (GameId != null && !DetectorBundleStore.IsGameId(GameId)) ||
            Model is not (DetectorBundleStore.V3Family or DetectorBundleStore.V5Family) ||
            Epochs is < 1 or > 500 || NominalEpochs() is < 1 or > 500 || BatchSize < 1 || BatchSize > (Side <= 640 ? 2 : 1) ||
            !double.IsFinite(LearningRate) || LearningRate <= 0 || LearningRate > .01 ||
            Side is < 256 or > 1280 || Side % 32 != 0 || FreezeBnStatistics && Model != DetectorBundleStore.V3Family ||
            (InitialCheckpoint != null && !DetectorBundleStore.IsHash(InitialCheckpointSha256)) ||
            !double.IsFinite(ReplayWeight) || ReplayWeight is < 0 or > 1 ||
            (ReplayWeight > 0 && (Model != DetectorBundleStore.V3Family || GameId == null ||
                string.IsNullOrWhiteSpace(ReplaySnapshot) || !DetectorBundleStore.IsHash(ReplaySnapshotSha256) ||
                ReplayImageIds == null || ReplayImageIds.Length == 0)))
            throw new InvalidDataException("配方的版本、型號、數值或檔案身分無效。");
    }
}

internal sealed partial class TrainingWindow
{
    internal sealed record AnnotationDetector(TextRegionDetector Detector, string GameId, string Fallback) : IDisposable
    {
        public void Dispose() => Detector.Dispose();
    }

    private void RestoreRecentProject()
    {
        string path = File.ReadAllText(projectHistory).Trim();
        if (File.Exists(path)) SetProject(TrainingProject.Open(path));
    }

    private void ValidateRecipeGame(TrainingRecipe value, TrainingProject owner)
    {
        if (gameScope != null && value.GameId != null && value.GameId != gameScope)
            throw new InvalidDataException("配方屬於另一個遊戲，請先在主窗切換遊戲。");
        if (owner != null && value.GameId != null && owner.Images.Exists(
            image => !string.IsNullOrEmpty(image.GameId) && image.GameId != value.GameId))
            throw new InvalidDataException("專案已有其他遊戲的原圖。請開啟配方所屬專案。");
    }

    private void LoadRecipe()
    {
        RequireProject();
        string path = SelectFile("訓練配方 JSON|*.json");
        if (path == null) return;
        var value = TrainingProject.Read<TrainingRecipe>(path);
        value.Validate();
        ValidateRecipeGame(value, project);
        if (value.InitialCheckpoint != null)
        {
            var start = Path.GetFullPath(value.InitialCheckpoint, Path.GetDirectoryName(path));
            CheckHash(start, value.InitialCheckpointSha256);
            if (ModelFamily(ReadCompleteCheckpoint(start)) != value.Model)
                throw new InvalidDataException("配方起點與模型家族不符。");
            value = value with { InitialCheckpoint = start };
        }
        if (value.ReplayWeight > 0)
        {
            var replay = Path.GetFullPath(value.ReplaySnapshot, Path.GetDirectoryName(path));
            CheckHash(Path.Combine(replay, "snapshot.json"), value.ReplaySnapshotSha256);
            value = value with { ReplaySnapshot = replay };
        }
        recipe = value;
        dirty = true;
        RefreshPaths();
        status.Text = "已載入新工作配方。按「儲存目前配方」保存；原續訓保存點仍使用自己的設定。";
    }

    private void OpenResults()
    {
        RequireProject();
        var path = Path.Combine(project.Root, "runs");
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void ShowTrainingOptions()
    {
        using var dialog = new Form { Text = "進階操作", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(710, 218), FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false };
        int configured = recipe.Epochs;
        var total = new NumericUpDown { Minimum = 1, Maximum = 500, Value = configured, Width = 68 };
        var guide = new Label { Dock = DockStyle.Top, Height = 46,
            Text = $"新工作的總輪數 · 目前 {configured}，配方值 {recipe.NominalEpochs()}。\r\n每輪走完一次學習集。增加輪數會延長訓練，過多可能失去舊能力。續訓沿用其保存點的總輪數。" };
        var set = new Button { Text = "套用至新工作", AutoSize = true, DialogResult = DialogResult.OK };
        var restore = new Button { Text = "恢復配方值", AutoSize = true };
        restore.Click += (_, _) => total.Value = recipe.NominalEpochs();
        var close = new Button { Text = "關閉", AutoSize = true, DialogResult = DialogResult.Cancel };
        var selection = new Button { Text = "選擇可信 checkpoint", AutoSize = true };
        selection.Click += (_, _) =>
        {
            dialog.Close();
            TryLocal(() =>
            {
                string file = SelectFile("訓練 checkpoint|checkpoint.json;source-checkpoint.json");
                if (file != null) SelectCheckpoint(file, remember: true);
            });
        };
        Button Action(string label, Func<Task> action)
        {
            var button = new Button { Text = label, AutoSize = true };
            button.Click += async (_, _) => { dialog.Close(); await PerformTrainingWork(action); };
            return button;
        }
        var markBest = new Button { Text = "另記開發最佳", AutoSize = true };
        markBest.Click += (_, _) => { dialog.Close(); TryLocal(MarkBestCheckpoint); };
        var loadBest = new Button { Text = "選擇開發最佳", AutoSize = true };
        loadBest.Click += (_, _) =>
        {
            dialog.Close();
            TryLocal(() =>
            {
                RequireProject();
                string file = project.Resolve(project.BestCheckpoint);
                if (!File.Exists(file)) throw new InvalidOperationException("目前沒有可載入的開發最佳保存點。");
                SelectCheckpoint(file);
            });
        };
        dialog.CancelButton = close;
        dialog.Controls.Add(Bar(42, Action("開始訓練（作者共同任務）", () => TrainAuthorRound(false)),
            Action("繼續訓練（作者共同任務）", () => TrainAuthorRound(true))));
        dialog.Controls.Add(Bar(38, selection, markBest, loadBest, Action("流程驗證（診斷）", () => Train(true, false))));
        dialog.Controls.Add(Bar(40, Caption("總輪數（1–500）"), total, restore, set, close));
        dialog.Controls.Add(guide);
        if (dialog.ShowDialog(this) != DialogResult.OK || configured == (int)total.Value) return;
        recipe = recipe with { Epochs = (int)total.Value, DefaultEpochs = recipe.NominalEpochs() };
        dirty = true;
        RefreshPaths();
    }

    private async Task PerformTrainingWork(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        tabs.Enabled = false;
        try { await action(); }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing)
            {
                status.Text = (manualTrainingActive ? "待命 · " : "") + ex.Message;
                output.AppendText(ex.Message + Environment.NewLine);
            }
        }
        finally
        {
            if (!IsDisposed && !Disposing) tabs.Enabled = true;
            busy = false;
            manualTrainingActive = false;
            CompleteDeferredClose();
        }
    }
}
