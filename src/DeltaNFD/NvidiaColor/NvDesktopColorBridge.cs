using DeltaNFD.ColorStudio;

namespace DeltaNFD.NvidiaColor;

/// <summary>On-demand normal-user driver settings. No work in the constructor; scan, read, consented write and launching the vendor panel are separate actions.</summary>
public sealed class NvDesktopColorBridge
{
    private readonly NvColorJournal _journal;
    private readonly INvOutputDriver _driver;
    private readonly TimeProvider _clock;
    private readonly string _scope = Guid.NewGuid().ToString("N");
    private static readonly NvControl[] Items = [NvControl.DigitalVibrance, NvControl.Hue];
    public NvDesktopColorBridge(string dataDirectory) : this(dataDirectory, new NvOutputDriver(), TimeProvider.System) { }
    internal NvDesktopColorBridge(string dir, INvOutputDriver driver, TimeProvider time) => (_journal, _driver, _clock) = (new(dir), driver, time);

    public NvColorScan Scan()
    {
        try { var t = _driver.Topology(); return new(t.Present, Array.AsReadOnly(t.Routes.Select(r => r.Output).ToArray()), t.Message); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(false, [], "显卡及活动输出未读全：" + e.Message); }
    }
    public NvColorInspection Inspect(string outputId)
    {
        NvColorOutput? output = null; NvSaved? saved = null;
        try
        {
            return _journal.Locked(() =>
            {
                if (!NvIdentity.ValidId(outputId)) throw new InvalidDataException("请先选择活动显示器。");
                saved = _journal.Read(outputId);
                var t = _driver.Topology(); var r = t.Routes.SingleOrDefault(r => r.Output.Id == outputId);
                if (r == null) throw new IOException("所选物理屏已不在当前活动输出中。" + t.Message);
                output = r.Output;
                if (!r.Eligible || !output.NvidiaOwned) return new NvColorInspection(true, r.Output.Reason + RecoveryHint(saved), output, saved: saved);
                var sample = _driver.Read(outputId); if (sample.Route != r || !sample.Matches(_driver.Read(outputId))) throw new IOException("连续两次读取的输出、驱动范围或当前读数不同，请重试。");
                _journal.Assert(outputId, saved);
                string msg = sample.Detail;
                if (saved?.Record.Live == true)
                {
                    var rec = saved.Record;
                    msg = $"本屏有原值备份（{Names(rec.Pending)}）。{OriginalText(rec)}。" +
                        (!rec.MatchesContext(sample) ? "请接回记录中的物理屏及原接口、恢复原来的扩展/RGB SDR 模式。若驱动值由外部更改，请在面板按上述原值恢复后再点「恢复」核对；原记录保留。" : Items.Any(i => (rec.Pending & i) != 0 && sample.Raw.Get(i) != rec.Original.Get(i) && sample.Raw.Get(i) != rec.Wanted.Get(i)) ? "检测到外部修改，恢复时会保留该项。" : "先恢复这次备份，再应用新方案。") + msg;
                }
                return new NvColorInspection(true, msg, output, sample, _scope, _clock.GetTimestamp(), saved);
            });
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(false, "显示读数未确认：" + e.Message + RecoveryHint(saved), output, saved: saved); }
    }
    private static string RecoveryHint(NvSaved? s) => s?.Record.Live == true ? " 本屏原值记录已保留。" + OriginalText(s.Record) + "。接回原屏和原接口，调回应用时的 RGB SDR 显示模式；如控制面板已手动恢复上述原值，再点「恢复」仅核对并结束记录。" : "";
    public NvColorResult OpenControlPanel() => NvVendorRuntime.OpenPanel();

