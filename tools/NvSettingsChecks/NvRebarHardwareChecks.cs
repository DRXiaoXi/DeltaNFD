using System.Buffers.Binary;
using System.Xml.Linq;
using static DeltaNFD.Inspection.NvRebarInspection;

internal static class NvRebarHardwareChecks
{
    private const ulong MiB = 1UL << 20;
    private const ulong Small = 256 * MiB, Large = 8192 * MiB;
    private const uint Memory = 1, LargeMemory = 7, Bar = 0x80, Prefetch = 0x4, Bridge = 0x40;
    private const string Id = @"PCI\VEN_10DE&DEV_1ABC&SUBSYS_23AB10DE&REV_01\4&12345678&0&0000";

    private static MemoryBar Window(ulong start, ulong size, bool prefetch = true) => new(start, start + size - 1, prefetch);
    private static MemoryRange Pinned(MemoryBar bar) => new(bar.Size, bar.Start, bar.End, ulong.MaxValue);
    private static MemoryRange Anywhere(ulong size) => new(size, 0, ulong.MaxValue, ~(size - 1));
    private static BarRequirements Options(MemoryBar current, params MemoryRange[] other) => new([Pinned(current), .. other], current.Prefetchable);

    public static void Run(string root, Action<bool, string> check)
    {
        var control = Window(0xfb000000, 16 * MiB, false);
        var small = Window(0xc0000000, Small);
        var large = Window(0xfa00000000, Large);
        var another = Window(0xfc00000000, 32 * MiB);
        var evidence = new GpuEvidence(Id, "fixture", true, Large, 8188 * MiB, [control, large, another], null);
        var result = Evaluate(evidence);
        check(result.HardwareConfirmed && result.LargeBarActive == true, "matching large BAR1 and Windows PCI allocation confirm hardware conditions");
        check(result.ApertureText.Contains("8192 MB") && result.CoverageText.Contains("全部显存"), "BAR1 and reported VRAM capacity are presented separately");
        result = Evaluate(evidence with { VideoMemoryBytes = Large * 2 });
        check(result.HardwareConfirmed && result.CoverageText.Contains("未覆盖"), "a large window does not have to cover all VRAM");
        result = Evaluate(evidence with { VideoMemoryBytes = null });
        check(result.HardwareConfirmed && result.CoverageText.Length == 0, "unavailable VRAM size is not a hardware gate");
        check(Evaluate(evidence with { Requirements = [] }).HardwareConfirmed, "no requirements query needed if a large BAR is already allocated");

        var atLimit = evidence with { Bar1Bytes = Small, AllocatedBars = [another, control, small] };
        result = Evaluate(atLimit);
        check(!result.HardwareConfirmed && result.LargeBarActive == false, "exactly 256 MiB is a small current allocation, not an unsupported GPU verdict");
        check(result.HardwareStatus.Contains("未确认") && result.CurrentBarStatus.Contains("不代表"), "small BAR is explained without red or a false No");
        var resized = atLimit with { Requirements = [Options(control), Options(small, Anywhere(Large)), Options(another)] };
        result = Evaluate(resized);
        check(result.HardwareConfirmed && result.LargeBarActive == false && result.Evidence.Contains("8192 MB"), "same BAR1's verified large option confirms hardware even while current BAR is small");
        check(!Evaluate(atLimit with { Requirements = [Options(control), Options(small), Options(another, Anywhere(Large))] }).HardwareConfirmed,
            "a different BAR's large alternative does not count as BAR1 support");
        check(!Evaluate(atLimit with { Requirements = [Options(control), Options(another, Anywhere(Small), Anywhere(Large))] }).HardwareConfirmed,
            "incomplete mapping does not mistake one descriptor for two BARs");
        check(!Evaluate(resized with { Requirements = [Options(control), Options(small, Anywhere(Large)), Options(another, Anywhere(Small))] }).HardwareConfirmed,
            "ambiguous resource requirements do not confirm support");
        check(!Evaluate(atLimit with { Requirements = [Options(control), Options(small, new MemoryRange(Large, 0x800000000, 0x800000001, ulong.MaxValue)), Options(another)] }).HardwareConfirmed,
            "an impossible large address range does not count");
        check(!Evaluate(atLimit with { Requirements = [Options(control), new([Pinned(Window(0xd0000000, Small)), Anywhere(Large)], true), Options(another)] }).HardwareConfirmed,
            "matching sizes without a matching address range does not establish that the alternative is BAR1");
        check(!Evaluate(atLimit with { Requirements = [Options(control), new([Pinned(small), Anywhere(Large)], false), Options(another)] }).HardwareConfirmed,
            "prefetchable BAR1 cannot be associated with a non-prefetchable descriptor");
        check(!Evaluate(atLimit with { Requirements = [Options(control), Options(small, Anywhere(128 * MiB)), Options(another)] }).HardwareConfirmed,
            "alternatives no larger than 256 MiB are not hardware evidence for a large BAR");

        foreach (var (invalid, why) in new (GpuEvidence, string)[]
        {
            (evidence with { Started = false }, "non-started device"),
            (evidence with { Started = null }, "unreadable device status"),
            (evidence with { AllocatedBars = null }, "unreadable configuration manager resources"),
            (evidence with { Bar1Bytes = null }, "missing driver BAR1 query"),
            (evidence with { Bar1Bytes = 0 }, "zero driver BAR1 size"),
            (evidence with { Bar1Bytes = Large - 1 }, "non-power-of-two driver BAR1 size"),
            (evidence with { Bar1Bytes = Small }, "mismatched PnP and NVML current sizes"),
            (evidence with { AllocatedBars = [control, large with { Prefetchable = false }, another] }, "non-prefetchable window"),
            (evidence with { AllocatedBars = [control, large, Window(0xf800000000, Large)] }, "duplicate BAR1 size"),
            (evidence with { AllocatedBars = [control, large, Window(large.Start, 16 * MiB)] }, "overlapping windows"),
            (evidence with { AllocatedBars = [large with { Start = large.Start + 1 }] }, "malformed BAR range"),
        })
        {
            result = Evaluate(invalid);
            check(!result.HardwareConfirmed && result.LargeBarActive is null, why + " stays unknown rather than green or unsupported");
        }
        result = Evaluate(evidence with { AllocatedBars = null, UnavailableReason = "resources changed" });
        check(result.Evidence == "resources changed", "failed probes surface their retry reason");

        CheckIdentity(check);
        CheckResourceDecoders(check, small, large);
        CheckCard(root, check);
    }

