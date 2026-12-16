# ============================================================
#  T5 self-contained publish layout (isolated output dir only; no installer, no upload)
#
#  Default mode: Slim .NET 10 NativeAOT frontend + 7 Rust native backends +
#                Rust MCP host + Microsoft-CDN on-demand runtimes (~96 MB, ~200 files).
#  Optional full offline mode: pass -IncludeBundledRuntimes true.
#
#  Output (default <repo>/_buildcheck/t5/publish):
#    DeltaNFD.exe                                frontend (WinUI + .NET 10 NativeAOT + WindowsAppSDK)
#    Backends/                                  seven native Rust backends (zero CoreCLR)
#    Tools/Mcp/DeltaNFD.Mcp.exe                 native Rust MCP host
#    Assets/...                                  TweakDb / UpdateConfig / background / (optional offline runtimes)
#
#  Usage:
#    powershell -NoProfile -ExecutionPolicy Bypass -File installer\publish-selfcontained.ps1
#    powershell -NoProfile -ExecutionPolicy Bypass -File installer\publish-selfcontained.ps1 -IncludeBundledRuntimes true
# ============================================================
[CmdletBinding()]
param(
    [string]$OutDir = "_buildcheck/t5/publish",
    [string]$Configuration = "Release",
    [string]$ArtifactsRoot = "_buildcheck/t5/publish-artifacts",
    [switch]$SkipFrontendBuild,
    [ValidateSet('true','false')][string]$RuntimeUiEnabled = 'true',
    [ValidateSet('true','false')][string]$PublishAot = 'true',
    [ValidateSet('true','false')][string]$IncludeBundledRuntimes = 'false',
    [ValidateSet('true','false')][string]$CargoOffline = 'true',
    [switch]$CleanStaging
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$frontendProject = Join-Path $repo "src/DeltaNFD/DeltaNFD.csproj"
& (Join-Path $repo 'tools/Check-DeploymentScript.ps1') -ScriptPath (Join-Path $PSScriptRoot 'DeploymentControl.ps1')
# 调用同会话 PowerShell 脚本时 $LASTEXITCODE 可能是上一次原生命令的旧值（新进程里还是 $null），
# 不能用它判断脚本结果；$? 才反映刚才这条命令是否成功（脚本内 exit 非零时为 False）。
if (-not $?) { throw 'Installer deployment script validation failed before build.' }
$out = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($OutDir)) { $OutDir } else { Join-Path $repo $OutDir }))
if (Test-Path -LiteralPath $out) { throw "Output must be a new directory: $out" }
$componentLayout = $out + '.components-' + [Guid]::NewGuid().ToString('N')
$artifacts = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($ArtifactsRoot)) { $ArtifactsRoot } else { Join-Path $repo $ArtifactsRoot }))
$frontendArtifacts = Join-Path $artifacts "frontend"

$layoutLabel = if ($IncludeBundledRuntimes -eq 'true') { 'offline-full' } else { 'slim-online-runtimes' }
$frontendLabel = if ($PublishAot -eq 'true') { 'NativeAOT' } else { 'self-contained .NET' }
Write-Host "Publishing DeltaNFD layout ($frontendLabel, $layoutLabel)..."

