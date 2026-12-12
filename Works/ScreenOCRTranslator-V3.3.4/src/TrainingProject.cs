#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace ScreenOCRTranslator.DetectionTraining;

internal sealed record TrainingRegion(string Role, string GroupId, int[][] Points);

internal sealed class TrainingImage
{
    public required string ImageId { get; init; }
    public required string File { get; init; }
    public required string Source { get; init; }
    public required string Sha256 { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public string GameId { get; set; } = "";
    public string SceneGroupId { get; set; } = "";
    public string Language { get; set; } = "";
    public string Review { get; set; } = "pending";
    public bool CleanSource { get; set; }
    public int AnnotationVersion { get; set; }
    public string Split { get; set; } = "auto";
    public List<TrainingRegion> Regions { get; set; } = [];

    [JsonIgnore]
    public string Label => $"{Review switch { "text" => "有字", "empty" => "無字", _ => "待覆核" }} · "
        + Path.GetFileName(Path.IsPathFullyQualified(Source) ? Source : File);
}

// 原圖在 images 內，區域端點是原圖整數像素。工作快照與目前標註分開。
internal sealed class TrainingProject
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp"];

    public int Version { get; init; } = 1;
    public string Purpose { get; init; } = "GAME";
    public List<TrainingImage> Images { get; init; } = [];
    public string? LastDataset { get; set; }
    public string? LastCheckpoint { get; set; }
    public string? BestCheckpoint { get; set; }
    public string? BestEvaluation { get; set; }
    public string? CollaborationClientId { get; set; }
    public string? LastBundle { get; set; }
    public TrainingRecipe? Recipe { get; set; }
    public Dictionary<string, string> LatestCheckpointByGame { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> CollaborationTaskByGame { get; set; } = new(StringComparer.Ordinal);

    [JsonIgnore] public string ProjectFile { get; private set; } = "";
    [JsonIgnore] public string Root => Path.GetDirectoryName(ProjectFile)!;

    public static TrainingProject New(string directory)
    {
        var file = Path.Combine(directory, "project.json");
        if (System.IO.File.Exists(file))
            throw new IOException("此資料夾已有 project.json，請用「開啟專案」。");
        var project = new TrainingProject { ProjectFile = file };
        project.Save();
        return project;
    }

    public static TrainingProject Open(string file)
    {
        var project = Read<TrainingProject>(file);
        if (project.Version != 1 || project.Purpose is not ("GAME" or "SMOKE_ONLY") || project.Images is null ||
            project.LatestCheckpointByGame is null || project.CollaborationTaskByGame is null ||
            project.LatestCheckpointByGame.Keys.Concat(project.CollaborationTaskByGame.Keys).Any(id => !DetectorBundleStore.IsGameId(id)))
            throw new InvalidDataException("資料集專案版本或用途無效。");
        project.ProjectFile = Path.GetFullPath(file);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in project.Images)
        {
            if (!ids.Add(image.ImageId) || image.Review is not ("pending" or "text" or "empty")
                || image.Split is not ("auto" or "train" or "val" or "test")
                || image.Width <= 0 || image.Height <= 0 || (long)image.Width * image.Height > 30_000_000
                || image.Regions is null || image.Regions.Any(r => !ValidRegion(r, image.Width, image.Height))
                || image.Review == "text" && !image.Regions.Any(r => r.Role == "text")
                || image.Review == "empty" && image.Regions.Any(r => r.Role != "guard"))
                throw new InvalidDataException($"覆核狀態或標註無效：{image.ImageId}");
            _ = project.ImagePath(image);
        }
        return project;
    }

    public string ImagePath(TrainingImage image)
    {
        var folder = Path.Combine(Root, "images") + Path.DirectorySeparatorChar;
        var file = Path.GetFullPath(image.File, Root);
        if (Path.IsPathRooted(image.File) || !file.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"原圖路徑不在專案 images 內：{image.ImageId}");
        return file;
    }

