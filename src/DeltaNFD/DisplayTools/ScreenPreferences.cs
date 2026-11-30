using System.Globalization;
using System.Text.Json;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.DisplayTools;

internal enum ReticleShape { Dot, Cross }
internal sealed record ReticleStyle(ReticleShape Shape = ReticleShape.Dot, int Size = 9, int Stroke = 3, uint Rgb = 0x58E7BE)
{
    internal bool Valid => Enum.IsDefined(Shape) && Size is >= 3 and <= 63 && (Size & 1) == 1
        && Stroke is >= 1 and <= 9 && (Stroke & 1) == 1 && Stroke <= Size && Rgb <= 0xffffff;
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
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("显示记录为空。");
    }
}
