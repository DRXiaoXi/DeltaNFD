using System.Security.Cryptography;

namespace DeltaNFD.Native;

// No persisted raw path/mode buffers or arbitrary native parameters are replayed. Recovery builds from a
// fresh active topology, permits only the fields touched by FindStretch, then checks the whole original stamp.
internal sealed record DisplayOrigin(FrameDisplayTarget Target, int X, int Y);
internal sealed record DisplayStamp(FrameDisplayTarget Target, uint Width, uint Height, uint Scaling,
    DisplayOrigin[] Positions, string Digest)
{
    internal bool Valid => Width is > 0 and <= 65535 && Height is > 0 and <= 65535 && Scaling is >= 1 and <= 128
        && Positions is {Length:>0 and <=64} && Positions.All(p => p is not null && !string.IsNullOrWhiteSpace(p.Target.MonitorPath)
            && p.Target.MonitorPath.Length <= 256) && Positions.Select(p=>p.Target).Distinct().Count() == Positions.Length
        && Positions.Count(p => p.Target == Target) == 1 && Digest is {Length:64} && Digest.All(Uri.IsHexDigit);
}
internal interface IDisplayRecoveryCodec
{
    DisplayStamp Stamp(IFrameDisplayMode mode);
    IFrameDisplayMode? RebuildOriginal(IFrameDisplayMode current, DisplayStamp original);
}
internal interface IDisplayEvidence
{
    void Plan(IFrameDisplayMode original, IFrameDisplayMode intended);
    void Observed(IFrameDisplayMode owned);
    void VerifiedOriginal(IFrameDisplayMode original);
    void KeepExternal(IFrameDisplayMode external);
}
internal sealed partial class FrameDisplayMode : IDisplayRecoveryCodec
{
    public DisplayStamp Stamp(IFrameDisplayMode mode)
    {
        var s=(Snapshot)mode;
        var ordered = Enumerable.Range(0,s.Paths.Length).OrderBy(i => s.Targets[i].MonitorPath, StringComparer.Ordinal)
            .ThenBy(i=>s.Targets[i].AdapterHigh).ThenBy(i=>s.Targets[i].AdapterLow).ThenBy(i=>s.Targets[i].Id).ToArray();
        var positions = new List<DisplayOrigin>();
        using var buffer=new MemoryStream(); using var w=new BinaryWriter(buffer);
        foreach (var i in ordered)
        {
            var t=s.Targets[i]; var p=s.Paths[i]; var source=s.Modes[p.SourceIndex].Source; var signal=s.Modes[p.TargetIndex].Signal;
            w.Write(t.MonitorPath); w.Write(t.AdapterLow); w.Write(t.AdapterHigh); w.Write(t.Id); w.Write(p.Source.Adapter.Low); w.Write(p.Source.Adapter.High); w.Write(p.Source.Id);
            w.Write(source.Width); w.Write(source.Height); w.Write(source.PixelFormat); w.Write(source.Position.X); w.Write(source.Position.Y);
            w.Write(p.Target.OutputTechnology); w.Write(p.Target.Rotation); w.Write(p.Target.Scaling); w.Write(p.Target.RefreshRate.Numerator); w.Write(p.Target.RefreshRate.Denominator);
            w.Write(p.Target.ScanLineOrdering); w.Write(p.Flags & BoostRefreshRate);
            w.Write(signal.PixelRate); w.Write(signal.HSync.Numerator); w.Write(signal.HSync.Denominator); w.Write(signal.VSync.Numerator); w.Write(signal.VSync.Denominator);
            w.Write(signal.ActiveSize.Width); w.Write(signal.ActiveSize.Height); w.Write(signal.TotalSize.Width); w.Write(signal.TotalSize.Height); w.Write(signal.Standard); w.Write(signal.ScanLineOrdering);
            w.Write(p.DesktopIndex>=0);
            if (p.DesktopIndex>=0)
            {
                var d=s.Modes[p.DesktopIndex].Desktop;
                w.Write(d.SourceSize.X); w.Write(d.SourceSize.Y);
                foreach (var r in new[]{d.Region,d.Clip}) { w.Write(r.Left); w.Write(r.Top); w.Write(r.Right); w.Write(r.Bottom); }
            }
            positions.Add(new(t,source.Position.X,source.Position.Y));
        }
        w.Flush();
        return new(s.Target,s.Width,s.Height,s.Paths[s.Selected].Target.Scaling,positions.ToArray(),Convert.ToHexString(SHA256.HashData(buffer.ToArray())));
    }
    public IFrameDisplayMode? RebuildOriginal(IFrameDisplayMode current, DisplayStamp original) =>
        PrepareOriginal(current,original) is Snapshot candidate && Set(candidate,Validate)==0 ? candidate : null;

    // Pure reconstruction; SDC_VALIDATE above remains mandatory before native Apply.
    internal IFrameDisplayMode? PrepareOriginal(IFrameDisplayMode current, DisplayStamp original)
    {
        if (current is not Snapshot s || !original.Valid || original.Target!=s.Target || original.Positions.Length!=s.Targets.Length) return null;
        var paths=(PathInfo[])s.Paths.Clone(); var modes=(ModeInfo[])s.Modes.Clone(); var chosen=paths[s.Selected];
        foreach (var prior in original.Positions)
        {
            var i=Array.IndexOf(s.Targets,prior.Target); if (i<0) return null;
            modes[paths[i].SourceIndex].Source.Position=new(prior.X,prior.Y);
        }
        modes[chosen.SourceIndex].Source.Width=original.Width; modes[chosen.SourceIndex].Source.Height=original.Height;
        if (chosen.DesktopIndex>=0) modes[chosen.DesktopIndex].Desktop=DesktopImage.Full(original.Width,original.Height);
        paths[s.Selected].Target.Scaling=original.Scaling;
        var candidate=new Snapshot(paths,modes,s.Targets,s.Selected);
        return Stamp(candidate).Digest==original.Digest ? candidate : null;
    }
}
