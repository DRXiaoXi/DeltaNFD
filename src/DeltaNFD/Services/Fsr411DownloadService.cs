using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DeltaNFD.Services;

/// <summary>FSR 4.1.1 官方签名文件的显式下载、验证和原子落盘服务。</summary>
internal static class Fsr411DownloadService
{
    internal const string ExpectedHash = "D0DCCCC74A43C44BA435B7A369B456E0970D8A4464E4BD683119B374F2C9FB46";
    internal const long ExpectedSize = 28_761_864;
    internal const string ExpectedVersion = "4.1.1.2740";
    internal const string SdkVersion = "2.3.0";
    internal const string FileName = "amd_fidelityfx_upscaler_dx12.dll";
    internal const string ZipMember = "Samples/Upscalers/FidelityFX_FSR/dx12/x64/Release/amd_fidelityfx_upscaler_dx12.dll";

    private const string Primary = "https://raw.githubusercontent.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/60f4ea81909200d8542eca14dccb2628b763a9a3/Kits/FidelityFX/signedbin/amd_fidelityfx_upscaler_dx12.dll";
    private const string Blob = "https://api.github.com/repos/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/git/blobs/199de3a500a1d153b7e73fa5ca0adbd2a4ac1229";
    private const string Prebuilt = "https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/releases/download/v2.3.0/FidelityFX-Samples-v2.3.0-prebuilt.zip";

    private static readonly HttpClient Client = CreateClient();
    internal static string PreferredPath => Path.Combine(AppContext.BaseDirectory, "fsr", "4.1.1 官方签名", FileName);
    internal static string FallbackPath => Path.Combine(AppDataPaths.Root, "fsr", "4.1.1 官方签名", FileName);

    internal sealed record Verification(bool Success, string Message, string Hash, string Version, bool Signed)
    {
        internal string Summary => Success
            ? $"AMD Authenticode 已通过 · 文件版本 {Version} · SHA-256 {Hash}"
            : Message;
    }

    internal sealed record DownloadResult(string Path, string Source, Verification Verification);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DeltaNFD-FSR4/Alpha0.97-RC2");
        return client;
    }

    internal static Verification Verify(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                return new(false, "FSR DLL 不存在。", "", "", false);
            var info = new FileInfo(path);
            if (info.Length != ExpectedSize)
                return new(false, $"FSR DLL 大小不符，应为 {ExpectedSize:N0} 字节。", "", "", false);
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            if (!hash.Equals(ExpectedHash, StringComparison.OrdinalIgnoreCase))
                return new(false, "FSR DLL SHA-256 不匹配，已拒绝该文件。", hash, "", false);
            var version = FileVersionInfo.GetVersionInfo(path).FileVersion?.Trim() ?? "";
            if (!version.Equals(ExpectedVersion, StringComparison.OrdinalIgnoreCase))
                return new(false, $"FSR DLL 文件版本不符，应为 {ExpectedVersion}。", hash, version, false);
            if (!VerifyAuthenticode(path, out var signer))
                return new(false, "Windows 未确认该 FSR DLL 的有效 Authenticode 签名。", hash, version, false);
            if (!signer.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) &&
                !signer.Contains("AMD", StringComparison.OrdinalIgnoreCase))
                return new(false, $"FSR DLL 签名者不是 AMD，实际为 {signer}。", hash, version, false);
            return new(true, "验证通过。", hash, version, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(false, "FSR DLL 校验失败 · " + ex.Message, "", "", false);
        }
    }

    internal static Task<DownloadResult> DownloadAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => DownloadFromSourcesAsync(Client, ChooseWritableTarget, TimeSpan.FromMinutes(10), progress, cancellationToken);

    internal static async Task<DownloadResult> DownloadFromSourcesAsync(HttpClient client, Func<string> chooseTarget,
        TimeSpan timeout, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var target = chooseTarget();
        var failures = new List<string>();
        foreach (var (url, name) in new[] { (Primary, "AMD 固定提交直链"), (Blob, "GitHub API"), (Prebuilt, "AMD 官方预编译 ZIP") })
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Same directory as the destination, including when the chosen drive differs from TEMP.
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(timeout);
            try
            {
                progress?.Report($"正在从{name}下载…");
                if (url == Prebuilt) await DownloadZipMemberAsync(client, url, temp, attempt.Token).ConfigureAwait(false);
                else await DownloadFileAsync(client, url, temp, url == Blob, attempt.Token).ConfigureAwait(false);
                var verification = Verify(temp);
                if (!verification.Success) throw new InvalidDataException(verification.Message);
                attempt.Token.ThrowIfCancellationRequested();
                File.Move(temp, target, true);
                var final = Verify(target);
                if (!final.Success) throw new InvalidDataException("落盘后的 FSR DLL 未通过复核 · " + final.Message);
                progress?.Report("FSR 4.1.1 官签 DLL 已保存并验证。");
                return new(target, name, final);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { failures.Add(name + "：下载超时"); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { failures.Add($"{name}：{ex.Message}"); }
            finally { try { File.Delete(temp); } catch { } }
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException("FSR 4.1.1 下载失败。" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    private static string ChooseWritableTarget()
    {
        try
        {
            var directory = Path.GetDirectoryName(PreferredPath)!;
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".write-test-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe)) { }
            File.Delete(probe);
            return PreferredPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FallbackPath)!);
            return FallbackPath;
        }
    }

    private static async Task DownloadFileAsync(HttpClient client, string url, string path, bool githubBlob, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (githubBlob) request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
        var buffer = new byte[128 * 1024];
        long received = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            received += count;
            if (received > ExpectedSize) throw new InvalidDataException("下载内容超过官签 DLL 大小。");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DownloadZipMemberAsync(HttpClient client, string url, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        // ZipArchive buffers a non-seekable HTTP stream in memory. Spool the SDK to disk instead.
        await using var zip = new FileStream(path + ".zip", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await input.CopyToAsync(zip, cancellationToken).ConfigureAwait(false);
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var entry = archive.GetEntry(ZipMember) ?? archive.Entries.FirstOrDefault(e => e.FullName.EndsWith('/' + FileName, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("官方预编译 ZIP 中未找到 FSR 4.1.1 DLL。");
        if (entry.Length != ExpectedSize) throw new InvalidDataException("压缩包中的 DLL 大小不符。");
        await using var source = entry.Open();
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
        await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool VerifyAuthenticode(string path, out string signer)
    {
        signer = "";
        if (!OperatingSystem.IsWindows()) return false;
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1, File = pointer, Flags = 0x1000 };
            var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
            if (WinVerifyTrust(new(-1), ref action, ref data) != 0) return false;
#pragma warning disable SYSLIB0057
            using var certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            using var cert = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            signer = cert.GetNameInfo(X509NameType.SimpleName, false);
            return !string.IsNullOrWhiteSpace(signer);
        }
        catch { return false; }
        finally { Marshal.DestroyStructure<TrustFile>(pointer); Marshal.FreeHGlobal(pointer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct TrustFile
    { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr Handle, Subject; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustData
    { public uint Size; public IntPtr Policy, Sip; public uint Ui, Revocation, Choice; public IntPtr File; public uint State; public IntPtr StateData, Url; public uint Flags, Context; public IntPtr SignatureSettings; }
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
}