    private static void CheckIdentity(Action<bool, string> check)
    {
        var first = new PciKey(1, 0, 0, 0x1abc10de, 0x23ab10de);
        var second = first with { Bus = 2, Device = 3, Function = 1 };
        var nvFirst = new NvmlReading(first, 0, Large, 8188 * MiB);
        var nvSecond = new NvmlReading(second, 0, Small, 8188 * MiB);
        check(ParsePciKey(Id.ToLowerInvariant(), 1, 0) == first, "PnP PCI identity parsing is case insensitive");
        check(ParsePciKey(Id, 2, 0x00030001) == second, "PnP slot and function fields remain distinct");
        check(ParsePciKey(Id, 1, 0x00200000) is null && ParsePciKey(Id, 1, 8) is null, "reject out-of-range device and function");
        check(ParseNvmlKey("00000000:01:00.0", 0, 1, 0, first.DeviceId, first.SubsystemId) == first, "NVML v3 PCI identity matches Windows fields");
        check(ParseNvmlKey("0000:02:03.1", 0, 2, 3, second.DeviceId, second.SubsystemId) == second, "4-digit PCI domain format is allowed");
        check(ParseNvmlKey("00000000:01:00.8", 0, 1, 0, first.DeviceId, first.SubsystemId) is null
            && ParseNvmlKey("00000000:01:00.0", 0, 2, 0, first.DeviceId, first.SubsystemId) is null, "reject inconsistent NVML address fields");
        check(MatchDriver(first, [first, second], [nvSecond, nvFirst]) == nvFirst
            && MatchDriver(second, [first, second], [nvFirst, nvSecond]) == nvSecond, "two same-model GPUs are matched independently, not by name or index");
        check(MatchDriver(first, [first], [nvFirst with { Key = first with { SubsystemId = 0 } }]) is null, "different subsystem cannot impersonate a GPU");
        check(MatchDriver(first, [first, first], [nvFirst]) is null
            && MatchDriver(first, [first], [nvFirst, nvFirst]) is null, "duplicate identities in either list fail closed");
        check(MatchDriver(first, [first, null], [nvFirst]) is null, "an incomplete device identity list cannot hide a duplicate");
        check(MatchDriver(first, [first], [nvFirst with { Domain = 1 }]) is null
            && MatchDriver(first, [first], [nvFirst, nvFirst with { Domain = 1 }]) is null, "an unverified PCI segment is not silently attributed to a domain-zero GPU");
    }

