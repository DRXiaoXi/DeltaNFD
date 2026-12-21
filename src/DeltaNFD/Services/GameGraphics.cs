using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DeltaNFD.Services;

internal static class GameGraphics
{
    internal const string Fsr4 = "D0DCCCC74A43C44BA435B7A369B456E0970D8A4464E4BD683119B374F2C9FB46";
    // Legacy hash is accepted only when undoing a previous installation.
    internal const string LegacyFsr3 = "12A5081257EC95B0B53AD51B4A87FB3C03F97FE0BBB59F9496968F8D50EF93A6";
    private const string Section = "[/Script/GPGlobalDefines.ClientVideoSettingHD]";
    private static readonly object Gate = new();

    internal static string Target(string root, bool fsr)
    {
        var nested = Path.Combine(root, "DeltaForce");
        if (File.Exists(Path.Combine(nested, "Binaries", "Win64", DeltaForceLocator.GameProcessName + ".exe"))
            || Directory.Exists(Path.Combine(nested, "Content", "Paks"))) root = nested;
        var file = Path.Combine(root, fsr ? @"Binaries\Win64\amd_fidelityfx_dx12.dll"
            : @"Saved\Config\WindowsClient\UserSystemSettingHD.ini");
        Check(file);
        return file;
    }

    private static void Check(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("不支持链接或重定向路径：" + p);
        if (new FileInfo(path).Length is <= 0 or > 134217728)
            throw new IOException("文件大小异常：" + path);
    }

    private static void RequireClosed()
    {
        foreach (var name in new[] { "DeltaForceClient", DeltaForceLocator.GameProcessName })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var p in processes) p.Dispose();
            if (processes.Length != 0) throw new IOException("请先退出三角洲行动。");
        }
    }

    internal static byte[] Reflex(byte[] data, int mode, out string state)
    {
        if (mode is < -1 or > 2) throw new ArgumentOutOfRangeException(nameof(mode));
        if (data.Length > 4194304 || data.Contains((byte)0)) throw new IOException("不支持的 INI 编码或大小。");
        // Only edit ASCII keys. Preserve every other byte, including legacy Chinese encodings.
        var text = Encoding.Latin1.GetString(data);
        var bom = text.StartsWith("\u00ef\u00bb\u00bf", StringComparison.Ordinal) ? text[..3] : "";
        var lines = text[bom.Length..].Split('\n').ToList();
        var headers = Enumerable.Range(0, lines.Count).Where(i => lines[i].Trim().Equals(Section, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (headers.Length != 1) throw new IOException("画质配置节缺失或重复，请先在游戏中保存画质设置。");
        var start = headers[0] + 1;
        int end = start;
        while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
        var cr = lines[start - 1].EndsWith('\r') ? "\r" : "";
        string Edit(string key, string? value)
        {
            var old = new List<string>();
            for (int i = end - 1; i >= start; i--)
            {
                var pair = lines[i].Split('=', 2);
                if (pair.Length != 2 || !pair[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                old.Add(pair[1].Trim());
                if (value == null) continue;
                lines.RemoveAt(i);
                end--;
            }
            if (!string.IsNullOrEmpty(value))
            {
                lines.Insert(start, key + "=" + value + cr);
                end++;
            }
            return old.Count == 0 ? "缺失" : string.Join("/", old);
        }
        var legacy = Edit("NVIDIAReflex", mode < 0 ? "" : mode == 0 ? "False" : "True");
        var current = Edit("NVIDIAReflexMode", mode < 0 ? null : mode.ToString());
        state = $"NVIDIAReflexMode = {current}，NVIDIAReflex = {legacy}";
        
        return Encoding.Latin1.GetBytes(bom + string.Join("\n", lines));
    }

    internal static string Hash(string file)
    {
        Check(file);
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string Apply(string file, string expected, int mode, string? source, FsrPlan? launch = null)
    {
        lock (Gate)
        {
            if (launch == null) RequireClosed(); else launch.VerifyLaunch(file, expected, mode, source);
            if (Hash(file) != expected) throw new IOException("文件已变化，请重新确认。");
            var fsr = file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            var prefix = Path.GetFileName(file) + ".deltanfd-";
            var backups = Directory.GetFiles(Path.GetDirectoryName(file)!, prefix + "*.bak");
            var backup = file + ".deltanfd-" + expected + ".bak";
            byte[] next;
            if (!fsr) next = Reflex(File.ReadAllBytes(file), mode, out _);
            else if (mode == -1)
            {
                if (expected is not (Fsr4 or LegacyFsr3) || backups.Length != 1 ||
                    backups[0] != file + ".deltanfd-" + Hash(backups[0]) + ".bak")
                    throw new IOException("原件备份或当前 DLL 无法核对，已保留现场。");
                next = File.ReadAllBytes(backups[0]);
                if (backups[0] != file + ".deltanfd-" + Convert.ToHexString(SHA256.HashData(next)) + ".bak")
                    throw new IOException("备份已变化。");
            }
            else
            {
                if (mode != 4) throw new IOException("仅支持替换为 FSR 4.1.1。");
                if (expected == Fsr4) return "已是所选版本。";
                if (backups.Length != 0)
                    throw new IOException("已有替换或备份，请先从原工具还原并核对。");
                Check(source!);
                next = File.ReadAllBytes(source!);
                if (Convert.ToHexString(SHA256.HashData(next)) != Fsr4)
                    throw new IOException("未匹配已核验的 AMD 官方文件。");
            }
            var digest = Convert.ToHexString(SHA256.HashData(next));
            if (expected == digest) return "文件已符合目标，无需写入。";
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    writer.Write(next);
                    writer.Flush(true);
                }
                if (launch == null) RequireClosed(); else launch.VerifyLaunch(file, expected, mode, source);
                if (Hash(file) != expected || Hash(temp) != digest) throw new IOException("文件已变化，请重试。");
                var restore = fsr && mode == -1;
                if (!restore && File.Exists(backup) && Hash(backup) != expected) throw new IOException("已有备份不匹配。");
                File.Replace(temp, file, restore || File.Exists(backup) ? null : backup);
                if (Hash(file) != digest) throw new IOException("写后核验失败，请检查备份。");
                if (restore) File.Delete(backups[0]);
                return restore ? "已还原并核验原版 DLL。" : "已写入并核验。原件备份：" + backup;
            }
            finally { File.Delete(temp); }
        }
    }
}



