using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DeltaNFD.Updates;
using Xunit;

namespace DeltaNFD.UnitTests;

public sealed class RustFileUpdaterE2ETests
{
    private static string ResolveUpdaterExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "rust-backends", "target", "release", "delta-file-updater.exe");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("delta-file-updater.exe not built yet.");
    }

    [Fact]
    public void Describe_WorksWithoutDotNetRuntime_AndMatchesProtocolV1()
    {
        var exe = ResolveUpdaterExe();
        var psi = new ProcessStartInfo(exe, "--describe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["DOTNET_ROOT"] = "";
        psi.Environment["DOTNET_ROOT_X64"] = "";
        psi.Environment["PATH"] = "";

        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd().Trim();
        Assert.True(proc.WaitForExit(10_000));
        Assert.Equal(0, proc.ExitCode);
        Assert.Equal("{\"moduleId\":\"file-updater\",\"protocol\":1}", stdout);
    }

    [Fact]
    public void InvalidArgs_ReturnsExitCode2()
    {
        var exe = ResolveUpdaterExe();
        var psi = new ProcessStartInfo(exe, "--invalid")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        Assert.True(proc.WaitForExit(10_000));
        Assert.Equal(2, proc.ExitCode);
    }

    [Fact]
    public void FileUpdateRules_AcceptsNativeRustBackendManifestWithoutDotNetCompanions()
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("rust-binary")));
        FileUpdateEntry Make(string path) => new()
        {
            Path = path,
            SizeBytes = 11,
            Sha256 = hash,
            DownloadSize = 11,
            DownloadSha256 = hash,
            Compression = "none",
            Urls = ["https://deltaxiaoxi.xin/updates/test"],
        };

        var manifest = new FileUpdateManifest
        {
            SchemaVersion = 1,
            Version = "0.9602.0",
            DisplayVersion = "Alpha0.96-RC2",
            Channel = "alpha",
            Files =
            [
                Make("DeltaNFD.exe"),
                Make("DeltaNFD.dll"),
                Make("DeltaNFD.deps.json"),
                Make("DeltaNFD.runtimeconfig.json"),
                Make("DeltaNFD.Shared.dll"),
                Make("DeltaNFD.Contracts.dll"),
                Make("DeltaNFD.UpdateCore.dll"),
                Make("DeltaNFD.pri"),
                Make("Tools/DeploymentControl.ps1"),
                Make("Backends/DeltaNFD.FileUpdater.exe"),
                Make("Backends/DeltaNFD.Backend.Ace.exe"),
                Make("Backends/DeltaNFD.Backend.Gpu.exe"),
                Make("Backends/DeltaNFD.Backend.Runtime.exe"),
                Make("Backends/DeltaNFD.Backend.SystemMaintenance.exe"),
                Make("Backends/DeltaNFD.Backend.CpuFrame.exe"),
                Make("Backends/DeltaNFD.Backend.Procman.exe"),
            ],
        };

        FileUpdateRules.Validate(manifest, requireProduct: true);

        // Removing any backend exe must still be rejected.
        manifest.Files.RemoveAt(manifest.Files.Count - 1);
        Assert.Throws<InvalidDataException>(() => FileUpdateRules.Validate(manifest, requireProduct: true));
    }

    [Fact]
    public void FileUpdateRules_AcceptsNativeAotUiManifestWithoutManagedDlls()
    {
        var hash = new string('B', 64);
        FileUpdateEntry Make(string path) => new()
        {
            Path = path,
            SizeBytes = 11,
            Sha256 = hash,
            DownloadSize = 11,
            DownloadSha256 = hash,
            Compression = "none",
            Urls = ["https://deltaxiaoxi.xin/updates/test"],
        };

        var manifest = new FileUpdateManifest
        {
            SchemaVersion = 1,
            Version = "0.9602.0",
            DisplayVersion = "Alpha0.96-RC2",
            Channel = "alpha",
            Files =
            [
                Make("DeltaNFD.exe"),
                Make("DeltaNFD.pri"),
                Make("Tools/DeploymentControl.ps1"),
                Make("Backends/DeltaNFD.FileUpdater.exe"),
                Make("Backends/DeltaNFD.Backend.Ace.exe"),
                Make("Backends/DeltaNFD.Backend.Gpu.exe"),
                Make("Backends/DeltaNFD.Backend.Runtime.exe"),
                Make("Backends/DeltaNFD.Backend.SystemMaintenance.exe"),
                Make("Backends/DeltaNFD.Backend.CpuFrame.exe"),
                Make("Backends/DeltaNFD.Backend.Procman.exe"),
            ],
        };

        FileUpdateRules.Validate(manifest, requireProduct: true);

        // Removing DeltaNFD.pri must still be rejected.
        manifest.Files.RemoveAt(1);
        Assert.Throws<InvalidDataException>(() => FileUpdateRules.Validate(manifest, requireProduct: true));
    }

    [Fact]
    public void AgentCatalogAndJsonContexts_LoadAndValidateAllPublicActions()
    {
        var actions = DeltaNFD.AgentBridge.AgentCatalog.Actions;
        Assert.True(actions.Count >= 100, $"Expected >= 100 MCP actions, got {actions.Count}");
        var validated = DeltaNFD.AgentBridge.AgentCatalog.Validate("system.advanced.apply",
            System.Text.Json.JsonDocument.Parse("{\"groupId\":\"test\"}").RootElement);
        Assert.Equal("test", validated.GetProperty("groupId").GetString());
        var roundTrip = DeltaNFD.Backends.BackendJson.Deserialize<DeltaNFD.Services.OperationResult>(
            System.Text.Json.JsonDocument.Parse(
                DeltaNFD.Backends.BackendJson.Serialize(DeltaNFD.Services.OperationResult.Ok("aot-ok"))).RootElement);
        Assert.True(roundTrip.Success);
        Assert.Equal("aot-ok", roundTrip.Message);
    }
}
