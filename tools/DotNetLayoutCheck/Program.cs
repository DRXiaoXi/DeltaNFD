using System.Diagnostics;
using DeltaNFD.Backends;
using DeltaNFD.Services;

if (args.Length != 1 && !(args.Length == 2 && args[0] == "--single"))
{
    Console.Error.WriteLine("Usage: DotNetLayoutCheck <self-contained-publish-directory> | --single <runtimeconfig.json>");
    return 2;
}
var apps = new List<DotNetApp>();
if (args.Length == 2) apps.Add(new("SDK self-contained publication", Path.GetFullPath(args[1])));
else
{
    var root = Path.GetFullPath(args[0]);
    var frontendRuntimeConfig = Path.Combine(root, "DeltaNFD.runtimeconfig.json");
    if (File.Exists(frontendRuntimeConfig))
    {
        apps.Add(new("Frontend", frontendRuntimeConfig));
    }
    else
    {
        // NativeAOT frontend: no .runtimeconfig.json / .deps.json / CoreCLR runtime expected.
        var frontendExe = Path.Combine(root, "DeltaNFD.exe");
        if (!File.Exists(frontendExe) || new FileInfo(frontendExe).Length == 0)
        {
            Console.Error.WriteLine($"Missing or empty NativeAOT frontend executable: {frontendExe}");
            return 1;
        }
        foreach (var forbidden in new[] { "DeltaNFD.deps.json", "DeltaNFD.dll", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll" })
        {
            var forbiddenPath = Path.Combine(root, forbidden);
            if (File.Exists(forbiddenPath))
            {
                Console.Error.WriteLine($"NativeAOT frontend layout contains unexpected .NET managed/CoreCLR file: {forbiddenPath}");
                return 1;
            }
        }
        foreach (var winUiRequired in new[] { "DeltaNFD.pri", "App.xbf", "Microsoft.ui.xaml.dll", "Microsoft.WindowsAppRuntime.dll" })
        {
            var reqPath = Path.Combine(root, winUiRequired);
            if (!File.Exists(reqPath) || new FileInfo(reqPath).Length == 0)
            {
                Console.Error.WriteLine($"NativeAOT frontend layout missing required WinUI/WindowsAppRuntime file: {reqPath}");
                return 1;
            }
        }
        Console.WriteLine($"Frontend detected as NativeAOT standalone binary ({new FileInfo(frontendExe).Length / 1024} KiB, no .NET CoreCLR required).");
    }

    foreach (var spec in BackendModules.All.Values)
    {
        var exePath = Path.Combine(root, "Backends", spec.ExecutableName);
        var runtimeConfigPath = Path.Combine(root, "Backends", Path.ChangeExtension(spec.ExecutableName, ".runtimeconfig.json"));
        if (File.Exists(runtimeConfigPath))
        {
            apps.Add(new(spec.DisplayName, runtimeConfigPath));
        }
        else
        {
            // Native (Rust) backend: no .runtimeconfig.json or .deps.json expected; verify binary exists and is non-empty.
            if (!File.Exists(exePath) || new FileInfo(exePath).Length == 0)
            {
                Console.Error.WriteLine($"Missing or empty native backend executable: {exePath}");
                return 1;
            }
            var depsPath = Path.Combine(root, "Backends", Path.ChangeExtension(spec.ExecutableName, ".deps.json"));
            if (File.Exists(depsPath))
            {
                Console.Error.WriteLine($"Backend {spec.Id} has .deps.json without .runtimeconfig.json: {depsPath}");
                return 1;
            }
            Console.WriteLine($"{spec.DisplayName} detected as native standalone binary ({new FileInfo(exePath).Length / 1024} KiB, no .NET runtime required).");
        }
    }

    var fileUpdaterExe = Path.Combine(root, "Backends", "DeltaNFD.FileUpdater.exe");
    var fileUpdaterRuntimeConfig = Path.Combine(root, "Backends", "DeltaNFD.FileUpdater.runtimeconfig.json");
    if (File.Exists(fileUpdaterRuntimeConfig))
    {
        apps.Add(new("FileUpdater", fileUpdaterRuntimeConfig));
    }
    else
    {
        if (!File.Exists(fileUpdaterExe) || new FileInfo(fileUpdaterExe).Length == 0)
        {
            Console.Error.WriteLine($"Missing or empty native FileUpdater executable: {fileUpdaterExe}");
            return 1;
        }
        var updaterDeps = Path.Combine(root, "Backends", "DeltaNFD.FileUpdater.deps.json");
        if (File.Exists(updaterDeps))
        {
            Console.Error.WriteLine($"FileUpdater has .deps.json without .runtimeconfig.json: {updaterDeps}");
            return 1;
        }
        Console.WriteLine($"FileUpdater detected as native standalone binary ({new FileInfo(fileUpdaterExe).Length / 1024} KiB, no .NET runtime required).");
    }

    var mcpExe = Path.Combine(root, "Tools", "Mcp", "DeltaNFD.Mcp.exe");
    var mcpRuntimeConfig = Path.Combine(root, "Tools", "Mcp", "DeltaNFD.Mcp.runtimeconfig.json");
    if (File.Exists(mcpRuntimeConfig))
    {
        apps.Add(new("MCP Host", mcpRuntimeConfig));
    }
    else
    {
        if (!File.Exists(mcpExe) || new FileInfo(mcpExe).Length == 0)
        {
            Console.Error.WriteLine($"Missing or empty native MCP host executable: {mcpExe}");
            return 1;
        }
        var mcpDeps = Path.Combine(root, "Tools", "Mcp", "DeltaNFD.Mcp.deps.json");
        if (File.Exists(mcpDeps))
        {
            Console.Error.WriteLine($"MCP host has .deps.json without .runtimeconfig.json: {mcpDeps}");
            return 1;
        }
        Console.WriteLine($"MCP host detected as native standalone binary ({new FileInfo(mcpExe).Length / 1024} KiB, no .NET runtime required).");
    }
}
// Deployment validation must pass from the staged files, without borrowing an installed system runtime
// or falling back to development directories elsewhere on the build machine.
if (apps.Count > 0)
{
    var result = await DotNetEnvironmentProbe.CheckAsync(apps, []);
    Console.WriteLine(result.Summary);
    Console.WriteLine(result.Details);
    if (result.Level != DotNetCheckLevel.Complete || result.Components.Any(c => !c.Bundled)) return 1;
}
else
{
    Console.WriteLine("All frontend, backend, updater, and MCP executables are native (NativeAOT/Rust); zero CoreCLR runtime required.");
}
if (args.Length == 2) return 0;

// File checks alone cannot establish that an apphost actually starts. Run only the
// metadata entry point, with no user state and no installed runtime fallback.
var checkId = Guid.NewGuid();
var isolated = Path.Combine(Path.GetTempPath(), "DeltaNFD-layout-startup", checkId.ToString("N"));
Directory.CreateDirectory(isolated);
File.WriteAllText(Path.Combine(isolated, "isolated-test.marker"), checkId.ToString("D"));
try
{
    var publishRoot = Path.GetFullPath(args[0]);
    foreach (var spec in BackendModules.All.Values)
    {
        var exe = Path.Combine(publishRoot, "Backends", spec.ExecutableName);
        var start = new ProcessStartInfo(exe, "--describe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        start.Environment["DOTNET_ROOT"] = isolated;
        start.Environment["DOTNET_ROOT_X64"] = isolated;
        start.Environment["PATH"] = "";
        start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
        start.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolated;
        start.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = checkId.ToString("D");
        using var process = Process.Start(start) ?? throw new IOException("Cannot start " + exe);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new IOException(spec.Id + " --describe startup timed out.");
        }
        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(await output))
            throw new IOException($"{spec.Id} --describe failed (0x{process.ExitCode:X8}): {await error}");
        Console.WriteLine(spec.Id + " apphost startup passed without system .NET (--describe only).");
    }

    var updaterExe = Path.Combine(publishRoot, "Backends", "DeltaNFD.FileUpdater.exe");
    var updaterStart = new ProcessStartInfo(updaterExe, "--describe")
    {
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = Path.GetDirectoryName(updaterExe)!,
    };
    updaterStart.Environment["DOTNET_ROOT"] = isolated;
    updaterStart.Environment["DOTNET_ROOT_X64"] = isolated;
    updaterStart.Environment["PATH"] = "";
    updaterStart.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
    updaterStart.Environment["DELTANFD_BACKEND_ISOLATED_ROOT"] = isolated;
    updaterStart.Environment["DELTANFD_BACKEND_ISOLATED_ID"] = checkId.ToString("D");
    using (var updaterProc = Process.Start(updaterStart) ?? throw new IOException("Cannot start " + updaterExe))
    {
        var updaterOut = updaterProc.StandardOutput.ReadToEndAsync();
        var updaterErr = updaterProc.StandardError.ReadToEndAsync();
        try { await updaterProc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            updaterProc.Kill(entireProcessTree: true);
            await updaterProc.WaitForExitAsync();
            throw new IOException("file-updater --describe startup timed out.");
        }
        var updaterText = await updaterOut;
        if (updaterProc.ExitCode != 0 || string.IsNullOrWhiteSpace(updaterText))
            throw new IOException($"file-updater --describe failed (0x{updaterProc.ExitCode:X8}): {await updaterErr}");
        using var updaterJson = System.Text.Json.JsonDocument.Parse(updaterText);
        if (!updaterJson.RootElement.TryGetProperty("moduleId", out var moduleId) || moduleId.GetString() != "file-updater"
            || !updaterJson.RootElement.TryGetProperty("protocol", out var protocol) || !protocol.TryGetInt32(out var protocolVersion) || protocolVersion != 1)
            throw new IOException($"file-updater --describe returned unexpected metadata: {updaterText}");
        Console.WriteLine("file-updater apphost startup passed without system .NET (--describe only).");
    }

    var mcpPath = Path.Combine(publishRoot, "Tools", "Mcp", "DeltaNFD.Mcp.exe");
    if (File.Exists(mcpPath) && !File.Exists(Path.Combine(publishRoot, "Tools", "Mcp", "DeltaNFD.Mcp.runtimeconfig.json")))
    {
        var mcpStart = new ProcessStartInfo(mcpPath, "--catalog")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(mcpPath)!,
        };
        mcpStart.Environment["DOTNET_ROOT"] = isolated;
        mcpStart.Environment["DOTNET_ROOT_X64"] = isolated;
        mcpStart.Environment["PATH"] = "";
        using var mcpProc = Process.Start(mcpStart) ?? throw new IOException("Cannot start " + mcpPath);
        var mcpOut = mcpProc.StandardOutput.ReadToEndAsync();
        var mcpErr = mcpProc.StandardError.ReadToEndAsync();
        try { await mcpProc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            mcpProc.Kill(entireProcessTree: true);
            await mcpProc.WaitForExitAsync();
            throw new IOException("MCP host --catalog startup timed out.");
        }
        var catalogText = await mcpOut;
        if (mcpProc.ExitCode != 0 || string.IsNullOrWhiteSpace(catalogText) || !catalogText.TrimStart().StartsWith('['))
            throw new IOException($"MCP host --catalog failed (0x{mcpProc.ExitCode:X8}): {await mcpErr}");
        Console.WriteLine("mcp-host startup passed without system .NET (--catalog only).");
    }
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
finally { Directory.Delete(isolated, true); }
