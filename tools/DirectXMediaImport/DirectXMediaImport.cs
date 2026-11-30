using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly:AssemblyTitle("Delta NFD DirectX Media Import")]
[assembly:AssemblyProduct("Delta No FPS Drops")]
[assembly:AssemblyCompany("DeltaNFD")]
[assembly:AssemblyVersion("0.9600.0.0")]
[assembly:AssemblyFileVersion("0.9600.0.0")]
[assembly:AssemblyInformationalVersion("Alpha0.96")]
[assembly:DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace DeltaNFD.DirectXMedia
{
    [DataContract] internal sealed class Member { [DataMember] internal string Path {get;set;} [DataMember] internal int Length {get;set;} [DataMember] internal string Sha256 {get;set;} }
    [DataContract] internal sealed class Probe { [DataMember] internal string Name {get;set;} [DataMember] internal string Architecture {get;set;} [DataMember] internal string Sha256 {get;set;} [DataMember] internal string Cab {get;set;} [DataMember] internal int Length {get;set;} [DataMember] internal bool OsManaged {get;set;} }
    [DataContract] internal sealed class RepairCatalog { [DataMember] internal Probe[] Files {get;set;} }
    [DataContract] internal sealed class Manifest
    {
        [DataMember] internal int SchemaVersion {get;set;} [DataMember] internal string RedistSha256 {get;set;}
        [DataMember] internal Member[] Files {get;set;} [DataMember] internal Probe[] Probes {get;set;}
    }
    internal static class ImportMedia
    {
        const int OriginalSize=100275120, CabOffset=155544, CabSize=100094202;
        const string OriginalHash="053f76dcbb28802e23341b6a787e3b0791c0fa5c8d4d011b1044172dbf89c73b";
        const string OuterHash="a2974015f82256b20e637f72d73d96edfbf11570925a5e2b639c4813a59aee8c";
        static readonly StringComparer Ignore=StringComparer.OrdinalIgnoreCase;
        static string Hash(Stream s) { s.Position=0; using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(s)).Replace("-","").ToLowerInvariant(); }
        static void Require(bool ok,string why) { if(!ok) throw new InvalidDataException(why); }
        static Manifest LoadManifest(string file)
        {
            using(var s=LocalPaths.Read(file)) {
                Require(s.Length>0 && s.Length<=131072,"本地导入清单大小有误，请从原产品安装包恢复工具。");
                string hash=Hash(s); // Same pinned file in the two supported checkout line endings.
                Require(hash=="4f47fec83e08a38738cc8c72d020bb0cf3749223a5e95279bd246e2259cab301" || hash=="6ef193bd7cd211c4b134bb77cffac048035b688de0ff974566c516f675f691f6","本地导入清单已改变，请从原产品安装包恢复工具。");
                s.Position=0; var m=(Manifest)new DataContractJsonSerializer(typeof(Manifest)).ReadObject(s);
                Require(m.SchemaVersion==1 && m.RedistSha256==OriginalHash && m.Files.Length==157 && m.Probes.Length==182 && m.Files.Select(x=>x.Path).Distinct(Ignore).Count()==157 && m.Probes.Select(x=>x.Architecture+"/"+x.Name).Distinct(Ignore).Count()==182,"导入清单项目不完整。");
                foreach(var f in m.Files) Require(Regex.IsMatch(f.Path,@"\A[A-Za-z0-9_\-.]+\z") && f.Length>0 && f.Length<=8*1024*1024,"柜成员不在范围内。");
                foreach(var f in m.Probes) Require(Regex.IsMatch(f.Name,@"\A[A-Za-z0-9_\-]+\.dll\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant) && (f.Architecture=="x86" || f.Architecture=="x64") && m.Files.Any(x=>Ignore.Equals(x.Path,f.Cab) && x.Path.EndsWith(".cab",StringComparison.OrdinalIgnoreCase)),"修复文件不在清单内。");
                // Preserve even the exact filename casing and size used by the repair backend.
                // This embedded resource is the backend's same text catalog, not another media set.
                using(var cat=Assembly.GetExecutingAssembly().GetManifestResourceStream("RepairCatalog")) {
                    Require(cat!=null,"缺少修复引擎清单。");
                    var fixedFiles=((RepairCatalog)new DataContractJsonSerializer(typeof(RepairCatalog)).ReadObject(cat)).Files.Where(f=>!f.OsManaged).ToDictionary(f=>f.Architecture+"/"+f.Name,Ignore);
                    Require(fixedFiles.Count==182,"修复引擎清单数量异常。");
                    foreach(var f in m.Probes) { Probe canonical; Require(fixedFiles.TryGetValue(f.Architecture+"/"+f.Name,out canonical) && Ignore.Equals(f.Sha256,canonical.Sha256) && canonical.Length>0,"导入清单与修复引擎不一致。"); f.Name=canonical.Name; f.Length=canonical.Length; }
                }
                return m;
            }
        }
        static void VerifyDll(Stream s, Probe f)
        {
            Require(s.Length==f.Length && s.Length>=256 && s.Length<=8*1024*1024 && Hash(s)==f.Sha256,"修复文件字节不符："+f.Architecture+"/"+f.Name);
            s.Position=0; using(var b=new BinaryReader(s,Encoding.UTF8,true)) {
                Require(b.ReadUInt16()==0x5a4d,"缺少 PE 文件头："+f.Name); s.Position=60; var pe=b.ReadInt32();
                Require(pe>=64 && pe<=s.Length-24,"无效的 PE 文件头："+f.Name); s.Position=pe;
                Require(b.ReadUInt32()==0x4550 && b.ReadUInt16()==(f.Architecture=="x64" ? 0x8664 : 0x14c),"修复文件位数不符："+f.Name);
            }
        }
        static void VerifyTree(string directory,Manifest m,string locked=null)
        {
            using(var held=new LocalPaths.Pins(locked)) {
                held.Add(directory);
                Require(Directory.GetFileSystemEntries(directory).Length==2,"介质目录存在额外或缺少项目；已保留原状。");
                foreach(var arch in new[]{"x86","x64"}) {
                    string dir=Path.Combine(directory,arch); held.Add(dir); var entries=m.Probes.Where(x=>x.Architecture==arch).ToArray();
                    var actual=Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).ToArray();
                    Require(actual.Length==91 && new HashSet<string>(actual,Ignore).SetEquals(entries.Select(x=>x.Name)),"介质目录清单有冲突："+arch+"；已保留原状。");
                    foreach(var f in entries) using(var file=LocalPaths.Read(Path.Combine(dir,f.Name))) VerifyDll(file,f);
                }
            }
        }
        static void Extract(Segment source,Manifest m,string stage,Dictionary<string,string> owned)
        {
            var files=m.Files.ToDictionary(f=>f.Path,Ignore); var required=m.Probes.ToLookup(f=>f.Cab,Ignore);
            var seen=new HashSet<string>(Ignore); int count=0;
            Cabinet.Read(source,delegate(string name,int size) { Member f; Require(files.TryGetValue(name,out f) && size==f.Length && seen.Add(name),"原件外柜的文件名或大小不符："+name); return new MemoryStream(size); },
                delegate(string name,Stream bytes) {
                    Require(Hash(bytes)==files[name].Sha256,"原件柜成员哈希不符："+name);
                    var wanted=required[name].ToDictionary(x=>x.Name,Ignore); if(wanted.Count==0) return; // Never writes CAB or installer bytes to disk.
                    var found=new HashSet<string>(Ignore);
                    // Authenticode data follows cbCabinet in these signed inner files. Their
                    // entire bytes (including the signature) were matched above; FDI sees the cabinet extent.
                    int extent; bytes.Position=8; using(var header=new BinaryReader(bytes,Encoding.UTF8,true)) extent=header.ReadInt32();
                    Require(extent>=36 && extent<=bytes.Length,"内柜范围不符："+name);
                    Cabinet.Read(new Segment(bytes,0,extent),delegate(string inner,int size) {
                        Probe f; if(!wanted.TryGetValue(inner,out f)) return null;
                        Require(found.Add(inner) && size==f.Length && size>=256 && size<=8*1024*1024,"柜内文件重复或大小有误："+inner);
                        string path=Path.Combine(stage,f.Architecture,f.Name);
                        var output=new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
                        try { owned.Add(path,LocalPaths.Id(output,path)); return output; } catch { output.Dispose(); throw; }
                    }, delegate(string inner,Stream output) { ((FileStream)output).Flush(true); VerifyDll(output,wanted[inner]); ++count; });
                    Require(found.Count==wanted.Count,"微软内柜缺少所需文件："+name);
                });
            Require(seen.Count==157 && count==182,"未取得完整介质，未提交。");
        }
        static void CleanOwnStage(string stage,Dictionary<string,string> owned)
        {
            // No recursive removal and no following replacement links. Keep unidentified items.
            using(var held=new LocalPaths.Pins()) {
                held.Add(stage);
                foreach(var arch in new[]{"x86","x64"}) {
                    string sub=Path.Combine(stage,arch); if(!LocalPaths.Exists(sub)) continue;
                    using(var dirs=new LocalPaths.Pins()) {
                        dirs.Add(sub);
                        foreach(var f in owned.Where(x=>Ignore.Equals(Path.GetDirectoryName(x.Key),sub))) {
                            if(!LocalPaths.Exists(f.Key)) continue;
                            using(var s=LocalPaths.Read(f.Key)) Require(LocalPaths.Id(s,f.Key)==f.Value,"暂存文件身份已变化；保留未确认项目。");
                            File.Delete(f.Key);
                        }
                    }
                    Directory.Delete(sub,false);
                }
            }
            Directory.Delete(stage,false);
        }
        internal static string ProductRoot()
        {
            string self=LocalPaths.Local(Assembly.GetExecutingAssembly().Location), tools=Path.GetDirectoryName(self), root=Path.GetDirectoryName(tools);
            Require(Ignore.Equals(Path.GetFileName(self),"DirectXMediaImport.exe") && Ignore.Equals(Path.GetFileName(tools),"Tools") && root!=null && !Ignore.Equals(root,Path.GetPathRoot(root)),"请从产品安装目录的 Tools 文件夹启动导入工具。");
            string windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Require(!Ignore.Equals(root,windows) && !root.StartsWith(windows+"\\",StringComparison.OrdinalIgnoreCase),"不接受 Windows 系统目录。");
            return root;
        }
        // Production entry has no destination (or test override). The only output is derived
        // from this executable's own product tree and never from the selected media path.
        internal static string Run(string selected)
        {
            string root=ProductRoot(), assets=Path.Combine(root,"Assets"), tools=Path.Combine(root,"Tools");
            string target=Path.Combine(assets,"DirectXRepair"), exe=Path.Combine(root,"DeltaNFD.exe");
            string input=LocalPaths.Local(selected);
            using(var dirs=new LocalPaths.Pins()) {
                dirs.Add(tools); dirs.Add(assets); dirs.Add(Path.GetDirectoryName(input));
                using(var self=LocalPaths.Read(Assembly.GetExecutingAssembly().Location))
                using(var app=LocalPaths.Read(exe)) using(var config=LocalPaths.Read(Path.Combine(assets,"UpdateConfig.json")))
                using(var managed=LocalPaths.Read(Path.Combine(root,"DeltaNFD.dll")))
                using(var s=LocalPaths.Read(input)) {
                    Require(FileVersionInfo.GetVersionInfo(exe).ProductName=="Delta No FPS Drops" && AssemblyName.GetAssemblyName(Path.Combine(root,"DeltaNFD.dll")).Name=="DeltaNFD" && config.Length>0,"当前目录缺少本产品标记；未导入。");
                    var m=LoadManifest(Path.Combine(tools,"directx-payload-manifest.json"));
                    Require(s.Length==OriginalSize && Hash(s)==OriginalHash,"所选文件不是要求的 2010 年 6 月微软完整离线原件（大小或 SHA-256 不符）。请从微软官方下载页重新选择。");
                    LocalPaths.VerifyMicrosoft(input,s);
                    // The verified PE's RT_RCDATA / CABINET / 1033 resource is this exact span;
                    // never scan arbitrary bytes for a CAB marker or execute/map the PE as code.
                    var cab=new Segment(s,CabOffset,CabSize);
                    using(var b=new BinaryReader(cab,Encoding.UTF8,true)) { Require(b.ReadUInt32()==0x4643534d,"原件缺少固定柜资源。"); cab.Position=8; Require(b.ReadInt32()==CabSize && Hash(cab)==OuterHash,"原件内柜资源不符。"); }
                    if(LocalPaths.Exists(target)) { VerifyTree(target,m); return "已有介质完整：182 / 182 项校验通过，未覆盖任何文件。"; }
                    // CreateNew cannot follow a stale lock or truncate someone else's file;
                    // DeleteOnClose releases our own lock even if the process exits unexpectedly.
                    using(var gate=new FileStream(Path.Combine(assets,".DirectXMediaImport.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.DeleteOnClose)) {
                        if(LocalPaths.Exists(target)) { VerifyTree(target,m); return "已有完整介质，未覆盖任何文件。"; }
                        string stage=Path.Combine(assets,".directx-import-"+Guid.NewGuid().ToString("N")); var owned=new Dictionary<string,string>(Ignore);
                        LocalPaths.MakeDirectory(stage,true);
                        try {
                            using(var transaction=new LocalPaths.CommitHandle(stage)) {
                                using(var held=new LocalPaths.Pins(stage)) {
                                    foreach(var arch in new[]{"x86","x64"}) { string sub=Path.Combine(stage,arch); LocalPaths.MakeDirectory(sub,false); held.Add(sub); }
                                    Extract(cab,m,stage,owned); VerifyTree(stage,m,stage);
                                }
                                Require(!LocalPaths.Exists(target),"出现已有目标，未覆盖。");
                                transaction.Commit(target);
                            }
                        } catch(Exception e) {
                            try { CleanOwnStage(stage,owned); } catch(Exception cleanup) { throw new IOException(e.Message+"\n未确认的暂存内容保留于 “"+stage+"”："+cleanup.Message,e); } throw;
                        }
                    }
                }
            }
            return "导入完成：已核验 157 个原件成员、182 / 182 个修复文件。Windows 系统文件未更改。请返回运行库页面重新检测。";
        }
    }

    internal static class Program
    {
        const string Title="导入 DirectX 离线介质";
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] sealed class FileDialogData
        {
            internal int size; internal IntPtr owner,instance; internal string filter; internal IntPtr custom; internal int maxCustom,index; internal IntPtr file; internal int maxFile; internal IntPtr fileTitle; internal int maxTitle; internal string initial,title; internal int flags; internal short offset,extOffset; internal string defaultExt; internal IntPtr data,hook,template,reserved; internal int reserved2,flagsEx;
        }
        [DllImport("comdlg32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)] static extern bool GetOpenFileNameW([In,Out] FileDialogData data);
        [DllImport("comdlg32.dll",ExactSpelling=true)] static extern int CommDlgExtendedError();
        static string Pick()
        {
            IntPtr buf=Marshal.AllocHGlobal(32768*2);
            try { Marshal.WriteInt16(buf,0); var data=new FileDialogData{size=Marshal.SizeOf(typeof(FileDialogData)),filter="微软离线原件 (*.exe)\0*.exe\0\0",index=1,file=buf,maxFile=32768,title="选择自己取得的 directx_Jun2010_redist.exe（不会运行）",flags=0x02000000|0x00100000|0x00080000|0x1000|0x800|8}; // don't add to recent, no link resolution, no change of CWD
                if(GetOpenFileNameW(data)) return Marshal.PtrToStringUni(buf); int err=CommDlgExtendedError(); if(err!=0) throw new IOException("打开文件选择窗口失败："+err); return null;
            } finally { Marshal.FreeHGlobal(buf); }
        }
        [STAThread] static int Main(string[] args)
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            try {
                if(args.Length!=0) throw new ArgumentException("此工具不接受命令行参数。请直接打开工具并选择本地原件。");
                string root=ImportMedia.ProductRoot(), source=Pick(); if(source==null) return 0;
                if(MessageBox.Show("只为以下应用准备非 C++ 修复介质，不安装 DirectX、不修改 Windows：\n"+root+"\n\n所选文件："+source+"\n\n开始校验并导入？",Title,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return 0;
                string result=null; Exception error=null;
                using(var form=new Form {Text=Title,StartPosition=FormStartPosition.CenterScreen,FormBorderStyle=FormBorderStyle.FixedDialog,ControlBox=false,ClientSize=new Size(430,75),AutoScaleMode=AutoScaleMode.Dpi}) {
                    form.Controls.Add(new Label{Text="正在校验微软签名并读取本地介质，请稍候…",AutoSize=true,Location=new Point(14,12)});
                    form.Controls.Add(new ProgressBar{Style=ProgressBarStyle.Marquee,Location=new Point(14,39),Size=new Size(400,16)});
                    form.Shown+=async delegate { try { result=await Task.Run(()=>ImportMedia.Run(source)); } catch(Exception ex) { error=ex; } finally { form.Close(); } };
                    Application.Run(form);
                }
                if(error!=null) throw error; MessageBox.Show(result,Title,MessageBoxButtons.OK,MessageBoxIcon.Information); return 0;
            } catch(Exception ex) { MessageBox.Show("未完成导入。\n"+ex.Message+"\n\n若产品位于受保护的安装目录且没有写入权限，可右键本工具选择“以管理员身份运行”。不要运行所选微软原件。已有介质和修复备份会保留。",Title,MessageBoxButtons.OK,MessageBoxIcon.Warning); return 1; }
        }
    }
}