    public string? Resolve(string? value) => string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value, Root);
    public string Remember(string path) => Path.GetRelativePath(Root, path);

    public TrainingImage? Import(string source)
    {
        var ext = Path.GetExtension(source).ToLowerInvariant();
        if (!Extensions.Contains(ext))
            throw new InvalidDataException("圖片格式須為 PNG、JPEG 或 BMP。");
        var bytes = ReadPixels(source);
        using var bitmap = Decode(bytes);
        return AddImage(bytes, ext, Path.GetFullPath(source), bitmap.Size);
    }

    // 2026-11-17 Steve Peng：原本只從檔案匯入，現在也可保存原尺寸、無回貼的遊戲 client PNG。
    public TrainingImage? ImportCapture(byte[] png, Size size, DateTimeOffset at, string game, string scene, string language) =>
        AddImage(png, ".png", $"game-capture/{at:yyyyMMdd-HHmmss-fff}.png", size, game, scene, language);

    private TrainingImage? AddImage(byte[] bytes, string ext, string source, Size size,
        string game = "", string scene = "", string language = "")
    {
        if (bytes.Length is <= 0 or > 64 * 1024 * 1024) throw new InvalidDataException("原圖檔案過大或為空。");
        string sha = Digest(bytes);
        if (Images.Any(item => item.Sha256 == sha))
            return null;
        var id = Guid.NewGuid().ToString("N");
        var image = new TrainingImage
        {
            ImageId = id, File = "images/" + id + ext, Source = source, Sha256 = sha,
            Width = size.Width, Height = size.Height, GameId = game, SceneGroupId = scene, Language = language
        };
        Directory.CreateDirectory(Path.Combine(Root, "images"));
        using (var saved = new FileStream(ImagePath(image), FileMode.CreateNew, FileAccess.Write))
            saved.Write(bytes);
        Images.Add(image);
        return image;
    }

    public Bitmap LoadImage(TrainingImage image)
    {
        var bytes = ReadPixels(ImagePath(image));
        if (Digest(bytes) != image.Sha256)
            throw new InvalidDataException("原圖內容和專案記錄不同。");
        var bitmap = Decode(bytes);
        if (bitmap.Width != image.Width || bitmap.Height != image.Height)
        {
            bitmap.Dispose();
            throw new InvalidDataException("原圖尺寸和專案記錄不同。");
        }
        return bitmap;
    }

    private static byte[] ReadPixels(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length is <= 0 or > 64 * 1024 * 1024)
            throw new InvalidDataException("原圖檔案為空或大於 64 MiB。");
        byte[] bytes = new byte[(int)source.Length];
        source.ReadExactly(bytes);
        return bytes;
    }

    private static Bitmap Decode(byte[] bytes)
    {
        using var data = new MemoryStream(bytes, writable: false);
        using var source = Image.FromStream(data, useEmbeddedColorManagement: false, validateImageData: true);
        if ((long)source.Width * source.Height is <= 0 or > 30_000_000)
            throw new InvalidDataException("原圖像素數超過 3000 萬。");
        return new Bitmap(source);
    }

    internal static bool ValidRegion(TrainingRegion region, int width, int height)
    {
        var points = region.Points;
        if (region.Role is not ("text" or "ignore" or "guard") || points is null || points.Length is < 4 or > 32
            || points.Any(p => p is null || p.Length != 2 || p[0] < 0 || p[1] < 0 || p[0] >= width || p[1] >= height)
            || points.Select(p => (p[0], p[1])).Distinct().Count() != points.Length)
            return false;
        long areaTwice = 0;
        for (int i = 0; i < points.Length; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Length];
            areaTwice += (long)a[0] * b[1] - (long)b[0] * a[1];
            for (int j = i + 2; j < points.Length && (i != 0 || j < points.Length - 1); j++)
            {
                var c = points[j];
                var d = points[(j + 1) % points.Length];
                if (Intersects(a, b, c, d)) return false;
            }
        }
        return Math.Abs(areaTwice) >= 8;
    }

    private static bool Intersects(int[] a, int[] b, int[] c, int[] d)
    {
        static long Cross(int[] p, int[] q, int[] r) =>
            (long)(q[0] - p[0]) * (r[1] - p[1]) - (long)(q[1] - p[1]) * (r[0] - p[0]);
        static bool Overlaps(int a, int b, int c, int d) =>
            Math.Max(Math.Min(a, b), Math.Min(c, d)) <= Math.Min(Math.Max(a, b), Math.Max(c, d));
        return Overlaps(a[0], b[0], c[0], d[0]) && Overlaps(a[1], b[1], c[1], d[1])
            && Math.Sign(Cross(a, b, c)) * Math.Sign(Cross(a, b, d)) <= 0
            && Math.Sign(Cross(c, d, a)) * Math.Sign(Cross(c, d, b)) <= 0;
    }

    internal static T Read<T>(string path) =>
        JsonSerializer.Deserialize<T>(System.IO.File.ReadAllText(path), Json)
        ?? throw new InvalidDataException($"無法讀取 {path}");

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public void Save() => SaveJson(ProjectFile, this);

    internal static void SaveJson<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            System.IO.File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, Json));
            System.IO.File.Move(temporary, path, overwrite: true);
        }
        finally { System.IO.File.Delete(temporary); }
    }
}
