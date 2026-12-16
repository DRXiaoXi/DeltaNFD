using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LowFrameDisplayChecks;

internal static partial class Program
{
    // Only the verified private HWND and its own real controls are asked to print. No screen DC or desktop capture.
    private static object CaptureOwnClient(nint root)
    {
        GuardDialog(root);
        if (!GetClientRect(root,out var window) || window.W is <100 or >2400 || window.H is <45 or >1200) throw Error("Bound owned client");
        _=RedrawWindow(root,0,0,0x185 /* INVALIDATE | ERASE | ALLCHILDREN | UPDATENOW */);
        var data=PrintIntoMemory(root,window.W,window.H,false);
        var controls=new List<object>();
        foreach(var (id,cls) in new[]{(100,"Static"),(102,"Static"),(KeepId,"Button"),(RestoreId,"Button")})
        {
            var child=Child(root,id,cls); if(!IsWindowVisible(child) || !GetWindowRect(child,out var rect)) throw Error("Bound visible own control");
            _=MapWindowPoints(0,root,ref rect,2); // screen coordinates only, never screen pixels
            if(rect.W<6 || rect.H<8 || rect.Left<0 || rect.Top<0 || rect.Right>window.W || rect.Bottom>window.H) throw new InvalidOperationException("Control outside the private client");
            // Some inactive desktops print only the first STATIC as part of the root. Never call that a complete picture.
            // If necessary use WM_PRINT on the actual child at its measured position. No synthetic text/painting.
            var method="parent PrintWindow";
            (int ink,int span) TestInk()
            {
                var lum=new int[256]; int borderX=cls=="Button"?rect.W/5:1, borderY=cls=="Button"?rect.H/4:1;
                for(int y=rect.Top+borderY;y<rect.Bottom-borderY;y++) for(int x=rect.Left+borderX;x<rect.Right-borderX;x++)
                {int i=(y*window.W+x)*4; lum[(data[i]*11+data[i+1]*59+data[i+2]*30)/100]++;}
                int main=Array.IndexOf(lum,lum.Max()), ink=0;
                for(int v=0;v<256;v++) if(Math.Abs(main-v)>=64) ink+=lum[v];
                return(ink,Array.FindLastIndex(lum,n=>n>0)-Array.FindIndex(lum,n=>n>0));
            }
            var appearance=TestInk();
            if(appearance.ink<10 || appearance.span<80)
            {
                var copy=PrintIntoMemory(child,rect.W,rect.H,true); method="own child WM_PRINT";
                for(int y=0;y<rect.H;y++) Array.Copy(copy,y*rect.W*4,data,((rect.Top+y)*window.W+rect.Left)*4,rect.W*4);
                appearance=TestInk();
            }
            WriteBitmap(data,window.W,window.H); // diagnostics survive a failed per-control visibility assertion
            Check(appearance.ink>=10 && appearance.span>=80,$"{id} {cls}: visible contrasting glyph pixels in its actual text area ({appearance.ink})");
            controls.Add(new{id,cls,method,x=rect.Left,y=rect.Top,width=rect.W,height=rect.H,text=Text(child),glyphPixels=appearance.ink,lumaRange=appearance.span});
        }
        GuardDialog(root);
        return new {source="Own inactive-desktop native dialog client + actual child HWND prints where needed; not desktop-compositor capture",width=window.W,height=window.H,controls};
    }

    private static byte[] PrintIntoMemory(nint hwnd,int width,int height,bool child)
    {
        var info=new BitmapInfo{Size=40,Width=width,Height=-height,Planes=1,Bits=32,ImageSize=checked((uint)(width*height*4))};
        var dc=CreateCompatibleDC(0); if(dc==0) throw Error("Create memory DC");
        nint bitmap=0, previous=0;
        try
        {
            bitmap=CreateDIBSection(dc,in info,0,out var pixels,0,0); if(bitmap==0 || pixels==0) throw Error("Create private DIB");
            previous=SelectObject(dc,bitmap); if(previous==0 || previous==-1) throw Error("Select DIB");
            GuardOwner(hwnd);
            if(child) _=Send(hwnd,0x0317 /* WM_PRINT */, (nuint)dc,0x1e /* NONCLIENT | CLIENT | ERASEBKGND | CHILDREN */);
            else if(!PrintWindow(hwnd,dc,3 /* PW_CLIENTONLY | PW_RENDERFULLCONTENT */)) throw Error("Print private dialog client");
            if(!GdiFlush()) throw Error("Flush native drawing");
            var data=new byte[info.ImageSize]; Marshal.Copy(pixels,data,0,data.Length); return data;
        }
        finally { if(previous!=0 && previous!=-1) _=SelectObject(dc,previous); if(bitmap!=0) _=DeleteObject(bitmap); _=DeleteDC(dc); }
    }
    private static void WriteBitmap(byte[] data,int width,int height)
    {
        using var file=File.Create(Path.Combine(Evidence,"own-dialog-client.bmp")); using var b=new BinaryWriter(file);
        b.Write((ushort)0x4d42); b.Write(54+data.Length); b.Write(0); b.Write(54);
        b.Write(40); b.Write(width); b.Write(-height); b.Write((ushort)1); b.Write((ushort)32);
        b.Write(0); b.Write(data.Length); b.Write(0); b.Write(0); b.Write(0); b.Write(0); b.Write(data);
    }
    private static object InspectModules(string phase)
    {
        using var self=Process.GetCurrentProcess();
        var native=self.Modules.Cast<ProcessModule>().Select(m=>m.ModuleName).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var managed=AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetName().Name??"").Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var forbidden=new[]{"Microsoft.UI.Xaml","Windows.UI.Xaml","Microsoft.WinUI","Microsoft.WindowsAppRuntime","PresentationFramework","PresentationCore","System.Windows.Forms","WebView2"};
        Check(!native.Concat(managed).Any(n=>forbidden.Any(f=>n.Contains(f,StringComparison.OrdinalIgnoreCase))),$"{phase}: no XAML, WinUI, WPF, WinForms or embedded web modules");
        return new {phase,native,managed};
    }
    private static (uint gdi,uint user) GuiCounts()
    {
        using var self=Process.GetCurrentProcess();
        return(GetGuiResources(self.Handle,0),GetGuiResources(self.Handle,1));
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {public uint Size; public int Width,Height;public ushort Planes,Bits;public uint Compression,ImageSize;public int XPpm,YPpm;public uint Used,Important,Color;}
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetClientRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool GetWindowRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")] private static extern int MapWindowPoints(nint from,nint to,ref Rect rect,uint points);
    [DllImport("user32.dll")] private static extern bool RedrawWindow(nint hwnd,nint rect,nint region,uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindowDpiAwarenessContext(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AreDpiAwarenessContextsEqual(nint first,nint second);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process,uint which);
    [DllImport("user32.dll", SetLastError=true)] private static extern bool PrintWindow(nint hwnd,nint dc,uint flags);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError=true)] private static extern nint CreateDIBSection(nint dc,in BitmapInfo info,uint use,out nint bits,nint section,uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc,nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
