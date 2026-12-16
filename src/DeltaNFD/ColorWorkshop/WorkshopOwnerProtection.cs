using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DeltaNFD.ColorWorkshop;

internal interface IWorkshopOwnerProtection
{
    byte[] Protect(byte[] bytes, byte[] entropy);
    byte[] Unprotect(byte[] bytes, byte[] entropy);
}

// DPAPI's default is CurrentUser. No CRYPTPROTECT_LOCAL_MACHINE, persisted password, COM prompt
// or plaintext fallback. The encrypted envelope binds the exact canonical origin+path as entropy.
internal sealed class WorkshopOwnerProtection : IWorkshopOwnerProtection
{
    public byte[] Protect(byte[] bytes, byte[] entropy) => Transform(bytes, entropy, protect: true);
    public byte[] Unprotect(byte[] bytes, byte[] entropy) => Transform(bytes, entropy, protect: false);
    private static byte[] Transform(byte[] bytes, byte[] entropy, bool protect)
    {
        if (!OperatingSystem.IsWindows() || bytes.Length is <= 0 or > WorkshopOwnerStore.EnvelopeCap || entropy.Length != 32)
            throw new InvalidDataException("系统用户级保护不可用，未使用明文保存归属收据。");
        var inputHandle = default(GCHandle); var entropyHandle = default(GCHandle); var result = default(Blob);
        try
        {
            inputHandle = GCHandle.Alloc(bytes, GCHandleType.Pinned); entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
            var input = new Blob(bytes.Length, inputHandle.AddrOfPinnedObject()); var salt = new Blob(entropy.Length, entropyHandle.AddrOfPinnedObject());
            const int UiForbidden = 1;
            bool ok = protect ? CryptProtectData(ref input, null, ref salt, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result) :
                CryptUnprotectData(ref input, IntPtr.Zero, ref salt, IntPtr.Zero, IntPtr.Zero, UiForbidden, out result);
            if (!ok || result.Data == IntPtr.Zero || result.Length is <= 0 or > WorkshopOwnerStore.EnvelopeCap)
                throw new InvalidDataException("系统未能保护或验证归属收据。请使用保存它的 Windows 账户，原文件已保留。");
            var buffer = new byte[result.Length]; Marshal.Copy(result.Data, buffer, 0, buffer.Length); return buffer;
        }
        finally
        {
            if (result.Data != IntPtr.Zero)
            {
                try
                {
                    if (!protect && result.Length is > 0 and <= WorkshopOwnerStore.EnvelopeCap)
                    {
                        var zeros = new byte[4096];
                        for (int p = 0; p < result.Length; p += zeros.Length) Marshal.Copy(zeros, 0, IntPtr.Add(result.Data, p), Math.Min(zeros.Length, result.Length - p));
                    }
                }
                finally { _ = LocalFree(result.Data); }
            }
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (inputHandle.IsAllocated) inputHandle.Free();
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct Blob(int length, IntPtr data) { public int Length = length; public IntPtr Data = data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern IntPtr LocalFree(IntPtr memory);
}
