using System.Security.Cryptography;
using System.Text.Json;

namespace DeltaNFD.Services;

// An opt-in recipe, not a hardware lease. Losing this preference never loses the original LUT.
internal sealed record ColorFollowRule(int Version, bool Enabled, string DisplayId, string DisplayLabel, ushort[] Ramp, string Digest);

internal sealed class ColorFollowStore(string directory)
{
    internal static event Action? Saved;
    private string Filename => Path.Combine(directory, "frame-color.json");
    private static ColorFollowRule Off => new(1, false, "", "", [], "");
    internal static void ValidateRamp(ushort[] samples)
    {
        // Use exactly the same minimum usable span and monotonicity as the eventual device write.
        DeltaNFD.DisplayNative.SdrColorLease.ValidateCurve(samples);
    }

    private static string Digest(string id, ushort[] values) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new ColorFollowDigestPayload(id, values), DeltaNfdDefaultJsonContext.Default.ColorFollowDigestPayload)));
    private static void CheckPath(string path)
    {
        for (FileSystemInfo? item = new FileInfo(Path.GetFullPath(path)); item is not null;
             item = item is DirectoryInfo d ? d.Parent : ((FileInfo)item).Directory)
        {
            try { if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0) throw new IOException("校准偏好路径含重解析点，未读写。"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    internal ColorFollowRule Read()
    {
        CheckPath(Filename);
        FileStream stream;
        try { stream = new FileStream(Filename, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return Off; }
        catch (DirectoryNotFoundException) { return Off; }
        using (stream)
        {
            if (stream.Length is < 2 or > 16384) throw new InvalidDataException("校准联动快照大小异常。");
            var rule = JsonSerializer.Deserialize(stream, DeltaNfdDefaultJsonContext.Default.ColorFollowRule) ?? throw new InvalidDataException("校准联动快照为空。");
            if (rule.Version != 1 || rule.Ramp is null || rule.DisplayId is null || rule.DisplayLabel is null || rule.Digest is null)
                throw new InvalidDataException("校准联动快照格式异常。");
            if (!rule.Enabled && rule.Ramp.Length == 0 && rule.Digest.Length == 0) return Off;
            ValidateRamp(rule.Ramp);
            if (!rule.Enabled || rule.DisplayId.Length is < 1 or > 2048 || rule.DisplayLabel.Length > 256 || Digest(rule.DisplayId, rule.Ramp) != rule.Digest)
                throw new InvalidDataException("校准联动快照与记录的显示器或曲线不匹配。");
            return rule;
        }
    }

    internal void Save(bool enable, string id, string label, ushort[] ramp)
    {
        var rule = Off;
        if (enable)
        {
            ValidateRamp(ramp);
            if (id.Length is < 1 or > 2048 || label.Length > 256) throw new InvalidDataException("未取得有效的显示器标识。");
            rule = new(1, true, id, label, ramp, Digest(id, ramp));
        }
        CheckPath(Filename);
        Directory.CreateDirectory(directory);
        CheckPath(Filename);
        var tmp = Path.Combine(directory, ".color-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(f, rule, DeltaNfdDefaultJsonContext.Default.ColorFollowRule); f.Flush(flushToDisk: true); }
            CheckPath(Filename);
            File.Move(tmp, Filename, overwrite: true);
            var actual = Read();
            if (actual.Enabled != enable || actual.Digest != rule.Digest) throw new IOException("校准联动偏好回读不一致，请重试。");
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
        foreach (Action observer in Saved?.GetInvocationList() ?? [])
            try { observer(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }
}