Write-Host "[1/3] Build frontend (produces xbf/pri and native backend binaries)..."
if (-not $SkipFrontendBuild) {
    dotnet build $frontendProject -c $Configuration -p:Platform=x64 -m:1 -nr:false `
        -p:UseArtifactsOutput=true "-p:ArtifactsPath=$frontendArtifacts" -p:NuGetAudit=false `
        "-p:RuntimeUiEnabled=$RuntimeUiEnabled" "-p:PublishAot=$PublishAot" `
        "-p:IncludeBundledRuntimes=$IncludeBundledRuntimes" "-p:CargoOffline=$CargoOffline"
    if ($LASTEXITCODE -ne 0) { throw "frontend build failed (exit=$LASTEXITCODE)" }
}

Write-Host "[2/3] Publish isolated self-contained components (frontend + 7 backends + MCP)..."
dotnet publish $frontendProject -c $Configuration -r win-x64 --self-contained true -p:Platform=x64 -m:1 -nr:false `
    -p:UseArtifactsOutput=true "-p:ArtifactsPath=$frontendArtifacts" `
    "-p:PublishComponentsArtifactsPath=$artifacts/components" `
    -p:PublishSelfContainedComponents=true -p:NuGetAudit=false `
    "-p:RuntimeUiEnabled=$RuntimeUiEnabled" "-p:PublishAot=$PublishAot" `
    "-p:IncludeBundledRuntimes=$IncludeBundledRuntimes" "-p:CargoOffline=$CargoOffline" -o $componentLayout
if ($LASTEXITCODE -ne 0) { throw "publish failed (exit=$LASTEXITCODE)" }

# WinUI3 unpackaged publish is known to drop .xbf and pri in some SDK paths; ensure they are staged at root.
Write-Host "[3/3] Verify/copy WinUI resources (xbf + pri)..."
$buildOut = Join-Path $frontendArtifacts ("bin/DeltaNFD/" + $Configuration.ToLower() + "_win-x64")
if (Test-Path -LiteralPath $buildOut) {
    robocopy $buildOut $componentLayout *.xbf DeltaNFD.pri /S /NFL /NDL /NJH /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copy WinUI resources failed (robocopy exit=$LASTEXITCODE)" }
} elseif (-not (Test-Path -LiteralPath (Join-Path $componentLayout 'App.xbf'))) {
    throw "frontend build output not found and App.xbf missing from publish layout: $buildOut"
}

# Merge component backends into one Backends/ folder and copy frontend payload.
& (Join-Path $PSScriptRoot 'merge-shared-backends.ps1') -SourceLayout $componentLayout -Destination (Join-Path $out 'Backends')
robocopy $componentLayout $out /E /NFL /NDL /NJH /NP /XD (Join-Path $componentLayout 'Backends') (Join-Path $componentLayout 'OfflineHelper') | Out-Null
if ($LASTEXITCODE -ge 8) { throw "copy frontend payload failed (robocopy exit=$LASTEXITCODE)" }

$required = @(
    "DeltaNFD.exe",
    "DeltaNFD.pri",
    "App.xbf",
    "MainWindow.xbf",
    "Backends/DeltaNFD.Backend.Ace.exe",
    "Backends/DeltaNFD.Backend.Gpu.exe",
    "Backends/DeltaNFD.Backend.Runtime.exe",
    "Backends/DeltaNFD.Backend.SystemMaintenance.exe",
    "Backends/DeltaNFD.Backend.CpuFrame.exe",
    "Backends/DeltaNFD.Backend.Procman.exe",
    "Backends/DeltaNFD.FileUpdater.exe",
    "Backends/DeploymentControl.ps1",
    "Tools/DeploymentControl.ps1",
    "Tools/Mcp/DeltaNFD.Mcp.exe",
    "Assets/UpdateConfig.json",
    "Assets/NoPowerSave-Scheme.pow",
    "Assets/TweakDb/RegistryTweaks.json"
)
if ($IncludeBundledRuntimes -eq 'true') {
    $required += @(
        "Assets/Vc14Baseline14.44/vc_redist.x64.exe",
        "Assets/Vc14Baseline14.44/vc_redist.x86.exe",
        "Assets/Vc14Baseline14.52/vc_redist.x64.exe",
        "Assets/Vc14Baseline14.52/vc_redist.x86.exe",
        "Assets/RuntimeHighFps/Installer.cmd",
        "Assets/RuntimeHighFps/payload_manifest_sha256.csv"
    )
}
$missing = @()
foreach ($relative in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $out $relative))) { $missing += $relative }
}
if ($missing.Count -gt 0) { throw ("publish layout missing: " + ($missing -join ", ")) }

$bgFiles = @(Get-ChildItem -LiteralPath (Join-Path $out 'Assets') -Filter 'background.*' -File -ErrorAction SilentlyContinue)
if ($bgFiles.Count -lt 1) { throw 'publish layout missing required bundled background image (Assets/background.*)' }

if ($PublishAot -eq 'true') {
    $leakedPdbs = @(Get-ChildItem -LiteralPath $out -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue)
    if ($leakedPdbs.Count -gt 0) { throw ('NativeAOT slim layout must not contain .pdb files: ' + ($leakedPdbs[0].FullName)) }
    foreach ($forbidden in @('DeltaNFD.dll', 'DeltaNFD.deps.json', 'DeltaNFD.runtimeconfig.json', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'onnxruntime.dll', 'DirectML.dll', 'WindowsAppSdk.AppxDeploymentExtensions.Desktop.dll')) {
        if (Test-Path -LiteralPath (Join-Path $out $forbidden)) { throw ('NativeAOT slim layout contains unexpected file: ' + $forbidden) }
    }
}

