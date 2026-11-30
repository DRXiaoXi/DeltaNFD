using DeltaNFD.Native;
using DeltaNFD.Services;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace DeltaNFD;

public partial class App : Application
{
    public static MainWindow? MainWindow { get; private set; }
    private SessionEndHook? _sessionEndHook;
    internal static bool ExitAlreadyPrepared { get; set; }
    private static bool _windowsSessionEnding;
    internal static bool WindowsSessionEnding => _windowsSessionEnding;
    internal static (string Session, string Nonce)? PendingFileFallback { get; private set; }

    /// <summary>旧设置沿用的默认原色；实际文字、底色和交互态分别计算对比度。</summary>
    public static readonly Windows.UI.Color DefaultAccent = Windows.UI.Color.FromArgb(255, 0x5E, 0xB0, 0xFF);

    public App()
    {
        InitializeComponent();

        // 全局异常落日志（其他电脑排障用；处理后不再让默认崩溃对话框吞掉细节）
        UnhandledException += (s, e) =>
        {
            Log.Error($"WinUI 未处理异常：{e.Message}", e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            Log.Error("AppDomain 未处理异常（进程级）", e.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            Log.Error("Task 未观察异常", e.Exception);
            e.SetObserved();
        };

        // 前后端分离 C5：进程退出前排空官方后端（异步启动，短时间宽限后允许退出）。
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (ExitAlreadyPrepared || _windowsSessionEnding) return;
            // 优化：启动排空任务但不同步等待，给予 5 秒宽限期后允许进程退出
            var drainTask = Task.Run(async () =>
            {
                try
                {
                    var remaining = await Services.Backends.BackendLifecycle.PrepareHandoverAsync("进程退出", TimeSpan.FromSeconds(30));
                    if (remaining.Count == 0) Log.Info("进程退出：后端排空完成");
                    else Log.Warn("进程退出：仍有未确认状态，证据保留：" + string.Join("、", remaining));
                }
                catch (Exception ex)
                {
                    Log.Warn("进程退出：后端排空失败 - " + ex.Message);
                }
            });

            // 给予 5 秒宽限期，避免阻塞进程退出过久
            if (!drainTask.Wait(TimeSpan.FromSeconds(5)))
            {
                Log.Info("进程退出：后端排空未在 5 秒内完成，允许进程退出");
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length == 4 && commandLine[1] == "--resume-file-update-fallback")
            PendingFileFallback = (commandLine[2], commandLine[3]);
        if (commandLine.Length == 4 && commandLine[1] == "--verify-file-update")
        {
            ExitAlreadyPrepared = true;
            // Boot verification deliberately precedes settings, frame services and backend startup.
            Environment.Exit(FileUpdateHealth.Verify(commandLine[2], commandLine[3]));
            return;
        }
        if (commandLine.Contains("--prepare-removal-preserving-settings", StringComparer.Ordinal)
            || commandLine.Contains("--prepare-deployment", StringComparer.Ordinal)
            || commandLine.Contains("--restore-runtime-guard-for-uninstall", StringComparer.Ordinal))
        {
            ExitAlreadyPrepared = true;
            _ = RestoreRuntimeGuardForUninstallAsync();
            return;
        }
        if (SingleInstanceGuard.DeploymentInProgress())
        {
            ExitAlreadyPrepared = true;
            Log.Info("安装或卸载正在进行，本次启动已拒绝；请等待完成后重新打开工具。");
            Application.Current.Exit();
            return;
        }
        if (!SingleInstanceGuard.TryBecomePrimary(activateExisting: !StartupPresentation.IsLogonLaunch(commandLine)))
        {
            ExitAlreadyPrepared = true;
            Application.Current.Exit();
            return;
        }

        Log.Startup();
        UpdateChannelInstallation.ApplyCurrentInstallation();
        if (PendingFileFallback is null) UpdateServerPolicy.ApplyCurrentDefault();
        Log.Info("主窗口启动");
        // No worker may consume an orphaned active bit as permission to reapply changes.
        if (PendingFileFallback is null)
        {
            try
            {
                var previous = AppSettingsStore.ReadRequired();
                if (previous.FrameModeActive || previous.FramePowerRestorePending
                    || Services.Backends.BackendUnconfirmedStore.AttentionFingerprint(Backends.BackendModules.CpuFrame) is not null
                    || File.Exists(Path.Combine(AppDataPaths.Root, "frame_power_scheme_snapshot.json")))
                    AppSettingsStore.UpdateRequired(s =>
                    {
                        FrameSessionState.BeginLaunch(s);
                        s.FrameStartupRecoveryPending = true;
                    });
            }
            catch (Exception ex)
            {
                Log.Error("上次帧格状态未能安全登记，未启动后台", ex);
                ExitAlreadyPrepared = true;
                Application.Current.Exit();
                return;
            }
        }
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        try
        {
            _sessionEndHook = new SessionEndHook(WinRT.Interop.WindowNative.GetWindowHandle(mainWindow),
                new SessionEndDrain(
                    async () =>
                    {
                        using var pause = ServiceLocator.PauseGameMonitorConnections();
                        return await Services.Backends.BackendLifecycle.PrepareHandoverAsync(
                            "Windows 注销/关机", TimeSpan.FromSeconds(20), windowsSessionEnd: true);
                    },
                    Services.Backends.BackendOperationGate.BlockNewOperations, Log.Info,
                    () => mainWindow.DispatcherQueue.TryEnqueue(mainWindow.RefreshFrameAfterCancelledShutdown)),
                success =>
                {
                    // SessionEndHook already owns this drain, including an unconfirmed outcome.
                    // Do not race it with a second ProcessExit drain or reissue any shutdown command.
                    _windowsSessionEnding = true;
                    ExitAlreadyPrepared = success;
                    mainWindow.DispatcherQueue.TryEnqueue(() =>
                    {
                        mainWindow.FlushWindowPlacement();
                        Application.Current.Exit();
                    });
                },
                needsWait: () => AppSettingsStore.Read().FrameModeActive || ColorDisplaySession.RequiresResident);
            mainWindow.Closed += (_, _) => _sessionEndHook?.Dispose();
            Log.Info("Windows 注销/关机收尾通知已登记。");
        }
        catch (Exception ex) { Log.Error("Windows 会话收尾通知登记失败，原退出与核对机制仍保留", ex); }
        if (PendingFileFallback is null) _ = ServiceLocator.Frame;
        if (PendingFileFallback is null && AppSettingsStore.Read().GamePriorityEnabled)
        {
            _ = ServiceLocator.GameProcess;
        }
        var dispatcherQueue = mainWindow.DispatcherQueue;
        SingleInstanceGuard.StartActivationListener(() =>
        {
            if (!dispatcherQueue.TryEnqueue(mainWindow.ActivateFromSecondLaunch))
            {
                Log.Warn("单实例：主窗口 Dispatcher 已停止，无法恢复窗口");
            }
        });
        DeploymentPipe.Start(dispatcherQueue, mainWindow.PrepareDeploymentAsync, mainWindow.PrepareRemovalAsync, mainWindow.ExitForDeployment);
        mainWindow.PresentOnStartup(StartupPresentation.ShouldStartHidden(commandLine,
            AppSettingsStore.Read().SilentStartupEnabled,
            OfflineModeGuard.BlocksNormalAutomation || AppDataPaths.MigrationWarning is not null || PendingFileFallback is not null || ColorDisplaySession.RequiresResident));
        if (AppDataPaths.MigrationWarning is { } migrationWarning)
        {
            Log.Warn(migrationWarning);
            dispatcherQueue.TryEnqueue(() =>
                _ = MessageBoxW(nint.Zero, migrationWarning + "\n\n请先核对旧版设置和备份，再使用系统优化功能。", "三角帧不掉洲", 0x30));
        }

        // 主窗口已在首次导航前读取外观偏好。壁纸、明暗、材质互相独立；启动不回写外观。
        _ = mainWindow.StartMcpOnStartupAsync();
    }

    /// <summary>部署交接的分项报告文件；保留旧文件名以兼容已有诊断工具。</summary>
    private static string UninstallReportPath =>
        Path.Combine(AppDataPaths.Root, "logs", "uninstall-restore-report.txt");

    /// <summary>无 UI 的部署交接入口；保留设置卸载与旧版完整恢复使用不同开关。</summary>
    private static async Task RestoreRuntimeGuardForUninstallAsync()
    {
        var args = Environment.GetCommandLineArgs();
        string? Argument(string name) => Array.IndexOf(args, name) is var i && i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var request = Argument("--deployment-request");
        var uninstall = Argument("--deployment-mode") != "install";
        var preserveAppliedSettings = args.Contains("--prepare-removal-preserving-settings", StringComparer.Ordinal);
        var code = 2;
        var detail = "交接未完成。";
        DeploymentHandover? permit = null;
        try
        {
            // A standalone recovery process cannot restore the original main process's in-memory state.
            // The installer must complete cooperative exit before reaching this entry point.
            permit = preserveAppliedSettings ? await DeploymentHandover.PrepareForUninstallAsync()
                : await DeploymentHandover.PrepareAsync(uninstall);
            code = permit.ExitCode;
            detail = permit.Detail;
        }
        catch (Exception ex) { Log.Error("部署交接异常", ex); detail = ex.Message; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(UninstallReportPath)!);
            File.WriteAllText(UninstallReportPath, "交接结果=" + code + Environment.NewLine + detail);
            if (Guid.TryParse(request, out var requestId))
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(UninstallReportPath)!, "deployment-" + requestId.ToString("N") + ".txt"),
                    requestId.ToString("N") + "|" + code + Environment.NewLine + detail);
        }
        catch (Exception ex) { Log.Error("交接报告写入失败", ex); code = 2; }
        // Keep the successful permit alive through ProcessExit; do not admit fresh automatic calls.
        Environment.Exit(code);
        GC.KeepAlive(permit);
    }

    /// <summary>在当前窗口刷新已保存的外观偏好；不会重新导航、创建设置或改 Windows 设置。</summary>
    public static void RefreshDeskAppearance() => MainWindow?.RefreshDeskAppearance();

    /// <summary>旧调用方的临时主题覆盖。与持久化偏好使用同一个窗口应用路径。</summary>
    public static void SetAppTheme(ElementTheme theme) => MainWindow?.SetDeskTheme(theme);

    /// <summary>强调色原值可见且可保存；正文、按钮及相应原生状态分别按明暗主题计算对比度。</summary>
    public static void SetAccentColor(Windows.UI.Color accent, bool persist = true)
    {
        if (persist) AppSettingsStore.UpdateRequired(s => s.AccentColor = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}");
        MainWindow?.SetDeskAccent(accent);
    }

    /// <summary>解析 "#RRGGBB"；失败返回 false。</summary>
    public static bool TryParseColor(string? hex, out Windows.UI.Color color)
    {
        color = DefaultAccent;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var t = hex.Trim().TrimStart('#');
        if (t.Length != 6)
        {
            return false;
        }

        var span = t.AsSpan();
        if (!byte.TryParse(span[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(span[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(span[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return false;
        }

        color = Windows.UI.Color.FromArgb(255, r, g, b);
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hwnd, string text, string caption, uint type);
}
