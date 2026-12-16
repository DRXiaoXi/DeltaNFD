[CmdletBinding()]
param(
    [string]$OutDir = (Join-Path $PSScriptRoot 'bin\x64'),
    [string]$VcToolsRoot = $env:FRAME_MINI_VC_TOOLS,
    [string]$SdkRoot = "${env:ProgramFiles(x86)}\Windows Kits\10",
    [string]$SdkVersion = '10.0.26100.0'
)
$ErrorActionPreference = 'Stop'
if (-not $VcToolsRoot) { $VcToolsRoot = $env:VCToolsInstallDir }
if (-not $VcToolsRoot) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path -LiteralPath $vswhere) {
        $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($vs) {
            $roots = Get-ChildItem -Directory -LiteralPath (Join-Path $vs 'VC\Tools\MSVC')
            $VcToolsRoot = ($roots | Where-Object { Test-Path (Join-Path $_.FullName 'bin\Hostx64\x64\cl.exe') } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).FullName
        }
    }
}
if (-not $VcToolsRoot) { throw 'Need VS x64 C++ build tools. Install/select an existing toolset, or specify -VcToolsRoot / FRAME_MINI_VC_TOOLS.' }
$vc = (Resolve-Path -LiteralPath $VcToolsRoot).Path
$sdk = (Resolve-Path -LiteralPath $SdkRoot).Path
$cl = (Get-Item -LiteralPath (Join-Path $vc 'bin\Hostx64\x64\cl.exe')).FullName
$link = (Get-Item -LiteralPath (Join-Path $vc 'bin\Hostx64\x64\link.exe')).FullName
$out = [IO.Path]::GetFullPath($OutDir)
[void][IO.Directory]::CreateDirectory($out)
$inc = Join-Path $sdk "Include\$SdkVersion"
$lib = (Resolve-Path -LiteralPath (Join-Path $sdk "Lib\$SdkVersion\um\x64")).Path
$obj = Join-Path $out 'FrameMini.obj'
$dll = Join-Path $out 'DeltaNFD.FrameMini.dll'
# Use named SDK libraries, not the caller's INCLUDE/LIB, CL/_CL_ or LINK/_LINK_.
# No PDB, absolute source path, manifest dependency, VCRT or app-local redistributable.
$drop = 'CL','_CL_','LINK','_LINK_','INCLUDE','LIB'; $save = @{}
foreach ($n in $drop) { $save[$n] = [Environment]::GetEnvironmentVariable($n, 'Process'); [Environment]::SetEnvironmentVariable($n, $null, 'Process') }
try {
    $compile = @('/nologo','/c','/TC','/utf-8','/O1','/Oi','/GS','/guard:cf','/Zl','/X','/W4','/WX','/Brepro',
        '/DUNICODE','/D_UNICODE','/DWIN32_LEAN_AND_MEAN','/D_WIN32_WINNT=0x0A00',('/I'+(Join-Path $vc 'include')),('/I'+(Join-Path $inc 'shared')),('/I'+(Join-Path $inc 'um')),('/I'+(Join-Path $inc 'ucrt')),('/Fo'+$obj),(Join-Path $PSScriptRoot 'FrameMini.c'))
    & $cl @compile
    if ($LASTEXITCODE -ne 0) { throw "FrameMini compile failed: $LASTEXITCODE" }
    $argsLink = @('/nologo','/dll','/machine:x64','/subsystem:windows,10.00','/entry:FrameMiniEntry','/nodefaultlib','/manifest:no','/incremental:no','/opt:ref,icf','/Brepro','/nxcompat','/dynamicbase','/highentropyva','/guard:cf','/cetcompat','/noimplib','/noexp',('/out:'+$dll),$obj)
    foreach ($name in 'kernel32','user32','gdi32','advapi32','dwmapi') { $argsLink += Join-Path $lib "$name.lib" }
    foreach ($name in 'libcmt','libvcruntime') { $argsLink += Join-Path $vc "lib\x64\$name.lib" }
    & $link @argsLink
    if ($LASTEXITCODE -ne 0) { throw "FrameMini link failed: $LASTEXITCODE" }
    $sha = [Security.Cryptography.SHA256]::Create(); $stream = [IO.File]::OpenRead($dll)
    try { $hash = ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','') }
    finally { $stream.Dispose(); $sha.Dispose() }
    Write-Output ("FrameMini x64: MSVC {0}, SDK {1}, SHA256 {2}, {3}" -f (Get-Item $cl).VersionInfo.FileVersion, $SdkVersion, $hash, $dll)
} finally { foreach ($n in $drop) { [Environment]::SetEnvironmentVariable($n, $save[$n], 'Process') } }