    private static void CheckResourceDecoders(Action<bool, string> check, MemoryBar small, MemoryBar large)
    {
        byte[] sample = Header(0, 40, 1); // CM allocated MEM_LARGE_DES may carry one unused trailing MEM_LARGE_RANGE.
        BinaryPrimitives.WriteUInt64LittleEndian(sample.AsSpan(8), large.Start);
        BinaryPrimitives.WriteUInt64LittleEndian(sample.AsSpan(16), large.End);
        BinaryPrimitives.WriteUInt32LittleEndian(sample.AsSpan(24), Bar | Prefetch);
        check(TryDecodeBar(LargeMemory, sample, out var assigned) && assigned == large, "allocate decoder reads the 64-bit PnP physical window without truncation");
        check(TryDecodeBar(LargeMemory, sample[..32], out assigned) && assigned == large, "header-only allocation also works");
        check(!TryDecodeBar(Memory, sample, out _) && !TryDecodeBar(LargeMemory, sample[..31], out _), "reject mismatched or truncated allocated descriptor");
        BinaryPrimitives.WriteUInt32LittleEndian(sample.AsSpan(24), Bar | Prefetch | Bridge);
        check(TryDecodeBar(LargeMemory, sample, out assigned) && assigned is null, "bridge windows are not used as GPU BARs");

        var regular = Requirements(false, [(Pinned(small), Bar | Prefetch), (Anywhere(512 * MiB), Bar | Prefetch)]);
        check(TryDecodeRequirements(Memory, regular, out var requirements) && requirements is { Prefetchable: true }
            && requirements.Ranges.Select(option => option.Size).SequenceEqual(new[] { Small, 512 * MiB }), "packed MEM_RANGE preserves its alternatives as one BAR");
        var massive = Requirements(true, [(Pinned(small), Bar | Prefetch), (Anywhere(Large), Bar | Prefetch)]);
        check(TryDecodeRequirements(LargeMemory, massive, out requirements) && requirements?.Ranges[1].Size == Large, "packed MEM_LARGE_RANGE supports alternatives above 4 GiB");
        check(!TryDecodeRequirements(LargeMemory, massive[..^1], out _) && !TryDecodeRequirements(LargeMemory, [.. massive, 0], out _),
            "resource requirements length must exactly match header count and stride");
        var noBars = Requirements(false, [(Pinned(small), Bar | Prefetch | Bridge)]);
        check(TryDecodeRequirements(Memory, noBars, out requirements) && requirements is null, "non-BAR requirements are ignored");
        var mixed = Requirements(false, [(Pinned(small), Bar | Prefetch), (Anywhere(512 * MiB), Bar)]);
        check(!TryDecodeRequirements(Memory, mixed, out _), "mixed prefetchability in one descriptor is not evidence");
        mixed = Requirements(false, [(Pinned(small), Bar | Prefetch), (Anywhere(512 * MiB), Bar | Bridge)]);
        check(!TryDecodeRequirements(Memory, mixed, out _), "mixed bridge and BAR flags cannot be collapsed into one BAR");
        BinaryPrimitives.WriteUInt32LittleEndian(regular, uint.MaxValue);
        check(!TryDecodeRequirements(Memory, regular, out _), "BAR requirements are bounded before allocation");
        check(!TryDecodeRequirements(Memory, Requirements(false, [(Anywhere(123), Bar | Prefetch)]), out _), "invalid PCI BAR sizes do not count");
    }

