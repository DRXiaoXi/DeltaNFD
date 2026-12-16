using System.Collections.Concurrent;
using System.Diagnostics;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.ViewModels;

internal static class DashboardNavigationHealthChecks
{
    private static int _count;
    private static readonly string[] Components = ["shader", "ace", "runtime"];
    private static void Check(bool value, string label) { if (!value) throw new InvalidOperationException(label); _count++; }
    private static TaskCompletionSource<string> Pending() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The real WinUI continuation context runs on one thread. Pump only posted work: no sleeps,
    // thread-pool races or assumptions about how quickly a released reader will start the next one.
    private sealed class UiThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));
        public void Until(Func<bool> done, string label)
        {
            var deadline = Stopwatch.StartNew();
            while (!done())
            {
                var left = TimeSpan.FromSeconds(8) - deadline.Elapsed;
                if (left <= TimeSpan.Zero || !_queue.TryTake(out var work, left)) throw new TimeoutException(label);
                work.Callback(work.State);
            }
        }
        public void Finish(Task task, string label) { Until(() => task.IsCompleted, label); task.GetAwaiter().GetResult(); }
        public void Drain() { while (_queue.TryTake(out var work)) work.Callback(work.State); }
        public void Dispose() => _queue.Dispose();
    }

    internal static Task RunAsync()
    {
        _count = 0;
        var id = Guid.NewGuid(); var root = Path.Combine(Path.GetTempPath(), "desk-health-" + id.ToString("N"));
        Directory.CreateDirectory(root); File.WriteAllText(Path.Combine(root, "isolated-test.marker"), id.ToString("D"));
        AppDataPaths.ConfigureIsolatedDataRoot(root, id); // simulated read failures write only to the private test log
        var manager = PageBackendSessions.Manager;
        var original = manager.DeltaRunning;
        var window = new DeltaNFD.DashboardTestWindow { StartupGameDirectoryCheckCompleted = true };
        var active = new List<DashboardViewModel>();
        DashboardViewModel New(DashboardHealthTestDispatcher? dispatcher = null, DashboardReadMeter? meter = null)
        {
            var vm = new DashboardViewModel(dispatcher, meter); active.Add(vm);
            vm.SetHealthTarget(1, false, () => 1); return vm;
        }
        var sessions = BackendSessions.Snapshot().Count;
        var formerContext = SynchronizationContext.Current;
        using var ui = new UiThread();
        try
        {
            SynchronizationContext.SetSynchronizationContext(ui);
            DeltaNFD.App.MainWindow = window; manager.ObserveDelta(false);
            var vm = New();
            ui.Finish(vm.RefreshHealthAsync(), "before Loaded");
            Check(vm.Reads.Count == 0 && vm.MemoryRefreshes == 0 && vm.PreferenceRefreshes == 0, "navigation before Loaded cannot consume an observation or perform I/O");
            vm.AttachHealth(); // no Refresh call: the first pass is genuinely automatic
            ui.Until(() => vm.Applied.Count == 3 && !vm.IsHealthScanning, "first automatic scan");
            Check(vm.Reads.SequenceEqual(Components) && vm.CanUseCurrentHealthActions, "Loaded reads each component once; only completed evidence enables suggestions");
            Check(new[] { "DeskHeadline", "DeskDescription", "DeskGameState", "DeskCheckStamp", "DeskShaderBadge", "DeskAceBadge", "CanUseCurrentHealthActions", "CanRefreshHealth" }.All(vm.Notifications.Contains),
                "the production view model publishes the six observable bindings and actionable state after an automatic check");
            Check(vm.HealthSummary == "组件检测正常" && vm.LastHealthCheckText.StartsWith("最近检测") && vm.DeskCheckStamp.Contains(DateTime.Today.ToString("yyyy-MM-dd")), "complete component values have a real result stamp");
            vm.AttachHealth(); ui.Finish(vm.RefreshHealthWhenReadyAsync(), "duplicate directory-ready notification");
            Check(vm.Reads.Count == 3, "repeated Loaded / directory-ready events do not rescan a completed pass");
            var oldStamp = vm.DeskCheckStamp; vm.DetachHealth();
            Check(!vm.CanUseCurrentHealthActions && vm.HealthSummary == "组件检测正常" && vm.DeskCheckStamp == oldStamp, "leaving keeps the last result/time but disables current-result actions");
            var reentry = Pending(); vm.Probe = area => area == "shader" ? reentry.Task : Task.FromResult(area + " new");
            vm.AttachHealth(); ui.Until(() => vm.Meter.Active == 1, "cached reentry probe");
            Check(vm.IsHealthScanning && vm.ShaderHealthState == DashboardHealthState.Normal && vm.AceHealthState == DashboardHealthState.Normal && !vm.CanUseCurrentHealthActions,
                "reentry keeps previous result colors without authorizing action on cached values");
            reentry.SetResult("shader new"); ui.Until(() => vm.CanUseCurrentHealthActions, "replacement pass");
            Check(vm.ShaderStatusText == "shader new" && vm.AceStatusText == "ace new", "fresh results replace healthy checkpoint");

            var old = Pending(); var latest = Pending(); vm.ShaderActionAllowed = false;
            vm.Probe = area => area == "shader" ? old.Task : throw new InvalidOperationException("old read continued: " + area);
            var abandoned = vm.RefreshHealthAsync(); ui.Until(() => vm.Meter.Active == 1, "physical unfinished probe");
            vm.ShaderActionAllowed = true; vm.DetachHealth();
            Check(!vm.ShaderActionAllowed && !vm.IsHealthScanning && vm.ShaderStatusText == "shader new", "unload restores even benign-ASD action suppression from the checkpoint");
            int initialReads = vm.Reads.Count, initialApplied = vm.Applied.Count;
            for (var i = 0; i < 30; i++) { vm.AttachHealth(); vm.DetachHealth(); }
            Check(vm.Reads.Count == initialReads && vm.Meter.Active == 1 && vm.Meter.Peak == 1 && !vm.IsHealthScanning,
                "thirty attach/detach cycles have exactly one actual outstanding read, not thirty shader reads");
            vm.Probe = area => area == "shader" ? latest.Task : Task.FromResult(area + " newest");
            vm.AttachHealth();
            Check(vm.Reads.Count == initialReads && vm.DeskHeadline.Contains("等待") && !vm.IsHealthScanning && !vm.CanUseCurrentHealthActions,
                "the last attached window queues without claiming a component is being read");
            old.SetResult("STALE"); ui.Finish(abandoned, "old pass drains without waiting for the new unfinished pass");
            ui.Until(() => vm.Reads.Count > initialReads, "last generation starts after release");
            Check(vm.Reads.Count == initialReads + 1 && vm.Reads[^1] == "shader" && vm.Applied.Count == initialApplied && vm.ShaderStatusText == "shader new" && vm.IsHealthScanning,
                "only latest generation starts; old completion neither publishes nor releases new busy indicator");
            latest.SetResult("CURRENT"); ui.Until(() => vm.CanUseCurrentHealthActions, "latest generation completes"); ui.Drain();
            Check(vm.Reads.Skip(initialReads).SequenceEqual(Components) && vm.Applied.Skip(initialApplied).Select(r => r.Generation).Distinct().Count() == 1
                && vm.ShaderStatusText == "CURRENT" && vm.AceStatusText == "ace newest" && vm.Meter.Peak == 1 && vm.Meter.Active == 0,
                "one whole final pass, no old ACE/runtime continuation or queued middle generation");

            var gameRead = Pending(); vm.Probe = _ => gameRead.Task;
            var beforeGame = vm.RefreshHealthAsync(); ui.Until(() => vm.Meter.Active == 1, "read before game starts");
            manager.ObserveDelta(true);
            Check(!vm.IsHealthScanning && !vm.CanRefreshHealth && !vm.CanUseCurrentHealthActions && vm.DeskHeadline.Contains("暂停") && vm.ShaderStatusText == "CURRENT",
                "game entry immediately suspends actions/UI, retains last actual result");
            int beforePause = vm.Reads.Count;
            ui.Finish(vm.RefreshHealthAsync(), "manual refresh while playing");
            manager.ObserveDelta(false); manager.ObserveDelta(null); // an already queued restart must also be cancelled
            ui.Finish(vm.RefreshHealthAsync(), "manual refresh during unknown game state");
            gameRead.SetResult("GAME STALE"); ui.Finish(beforeGame, "return from superseded game-time read"); ui.Drain();
            Check(vm.Reads.Count == beforePause && vm.Meter.Active == 0 && vm.ShaderStatusText == "CURRENT" && !vm.CanRefreshHealth && vm.DeskGameState.Contains("待确认"),
                "game/unknown states never submit another read, even when an earlier restart was queued");
            vm.Probe = area => Task.FromResult(area + " resumed"); manager.ObserveDelta(false);
            ui.Until(() => vm.Applied[^1].Value == "runtime resumed", "auto restart on confirmed exit");
            Check(vm.Reads.Skip(beforePause).SequenceEqual(Components) && vm.ShaderStatusText == "shader resumed", "first confirmed exit resumes exactly one pass");
            int settled = vm.Reads.Count; manager.Navigate("dashboard"); manager.Navigate("dashboard");
            ui.Finish(vm.RefreshHealthWhenReadyAsync(), "idempotent already-ready signal");
            Check(vm.Reads.Count == settled, "ordinary navigation and already-ready notifications are not polling");
            vm.DetachHealth(); manager.ObserveDelta(true); manager.ObserveDelta(false);
            Check(vm.Reads.Count == settled, "detached VM is unsubscribed; exit does not relaunch its scan");

            manager.ObserveDelta(null); var unknown = New(); unknown.AttachHealth();
            Check(unknown.Reads.Count == 0 && !unknown.CanRefreshHealth && !unknown.HealthSummary.Contains("正在检测") && unknown.ShaderHealthState == DashboardHealthState.Information,
                "first unknown game state is explicit and performs no component I/O");
            manager.ObserveDelta(false); ui.Until(() => unknown.CanUseCurrentHealthActions, "first known-idle read");
            Check(unknown.Reads.SequenceEqual(Components), "unknown-to-idle starts first automatic pass"); unknown.DetachHealth();
            window.StartupGameDirectoryCheckCompleted = false; var startup = New(); startup.AttachHealth();
            ui.Finish(startup.RefreshHealthAsync(), "manual startup gate");
            Check(startup.Reads.Count == 0 && startup.DeskHeadline.Contains("目录"), "startup directory readiness gates automatic and manual reads");
            window.StartupGameDirectoryCheckCompleted = true;
            ui.Finish(startup.RefreshHealthWhenReadyAsync(), "directory now ready"); ui.Finish(startup.RefreshHealthWhenReadyAsync(), "repeated directory signal");
            Check(startup.Reads.SequenceEqual(Components), "startup completion while attached consumes pending work only once"); startup.DetachHealth();

            var failed = New(); failed.Probe = _ => throw new IOException("fixture probe failure"); failed.AttachHealth();
            ui.Until(() => failed.LastHealthCheckText.StartsWith("最近检测"), "failed read finalizes");
            Check(failed.ShaderActionAllowed && failed.Reads.SequenceEqual(Components) && failed.ShaderHealthState == DashboardHealthState.Failed && failed.AceHealthState == DashboardHealthState.Failed,
                "shader/ACE errors remain explicit and actionable; both are tried");
            Check(failed.RuntimeHealthState == DashboardHealthState.Failed && !failed.RuntimeAlertVisible && failed.RuntimeStatusText.Length == 0 && !failed.IsHealthScanning && failed.CanRefreshHealth,
                "unreadable runtime is not a below-14.44 alert; failures release refresh and record a completion time");
            ui.Finish(failed.RefreshHealthWhenReadyAsync(), "failed pass doesn't retry itself");
            Check(failed.Reads.Count == 3, "failed reads do not cause unbounded automatic retry");
            failed.Probe = area => Task.FromResult(area + " retry"); ui.Finish(failed.RefreshHealthAsync(), "manual retry");
            Check(failed.HealthSummary == "组件检测正常" && failed.Reads.Count == 6, "manual retry recovers from failures without replacing auto-start"); failed.DetachHealth();

            var queue = new DashboardHealthTestDispatcher(); var dispatched = New(queue); dispatched.AttachHealth();
            ui.Until(() => dispatched.CanUseCurrentHealthActions, "dispatcher baseline");
            queue.HasThreadAccess = false; manager.ObserveDelta(true); Check(queue.Pending.Count == 1, "off-thread manager signal posts to UI dispatcher");
            dispatched.DetachHealth(); manager.ObserveDelta(false); dispatched.AttachHealth();
            var beforeLateCallback = dispatched.Reads.Count; queue.Drain();
            Check(dispatched.Reads.Count == beforeLateCallback && dispatched.CanRefreshHealth, "queued old-page callback cannot change reattached state");
            var pulse = Pending(); dispatched.Probe = _ => pulse.Task; var sameIdle = dispatched.RefreshHealthAsync();
            ui.Until(() => dispatched.Meter.Active == 1, "before undelivered game pulse"); int beforePulse = dispatched.Reads.Count;
            queue.HasThreadAccess = false; manager.ObserveDelta(true); manager.ObserveDelta(false);
            Check(queue.Pending.Count >= 1 && !dispatched.CanUseCurrentHealthActions, "a brief game start/end revokes a result even with its dispatcher message still pending");
            pulse.SetResult("FALSE-IDLE"); ui.Finish(sameIdle, "old read after unseen game pulse");
            Check(dispatched.Applied.All(e => e.Value != "FALSE-IDLE") && dispatched.Reads.Count == beforePulse, "checking final idle value alone would publish stale results; pause epoch must match");
            dispatched.Probe = area => Task.FromResult("post-pulse:" + area); queue.Drain(); ui.Until(() => dispatched.CanUseCurrentHealthActions, "restart after brief game pulse");
            Check(dispatched.Reads.Skip(beforePulse).SequenceEqual(Components) && dispatched.ShaderStatusText == "post-pulse:shader", "coalesced dispatcher notifications schedule one fresh scan for the latest state"); dispatched.DetachHealth();

            // New page/window VMs must also respect the process-wide reader slot, not just a per-instance flag.
            var physical = new DashboardReadMeter(); var a = New(meter: physical); var b = New(meter: physical); var c = New(meter: physical);
            var blocked = Pending(); a.Probe = _ => blocked.Task; a.AttachHealth(); ui.Until(() => physical.Active == 1, "first window owns physical read");
            a.DetachHealth(); b.AttachHealth(); b.DetachHealth(); c.AttachHealth();
            Check(physical.Peak == 1 && b.Reads.Count == 0 && c.Reads.Count == 0, "replacement VM(s) cannot overlap a previous window's physical read");
            blocked.SetException(new IOException("stale old-window exception")); ui.Until(() => c.CanUseCurrentHealthActions, "replacement window automatic pass"); ui.Drain();
            Check(a.Reads.SequenceEqual(["shader"]) && a.Applied.Count == 0 && b.Reads.Count == 0 && c.Reads.SequenceEqual(Components) && physical.Peak == 1 && physical.Active == 0,
                "expired windows cannot publish exceptions or consume later components; newest live window alone completes"); c.DetachHealth();

            var authority = 11L; var target = New(); target.SetHealthTarget(authority, false, () => authority); target.AttachHealth();
            ui.Until(() => target.CanUseCurrentHealthActions, "initial target baseline");
            var oldAce = Pending(); target.Probe = area => area == "ace" ? oldAce.Task : Task.FromResult(area + " stale-target");
            var oldTargetRead = target.RefreshHealthAsync(); ui.Until(() => target.Reads[^1] == "ace" && target.Meter.Active == 1, "old target ACE read");
            int beforeSwitch = target.Reads.Count; authority++; // authoritative target changes before the queued UI target notification
            Check(!target.CanUseCurrentHealthActions, "authority change blocks even a cached action before UI delivery");
            oldAce.SetResult("OLD-ACE"); ui.Finish(oldTargetRead, "authority-fenced completion");
            Check(target.Applied.All(r => r.Value != "OLD-ACE") && target.Reads.Count == beforeSwitch,
                "late ACE result and old runtime stage rejected even before target event is applied on UI");
            var customRuntime = Pending(); target.Probe = _ => customRuntime.Task;
            target.SetHealthTarget(authority, true, () => authority); ui.Until(() => target.Reads.Count > beforeSwitch, "custom target pass begins");
            Check(target.Reads.Skip(beforeSwitch).SequenceEqual(["runtime"]) && target.ShaderHealthState == DashboardHealthState.NotApplicable && target.AceHealthState == DashboardHealthState.NotApplicable
                && target.DeskCheckStamp.Contains("尚无") && !target.CanUseCurrentHealthActions, "new target clears old checkpoint/time; custom targets never read Delta-only components");
            var nextDefault = Pending(); target.Probe = area => area == "shader" ? nextDefault.Task : Task.FromResult(area + " default-again");
            target.SetHealthTarget(++authority, true, () => authority); target.SetHealthTarget(++authority, false, () => authority);
            Check(target.Reads.Count == beforeSwitch + 1 && !target.CanUseCurrentHealthActions, "intermediate target changes do not start simultaneous physical work");
            customRuntime.SetResult("OLD-CUSTOM"); ui.Until(() => target.Reads.Count == beforeSwitch + 2, "latest default target starts");
            Check(target.Reads[^1] == "shader" && target.Applied.All(r => r.Value != "OLD-CUSTOM") && target.DeskCheckStamp.Contains("尚无"),
                "previous target runtime cannot install a stamp/alert for a later target");
            nextDefault.SetResult("NEW-DEFAULT"); ui.Until(() => target.CanUseCurrentHealthActions, "latest target completion"); ui.Drain();
            Check(target.Reads.Skip(beforeSwitch).SequenceEqual(["runtime", "shader", "ace", "runtime"]) && target.ShaderStatusText == "NEW-DEFAULT" && target.Meter.Peak == 1,
                "only the most recent target gets a new full automatic pass"); target.DetachHealth();
            var directory = New(); directory.AttachHealth(); ui.Until(() => directory.CanUseCurrentHealthActions, "initial directory baseline");
            var staleDirectory = Pending(); directory.Probe = area => area == "shader" ? staleDirectory.Task : Task.FromResult(area);
            var oldDirectoryRead = directory.RefreshHealthAsync(); ui.Until(() => directory.Meter.Active == 1, "old directory read");
            window.PlayerDeskDirectoryRevision++;
            Check(!directory.CanUseCurrentHealthActions, "a known-installation change revokes cached actions before UI notification");
            var beforeDirectory = directory.Reads.Count;
            staleDirectory.SetResult("OLD-DIRECTORY"); ui.Finish(oldDirectoryRead, "stale directory completion");
            Check(directory.Applied.All(r => r.Value != "OLD-DIRECTORY") && directory.Reads.Count == beforeDirectory, "old directory cannot publish or continue after its revision changes");
            var newestDirectory = Pending(); directory.Probe = area => area == "shader" ? newestDirectory.Task : Task.FromResult(area + " new-directory");
            directory.OnPlayerDeskDirectoryChanged(); directory.OnPlayerDeskDirectoryChanged();
            ui.Until(() => directory.Meter.Active == 1, "rescan on directory change");
            Check(directory.DeskCheckStamp.Contains("尚无") && !directory.CanUseCurrentHealthActions, "changing directory drops old stamp instead of showing it as this installation");
            newestDirectory.SetResult("NEW-DIRECTORY"); ui.Until(() => directory.CanUseCurrentHealthActions, "new directory accepted");
            directory.OnPlayerDeskDirectoryChanged(); ui.Finish(directory.RefreshHealthWhenReadyAsync(), "same directory revision");
            Check(directory.ShaderStatusText == "NEW-DIRECTORY" && directory.Reads.Skip(beforeDirectory).SequenceEqual(Components), "only one new full read per directory revision"); directory.DetachHealth();
            var limited = New(); limited.RuntimeUiEnabled = false; limited.AttachHealth();
            ui.Until(() => limited.LastHealthCheckText.StartsWith("最近检测"), "limited release pass");
            Check(limited.Reads.SequenceEqual(["shader", "ace"]) && !limited.RuntimeAlertVisible, "release gate prevents even first runtime read"); limited.DetachHealth();
            var none = New(); none.RuntimeUiEnabled = false; none.SetHealthTarget(2, true, () => 2); none.AttachHealth();
            ui.Finish(none.RefreshHealthWhenReadyAsync(), "no applicable automatic probe"); ui.Drain();
            Check(none.Reads.Count == 0 && none.Applied.Count == 0 && !none.IsHealthScanning && !none.CanUseCurrentHealthActions && none.DeskCheckStamp.Contains("尚无")
                && none.DeskHeadline.Contains("适用"), "when the release and target leave no applicable component, no actual read or successful timestamp is fabricated"); none.DetachHealth();

            Check(BackendSessions.Snapshot().Count == sessions && PageBackendSessions.Manager.Current is null, "lifecycle checks create no backend process or page lease");
            var app = PlayerDeskSources.AppDirectory;
            var page = PlayerDeskSources.Code(Path.Combine(app, "Views/DashboardPage.xaml.cs"));
            Check(page.Contains("NavigationCacheMode = NavigationCacheMode.Required"), "homepage retains its view model across frame navigation");
            Check(!page.Contains("override void OnNavigatedTo") && page.Contains("ViewModel.AttachHealth();"), "automatic refresh enters after Loaded attachment only");
            var source = PlayerDeskSources.Code(Path.Combine(app, "ViewModels/DashboardViewModel.cs"));
            var shell = PlayerDeskSources.Code(Path.Combine(app, "MainWindow.PageSessions.cs"));
            Check(page.Contains("ViewModel.AttachOptimizationStatus();") && !page.Contains("OptimizationScan.Run") &&
                source.Contains("OptimizationScan.Snapshot") && !source.Contains("OptimizationScan.Run") && !shell.Contains("OptimizationScan.Run"),
                "startup and dashboard observe only the published optimization state; neither initiates an inventory read");
            Console.WriteLine($"Dashboard navigation: {_count} passed; physical peak {physical.Peak}; production orchestration, single-thread UI fixture and suspended reads, no product or backend started.");
        }
        finally
        {
            foreach (var vm in active) vm.DetachHealth();
            manager.ObserveDelta(original); DeltaNFD.App.MainWindow = null;
            SynchronizationContext.SetSynchronizationContext(formerContext);
        }
        return Task.CompletedTask;
    }
}

namespace DeltaNFD
{
    internal static class App { internal static DashboardTestWindow? MainWindow; }
    internal sealed class DashboardTestWindow
    {
        internal bool StartupGameDirectoryCheckCompleted { get; set; }
        internal long PlayerDeskDirectoryRevision { get; set; }
    }
}
