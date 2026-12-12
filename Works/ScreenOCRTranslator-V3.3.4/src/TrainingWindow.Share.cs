using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Text.Json;

namespace ScreenOCRTranslator.DetectionTraining;

internal sealed partial class TrainingWindow
{
    private async Task TrainAuthorRound(bool resume)
    {
        RequireProject();
        if (!Directory.Exists(dataset) || resume && !File.Exists(checkpoint))
            throw new InvalidOperationException("先選擇封存快照。續訓時也須選擇當輪 checkpoint。");
        string task = SelectFile("作者共同任務|task.json");
        if (task == null) return;
        var taskRecord = TrainingProject.Read<JsonElement>(task);
        string gameId = taskRecord.TryGetProperty("game_id", out var scoped) ? scoped.GetString() : null;
        if (!DetectorBundleStore.IsGameId(gameId))
            throw new InvalidDataException("共同任務須包含作者指定的遊戲適用範圍。");
        if (project.CollaborationClientId == null)
        {
            project.CollaborationClientId = Guid.NewGuid().ToString("N");
            Save();
        }
        string path = NewOutput("collaboration", gameId);
        var args = new List<string> { "round-train", "--task", Path.GetDirectoryName(task), "--dataset", dataset,
            "--run", path, "--client-id", project.CollaborationClientId, "--managed" };
        if (resume) args.AddRange(["--resume", checkpoint]);
        if (!await Run(path, args.ToArray(), train: true)) return;
        var result = TrainingProject.Read<JsonElement>(Path.Combine(path, "result.json"));
        if (result.GetProperty("checkpoint").GetString() is { } checkpointFile)
            RememberLatestCheckpoint(checkpointFile, gameId, task);
        status.Text = File.Exists(Path.Combine(path, "endpoint.json"))
            ? "待命 · 本輪協作已完成。可在「準備貢獻包」選擇這次的 endpoint.json。"
            : "待命 · 本輪未完成。已有的完整 checkpoint 可在同一輪續訓。";
    }