    /// <summary>UI must first show the selected physical screen, original/requested supported controls, and require confirmation that forced reference override is OFF. An unchecked toggle is not inferred from a neutral reading.</summary>
    public NvColorResult Apply(NvColorInspection inspection, NvidiaColorPreset preset, CancellationToken cancellationToken = default) => Operation(() =>
    {
        ArgumentNullException.ThrowIfNull(preset); _ = preset.ToUtf8(); // Even an internally constructed record must obey the portable schema.
        var (initial, saved) = Reviewed(inspection, cancellationToken);
        if (saved?.Record.Live == true) return new(false, "此屏仍有待恢复的原值记录，请先恢复后再应用。");
        var wanted = new NvValues(initial.Raw.Vibrance.HasValue ? initial.Range!.FromPercent(preset.DigitalVibrance) : null, initial.Raw.Hue.HasValue ? preset.Hue : null);
        if (wanted.Flags == NvControl.None) return new(false, "此输出没有能独立读取并核验的驱动项目；请到 NVIDIA 控制面板按方案数值设置。");
        var changed = Items.Where(i => initial.Raw.Get(i) != wanted.Get(i)).ToArray();
        if (changed.Length == 0)
        {
            if (!initial.Matches(_driver.Read(initial.Route.Output.Id))) throw new IOException("复核期间目标读数已变。");
            return new(true, $"{Names(initial.Controls)} 的驱动读数已经与方案一致；未写入，也未取得恢复归属。RGB 三项仍需面板设置。", initial.Controls);
        }
        var rec = new NvRecord(1, 0, Guid.NewGuid().ToString("N"), initial.Route.Output.Id, initial.RestoreIdentity, initial.Route.Output.Label,
            initial.Range, initial.DefaultHue, initial.Raw, wanted, NvControl.None, "applying");
        NvSaved? live = saved; var state = initial;
        try
        {
            foreach (var i in changed)
            {
                Fresh(inspection); cancellationToken.ThrowIfCancellationRequested();
                if (!state.Matches(_driver.Read(rec.OutputId))) throw new IOException("进入下一个项目时检测到外部变更，已停止。");
                var previousMask = rec.Pending;
                rec = rec with { Pending = previousMask | i };
                // Persist exact raw original, target, display identity, driver ranges and per-field intent BEFORE crossing the native boundary.
                live = _journal.Save(live, rec); rec = live.Record;
                bool entered = false;
                try
                {
                    using var pin = _journal.Pin(live);
                    _driver.SetChecked(state, i, wanted.Get(i)!.Value, () => { Fresh(inspection); cancellationToken.ThrowIfCancellationRequested(); entered = true; });
                    if (!entered) throw new IOException("驱动未进入设置边界。");
                }
                catch
                {
                    if (!entered)
                    {
                        // The native call did not run. Never claim a concurrent outside change, even if its value happens to equal the requested value.
                        rec = rec with { Pending = previousMask, Phase = previousMask == 0 ? "closed" : "applying" };
                        live = _journal.Save(live, rec); rec = live.Record;
                    }
                    throw;
                }
                var after = _driver.Read(rec.OutputId);
                if (!(state with { Raw = state.Raw.With(i, wanted.Get(i)) }).Matches(after)) throw new IOException($"{Names(i)} 写后驱动回读或其他原值不符。");
                state = after;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!state.Matches(_driver.Read(rec.OutputId))) throw new IOException("二次复查时输出或读数已变。");
            _journal.Save(live, rec with { Phase = "active" });
            return new(true, $"{rec.Label}：{Names(initial.Controls)} 已按原生驱动数值复核（{DescribeValues(state)}）。已保存原值。本次未设置 RGB 亮度、对比度、伽马；未测量画面或更改强制参考模式。", initial.Controls);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Cancel after native entry, a thrown setter or a rejected follow-up is not a clean no-write. Roll back only provably owned values, ignoring cancellation.
            var last = _journal.Read(rec.OutputId);
            if (last is null || !last.Record.Live || last.Record.Transaction != rec.Transaction) return new(false, "应用已停止，没有待回写的本次驱动值：" + Reason(e));
            var undo = Rollback(last, initial, null, default);
            return new(false, "应用未完成：" + Reason(e) + " " + undo.Message);
        }
    });

