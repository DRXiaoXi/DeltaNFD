param([string]$OutputDirectory = $PSScriptRoot)
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$manifest = Join-Path $dir "app.manifest"
$icon = Join-Path $dir "app.ico"
$out = Join-Path $OutputDirectory "XiaoXiDeltaGC.exe"
$sources = @(
    "Models.cs",
    "ReportExporter.cs",
    "UiKit.cs",
    "UiSummaryBuilder.cs",
    "LogDiscovery.cs",
    "GcLogParser.cs",
    "PeriodicStutterAnalyzer.cs",
    "DiagnosticsEngine.cs",
    "AgentPromptBuilder.cs",
    "LiveLogTailer.cs",
    "GcChartControl.cs",
    "TelemetryCharts.cs",
    "OverviewView.cs",
    "StutterView.cs",
    "MetricsView.cs",
    "SystemAiView.cs",
    "FloatingHudForm.cs",
    "AppUpdater.cs",
    "AgentApiServer.cs",
    "MainForm.cs",
    "Program.cs"
) | ForEach-Object { Join-Path $dir $_ }

& $csc /nologo /target:winexe /optimize+ /platform:x64 /langversion:5 /codepage:65001 /utf8output `
    /win32manifest:"$manifest" `
    /win32icon:"$icon" `
    /reference:System.dll `
    /reference:System.Core.dll `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    /reference:System.IO.Compression.dll `
    /reference:System.IO.Compression.FileSystem.dll `
    /reference:System.Web.Extensions.dll `
    /out:"$out" $sources

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

$fi = Get-Item $out
Write-Host ("Built successfully: {0} ({1:N0} bytes)" -f $fi.FullName, $fi.Length)
