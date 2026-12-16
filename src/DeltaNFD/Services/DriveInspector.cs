using DeltaNFD.Native;

namespace DeltaNFD.Services;

/// <summary>一块固定磁盘的类型报告（介质类型 + 角色）。</summary>
public sealed class DriveTypeReport
{
    public char Letter { get; init; }

    /// <summary>true = 机械硬盘（HDD 介质）。</summary>
    public bool IsMechanical { get; init; }

    /// <summary>true = 固态（SSD / NVMe）。</summary>
    public bool IsSolidState { get; init; }

    /// <summary>是否为三角洲游戏安装所在盘。</summary>
    public bool IsGameDrive { get; init; }

    /// <summary>是否为 Windows 系统盘。</summary>
    public bool IsSystemDrive { get; init; }

    /// <summary>给 UI 的介质标注（"固态" / "机械硬盘" / ""=未知）。</summary>
    public string MediaLabel => IsSolidState ? "固态" : IsMechanical ? "机械硬盘" : "";
}

/// <summary>
/// 磁盘介质检测（固态 / 机械）：通过原生 Win32 IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS
/// 与 IOCTL_STORAGE_QUERY_PROPERTY（BusType=17 NVMe / StorageDeviceSeekPenaltyProperty）
/// 直接判定，无需管理员权限与存储 WMI；查询失败时介质按未知处理，不触发任何建议。
/// </summary>
public static class DriveInspector
{
    /// <summary>枚举全部固定磁盘并给出类型报告（调用方用于盘符下拉与机械盘/游戏盘建议）。</summary>
    public static IReadOnlyList<DriveTypeReport> GetFixedDriveReports()
    {
        var gameLetters = CollectGameDriveLetters();
        var systemLetter = SystemLetter();

        var reports = new List<DriveTypeReport>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
            {
                continue;
            }

            var letter = char.ToUpperInvariant(drive.Name[0]);
            bool? media = null;
            try
            {
                media = NativeSystemProbe.TryQueryVolumeIsSolidState(letter);
            }
            catch (Exception ex)
            {
                Log.Info($"DriveInspector：磁盘 {letter}: 原生介质探测失败，按未知处理 —— " + ex.Message);
            }

            reports.Add(new DriveTypeReport
            {
                Letter = letter,
                IsSolidState = media == true,
                IsMechanical = media == false,
                IsGameDrive = gameLetters.Contains(letter),
                IsSystemDrive = letter == systemLetter,
            });
        }

        return reports.OrderBy(r => r.IsSystemDrive ? 0 : r.IsGameDrive ? 1 : 2)
            .ThenBy(r => r.Letter)
            .ToList();
    }

    /// <summary>三角洲游戏安装根目录所在盘符集合（WeGame 注册表 + 常规目录扫描）。</summary>
    private static HashSet<char> CollectGameDriveLetters()
    {
        var letters = new HashSet<char>();
        try
        {
            foreach (var root in DeltaForceLocator.FindRoots())
            {
                var driveRoot = Path.GetPathRoot(root);
                if (!string.IsNullOrEmpty(driveRoot))
                {
                    letters.Add(char.ToUpperInvariant(driveRoot[0]));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("DriveInspector：游戏安装盘检测失败 —— " + ex.Message);
        }

        return letters;
    }

    private static char SystemLetter()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        return string.IsNullOrEmpty(root) ? 'C' : char.ToUpperInvariant(root[0]);
    }
}