    public NvColorResult Restore(NvColorInspection inspection, CancellationToken cancellationToken = default) => Operation(() =>
    {
        var (now, saved) = Reviewed(inspection, cancellationToken);
        if (saved is null || !saved.Record.Live) return new(false, "本屏没有待恢复的备份，未写入。");
        if (!saved.Record.MatchesContext(now)) return new(false, "原屏输出路径、驱动版本、HDR 状态或能力范围已变；不使用新环境强制恢复。" + RecoveryHint(saved));
        return Rollback(saved, now, inspection, cancellationToken);
    });
    private (NvSample, NvSaved?) Reviewed(NvColorInspection review, CancellationToken token)
    {
        Fresh(review); token.ThrowIfCancellationRequested(); var before = review.Sample!;
        var saved = _journal.Read(before.Route.Output.Id);
        if (saved?.Tag != review.JournalTag) throw new IOException("确认后恢复记录已换代，请重新读取本屏。");
        var now = _driver.Read(before.Route.Output.Id);
        if (!before.Matches(now)) throw new IOException("确认期间显示目标、原始驱动值或能力已变；请重新读取。");
        Fresh(review); token.ThrowIfCancellationRequested(); return (now, saved);
    }
    private NvColorResult Rollback(NvSaved saved, NvSample liveConsent, NvColorInspection? review, CancellationToken token)
    {
        NvControl verified = NvControl.None; var issues = new List<string>();
        var rec = saved.Record; var originalMask = rec.Pending;
        foreach (var i in Items.AsEnumerable().Reverse())
        {
            if ((rec.Pending & i) == 0) continue;
            try
            {
                if (review != null) Fresh(review); token.ThrowIfCancellationRequested();
                _journal.Assert(rec.OutputId, saved); var before = _driver.Read(rec.OutputId);
                if (!rec.MatchesContext(before) || !liveConsent.SameContext(before)) throw new IOException("物理屏、输出模式或驱动能力已变");
                int original = rec.Original.Get(i)!.Value;
                if (before.Raw.Get(i) != original)
                {
                    if (before.Raw.Get(i) != rec.Wanted.Get(i)) throw new IOException("已被外部改变，保留当前值，不强行覆盖");
                    saved = _journal.Save(saved, rec with { Phase = "restoring" }); rec = saved.Record;
                    bool entered = false;
                    using (var pin = _journal.Pin(saved)) _driver.SetChecked(before, i, original, () => { if (review != null) Fresh(review); token.ThrowIfCancellationRequested(); entered = true; });
                    if (!entered) throw new IOException("还原未进入设置边界");
                }
                var after = _driver.Read(rec.OutputId);
                if (!rec.MatchesContext(after) || !liveConsent.SameContext(after) || after.Raw.Get(i) != original || !after.Matches(_driver.Read(rec.OutputId))) throw new IOException("原始值未通过两次回读");
                if (review != null) Fresh(review);
                var left = rec.Pending & ~i;
                saved = _journal.Save(saved, rec with { Pending = left, Phase = left == 0 ? "closed" : "restoring" });
                rec = saved.Record; verified |= i;
            }
            catch (Exception e) when (e is not OutOfMemoryException) { issues.Add(Names(i) + "：" + Reason(e)); }
        }
        return !rec.Live ? new(true, $"{rec.Label}：{Names(originalMask)} 已恢复并按原始驱动数值逐项核实。", verified)
            : new(false, $"{rec.Label}：已保留未核实项目的原值与恢复责任。{string.Join("；", issues)}。{OriginalText(rec)}。接回原屏，检查是否强制了参考模式或发生外部改动后重试。", verified);
    }
    private void Fresh(NvColorInspection? r)
    {
        if (r is not { Success: true, Sample: not null } || r.Scope != _scope) throw new IOException("缺少本屏有效读数，请重新读取后确认。");
        var age = _clock.GetElapsedTime(r.Issued);
        if (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(2)) throw new IOException("本屏确认已过期，请重新读取后确认。");
    }
    private NvColorResult Operation(Func<NvColorResult> run)
    {
        try { return _journal.Locked(run); }
        catch (Exception e) when (e is not OutOfMemoryException) { return new(false, "驱动操作未确认，保留现有记录：" + Reason(e)); }
    }
    private static string Reason(Exception e) => e is OperationCanceledException ? "操作已取消。" : e.Message;
    private static string Names(NvControl items) => string.Join("、", Items.Where(i => (items & i) != 0).Select(i => i == NvControl.Hue ? "色相" : "数字鲜艳度"));
    private static string OriginalText(NvRecord r) => "原值：" + string.Join("、", Items.Where(i => (r.Pending & i) != 0).Select(i => i == NvControl.Hue ? $"色相 {r.Original.Hue}°" : $"数字鲜艳度 {r.Range!.ToPercent(r.Original.Vibrance!.Value)}%（驱动原始值 {r.Original.Vibrance}）"));
    private static string DescribeValues(NvSample s) => string.Join("、", Items.Where(i => (s.Controls & i) != 0).Select(i => i == NvControl.Hue ? $"{s.Raw.Hue}°" : $"{s.Readings.DigitalVibrance}%"));
}