foreach ($retired in @('Assets/DotNetRepair', 'Assets/VCRedistRepair', 'Assets/Vc14Baseline14.42', 'Assets/Vc14FileRepair14.42', 'Assets/Vc14Baseline14.51', 'Assets/Vc14FileRepair14.51', 'Assets/VCRedist2015-2022-x64.exe', 'Assets/VCRedist2015-2022-x86.exe', 'Assets/VCRedistRepair.exe')) {
    if (Test-Path -LiteralPath (Join-Path $out $retired)) { throw ('Retired repair payload found: ' + $retired) }
}

$offlineRuntimeDirs = @(
    'Assets/Vc14Baseline14.44',
    'Assets/Vc14Baseline14.52',
    'Assets/Vc14FileRepair14.44',
    'Assets/Vc14FileRepair14.52',
    'Assets/Vc14OwnershipOriginals',
    'Assets/RuntimeHighFps',
    'Assets/RuntimeCppOfficial',
    'Assets/DirectXRepair'
)
if ($IncludeBundledRuntimes -eq 'true') {
    $highFpsRoot = [IO.Path]::GetFullPath((Join-Path $out 'Assets/RuntimeHighFps'))
    $highFpsPrefix = $highFpsRoot + [IO.Path]::DirectorySeparatorChar
    $highFpsRows = @(Import-Csv -LiteralPath (Join-Path $highFpsRoot 'payload_manifest_sha256.csv'))
    if ($highFpsRows.Count -ne 375) { throw 'Auxiliary payload manifest must contain 375 files' }
    foreach ($year in @('2005', '2008', '2010', '2012', '2013', '2022', '2026')) {
        if (Test-Path -LiteralPath (Join-Path $highFpsRoot $year)) { throw 'Excluded AIO v14 payload found' }
    }
    foreach ($entry in $highFpsRows) {
        $file = [IO.Path]::GetFullPath((Join-Path $highFpsRoot $entry.relative_path))
        if (-not $file.StartsWith($highFpsPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'High-FPS payload path escaped its root' }
        if (-not (Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -ne [long]$entry.size_bytes) {
            throw ('High-FPS payload missing or incomplete: ' + $entry.relative_path)
        }
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256) { throw ('High-FPS payload hash mismatch: ' + $entry.relative_path) }
    }

    $officialCatalog = Get-Content -LiteralPath (Join-Path $repo 'src/DeltaNFD.Execution/Execution/AlphaRestore/RuntimeCppOfficial.catalog.json') -Raw | ConvertFrom-Json
    $fileRepairCatalogs = @(
        @{ Version = '14.44'; Directory = 'Assets/Vc14FileRepair14.44'; Catalog = 'src/DeltaNFD.Execution/Execution/Vc14FileRepair14.44.catalog.json' },
        @{ Version = '14.52'; Directory = 'Assets/Vc14FileRepair14.52'; Catalog = 'src/DeltaNFD.Execution/Execution/Vc14FileRepair14.52.catalog.json' }
    )
    $ownershipCatalog = @(Get-Content -LiteralPath (Join-Path $repo 'src/DeltaNFD.Execution/Execution/Vc14OwnershipOriginals.catalog.json') -Raw | ConvertFrom-Json)
    if ($ownershipCatalog.Count -ne 1) { throw 'Expected the pinned historical ownership original' }
    foreach ($entry in $ownershipCatalog) {
        $path = Join-Path $out ('Assets/Vc14OwnershipOriginals/' + $entry.File)
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $entry.Bytes -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Sha256) {
            throw ('Historical ownership original missing/hash mismatch; run tools/prepare-vc14-ownership.ps1: ' + $entry.File)
        }
    }
    foreach ($catalogInfo in $fileRepairCatalogs) {
        $fileRepairCatalog = Get-Content -LiteralPath (Join-Path $repo $catalogInfo.Catalog) -Raw | ConvertFrom-Json
        if ($fileRepairCatalog.Count -ne 4) { throw ('Expected four pinned ' + $catalogInfo.Version + ' MSI/CAB packages') }
        foreach ($package in $fileRepairCatalog) {
            foreach ($source in $package.Files) {
                $path = Join-Path $out ($catalogInfo.Directory + '/' + $source.Path)
                if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $source.Bytes -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $source.Sha256) {
                    throw ($catalogInfo.Version + ' forced-file source hash mismatch: ' + $source.Path)
                }
            }
        }
    }
    $directXCatalog = Get-Content -LiteralPath (Join-Path $repo 'src/DeltaNFD.Execution/Execution/NonCppRuntime.catalog.json') -Raw | ConvertFrom-Json
    foreach ($entry in @($directXCatalog.Files | Where-Object { -not $_.OsManaged })) {
        $path = Join-Path $out ('Assets/DirectXRepair/' + $entry.RelativePath)
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $entry.Length -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Sha256) {
            throw ('DirectX source missing/hash mismatch: ' + $entry.RelativePath)
        }
    }
    if ($officialCatalog.Count -ne 10) { throw 'Expected ten Microsoft C++ originals' }
    foreach ($officialPackage in $officialCatalog) {
        foreach ($officialFile in $officialPackage.Files) {
            $path = Join-Path $out ('Assets/RuntimeCppOfficial/' + $officialFile.Path)
            if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $officialFile.Bytes -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $officialFile.Sha256) {
                throw ('Microsoft original or original source hash mismatch: ' + $officialFile.Path)
            }
        }
    }
} else {
    foreach ($heavyDir in $offlineRuntimeDirs) {
        if (Test-Path -LiteralPath (Join-Path $out $heavyDir)) {
            throw ('Slim layout must not bundle offline runtime directory: ' + $heavyDir)
        }
    }
    Write-Host "Slim mode verified: 0 offline runtime bundles included (VC++/DirectX fetched on demand from verified Microsoft URLs)."
}

