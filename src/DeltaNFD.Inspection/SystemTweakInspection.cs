using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using DeltaNFD.Services;
using DeltaNFD.Services.TweakDb;

namespace DeltaNFD.Inspection;
/// <summary>Read-only inspection shared by the UI and backend. No system mutations.</summary>
public sealed class SystemTweakInspection
{
    private static bool? ParsePreLaunch(string? text) => text?.Trim() switch
    {
        "0" => false,
        "1" => true,
        _ => null
    };
    private const string DeviceGuardPath = @"SYSTEM\CurrentControlSet\Control\DeviceGuard";
    private const string HvciPath = DeviceGuardPath + @"\Scenarios\HypervisorEnforcedCodeIntegrity";
    private const string CredentialGuardPath = DeviceGuardPath + @"\Scenarios\CredentialGuard";
    private const string MemoryManagementPath = PrefetchConfiguration.MemoryManagementPath;
    private const string MousePath = @"Control Panel\Mouse";
    private const string GraphicsDriversPath = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string WSearchServicePath = @"SYSTEM\CurrentControlSet\Services\WSearch";
    private const string ApplicationPreLaunchPath = PrefetchConfiguration.ApplicationPreLaunchPath;
    private static readonly string[] HyperVFeatures = ["Microsoft-Hyper-V-All", "Microsoft-Hyper-V", "Microsoft-Hyper-V-Hypervisor", "Microsoft-Hyper-V-Services", "Microsoft-Hyper-V-Tools-All", "Microsoft-Hyper-V-Management-Clients", "Microsoft-Hyper-V-Management-PowerShell", "HypervisorPlatform", "VirtualMachinePlatform", ];
    public async Task<bool?> IsHyperVFullyDisabledAsync()
    {
        var launchType = await QueryHypervisorLaunchTypeAsync();
        if (launchType == "unknown")
            return null;
        if (!HyperVToState(launchType, ReadDword(DeviceGuardPath, "EnableVirtualizationBasedSecurity"), ReadDword(HvciPath, "Enabled"), ReadDword(CredentialGuardPath, "Enabled")).IsOptimized)
            return false;
        var features = string.Join(",", HyperVFeatures.Select(f => "'" + f + "'"));
        var script = "$items = @(Get-WindowsOptionalFeature -Online -ErrorAction Stop | Where-Object { $_.FeatureName -in @(" + features + ") } | Select-Object FeatureName,@{Name='State';Expression={$_.State.ToString()}}); ConvertTo-Json -InputObject $items -Compress";
        var(code, output, _) = await RunPowerShellAsync(script, TimeSpan.FromSeconds(30));
        return code == 0 ? AssessHyperVFeatureStates(output) : null;
    }

    internal static bool? AssessHyperVFeatureStates(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;
            var hasEnabled = false;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                var state = row.GetProperty("State").GetString();
                if (state is "Enabled" or "EnablePending" or "DisablePending")
                    hasEnabled = true;
                else if (state is not ("Disabled" or "DisabledWithPayloadRemoved"))
                    return null;
            }