    private async Task PrepareContribution()
    {
        using var dialog = new Form { Text = "準備貢獻包", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(820, 520), MinimumSize = new Size(650, 450), MinimizeBox = false, MaximizeBox = false };
        var kind = Choice("修框問題資料", "資料與可重現成果", "僅模型與結果", "受控協作更新");
        var imagesToShare = new CheckedListBox { Dock = DockStyle.Left, Width = 255, CheckOnClick = true,
            DisplayMember = nameof(TrainingImage.Label) };
        var preview = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
        var includeModel = new CheckBox { Text = "附選定 ONNX", AutoSize = true };
        var includeMetrics = new CheckBox { Text = "附該模型的評估摘要", AutoSize = true };
        var includeRecipe = new CheckBox { Text = "附選定 checkpoint 的配方", AutoSize = true };
        var details = Line(75);
        var export = new Button { Text = "匯出選取項目", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        dialog.AcceptButton = export;
        dialog.CancelButton = cancel;
        var sealedImages = dataset == null ? new List<TrainingImage>() :
            TrainingProject.Read<JsonElement>(Path.Combine(dataset, "snapshot.json")).GetProperty("images")
                .EnumerateArray().Select(row => JsonSerializer.Deserialize<TrainingImage>(row.GetRawText(), TrainingProject.Json)).ToList();

        void Rebuild()
        {
            preview.Image?.Dispose();
            preview.Image = null;
            imagesToShare.Items.Clear();
            var rows = kind.SelectedIndex switch
            {
                0 => project?.Images,
                1 => sealedImages,
                _ => null
            };
            if (rows != null)
                foreach (var row in rows.Where(r => r.CleanSource)) imagesToShare.Items.Add(row, false);
            includeModel.Checked = kind.SelectedIndex == 2;
            includeModel.Enabled = kind.SelectedIndex == 1 && bundle != null;
            includeRecipe.Checked = false;
            includeRecipe.Enabled = kind.SelectedIndex == 1 && checkpoint != null;
            includeMetrics.Checked = false;
            includeMetrics.Enabled = (kind.SelectedIndex is 1 or 2) && latestEvaluation != null;
            details.Text = kind.SelectedIndex switch
            {
                2 => bundle == null ? "先載入本機已匯出的 V3 模型套件。" : $"選定模型 {Path.GetFileName(Path.GetDirectoryName(bundle))}。不附原圖。",
                3 => "選擇作者共同任務及本輪已完成的客戶端輸出後，只匯出更新張量與輪次資料。",
                _ => "逐張預覽並勾選要分享給作者的乾淨原圖。匯出會附對應標註。部分原圖或缺配方只記為部分成果。"
            };
            export.Enabled = kind.SelectedIndex != 2 || bundle != null;
        }

        imagesToShare.SelectedIndexChanged += (_, _) =>
        {
            preview.Image?.Dispose();
            preview.Image = null;
            if (imagesToShare.SelectedItem is not TrainingImage row) return;
            try
            {
                if (kind.SelectedIndex == 0) preview.Image = project.LoadImage(row);
                else
                {
                    string path = Path.GetFullPath(Path.Combine(dataset, row.File));
                    if (!path.StartsWith(Path.GetFullPath(dataset) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("快照原圖路徑超界。");
                    CheckHash(path,row.Sha256);
                    using var source = Image.FromFile(path);
                    preview.Image = new Bitmap(source);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { details.Text = ex.Message; }
        };
        kind.SelectedIndexChanged += (_, _) => Rebuild();
        dialog.Controls.Add(preview);
        dialog.Controls.Add(imagesToShare);
        dialog.Controls.Add(details);
        dialog.Controls.Add(Bar(42, kind, includeModel, includeRecipe, includeMetrics, export, cancel));
        Rebuild();
        DialogResult selected;
        try { selected = dialog.ShowDialog(this); }
        finally { preview.Image?.Dispose(); preview.Image = null; }
        if (selected != DialogResult.OK) return;

        string mode = new[] { "fixes", "reproducible", "model", "update" }[kind.SelectedIndex];
        var args = new List<string> { "contribution-export", "--kind", mode };
        string[] imageSelection = null;
        if (mode is "fixes" or "reproducible")
        {
            imageSelection = imagesToShare.CheckedItems.Cast<TrainingImage>().Select(row => row.ImageId).ToArray();
            if (imageSelection.Length == 0) throw new InvalidOperationException("請先勾選要貢獻的原圖。");
            if (mode == "fixes") { Save(); args.AddRange(["--project", project.ProjectFile]); }
            else args.AddRange(["--snapshot", dataset]);
        }
        if (mode == "update")
        {
            string taskFile = SelectFile("作者共同任務|task.json");
            if (taskFile == null) return;
            string endpoint = SelectFile("已完成協作端點|endpoint.json");
            if (endpoint == null) return;
            args.AddRange(["--task",Path.GetDirectoryName(taskFile), "--run",Path.GetDirectoryName(endpoint)]);
        }
        if (includeModel.Checked && bundle != null) args.AddRange(["--bundle",bundle]);
        if (includeRecipe.Checked && checkpoint != null) args.AddRange(["--checkpoint",checkpoint]);
        if (includeMetrics.Checked && includeModel.Checked && latestEvaluation != null && evaluatedBundle == bundle)
            args.AddRange(["--evaluation",latestEvaluation]);
        using var save = new SaveFileDialog { Filter = "離線貢獻 ZIP|*.zip", FileName = "ocr-contribution.zip", OverwritePrompt = true };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        if (File.Exists(save.FileName)) throw new IOException("同名 ZIP 已存在，請指定新檔名。");
        args.AddRange(["--output",save.FileName]);
        string logPath = NewOutput("contribution");
        if (imageSelection != null)
        {
            string selectionPath = logPath + ".selection.json";
            TrainingProject.SaveJson(selectionPath,imageSelection);
            args.AddRange(["--selection",selectionPath]);
        }
        if (await Run(logPath,args.ToArray()))
            status.Text = "已匯出選取的離線貢獻包 · " + save.FileName;
    }
}

