using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DeltaNFD;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;
using DeltaNFD.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

internal static class Program
{
    private const string Activate = "开启一键帧格模式？", Deactivate = "退出一键帧格模式？", Review = "帧格需要先处理旧操作";
    private static readonly List<object> Cases = [];
    private static int _checks;
    private static FrameService Frame = null!;
    private static XamlRoot Root = null!;
    private static MainWindow Window = null!;
    private static void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); ++_checks; }
    private static async Task Reject<T>(Func<Task> action, string name) where T : Exception
    {
        try { await action(); } catch (T) { Check(true, name); return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + name);
    }
    private static void Reset(bool selected = false)
    {
        Check(FrameModeFlow.BusyText.Length == 0, "previous request released its gate");
        LowFramePreference.SetEnabled(selected); Frame = new(); ServiceLocator.Frame = Frame;
        var content = new FrameworkElement(); Root = new() { Content = content }; content.XamlRoot = Root;
        Window = new() { Content = content }; App.MainWindow = Window;
        OfflineModeGuard.BlocksNormalAutomation = false; AppSettingsStore.Value = new();
        FrameBackendReadiness.Blocker = ""; BackendAttention.Items = []; BackendReviewFlow.Reviewed = null;
        FrameDisplayFollowSummary.Current = new((true, "1920", "1080"), "分辨率：1920 × 1080；桌面准星；ICC 校准曲线");
        LowFrameEngine.Stamp = "fixture-snapshot-a"; Probe.Events.Clear(); Probe.Dialogs.Clear(); Probe.Reply = Probe.Passive;
    }
    private static void Primary(Action? confirmed = null) => Probe.Reply = d =>
    {
        if (d.Title as string is Activate or Deactivate) { confirmed?.Invoke(); return Task.FromResult(ContentDialogResult.Primary); }
        return Probe.Passive(d);
    };
    private static Task Start(Func<bool>? owns = null) => FrameModeFlow.RunToggleAsync(Root, Frame, true, owns);
    private static void NoStart(string reason) => Check(Window.Handoffs == 0 && Frame.Normal == 0, reason);
    private static int Count(string name) => Probe.Events.Count(e => e == name);
    private static async Task Case(string name, Func<Task> action)
    {
        int start = _checks; await action(); Cases.Add(new { name, checks = _checks - start }); Console.WriteLine("PASS " + name);
    }
    private static Task Case(string name, Action action) => Case(name, () => { action(); return Task.CompletedTask; });

    private static async Task Main(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Usage: LowFrameUiChecks SOURCE_ROOT NEW_OR_EXISTING_EVIDENCE_DIRECTORY");
        var sources = Path.GetFullPath(args[0]); var output = Path.GetFullPath(args[1]);
        if (!File.Exists(Path.Combine(sources, "src", "DeltaNFD", "Views", "FrameModeFlow.cs"))) throw new ArgumentException("Source root is missing");
        Directory.CreateDirectory(output); var id = Guid.NewGuid();
        var data = Path.Combine(output, "fixture-" + id.ToString("N")); Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "isolated-test.marker"), id.ToString("D"));
        AppDataPaths.ConfigureIsolatedDataRoot(data, id);
        if (!string.Equals(data, AppDataPaths.Root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Wrong isolated root");
        // Deliberately non-JSON. Any accidental write to the normal settings would destroy this canary.
        var settings = Path.Combine(data, "settings.json"); var original = Encoding.UTF8.GetBytes("unchanged-fixture-settings-" + id);
        File.WriteAllBytes(settings, original); string file = Path.Combine(data, LowFramePreference.FileName);
        await Case("absence is off and read-only", () =>
        {
            Check(!File.Exists(file) && !LowFramePreference.Enabled && LowFramePreference.Read() == default, "only missing is the default");
            Check(!File.Exists(file) && LowFramePreference.SetEnabled(false) == default && !File.Exists(file), "reading or opting out when already absent creates no file");
        });
        await Case("ordinary confirmation on a fresh install", async () =>
        {
            Reset(); Primary(); await Start();
            var d = Probe.Dialogs.Single(x => x.Title as string == Activate);
            Check(!((string)d.Content!).Contains("低占用") && d.DefaultButton == ContentDialogButton.Primary && d.PrimaryButtonText == "确认", "ordinary text/default preserved");
            Check(Frame.Normal == 1 && Window.Handoffs == 0 && Frame.HasResolutionCallback && Frame.SubmittedSummary == FrameDisplayFollowSummary.Current, "normal service receives exact display consent and resolution callback");
            Check(!Probe.Events.Any(x => x.StartsWith("stamp:")) && Count("display:read") == 2 && Count("review:check") == 1 && !File.Exists(file), "ordinary startup never samples a lightweight digest or writes its preference");
        });
        await Case("explicit preference only; serialized, verified, idempotent", async () =>
        {
            Reset(); var before = LowFramePreference.Read(); Task? simultaneousStart = null;
            void Reenter() { if (FrameModeFlow.BusyText.Contains("保存")) simultaneousStart = FrameModeFlow.RunActivateAsync(Root, Frame); }
            FrameModeFlow.SwitchChanged += Reenter;
            LowFramePreference.Snapshot saved;
            try { saved = await FrameModeFlow.SaveLowFramePreferenceAsync(Frame, true, before, default); }
            finally { FrameModeFlow.SwitchChanged -= Reenter; }
            await simultaneousStart!; NoStart("selecting the preference or clicking master while saving starts nothing");
            Check(Probe.Dialogs.IsEmpty && !Frame.FrameModeEnabled && Frame.Stops == 0 && !Probe.Events.Any(x => x.StartsWith("stamp:")), "preference change has no dialog, stamp, activation or deactivation");
            var bytes = File.ReadAllBytes(file); Check(saved.Enabled && saved.Revision != Guid.Empty && LowFramePreference.Read() == saved, "readback true with generation");
            Check(LowFramePreference.SetEnabled(true, saved) == saved && File.ReadAllBytes(file).SequenceEqual(bytes), "idempotent store without revision churn");
            await Reject<IOException>(() => Task.Run(() => LowFramePreference.SetEnabled(false, before)), "stale writer");
            Frame.SetActive(true); await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, saved, default), "active frame locks preference"); Frame.SetActive(false);
            Frame.TransitionForFixture.Wait(); try { await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, saved, default), "ordinary automatic transition locks preference"); } finally { Frame.TransitionForFixture.Release(); }
            OfflineModeGuard.BlocksNormalAutomation = true; await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, saved, default), "offline save denied"); OfflineModeGuard.BlocksNormalAutomation = false;
            using (BackendOperationGate.BlockNewOperations()) await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, saved, default), "handover locks preference");
            await Reject<OperationCanceledException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, saved, new(true)), "departed visit cannot write");
            Check(LowFramePreference.Read() == saved && FrameModeFlow.BusyText.Length == 0 && !BackendOperationGate.HasStartingBackends, "denials retained prior record and released locks");
        });
        await Case("unsupported platform still permits disabling a carried preference", async () =>
        {
            Reset(true); DeltaNFD.Native.FrameMiniWindow.IsSupported = false;
            try
            {
                var off = await FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, LowFramePreference.Read(), default);
                Check(!off.Enabled && !LowFramePreference.Enabled, "explicit opt-out remains possible even on unsupported systems");
                await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, true, off, default), "new opt-ins denied on unsupported systems");
                NoStart("unsupported platform preference never starts a session");
            }
            finally { DeltaNFD.Native.FrameMiniWindow.IsSupported = true; }
        });
        await Case("durable store publishes whole versions to independent readers", async () =>
        {
            LowFramePreference.SetEnabled(true);
            var tasks = Enumerable.Range(0, 3).Select(_ => Task.Run(() => { for (int i = 0; i < 400; i++) if (LowFramePreference.Read().Revision == Guid.Empty) throw new Exception("transient default"); })).ToArray();
            var revisions = new HashSet<Guid>(); for (int i = 0; i < 32; i++) revisions.Add(LowFramePreference.SetEnabled((i % 2) != 0).Revision);
            await Task.WhenAll(tasks); Check(revisions.Count == 32 && LowFramePreference.Enabled, "every real change has a unique, complete revision");
            Check(!Directory.EnumerateFiles(data, "*.tmp").Any() && File.ReadAllBytes(settings).SequenceEqual(original), "no temp leftovers or changes to other files");
        });
        await Case("bad, future, truncated and locked records cannot downgrade or overwrite", async () =>
        {
            Reset(true); var valid = File.ReadAllBytes(file);
            foreach (var invalid in new[] { "", "v2:1:" + Guid.NewGuid().ToString("N") + "\n", "v1:0:" + Guid.Empty.ToString("N") + "\n", new string('x', 1500) })
            {
                var bytes = Encoding.ASCII.GetBytes(invalid); File.WriteAllBytes(file, bytes);
                await Reject<InvalidDataException>(() => Task.Run(() => _ = LowFramePreference.Enabled), "invalid records are not off");
                await Reject<InvalidDataException>(() => Task.Run(() => LowFramePreference.SetEnabled(false)), "invalid records are not overwritten");
                Primary(); await Start(); NoStart("invalid store does not choose ordinary mode");
                Check(!Probe.Dialogs.Any(d => d.Title as string == Activate) && FrameModeFlow.LastIssue.Contains("偏好"), "invalid store feedback before startup confirmation");
                Check(File.ReadAllBytes(file).SequenceEqual(bytes), "original unknown bytes preserved");
            }
            File.WriteAllBytes(file, valid);
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Reject<IOException>(() => Task.Run(() => LowFramePreference.SetEnabled(false)), "access failure is not genuine absence");
            Check(File.ReadAllBytes(file).SequenceEqual(valid), "locked known record preserved");
        });
        await Case("adapter cannot consult or enter the live product", async () =>
        {
            Reset(true); var good = File.ReadAllBytes(file); File.WriteAllText(file, "damaged private fixture record");
            try
            {
                var adapter = new RecordingFrame(); Primary(); await FrameModeFlow.RunToggleAsync(Root, adapter, true);
                Check(adapter.Normal == 1 && !Probe.Events.Any(e => e.StartsWith("stamp:") || e == "display:read") && Window.Handoffs == 0, "pure adapter can only receive its own confirmed action");
                var other = new FrameService(); await FrameModeFlow.RunToggleAsync(Root, other, true); Check(other.Normal == 0 && Window.Handoffs == 0, "wrong concrete instance is not a live service");
            }
            finally { File.WriteAllBytes(file, good); }
        });
        await Case("explicit off is ordinary; stop remains independent of any preference", async () =>
        {
            Reset(false); Check(File.Exists(file) && !LowFramePreference.Enabled, "persisted false"); Primary(); await Start();
            Check(Frame.Normal == 1 && Window.Handoffs == 0 && !Probe.Events.Any(x => x.StartsWith("stamp:")), "explicit off never enters low mode");
            var good = File.ReadAllBytes(file); File.WriteAllText(file, "bad"); try { await FrameModeFlow.RunDeactivateAsync(Root, Frame); } finally { File.WriteAllBytes(file, good); }
            Check(Frame.Stops == 1 && !Frame.FrameModeEnabled && Probe.Dialogs.Any(d => d.Title as string == Deactivate), "stop does not depend on a readable next-start choice");
        });
        await Case("cancel from page and MCP shared flow", async () =>
        {
            foreach (bool mcp in new[] { false, true })
            {
                Reset(true); if (mcp) await FrameModeFlow.RunActivateAsync(Root, Frame); else await Start(() => true);
                var d = Probe.Dialogs.Single(); var text = (string)d.Content!;
                Check(d.Title as string == Activate && d.PrimaryButtonText == "开启并切换到小窗" && d.DefaultButton == ContentDialogButton.Close && d.CloseButtonText == "取消", "explicit affirmative, cancellation default");
                Check(text.Contains("低占用模式") && text.Contains("关闭帧格后会回到「帧格」页") && text.Contains("ICC 校准曲线") && text.Contains("超时未确认"), "handoff and saved display choices in one original confirmation");
                Check(Count("review:check") == 0 && Count("display:read") == 1 && Count("stamp:fixture-snapshot-a") == 1 && LowFramePreference.Enabled, "cancellation stops before readiness and execution; selection retained"); NoStart("no confirmation means no start");
            }
        });
        await Case("original preflight and recovery gates", async () =>
        {
            Reset(true); OfflineModeGuard.BlocksNormalAutomation = true; await Start(); NoStart("offline"); Check(Probe.Dialogs.IsEmpty && FrameModeFlow.LastIssue == FrameModeFlow.OfflineMessage, "offline notice");
            Reset(true); AppSettingsStore.Value.FrameStartupRecoveryPending = true; await Start(); NoStart("recovery pending"); Check(Probe.Dialogs.IsEmpty && Count("recovery:notice") == 1, "recovery remains prior to confirmation");
            foreach (bool? risk in new bool?[] { true, null })
            {
                Reset(true); Frame.GpuSpoofEnabled = Frame.IsGpuSpoofInFrame = true; Frame.GpuSpoofApplyMode = GpuSpoofApplyMode.DeviceRestart; Frame.Driving = risk;
                Primary(); await Start(); NoStart("risky GPU is not handed off"); Check(Count("risk:display") == 1 && !Probe.Dialogs.Any(d => d.Title as string == Activate), "original GPU display hard stop");
            }
            Reset(true); Primary(); FrameBackendReadiness.Blocker = "fixture recovery"; BackendAttention.Items = [new("cpu-frame")]; await Start(); NoStart("backend attention"); Check(Count("recovery:notice") == 1, "retained CPU recovery gate");
            Reset(true); Primary(); FrameBackendReadiness.Blocker = "fixture recovery"; await Start(); NoStart("review declined"); Check(Probe.Dialogs.Any(d => d.Title as string == Review) && Count("review:act") == 0, "review not bypassed");
        });
        await Case("revalidate preferences, display items, config digest and visit ownership", async () =>
        {
            foreach (bool low in new[] { true, false })
            {
                Reset(low); Primary(() => LowFramePreference.SetEnabled(!low)); await Start(); NoStart("changed mode never downgrades or upgrades implicitly"); Check(FrameModeFlow.LastIssue.Contains("选项已变化"), "preference changed notice");
                Reset(low); Primary(() => { LowFramePreference.SetEnabled(!low); LowFramePreference.SetEnabled(low); }); await Start(); NoStart("off/on ABA invalidates old consent"); Check(FrameModeFlow.LastIssue.Contains("选项已变化"), "ABA notice");
            }
            Reset(true); Primary(() => FrameDisplayFollowSummary.Current = FrameDisplayFollowSummary.Current with { ResolutionOptions = (true, "1280", "720") }); await Start(); NoStart("resolution changed"); Check(FrameModeFlow.LastIssue.Contains("分辨率"), "resolution feedback");
            Reset(true); Primary(() => FrameDisplayFollowSummary.Current = FrameDisplayFollowSummary.Current with { SelectionText = "NEW-ICC" }); await Start(); NoStart("display participation changed"); Check(FrameModeFlow.LastIssue.Contains("显示联动"), "participation feedback");
            Reset(true); Primary(() => LowFrameEngine.Stamp = "new-digest"); await Start(); NoStart("frame conditions changed"); Check(FrameModeFlow.LastIssue.Contains("配置已变化"), "digest feedback");
            Reset(true); var owns = true; Primary(() => owns = false); await Start(() => owns); NoStart("departed route");
            Reset(true); Primary(() => { Frame.SetActive(true); Frame.SetActive(false); }); await Start(); NoStart("frame state ABA revokes consent");
            Reset(true); ((FrameworkElement)Root.Content!).IsLoaded = false; Primary(); await Start(); NoStart("unloaded root"); Check(Probe.Dialogs.IsEmpty, "no prompt on unloaded root");
            Reset(true); Primary(() => OfflineModeGuard.BlocksNormalAutomation = true); await Start(); NoStart("offline after confirmation");
        });
        await Case("only current full window may receive a confirmed handoff", async () =>
        {
            foreach (int failure in new[] { 0, 1, 2 })
            {
                Reset(true); Primary(() => { if (failure == 0) App.MainWindow = null; if (failure == 1) Window.Content = new FrameworkElement(); if (failure == 2) Window.Available = false; });
                await Start(); NoStart("missing, stale or busy window"); Check(FrameModeFlow.LastIssue.Contains("窗口"), "window denial visible");
            }
        });
        await Case("denied/throwing handoff stays in normal UI without activation or fallback", async () =>
        {
            Reset(true); Primary(); Window.Enter = () => Task.FromResult("运行库守护仍在运行，请先处理。"); await Start();
            Check(Window.Handoffs == 1 && Frame.Normal == 0 && !Frame.FrameModeEnabled && LowFramePreference.Enabled, "refusal not counted as frame activity");
            Check(FrameModeFlow.LastIssue == "运行库守护仍在运行，请先处理。" && Probe.Dialogs.Any(d => d.Content as string == FrameModeFlow.LastIssue), "inline and dialog surface exact reason");
            Probe.Reply = Probe.Passive; await Start(); Check(Window.Handoffs == 1 && Probe.Dialogs.Count(d => d.Title as string == Activate) == 2, "retry requires fresh confirmation");
            Reset(true); Primary(); Window.Enter = () => Task.FromException<string>(new IOException("模拟交接异常")); await Start(); Check(Window.Handoffs == 1 && Frame.Normal == 0 && FrameModeFlow.LastIssue.Contains("模拟交接异常"), "throw is not normal fallback");
        });
        await Case("simultaneous page, agent, save while confirmation pending", async () =>
        {
            Reset(true); var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<ContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Probe.Reply = d => { opened.TrySetResult(); return answer.Task; };
            var first = Start(); await opened.Task.WaitAsync(TimeSpan.FromSeconds(6));
            try
            {
                await FrameModeFlow.RunActivateAsync(Root, Frame); await Start();
                await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, LowFramePreference.Read(), default), "confirmation in flight locks the preference");
                Check(Probe.Dialogs.Count == 1 && LowFramePreference.Enabled, "one prompt, no queued requests");
            }
            finally { answer.SetResult(ContentDialogResult.None); await first; }
            NoStart("duplicate requests do not revive canceled confirmation");
        });
        await Case("page wiring/accessibility and isolated source UI regression", () =>
        {
            var page = XDocument.Load(Path.Combine(sources, "src/DeltaNFD/Views/FramePage.xaml")); XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var console = page.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "FrameSessionConsole");
            var master = console.Descendants().Single(e => e.Name.LocalName == "HomeFrameSwitch"); var option = console.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "LowFrameToggle");
            var links = console.Descendants().Single(e => e.Name.LocalName == "FrameDisplayLinksPanel");
            Check(master.IsBefore(option) && option.IsBefore(links) && option.Name.LocalName == "ToggleSwitch", "preference next to but separate from the shared frame switch");
            Check((string?)option.Attribute("IsEnabled") == "False" && option.Attribute("IsOn") is null && (string?)option.Attribute("Toggled") == "LowFrame_Toggled" && (string?)option.Attribute("AutomationProperties.Name") == "低占用模式", "initial paint never writes, accessible native toggle");
            Check(console.Descendants().Any(e => (string?)e.Attribute(x + "Name") == "LowFrameStatus" && (string?)e.Attribute("AutomationProperties.LiveSetting") == "Polite" && (string?)e.Attribute("TextWrapping") == "Wrap"), "wrapping live status");
            var mcp = File.ReadAllText(Path.Combine(sources, "src/DeltaNFD/MainWindow.Mcp.cs")); Check(mcp.Contains("await FrameModeFlow.RunActivateAsync(Content.XamlRoot, ServiceLocator.Frame)") && !mcp.Contains("TryEnterLowFrameAsync"), "agent entry routes through the same original confirmation, never direct to lightweight process");
            Environment.SetEnvironmentVariable("DELTANFD_UI_SOURCE_ROOT", sources); UiDensityChecks.Run();
        });
        await Case("success after full review sends consent once; process stays latched on commit", async () =>
        {
            Reset(true); var saved = FrameDisplayFollowSummary.Current; FrameBackendReadiness.Blocker = "fixture recovery";
            Probe.Reply = d => Task.FromResult(d.Title as string is Activate or Review ? ContentDialogResult.Primary : ContentDialogResult.None);
            BackendReviewFlow.Reviewed = () => FrameBackendReadiness.Blocker = ""; Window.Enter = () => Task.FromResult("");
            await Start();
            Check(Window.Handoffs == 1 && Window.Received == saved && Window.Stamp == "fixture-snapshot-a" && Frame.Normal == 0 && !Frame.FrameModeEnabled, "exact frozen arguments, no optimistic frame state");
            var events = Probe.Events.ToArray(); int Pos(string s) => Array.IndexOf(events, s);
            Check(Pos("stamp:fixture-snapshot-a") < Pos("dialog:" + Activate) && Pos("display:read") < Pos("dialog:" + Activate) && Pos("dialog:" + Activate) < Pos("review:act") && Pos("review:act") < Array.LastIndexOf(events, "display:read") && Array.LastIndexOf(events, "stamp:fixture-snapshot-a") < Pos("handoff"), "capture, confirm, review, re-read, handoff order");
            Check(Count("review:check") == 2 && Count("display:read") == 2 && Count("stamp:fixture-snapshot-a") == 2 && FrameModeFlow.LowFrameSubmitted, "review rechecked, one handoff committed");
            await Start(); await FrameModeFlow.RunActivateAsync(Root, Frame); await Reject<InvalidOperationException>(() => FrameModeFlow.SaveLowFramePreferenceAsync(Frame, false, LowFramePreference.Read(), default), "commit not a new edit opportunity");
            Check(Window.Handoffs == 1 && Frame.Normal == 0 && Probe.Dialogs.Count(d => d.Title as string == Activate) == 1 && FrameModeFlow.BusyText.Contains("交接"), "stale clicks while the old UI exits are inert");
        });
        Check(File.ReadAllBytes(settings).SequenceEqual(original), "other settings bitwise unchanged across all cases");
        var result = new { success = true, assertions = _checks, cases = Cases, fixture = data, settingsSha256 = Convert.ToHexString(SHA256.HashData(original)),
            linked = new[] { "FrameModeFlow", "LowFramePreference", "FrameService.SetLowFramePreference", "BackendOperationGate", "BackendEvidenceFiles", "AppDataPaths" }, simulated = new[] { "UI dialogs", "frame service receipts", "display summary", "readiness", "settings digest", "window handoff" },
            boundaries = "No WinUI window, product, maintenance backend, reboot, device, game or live profile was started/accessed." };
        File.WriteAllText(Path.Combine(output, "ui-result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {Cases.Count} groups; {_checks} assertions; original settings unchanged.");
    }
}
