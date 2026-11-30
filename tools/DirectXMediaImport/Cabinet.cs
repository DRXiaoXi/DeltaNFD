// In-process Windows FDI reader. Cabinet-supplied names are NEVER opened as paths.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace DeltaNFD.DirectXMedia
{
    internal sealed class Segment : Stream
    {
        readonly Stream source; readonly long start, size; long pos;
        internal Segment(Stream s, long offset, long length) { source = s; start = offset; size = length; }
        public override bool CanRead { get { return true; } } public override bool CanSeek { get { return true; } } public override bool CanWrite { get { return false; } }
        public override long Length { get { return size; } } public override long Position { get { return pos; } set { Seek(value, SeekOrigin.Begin); } }
        public override long Seek(long n, SeekOrigin origin) { long p = checked((origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? pos : size) + n); if (p < 0 || p > size) throw new IOException("CAB seek out of bounds"); return pos = p; }
        public override int Read(byte[] b, int off, int count) { source.Position = start + pos; int n = source.Read(b, off, (int)Math.Min(count, size-pos)); pos += n; return n; }
        public override void Flush() {} public override void SetLength(long n) { throw new NotSupportedException(); } public override void Write(byte[] b,int off,int n) { throw new NotSupportedException(); }
    }

    internal static class Cabinet
    {
        [StructLayout(LayoutKind.Sequential)] struct Notification { internal int size; internal IntPtr name, name2, name3, user, handle; internal ushort date,time,attr,set,cab,folder; internal int error; }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Alloc(uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Free(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Open([MarshalAs(UnmanagedType.LPStr)] string name, int flags, int mode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint Io(IntPtr file, IntPtr buffer, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Close(IntPtr file);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Seek(IntPtr file,int offset,int origin);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Notify(int type, ref Notification note);
        [DllImport("cabinet.dll", CallingConvention=CallingConvention.Cdecl, ExactSpelling=true)] static extern IntPtr FDICreate(Alloc a, Free f, Open o, Io r, Io w, Close c, Seek s, int cpu, IntPtr error);
        [DllImport("cabinet.dll", CallingConvention=CallingConvention.Cdecl, CharSet=CharSet.Ansi, ExactSpelling=true)] static extern bool FDICopy(IntPtr h, string name, string prefix, int flags, Notify notify, IntPtr decrypt, IntPtr user);
        [DllImport("cabinet.dll", CallingConvention=CallingConvention.Cdecl, ExactSpelling=true)] static extern bool FDIDestroy(IntPtr h);

        // At most one input and one current output at each nesting level. Exact output sizes
        // bound decoding. Close/notify exceptions abort rather than unwinding across native code.
        internal static void Read(Stream input, Func<string,int,Stream> begin, Action<string,Stream> finish)
        {
            IntPtr invalid = new IntPtr(-1), dest = new IntPtr(1), context = IntPtr.Zero;
            int next=2; var inputs=new Dictionary<IntPtr,Stream>();
            Stream sink = null; string member = null; int limit = 0; Exception failure = null;
            byte[] buf = new byte[65536]; IntPtr erf = Marshal.AllocHGlobal(12);
            Alloc alloc = delegate(uint n) { try { return Marshal.AllocHGlobal(checked((int)n)); } catch { return IntPtr.Zero; } };
            Free free = delegate(IntPtr p) { Marshal.FreeHGlobal(p); };
            Open open = delegate(string name,int flags,int mode) { try { if (name != "media.cab" || (flags & 3) != 0 || inputs.Count>8) throw new IOException("Unexpected cabinet volume"); var h=new IntPtr(next++); inputs.Add(h,new Segment(input,0,input.Length)); return h; } catch(Exception e) { failure=e; return invalid; } };
            Io read = delegate(IntPtr file,IntPtr p,uint len) { try { Stream reader; if(!inputs.TryGetValue(file,out reader) || len>int.MaxValue) throw new IOException("Unexpected CAB read"); int total=0; while(total<(int)len) { int n=reader.Read(buf,0,Math.Min(buf.Length,(int)len-total)); if(n==0) break; Marshal.Copy(buf,0,IntPtr.Add(p,total),n); total+=n; } return (uint)total; } catch(Exception e) { failure=e; return uint.MaxValue; } };
            Io write = delegate(IntPtr file,IntPtr p,uint len) { try { if(file!=dest || sink==null || len>limit-sink.Position) throw new IOException("CAB member exceeds declared size"); for(int total=0;total<(int)len;) { int n=Math.Min(buf.Length,(int)len-total); Marshal.Copy(IntPtr.Add(p,total),buf,0,n); sink.Write(buf,0,n); total+=n; } return len; } catch(Exception e) { failure=e; return uint.MaxValue; } };
            Close close = delegate(IntPtr h) { return inputs.Remove(h) || h==dest ? 0 : -1; };
            Seek seek = delegate(IntPtr h,int off,int origin) { try { Stream reader; if(!inputs.TryGetValue(h,out reader) || origin<0 || origin>2) throw new IOException("Unexpected CAB seek"); return checked((int)reader.Seek(off,(SeekOrigin)origin)); } catch(Exception e) { failure=e; return -1; } };
            Notify notify = delegate(int type, ref Notification n) {
                try {
                    if (type==0 || type==5) return IntPtr.Zero; // CABINET_INFO / ENUMERATE
                    if (type==2) { // COPY_FILE; returning zero skips unrequested inner files
                        if (sink!=null || n.size<0) throw new InvalidDataException("Invalid CAB entry");
                        member=Marshal.PtrToStringAnsi(n.name); limit=n.size; sink=begin(member,limit);
                        return sink==null ? IntPtr.Zero : dest;
                    }
                    if (type==3) { // CLOSE_FILE_INFO, caller owns and flushes the output
                        if (n.handle!=dest || sink==null || sink.Length!=limit) throw new InvalidDataException("Incomplete CAB member: " + member);
                        try { finish(member,sink); } finally { sink.Dispose(); sink=null; }
                        return new IntPtr(1);
                    }
                    throw new InvalidDataException("Multipart CAB is not supported");
                } catch(Exception e) { failure=e; return type==3 ? IntPtr.Zero : invalid; }
            };
            try {
                for(int i=0;i<12;i+=4) Marshal.WriteInt32(erf,i,0);
                context=FDICreate(alloc,free,open,read,write,close,seek,-1,erf);
                if(context==IntPtr.Zero || !FDICopy(context,"media.cab","",0,notify,IntPtr.Zero,IntPtr.Zero) || failure!=null || sink!=null)
                    throw new InvalidDataException(failure==null ? "Windows CAB reader error " + Marshal.ReadInt32(erf) : failure.Message, failure);
            } finally {
                if(context!=IntPtr.Zero) FDIDestroy(context);
                GC.KeepAlive(new Delegate[]{alloc,free,open,read,write,close,seek,notify});
                if(sink!=null) sink.Dispose(); Marshal.FreeHGlobal(erf);
            }
        }
    }
}
