using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace DeltaNFD.DirectXMedia
{
    internal static class LocalPaths
    {
        const uint Reparse=0x400, Dir=0x10, OpenReparse=0x00200000, Backup=0x02000000;
        [StructLayout(LayoutKind.Sequential)] struct Info { internal uint attr; internal System.Runtime.InteropServices.ComTypes.FILETIME ct, at, wt; internal uint volume, highSize, lowSize, links, highId, lowId; }
        [StructLayout(LayoutKind.Sequential)] struct Security { internal int size; internal IntPtr descriptor; internal int inherit; }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)] static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr sec,uint mode,uint flags,IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)] static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, System.Text.StringBuilder buffer,uint size,uint flags);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)] static extern bool CreateDirectoryW(string path, IntPtr security);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)] static extern uint GetFileAttributesW(string path);
        internal static string Local(string path)
        {
            if(string.IsNullOrEmpty(path) || path.Length<3 || !char.IsLetter(path[0]) || path[1]!=':' || path[2]!='\\' || path.IndexOf(':',2)>=0 || !string.Equals(path, Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase)) throw new IOException("请选择本地磁盘上的普通文件；不接受网络、设备或相对路径。");
            var type = new DriveInfo(Path.GetPathRoot(path)).DriveType;
            if(type!=DriveType.Fixed && type!=DriveType.Removable && type!=DriveType.CDRom) throw new IOException("路径不在本地磁盘上。");
            return path;
        }
        static Exception WinError(string path) { return new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message + "：" + path); }
        internal static bool Exists(string path)
        {
            var a=GetFileAttributesW(path);
            if(a!=uint.MaxValue) { if((a&Reparse)!=0) throw new IOException("路径是链接，已保留原状：" + path); return true; }
            int e=Marshal.GetLastWin32Error(); if(e==2||e==3) return false; throw new IOException(new Win32Exception(e).Message + "：" + path);
        }
        static Info Check(SafeFileHandle h,string path,bool directory)
        {
            Info i; if(!GetFileInformationByHandle(h,out i)) throw WinError(path);
            if((i.attr&Reparse)!=0 || ((i.attr&Dir)!=0)!=directory || (!directory && i.links!=1)) throw new IOException("仅接受普通、无链接的路径："+path);
            var actual=new System.Text.StringBuilder(1024); uint len=GetFinalPathNameByHandleW(h,actual,(uint)actual.Capacity,0);
            if(len==0 || len>=actual.Capacity || !string.Equals(actual.ToString().TrimEnd('\\'),(@"\\?\"+path).TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)) throw new IOException("路径未解析到原位置；不接受重定向或磁盘别名："+path);
            return i;
        }
        static SafeFileHandle Open(string path,bool directory,uint share)
        {
            var h=CreateFileW(path,directory ? 0x80U : 0x80000000U,share,IntPtr.Zero,3,OpenReparse | (directory ? Backup : 0U),IntPtr.Zero);
            if(h.IsInvalid) { var error=WinError(path); h.Dispose(); throw error; }
            try { Check(h,path,directory); return h; } catch { h.Dispose(); throw; }
        }
        internal static FileStream Read(string path) { var h=Open(path,false,1); try { return new FileStream(h,FileAccess.Read); } catch { h.Dispose(); throw; } }
        internal static string Id(FileStream s,string path) { var i=Check(s.SafeFileHandle,path,false); return i.volume+":"+i.highId+":"+i.lowId; }
        // Directory handles without delete sharing keep every checked component anchored.
        internal sealed class Pins : IDisposable
        {
            readonly Dictionary<string,SafeFileHandle> dirs=new Dictionary<string,SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
            readonly string lockedAncestor;
            internal Pins(string locked=null) { lockedAncestor=locked; }
            internal void Add(string path) { Local(path); if(string.Equals(path,lockedAncestor,StringComparison.OrdinalIgnoreCase) || dirs.ContainsKey(path)) return; string parent=Path.GetDirectoryName(path); if(parent!=null) Add(parent); dirs.Add(path,Open(path,true,3)); }
            public void Dispose() { foreach(var h in dirs.Values) h.Dispose(); dirs.Clear(); }
        }
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct Rename { internal byte replace; internal IntPtr root; internal uint nameBytes; internal char first; }
        [DllImport("kernel32.dll",SetLastError=true)] static extern bool SetFileInformationByHandle(SafeFileHandle handle,int infoClass,IntPtr info,uint length);
        // Hold the exact newly created directory (no delete sharing) through the commit. A
        // path-based Move after releasing the directory handle would leave a replacement race.
        internal sealed class CommitHandle : IDisposable
        {
            readonly SafeFileHandle handle;
            internal CommitHandle(string path) {
                handle=CreateFileW(path,0x10080,3,IntPtr.Zero,3,OpenReparse|Backup,IntPtr.Zero);
                if(handle.IsInvalid) { var error=WinError(path); handle.Dispose(); throw error; }
                try { Check(handle,path,true); } catch { handle.Dispose(); throw; }
            }
            internal void Commit(string target) {
                Local(target); int off=Marshal.OffsetOf(typeof(Rename),"first").ToInt32(); byte[] bytes=System.Text.Encoding.Unicode.GetBytes(target);
                int len=Math.Max(Marshal.SizeOf(typeof(Rename)),off+bytes.Length+2); IntPtr p=Marshal.AllocHGlobal(len);
                try { Marshal.Copy(new byte[len],0,p,len); Marshal.WriteInt32(p,Marshal.OffsetOf(typeof(Rename),"nameBytes").ToInt32(),bytes.Length); Marshal.Copy(bytes,0,IntPtr.Add(p,off),bytes.Length);
                    // FileRenameInfo. ReplaceIfExists=false, same-volume absolute target under the pinned Assets directory.
                    if(!SetFileInformationByHandle(handle,3,p,(uint)len)) throw WinError(target);
                } finally { Marshal.FreeHGlobal(p); }
            }
            public void Dispose() { handle.Dispose(); }
        }
        // CreateDirectoryW (unlike Directory.CreateDirectory) never adopts an existing name.
        internal static void MakeDirectory(string path,bool privateAcl)
        {
            if(!privateAcl) { if(!CreateDirectoryW(path,IntPtr.Zero)) throw WinError(path); return; }
            string sid=WindowsIdentity.GetCurrent().User.Value;
            var descriptor=new RawSecurityDescriptor("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;"+sid+")");
            byte[] bytes=new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(bytes,0);
            var pinned=GCHandle.Alloc(bytes,GCHandleType.Pinned); IntPtr data=IntPtr.Zero;
            try { var sec=new Security{size=Marshal.SizeOf(typeof(Security)),descriptor=pinned.AddrOfPinnedObject()}; data=Marshal.AllocHGlobal(sec.size); Marshal.StructureToPtr(sec,data,false); if(!CreateDirectoryW(path,data)) throw WinError(path); }
            finally { if(data!=IntPtr.Zero) Marshal.FreeHGlobal(data); pinned.Free(); }
        }

        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct FileTrust { internal uint size; [MarshalAs(UnmanagedType.LPWStr)] internal string path; internal IntPtr handle,subject; }
        [StructLayout(LayoutKind.Sequential)] struct Trust { internal uint size; internal IntPtr policy,sip; internal uint ui,revocation,choice; internal IntPtr file; internal uint action; internal IntPtr state,url; internal uint flags,context; internal IntPtr signature; }
        [DllImport("wintrust.dll",ExactSpelling=true)] static extern int WinVerifyTrust(IntPtr window,ref Guid action,ref Trust trust);
        internal static void VerifyMicrosoft(string path, FileStream pinned)
        {
            var item=new FileTrust{size=(uint)Marshal.SizeOf(typeof(FileTrust)),path=path, handle=pinned.SafeFileHandle.DangerousGetHandle()};
            IntPtr p=Marshal.AllocHGlobal((int)item.size); Marshal.StructureToPtr(item,p,false);
            try {
                var action=new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
                // WTD_UI_NONE, WTD_CHOICE_FILE, WTD_REVOCATION_CHECK_NONE + WTD_CACHE_ONLY_URL_RETRIEVAL.
                // Validate embedded Authenticode/timestamp with Windows' existing local trust data only.
                var trust=new Trust{size=(uint)Marshal.SizeOf(typeof(Trust)),ui=2,choice=1,file=p,flags=0x1010};
                int status=WinVerifyTrust(new IntPtr(-1),ref action,ref trust);
                if(status!=0) throw new InvalidDataException("微软签名未通过 Windows 离线信任校验（0x"+status.ToString("X8")+"）。未导入；请核对微软原件与本机证书信任状态。");
                using(var cert=new X509Certificate2(X509Certificate.CreateFromSignedFile(path)))
                    if(!string.Equals(cert.Thumbprint,"2485A7AFA98E178CB8F30C9838346B514AEA4769",StringComparison.OrdinalIgnoreCase) || cert.GetNameInfo(X509NameType.SimpleName,false)!="Microsoft Corporation") throw new InvalidDataException("签名者不是此原件固定的 Microsoft Corporation 证书。");
            } finally { Marshal.DestroyStructure(p,typeof(FileTrust)); Marshal.FreeHGlobal(p); GC.KeepAlive(pinned); }
        }
    }
}
