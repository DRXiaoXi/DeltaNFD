using System.Security.Cryptography;
using System.Text;

namespace DeltaNFD.NvidiaColor;

[Flags]
public enum NvControl { None = 0, Brightness = 1, Contrast = 2, Gamma = 4, DigitalVibrance = 8, Hue = 16 }
public sealed record NvChannelReadings(int? Brightness, int? Contrast, decimal? Gamma);
public sealed record NvColorReadings(NvChannelReadings Red, NvChannelReadings Green, NvChannelReadings Blue, int? DigitalVibrance, int? Hue)
{
    internal static NvColorReadings Unknown { get; } = new(new(null, null, null), new(null, null, null), new(null, null, null), null, null);
}
public sealed record NvColorOutput(string Id, string Label, string Reason, bool NvidiaOwned);
public sealed record NvColorScan(bool HasNvidiaGpu, IReadOnlyList<NvColorOutput> Outputs, string Message);
public sealed record NvColorResult(bool Success, string Message, NvControl Verified = NvControl.None);

/// <summary>An immutable, short-lived reading. No public constructor; an id or imported preset is never a write authorization.</summary>
public sealed class NvColorInspection
{
    internal NvColorInspection(bool success, string message, NvColorOutput? output, NvSample? sample = null, string scope = "", long issued = 0, NvSaved? saved = null)
    {
        Success = success; Message = message; Output = output; Sample = sample; Scope = scope; Issued = issued;
        JournalTag = saved?.Tag; HasBackup = saved?.Record.Live == true;
    }
    public bool Success { get; }
    public string Message { get; }
    public NvColorOutput? Output { get; }
    public NvControl Writable => Sample?.Controls ?? NvControl.None;
    public NvColorReadings Current => Sample?.Readings ?? NvColorReadings.Unknown;
    public bool HasBackup { get; }
    internal NvSample? Sample { get; }
    internal string Scope { get; }
    internal long Issued { get; }
    internal string? JournalTag { get; }
}

internal sealed record NvRoute(NvColorOutput Output, string Gdi, string Guard, bool Eligible, string RestoreContext = "");
internal sealed record NvTopology(bool Present, NvRoute[] Routes, string Message);
internal sealed record DvcRange(int Min, int Neutral, int Max)
{
    // Keep original raw integer values, not normalized UI approximations, for every comparison and restore.
    internal bool Supports(int value) => Min >= -1_000_000 && Max <= 1_000_000 && Min < Neutral && Neutral < Max && value >= Min && value <= Max;
    internal int ToPercent(int raw) => checked((int)decimal.Round(50m + (raw - Neutral) * 50m / (raw >= Neutral ? Max - Neutral : Neutral - Min), 0, MidpointRounding.AwayFromZero));
    internal int FromPercent(int percent)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        var raw = checked((int)decimal.Round(Neutral + (percent - 50) * (percent >= 50 ? Max - Neutral : Neutral - Min) / 50m, 0, MidpointRounding.AwayFromZero));
        if (ToPercent(raw) != percent) throw new InvalidOperationException($"驱动的鲜艳度步长不支持 {percent}%（最接近 {ToPercent(raw)}%），请调整方案后再试。");
        return raw;
    }
}
internal sealed record NvValues(int? Vibrance, int? Hue)
{
    internal NvControl Flags => (Vibrance.HasValue ? NvControl.DigitalVibrance : 0) | (Hue.HasValue ? NvControl.Hue : 0);
    internal int? Get(NvControl item) => item == NvControl.DigitalVibrance ? Vibrance : item == NvControl.Hue ? Hue : throw new ArgumentException("未知驱动项目。");
    internal NvValues With(NvControl item, int? value) => item == NvControl.DigitalVibrance ? this with { Vibrance = value } : item == NvControl.Hue ? this with { Hue = value } : throw new ArgumentException("未知驱动项目。");
}
internal sealed record NvSample(NvRoute Route, string DriverGuard, DvcRange? Range, int? DefaultHue, NvValues Raw, string Detail, string RestoreDriver = "")
{
    internal string RestoreIdentity => string.IsNullOrEmpty(Route.RestoreContext) || string.IsNullOrEmpty(RestoreDriver) ? Stamp : NvIdentity.Hash(Route.RestoreContext, RestoreDriver);
    internal NvControl Controls => Raw.Flags;
    internal NvColorReadings Readings => NvColorReadings.Unknown with { DigitalVibrance = Raw.Vibrance is int v ? Range!.ToPercent(v) : null, Hue = Raw.Hue };
    internal string Stamp => NvIdentity.Hash(Route.Guard, DriverGuard);
    internal bool SameContext(NvSample other) => Route.Output.Id == other.Route.Output.Id && Route.Eligible && other.Route.Eligible &&
        Stamp == other.Stamp && RestoreIdentity == other.RestoreIdentity && Range == other.Range && DefaultHue == other.DefaultHue && Controls == other.Controls;
    internal bool Matches(NvSample other) => SameContext(other) && Raw == other.Raw;
}
internal static class NvIdentity
{
    internal static string Hash(params string[] input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', input))));
    internal static bool ValidId(string? id) => id is { Length: 64 } && id.All(c => char.IsAsciiDigit(c) || c is >= 'A' and <= 'F');
}
internal interface INvOutputDriver
{
    NvTopology Topology();                        // OS-only; no implicit vendor writes or launches
    NvSample Read(string outputId);                // reacquire both the CCD route and the vendor display binding
    // Call enter() only AFTER rechecking on the actual bound handle, IMMEDIATELY before the native setter.
    void SetChecked(NvSample expected, NvControl item, int value, Action enter);
}