            return !hasEnabled;
        }
        catch
        {
            return null;
        }
    }

    public Task<List<TweakStatus>> GetStatusesAsync() => InspectionScheduler.Run(async () =>
    {
        try
        {
            return await ReadStatusesCoreAsync();
        }
        catch (Exception ex)
        {
            return Enum.GetValues<SystemTweak>().Select(t => MakeStatus(t, (false, "读取失败：" + ex.Message), known: false)).ToList();
        }
    });
    private async Task<List<TweakStatus>> ReadStatusesCoreAsync()
    {
        var vbs = ReadDword(DeviceGuardPath, "EnableVirtualizationBasedSecurity");
        var hvci = ReadDword(HvciPath, "Enabled");
        var credentialGuard = ReadDword(CredentialGuardPath, "Enabled");
        // HKCU 兼容值不代表 MMAgent ApplicationPreLaunch；后者通过同一次 Get-MMAgent 查询取得。
        var(compressionOn, pageCombiningOn, hypervisor, applicationPreLaunchOn) = await QueryMmAgentAndHypervisorAsync();
        var prefetch = PrefetchInspection.Read(applicationPreLaunchOn);
        // 游戏微调包状态
        TweakStatus mouse;
        try { mouse = MakeStatus(SystemTweak.MouseAccelerationOff, SystemSwitchInspection.ReadMouse().Acceleration == 0
            ? (true, "Windows 当前已关闭鼠标加速") : (false, "Windows 当前启用鼠标加速")); }
        catch (Exception ex) { mouse = MakeStatus(SystemTweak.MouseAccelerationOff, (false, "鼠标运行状态待核对：" + ex.Message), known: false); }
        var hags = SystemSwitchInspection.ReadHags();
        var wSearch = ReadDword(WSearchServicePath, "Start");
        var sysMain = SecurityFeatureInspection.ReadService("SysMain");
        return[MakeStatus(SystemTweak.HyperVAndVbs, HyperVToState(hypervisor, vbs, hvci, credentialGuard), known: hypervisor != "unknown"), MakeStatus(SystemTweak.MemoryCompression, compressionOn is null ? (false, "状态无法确认") : compressionOn.Value ? (false, "已开启") : (true, "已关闭"), known: compressionOn.HasValue), MakeStatus(SystemTweak.PageCombining, pageCombiningOn is null ? (false, "状态无法确认") : pageCombiningOn.Value ? (false, "已开启") : (true, "已关闭"), known: pageCombiningOn.HasValue), MakeStatus(SystemTweak.Prefetch, (prefetch.Disabled == true, prefetch.Detail), known: prefetch.Disabled.HasValue), // 游戏微调包
        MakeStatus(SystemTweak.SysMainMemorySupport, (sysMain.Start == 4 || sysMain.RuntimeState == 1, "SysMain 服务状态"),
            known: sysMain.Exists == true && sysMain.Start is 2 or 3 or 4 && sysMain.RuntimeState is 1 or 4),
        mouse, MakeStatus(SystemTweak.HardwareGpuScheduling, (hags.State == BxState.On, hags.Detail),
            known: hags.State is BxState.On or BxState.Off), MakeStatus(SystemTweak.WSearchOff, wSearch == 4 ? (true, "已禁用 Windows Search") : (false, $"未优化（WSearch={ServiceStartText(wSearch)}）")), ];
    }

    private static string ServiceStartText(int? start) => start switch
    {
        2 => "自动",
        3 => "手动",
        4 => "已禁用",
        null => "未配置",
        _ => start.ToString() ?? "",
    };
    private static (bool IsOptimized, string Detail) ValueToState(int? current, int optimized, string defaultText, string optimizedText) => current == optimized ? (true, optimizedText) : (false, $"未优化（{defaultText}）");
    public async Task<string> GetVbsRuntimeSummaryAsync()
    {
        // VirtualizationBasedSecurityStatus: 0=未启用 1=已启用未运行 2=已启用并运行
        // SecurityServicesRunning 包含 2 表示 HVCI 正在运行
        try
        {
            var native = await Task.Run(NativeComProbes.TryQueryDeviceGuard).ConfigureAwait(false);
            if (native is not null)
            {
                var nativeHvci = native.RunningServices.Contains(2);
                var nativeVbsText = native.VbsStatus switch
                {
                    2 => "已启用并运行",
                    1 => "已启用（未运行）",
                    0 => "未启用",
                    _ => "未知",
                };
                return $"VBS：{nativeVbsText}；内核隔离（HVCI）：{(nativeHvci ? "运行中" : "未运行")}。（反映本次开机的实际状态，改注册表后需重启刷新）";
            }

            const string script = "$dg = Get-CimInstance -Namespace root\\Microsoft\\Windows\\DeviceGuard -ClassName Win32_DeviceGuard -ErrorAction Stop | Select-Object -First 1; if ($null -eq $dg) { 'NONE' } else { @{ s = [int]$dg.VirtualizationBasedSecurityStatus; r = @($dg.SecurityServicesRunning) } | ConvertTo-Json -Compress }";
            var (code, stdout, _) = await RunPowerShellAsync(script, TimeSpan.FromSeconds(15));
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
                return "运行时状态查询失败";
            var text = stdout.Trim();
            if (string.Equals(text, "NONE", StringComparison.OrdinalIgnoreCase))
                return "运行时状态查询失败（系统未提供 Win32_DeviceGuard）";
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            var root = doc.RootElement;
            var vbsStatus = root.TryGetProperty("s", out var sEl) && sEl.TryGetInt32(out var sVal) ? sVal : -1;
            var hvciRunning = false;
            if (root.TryGetProperty("r", out var rEl))
            {
                if (rEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var item in rEl.EnumerateArray())
                        if (item.TryGetInt32(out var svc) && svc == 2) { hvciRunning = true; break; }
                }
                else if (rEl.TryGetInt32(out var singleSvc) && singleSvc == 2)
                {
                    hvciRunning = true;
                }
            }
            var vbsText = vbsStatus switch
            {
                2 => "已启用并运行",
                1 => "已启用（未运行）",
                0 => "未启用",
                _ => "未知",
            };
            return $"VBS：{vbsText}；内核隔离（HVCI）：{(hvciRunning ? "运行中" : "未运行")}。" + "（反映本次开机的实际状态，改注册表后需重启刷新）";
        }
        catch
        {
            return "运行时状态查询失败";
        }
    }

    private static async Task<string> QueryHypervisorLaunchTypeAsync()
    {
        var(code, stdout, _) = await RunProcessCaptureAsync("bcdedit.exe", "/enum {current}", TimeSpan.FromSeconds(20));
        if (code != 0 || stdout is null)
        {
            return "unknown";
        }

        foreach (var line in SplitLines(stdout))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("hypervisorlaunchtype", StringComparison.OrdinalIgnoreCase))
            {
                var value = trimmed["hypervisorlaunchtype".Length..].Trim();
                return value.Equals("Off", StringComparison.OrdinalIgnoreCase) ? "off" : "auto";
            }
        }

        // bcdedit 输出中没有该项 = 未设置过 = 默认 auto
        return "auto";
    }

    private static (bool IsOptimized, string Detail) HyperVToState(string hypervisor, int? vbs, int? hvci, int? credentialGuard)
    {
        bool vbsOff = vbs == 0;
        bool hvciOff = hvci is null || hvci == 0;
        bool credentialOff = credentialGuard is null || credentialGuard == 0;
        if (hypervisor == "off" && vbsOff && hvciOff && credentialOff)
        {
            return (true, "已彻底关闭（hypervisor off；VBS / 内核隔离 / Credential Guard 均已关）");
        }

        if (hypervisor == "off" && vbsOff && credentialOff)
        {
            return (true, "已关闭（hypervisor off；VBS / Credential Guard 已关）");
        }

        var parts = new List<string>
        {
            hypervisor switch
            {
                "off" => "hypervisor 已关",
                "unknown" => "hypervisor 状态未知（需管理员）",
                _ => "hypervisor 自启动",
            },
            vbs switch
            {
                null => "VBS 未配置",
                0 => "VBS 已关",
                _ => "VBS 已开启",
            },
        };
        if (!hvciOff)
        {
            parts.Add("内核隔离开启");
        }

        if (!credentialOff)
        {
            parts.Add("Credential Guard 开启");
        }

        return (false, $"未优化（{string.Join("，", parts)}）");
    }

    private static int? ReadDword(string keyPath, string valueName) => ReadDword("HKLM", keyPath, valueName);
    private static int? ReadDword(string hive, string keyPath, string valueName)
    {
        using var key = OpenRead(hive, keyPath);
        return key?.GetValue(valueName)is int value ? value : null;
    }

    private static string? ReadString(string hive, string keyPath, string valueName)
    {
        using var key = OpenRead(hive, keyPath);
        return key?.GetValue(valueName) as string;
    }

    private static RegistryKey? OpenRead(string hive, string keyPath) => hive switch
    {
        "HKCU" => Registry.CurrentUser.OpenSubKey(keyPath),
        _ => Registry.LocalMachine.OpenSubKey(keyPath),
    };
    private static TweakStatus MakeStatus(SystemTweak tweak, (bool IsOptimized, string Detail) state, bool known = true)
    {
        var(displayName, description) = Describe(tweak);
        return new TweakStatus
        {
            Tweak = tweak,
            DisplayName = displayName,
            Description = description,
            IsOptimized = state.IsOptimized,
            StateKnown = known,
            Detail = state.Detail,
        };
    }

    private static (string DisplayName, string Description) Describe(SystemTweak tweak) => tweak switch
    {
        SystemTweak.HyperVAndVbs => ("关闭 Hyper-V / VBS（含内核隔离）", "等效 HyperV-off：关闭 hypervisor 启动、禁用 Hyper-V 与虚拟机平台功能、关闭内核隔离与 Credential Guard。" + "重启生效。注意：重启后 WSL2、虚拟机、Windows 沙盒将不可用，系统安全性降低"),
        SystemTweak.MemoryCompression => ("关闭内存压缩", "关闭 MemCompression 进程，降低 CPU 占用；可用内存量会略微减少"),
        SystemTweak.PageCombining => ("关闭分页合并", "关闭内存页合并，减少后台 CPU 活动"),
        SystemTweak.SysMainMemorySupport => ("SysMain 内存支持", "用于低内存引导中的状态核对和按原始备份恢复。"),
        SystemTweak.Prefetch => ("禁用预读取（Prefetch / PreLaunch / OperationAPI）", "关闭应用预读取、MMAgent ApplicationPreLaunch 与 OperationAPI，并保留用户级预启动兼容设置。" + "不停止、不禁用 SysMain；Windows Search 为独立开关。需重启后重新检测"),
        // ---- 游戏微调包 ----
        SystemTweak.MouseAccelerationOff => ("关闭鼠标加速", "关闭 Windows 提高指针精确度，立即生效；不改变 DPI 或指针速度，Raw Input 游戏通常不受此设置影响"),
        SystemTweak.HardwareGpuScheduling => ("HAGS 硬件加速 GPU 调度", "请求开启 HAGS；需要显卡与驱动支持，修改后重启核实。显示实际运行状态，不保证帧率或延迟收益"),
        SystemTweak.WSearchOff => ("禁用 Windows Search 服务", "关闭搜索索引，显著减少磁盘与 CPU 后台占用；开始菜单/文件搜索会变慢。" + "注意：不动 SysMain——SysMain 承载内存压缩（MemCompression），禁用它会把内存压缩一起关掉"),
        _ => ("未知", ""),
    };
    private static async Task<(bool? CompressionOn, bool? PageCombiningOn, string Hypervisor, bool? ApplicationPreLaunchOn)> QueryMmAgentAndHypervisorAsync()
    {
        var mmTask = QueryMmAgentAsync();
        var hvTask = QueryHypervisorLaunchTypeAsync();
        await Task.WhenAll(mmTask, hvTask);
        var(compressionOn, pageCombiningOn, applicationPreLaunchOn) = mmTask.Result;
        return (compressionOn, pageCombiningOn, hvTask.Result, applicationPreLaunchOn);
    }

    internal static Task<(bool? CompressionOn, bool? PageCombiningOn, bool? ApplicationPreLaunchOn)> QueryMmAgentAsync() =>
        QueryMmAgentPowerShellFallbackAsync();

    private static async Task<(bool? CompressionOn, bool? PageCombiningOn, bool? ApplicationPreLaunchOn)> QueryMmAgentPowerShellFallbackAsync()
    {
        var command = "$m = Get-MMAgent -ErrorAction Stop; [int]$m.MemoryCompression; [int]$m.PageCombining; if ($m.ApplicationPreLaunch -is [bool]) { [int]$m.ApplicationPreLaunch } else { 'UNKNOWN' }";
        var(exitCode, stdout, _) = await RunPowerShellAsync(command, TimeSpan.FromSeconds(20));
        if (exitCode != 0 || stdout is null)
        {
            // 查询失败时按「未优化」处理，避免误导用户
            return (null, null, null);
        }

        var lines = SplitLines(stdout);
        return (LineOn(lines.ElementAtOrDefault(0)), LineOn(lines.ElementAtOrDefault(1)), ParsePreLaunch(lines.ElementAtOrDefault(2)));
        static bool? LineOn(string? line) => line?.Trim() switch
        {
            "0" => false,
            "1" => true,
            _ => null
        };
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessCaptureAsync(string fileName, string arguments, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        if (process is null)
        {
            return (-1, "", $"无法启动 {fileName}");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            // 进程可能已自行退出
            }

            return (-1, "", "执行超时");
        }

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<(int ExitCode, string? StdOut, string? StdErr)> RunPowerShellAsync(string command, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " + $"\"[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; {command}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        using var process = Process.Start(psi);
        if (process is null)
        {
            return (-1, null, "无法启动 powershell.exe");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            // 进程可能已自行退出
            }

            return (-1, null, "PowerShell 执行超时");
        }

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string[] SplitLines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private const string PrefetchPath = PrefetchConfiguration.PrefetchPath;
    private const string ServicesRoot = @"SYSTEM\CurrentControlSet\Services";
    private static readonly (string KeyPath, string ValueName, string Label)[] DeviceGuardValues = [(DeviceGuardPath, "EnableVirtualizationBasedSecurity", "VBS（基于虚拟化的安全）"), (HvciPath, "Enabled", "内核隔离（内存完整性 HVCI）"), (CredentialGuardPath, "Enabled", "Credential Guard"), ];
    private readonly TweakBackupStore _backups = TweakBackupStore.Default;
    public IReadOnlyList<SystemTweak> GetBackedUpTweaks()
    {
        var entries = _backups.GetAllStrict();
        bool Has(string hive, string key, string value) => entries.Any(e => e.Id == TweakBackupStore.MakeId(hive, key, value));
        var result = new List<SystemTweak>();
        if (Has("State", "HyperV", "LaunchType") || Has("State", "HyperV", "FeatureBackupProtocol") || HyperVFeatures.Any(f => Has("State", "HyperVFeatures", f)) || Has("HKLM", ServicesRoot + @"\HvHost", "Start") || Has("HKLM", ServicesRoot + @"\vmms", "Start") || DeviceGuardValues.Any(v => Has("HKLM", v.KeyPath, v.ValueName)))
            result.Add(SystemTweak.HyperVAndVbs);
        if (Has("State", "MMAgent", "MemoryCompression"))
            result.Add(SystemTweak.MemoryCompression);
        if (Has("State", "MMAgent", "PageCombining"))
            result.Add(SystemTweak.PageCombining);
        if (Has("HKLM", MemoryManagementPath, "EnableApplicationLaunchPrefetching") || Has("HKLM", MemoryManagementPath, "EnableOperationAPI") || Has("HKLM", PrefetchPath, "EnablePrefetcher") || Has("HKCU", ApplicationPreLaunchPath, "Enabled") || Has("State", "MMAgent", "ApplicationPreLaunch"))
            result.Add(SystemTweak.Prefetch);
        if (Has("HKCU", MousePath, "MouseSpeed") || Has("State", "MouseAcceleration", "Runtime"))
            result.Add(SystemTweak.MouseAccelerationOff);
        if (Has("HKLM", GraphicsDriversPath, "HwSchMode"))
            result.Add(SystemTweak.HardwareGpuScheduling);
        if (Has("HKLM", WSearchServicePath, "Start"))
            result.Add(SystemTweak.WSearchOff);
        if (Has("State", "LowMemory", "SysMain"))
            result.Add(SystemTweak.SysMainMemorySupport);
        return result;
    }
}