Write-Host "Validate actual runtime files and native apphost startup in the final layout..."
dotnet build (Join-Path $repo 'tools/DotNetLayoutCheck/DotNetLayoutCheck.csproj') -c Release -m:1 -nr:false `
    -p:Platform=x64 -p:PublishAot=false -p:UseSharedCompilation=false -p:NuGetAudit=false -p:UseArtifactsOutput=true "-p:ArtifactsPath=$artifacts/layout-check"
if ($LASTEXITCODE -ne 0) { throw 'Build-only runtime layout checker failed to build.' }
& (Join-Path $artifacts 'layout-check/bin/DotNetLayoutCheck/release/DotNetLayoutCheck.exe') $out
if ($LASTEXITCODE -ne 0) { throw "Published layout dependency check failed; installer generation is blocked." }

& (Join-Path $repo 'tools/Check-DeploymentScript.ps1') -ScriptPath (Join-Path $out 'Tools/DeploymentControl.ps1')
if (-not $?) { throw 'Published deployment script is not compatible with Windows PowerShell 5.1.' }
if ((Get-FileHash -LiteralPath (Join-Path $out 'Tools/DeploymentControl.ps1')).Hash -ne (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'DeploymentControl.ps1')).Hash) { throw 'Published and installer-embedded deployment scripts differ.' }
$pythonExe = (Get-Command python, python3, py -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $pythonExe) {
    $pythonExe = Get-ChildItem "$env:LOCALAPPDATA\Programs\Python\Python*\python.exe", "C:\Python*\python.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $pythonExe) { throw 'Python 3 is required for driver_payloads.py layout audit.' }
& $pythonExe (Join-Path $repo 'tools/driver_payloads.py') audit-layout --root $repo --layout $out
if ($LASTEXITCODE -ne 0) { throw 'Vendor driver redistribution/security boundary rejected the installer layout.' }

if ($CleanStaging -and (Test-Path -LiteralPath $componentLayout)) {
    Remove-Item -LiteralPath $componentLayout -Recurse -Force -ErrorAction SilentlyContinue
}

$allFiles = @(Get-ChildItem -LiteralPath $out -Recurse -File)
$totalBytes = ($allFiles | Measure-Object -Property Length -Sum).Sum
$totalMb = [Math]::Round($totalBytes / 1MB, 2)
Write-Host ("Publish layout complete: {0} ({1} files, {2} MB, {3} / {4})" -f $out, $allFiles.Count, $totalMb, $frontendLabel, $layoutLabel)