    private static byte[] Header(uint count, int stride, int rows)
    {
        var data = new byte[32 + stride * rows];
        BinaryPrimitives.WriteUInt32LittleEndian(data, count);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)stride);
        return data;
    }

    private static byte[] Requirements(bool large, (MemoryRange Range, uint Flags)[] rows)
    {
        int stride = large ? 40 : 36, minOffset = large ? 16 : 12;
        var data = Header((uint)rows.Length, stride, rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var (range, flags) = rows[i];
            var row = data.AsSpan(32 + i * stride, stride);
            BinaryPrimitives.WriteUInt64LittleEndian(row, range.AlignmentMask);
            if (large) BinaryPrimitives.WriteUInt64LittleEndian(row[8..], range.Size);
            else BinaryPrimitives.WriteUInt32LittleEndian(row[8..], checked((uint)range.Size));
            BinaryPrimitives.WriteUInt64LittleEndian(row[minOffset..], range.Minimum);
            BinaryPrimitives.WriteUInt64LittleEndian(row[(minOffset + 8)..], range.Maximum);
            BinaryPrimitives.WriteUInt32LittleEndian(row[(minOffset + 16)..], flags);
        }
        return data;
    }

    private static void CheckCard(string root, Action<bool, string> check)
    {
        var page = XDocument.Load(Path.Combine(root, "src/DeltaNFD/Views/NvSettingsPage.xaml"));
        XNamespace ui = "using:DeltaNFD.Controls", x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace win = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XName owner = ui + "DeskSectionPicker.Owner", index = ui + "DeskSectionPicker.Index";
        const string nvOwner = "{Binding ElementName=NvWorkspace}";
        IEnumerable<XElement> Section(XDocument doc, string i) => doc.Descendants().Where(e =>
            (string?)e.Attribute(owner) == nvOwner && (string?)e.Attribute(index) == i);
        XElement? PaneOf(XElement e) => e.Ancestors().FirstOrDefault(a => a.Attribute(owner) != null || a.Attribute(index) != null);
        IEnumerable<XElement> BoundRows(XDocument doc) => doc.Descendants()
            .Where(e => (e.Name == win + "ItemsControl" || e.Name == win + "ItemsRepeater")
                && (string?)e.Attribute("ItemsSource") == "{x:Bind ViewModel.Rows}");
        bool Live(XElement e) => !e.AncestorsAndSelf().Any(a => (string?)a.Attribute("Visibility") == "Collapsed"
            || a.Name.LocalName is "DataTemplate" or "ControlTemplate" or "ResourceDictionary"
            || a.Name.LocalName.EndsWith(".Resources", StringComparison.Ordinal));
        bool Heading(XElement pane, string text) => pane.Descendants(win + "TextBlock").Any(e => Live(e) && PaneOf(e) == pane
            && (string?)e.Attribute("Text") == text && (string?)e.Attribute("AutomationProperties.HeadingLevel") == "Level2");
        bool Layout(XDocument doc) =>
            doc.Descendants().Where(e => (string?)e.Attribute(x + "Name") == "NvWorkspace").ToArray() is [var picker]
            && Live(picker) && picker.Name == ui + "DeskSectionPicker" && ((string?)picker.Attribute("Labels"))?.Split('|') is ["游戏画面", "驱动环境", ..]
            && doc.Descendants(win + "Grid").Where(e => (string?)e.Attribute(x + "Name") == "NvEditorCanvas").ToArray() is [var canvas]
            && Section(doc, "0").ToArray() is [var game] && game.Ancestors().Contains(canvas) && PaneOf(game) == null
            && Heading(game, "游戏驱动配置") && BoundRows(doc).ToArray() is [var rows] && Live(rows) && PaneOf(rows) == game
            && Section(doc, "1").ToArray() is [var driver] && driver.Ancestors().Contains(canvas) && PaneOf(driver) == null
            && Heading(driver, "驱动环境") && doc.Descendants(ui + "NvRebarComplianceCard").ToArray() is [var card]
            && Live(card) && PaneOf(card) == driver;
        check(Layout(page), "NvWorkspace owns game profile heading and bound rows in pane 0 and the sole ReBAR card in driver pane 1");

        void RejectLayout(Action<XDocument> change, string label)
        {
            var broken = new XDocument(page);
            change(broken);
            check(!Layout(broken), label);
        }
        RejectLayout(d => { var c = d.Descendants(ui + "NvRebarComplianceCard").Single(); c.Remove(); Section(d, "0").Single().Add(c); },
            "layout check rejects a ReBAR card moved into the game editor");
        RejectLayout(d => { var c = d.Descendants(ui + "NvRebarComplianceCard").Single(); c.AddAfterSelf(new XElement(c)); },
            "layout check rejects duplicate ReBAR cards");
        RejectLayout(d => Section(d, "1").Single().SetAttributeValue(owner, "{Binding ElementName=OtherWorkspace}"),
            "layout check rejects an unrelated picker with the same driver pane index");
        RejectLayout(d => BoundRows(d).Single().Attribute("ItemsSource")!.Remove(),
            "layout check rejects an unbound game editor even when both pane headings remain");
        var cardXaml = XDocument.Load(Path.Combine(root, "src/DeltaNFD/Controls/NvRebarComplianceCard.xaml"));
        check(cardXaml.Descendants().Any(e => (string?)e.Attribute("Text") == "ReBAR 硬件条件")
            && cardXaml.Descendants().Any(e => (string?)e.Attribute("AutomationProperties.LiveSetting") == "Polite")
            && cardXaml.Descendants().Any(e => (string?)e.Attribute("Click") == "Refresh_Click")
            && !cardXaml.Descendants().Any(e => e.Name.LocalName == "ItemsControl"),
            "card exposes accessible hardware status and refresh, with no all-Yes checklist");
    }
}
