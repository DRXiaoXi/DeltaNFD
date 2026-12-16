using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using DeltaNFD.Native;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.DisplayTools;

internal sealed record ResolutionReceipt(int Schema, Guid Id, string Machine, string Account,
    DisplayStamp Original, DisplayStamp Expected);

/// <summary>A readback-bound receipt, not a Windows config dump. Old/foreign/malformed data is never sent to CCD.</summary>
internal sealed class RecordedDisplay(IFrameDisplay driver, IDisplayRecoveryCodec codec, string directory, string machine, string account)
    : IFrameDisplay, IDisplayEvidence, IDisposable
{
    private const int MaxBytes = 65536;
    private FileStream? _lease;
    private ResolutionReceipt? _receipt;
    private string RecordPath => Path.Combine(directory,"resolution-active.json");
    internal static string ActivePath => Path.Combine(ScreenPreferences.DirectoryPath,"resolution-active.json");
    internal static bool ReceiptExists(string path)
    {
        try { _=File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return true; } // Inaccessible is unknown, never an empty slot.
    }
    internal static RecordedDisplay Create()
    {
        var native=new FrameDisplayMode();
        using var identity=WindowsIdentity.GetCurrent();
        return new(native,native,ScreenPreferences.DirectoryPath,Environment.MachineName,
            identity.User?.Value ?? throw new InvalidOperationException("当前用户身份不可读。"));
    }
    public IFrameDisplayMode? Read(FrameDisplayTarget? target=null) => driver.Read(target);
    public IFrameDisplayMode? FindStretch(IFrameDisplayMode current,uint w,uint h) => driver.FindStretch(current,w,h);
    public int Change(IFrameDisplayMode mode,IFrameDisplayMode expected) => driver.Change(mode,expected);
    public void Plan(IFrameDisplayMode original,IFrameDisplayMode intended)
    {
        if (_receipt is null)
        {
            Lock();
            if (ReceiptExists(RecordPath)) throw new IOException("已有一次显示记录待核对，请先进入分辨率栏目处理。");
            var r=new ResolutionReceipt(1,Guid.NewGuid(),machine,account,codec.Stamp(original),codec.Stamp(intended));
            Validate(r); BackendEvidenceFiles.WriteJson(RecordPath,r); _receipt=r;
        }
        else Observed(intended);
    }
    public void Observed(IFrameDisplayMode owned)
    {
        var prior=_receipt??throw new InvalidOperationException("显示记录未建立。");
        var stamp=codec.Stamp(owned);
        if (stamp.Digest==prior.Expected.Digest) return;
        var next=prior with { Expected=stamp }; Validate(next);
        BackendEvidenceFiles.WriteJson(RecordPath,next,overwrite:true); _receipt=next;
    }
    public void VerifiedOriginal(IFrameDisplayMode original)
    {
        if (_receipt is not {} r || codec.Stamp(original).Digest!=r.Original.Digest) throw new IOException("原显示模式的完整摘要不匹配。");
        Archive("restored",r.Id);
    }
    public void KeepExternal(IFrameDisplayMode external)
    {
        if (_receipt is not {} r || external.Target!=r.Original.Target) throw new IOException("外部显示模式的身份不匹配。");
        Archive("kept-external",r.Id);
    }
    private void Validate(ResolutionReceipt r)
    {
        if (r.Schema!=1 || r.Id==Guid.Empty || r.Machine!=machine || r.Account!=account || r.Original is not {Valid:true} || r.Expected is not {Valid:true}
            || r.Original.Target!=r.Expected.Target) throw new InvalidDataException("旧版、其他账户/机器或损坏的显示记录，仅可人工核对。");
    }
    private void Lock()
    {
        if (_lease is not null) return;
        var root=Path.GetDirectoryName(directory) ?? throw new IOException("显示记录父目录无效。");
        Directory.CreateDirectory(root); ScreenPreferences.RequireOrdinaryDirectory(root);
        Directory.CreateDirectory(directory); ScreenPreferences.RequireOrdinaryDirectory(directory);
        var file=Path.Combine(directory,"resolution-session.lock");
        if (File.Exists(file) && (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0) throw new IOException("显示会话锁异常。");
        _lease=new FileStream(file,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
    private void Archive(string kind,Guid id)
    {
        // Unique destination also preserves a malformed record exactly as it was observed.
        File.Move(RecordPath,Path.Combine(directory,$"resolution-{kind}-{id:N}-{Guid.NewGuid():N}.json"));
        _receipt=null; Dispose();
    }
    public void Dispose() { _lease?.Dispose(); _lease=null; }

    internal FrameDisplayReply Orphan(bool restore = false, string? accept = null)
    {
        static FrameDisplayReply Pending(string m,string token="") => new(false,FrameDisplayState.RestorePending,m,ReviewToken:token);
        static FrameDisplayReply Idle(string m) => new(true,FrameDisplayState.Idle,m);
        if (!ReceiptExists(RecordPath)) return Idle("当前没有临时分辨率记录。");
        try
        {
            Lock(); // Another still-running worker is the only process entitled to its active snapshot.
            if (!ReceiptExists(RecordPath)) return Idle("原分辨率记录已处理。");
            if ((File.GetAttributes(RecordPath)&FileAttributes.ReparsePoint)!=0) return Pending("显示记录为链接，未读取或改动。");
            using var file=new FileStream(RecordPath,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if (file.Length>MaxBytes) return Pending("遗留分辨率记录超过读取上限，请在 Windows 显示设置中核对；已保留原件。");
            var bytes=new byte[(int)file.Length]; file.ReadExactly(bytes);
            var recordHash=Convert.ToHexString(SHA256.HashData(bytes));
            ResolutionReceipt? r=null; bool valid=false;
            try { r=System.Text.Json.JsonSerializer.Deserialize(bytes, DeltaNFD.Services.DeltaNfdDefaultJsonContext.Default.ResolutionReceipt); if(r is not null){Validate(r);valid=true;} }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or NotSupportedException) { }
            // Invalid records are not trusted even to select an adapter.
            var live=driver.Read(valid ? r!.Original.Target : null);
            var current=live is null ? null : codec.Stamp(live);
            string token=current is null ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recordHash+":"+current.Digest)));
            if (accept is not null)
            {
                if (token.Length==0 || token!=accept) return Pending("显示模式或记录已变化，请重新核对。");
                Archive("acknowledged",valid ? r!.Id : Guid.NewGuid());
                return Idle("已按你的选择保留当前显示并归档原件；这不是自动恢复。");
            }
            if (!valid) return Pending("发现旧版、其他环境或格式不完整的分辨率记录。未据此写入 Windows；请核对当前显示后归档。",token);
            if (live is null || current is null) return Pending("原主显示器暂不可读。连接原显示器后重试。");
            if (current.Digest==r!.Original.Digest)
            {
                if (!restore) return Pending("原显示模式已匹配；点击「恢复 / 核对原模式」完成回读归档。");
                Archive("verified",r.Id); return Idle($"已核实原显示模式 {current.Width} × {current.Height}，未再次写入。");
            }
            if (current.Digest!=r.Expected.Digest) return Pending("当前显示不属于本次临时模式，已避让外部变更。可手动核对并保留。",token);
            if (!restore) return Pending("发现未收尾的临时分辨率；可按原主屏记录恢复。",token);
            var rebuilt=codec.RebuildOriginal(live,r.Original);
            if (rebuilt is null || codec.Stamp(rebuilt).Digest!=r.Original.Digest) return Pending("原显示拓扑的完整摘要未通过核对，未改动。",token);
            var code=driver.Change(rebuilt,live);
            for (int i=0;i<4;i++)
            {
                if(i!=0) Thread.Sleep(100);
                if(driver.Read(live.Target) is {} after && codec.Stamp(after).Digest==r.Original.Digest)
                { Archive("recovered",r.Id); return Idle($"已恢复原主屏 {r.Original.Width} × {r.Original.Height} 并核实完整显示模式。"); }
            }
            return Pending($"恢复后的完整显示模式未核实（Windows {code}），原始记录仍保留。");
        }
        catch (Exception ex) { return Pending("原显示记录仍待处理："+ex.Message); }
        finally { Dispose(); }
    }
}
