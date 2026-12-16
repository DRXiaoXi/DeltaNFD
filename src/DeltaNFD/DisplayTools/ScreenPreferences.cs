using System.Globalization;
using System.Text.Json;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.DisplayTools;

// These numbers are the on-disk contract. Append shapes; never repurpose a saved value.
internal enum ReticleShape
{
    Dot = 0, Cross = 1, Ring = 2, Diamond = 3, DiagonalCross = 4, Tee = 5, GapCross = 6, CornerFrame = 7
}
internal sealed record ReticleStyle(ReticleShape Shape = ReticleShape.Dot, int Size = 9, int Stroke = 3, uint Rgb = 0x58E7BE)
{
    internal bool Valid => Enum.IsDefined(Shape) && Size is >= 3 and <= 63 && (Size & 1) == 1
        && Stroke is >= 1 and <= 9 && (Stroke & 1) == 1 && Stroke <= Size && Rgb <= 0xffffff;

    internal static string NameOf(ReticleShape shape) => shape switch
    {
        ReticleShape.Dot => "圆点", ReticleShape.Cross => "十字", ReticleShape.Ring => "空心环",
        ReticleShape.Diamond => "菱形", ReticleShape.DiagonalCross => "斜十字", ReticleShape.Tee => "T 形",
        ReticleShape.GapCross => "断点十字", ReticleShape.CornerFrame => "四角框",
        _ => throw new ArgumentOutOfRangeException(nameof(shape))
    };
    internal static int StrokeLimit(ReticleShape shape, int size)
    {
        // Keep legacy styles exact. Other shapes need room for their opening or separate arms.
        int limit = Math.Min(9, shape is ReticleShape.Dot or ReticleShape.Cross ? size : size / 2);
        return Math.Max(1, (limit - 1) / 2 * 2 + 1);
    }
    internal int PaintedStroke => Math.Min(Stroke, StrokeLimit(Shape, Size));
    internal string Describe() => Shape == ReticleShape.Dot
        ? $"{NameOf(Shape)} · {Size} 像素 · #{Rgb:X6}"
        : $"{NameOf(Shape)} · {Size} 像素 · 线宽 {PaintedStroke} 像素 · #{Rgb:X6}";
}
internal sealed record ScreenSettings(int Schema = 1, bool FollowReticle = false, ReticleStyle? Mark = null,
    bool FollowResolution = false, string Width = "", string Height = "")
{
    internal ReticleStyle Style => Mark ?? new();
    internal bool Valid => Schema == 1 && Style.Valid && (Width == "" && Height == "" && !FollowResolution
        || ScreenPreferences.Pixels(Width, out _) && ScreenPreferences.Pixels(Height, out _));
}

// These are preferences, never proof of a live display change. Manual visibility is deliberately not persisted.
internal static class ScreenPreferences
{
    internal static string DirectoryPath => Path.Combine(AppDataPaths.Root, "ScreenTools");
    private static readonly object Sync = new();
    private static string FilePath => Path.Combine(DirectoryPath, "preferences.json");
    internal static bool Pixels(string? input, out int value) => int.TryParse(input?.Trim(), NumberStyles.None,
        CultureInfo.InvariantCulture, out value) && value is > 0 and <= 65535;

    internal static void RequireOrdinaryDirectory(string path)
    {
        if ((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) throw new IOException("显示记录目录包含链接，未继续。");
    }
    internal static ScreenSettings Read()
    {
        lock (Sync)
        {
            try
            {
                RequireOrdinaryDirectory(AppDataPaths.Root); RequireOrdinaryDirectory(DirectoryPath);
                return ReadBounded<ScreenSettings>(FilePath, 4096) is { Valid: true } s ? s : throw new InvalidDataException("显示偏好格式不受支持。");
            }
            catch (FileNotFoundException) { return new(); }
            catch (DirectoryNotFoundException) { return new(); }
        }
    }
    // Notify only after a successful write AND readback; subscribers never own this transaction.
    internal static event Action? Saved;
    internal static ScreenSettings Update(Func<ScreenSettings, ScreenSettings> edit)
    {
        ScreenSettings verified;
        lock (Sync)
        {
            var next = edit(Read());
            if (!next.Valid) throw new ArgumentException("请检查尺寸和样式后再保存。");
            Directory.CreateDirectory(AppDataPaths.Root); RequireOrdinaryDirectory(AppDataPaths.Root);
            Directory.CreateDirectory(DirectoryPath); RequireOrdinaryDirectory(DirectoryPath);
            BackendEvidenceFiles.WriteJson(FilePath, next, overwrite: true);
            verified = Read();
            if (verified != next) throw new IOException("显示偏好保存后未通过回读。");
        }
        foreach (Action observer in Saved?.GetInvocationList() ?? [])
            try { observer(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        return verified;
    }
    internal static T ReadBounded<T>(string path, int limit) where T : class
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("显示记录路径异常，未读取。");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length < 2 || file.Length > limit) throw new InvalidDataException("显示记录长度异常。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return (T?)JsonSerializer.Deserialize(bytes, DeltaNFD.Backends.BackendJson.DefaultOptions.GetTypeInfo(typeof(T))) ?? throw new InvalidDataException("显示记录为空。");
    }
}
