param([Parameter(Mandatory)][string]$Eager,[Parameter(Mandatory)][string]$Final)
$ErrorActionPreference='Stop'
$q=(Resolve-Path '_buildcheck/frame-lite-20261202/qa').Path
$p=Join-Path $q 'pe';$null=New-Item -Path $p -ItemType Directory -Force
$csproj=@'
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings><LangVersion>latest</LangVersion><NuGetAudit>false</NuGetAudit><UseSharedCompilation>false</UseSharedCompilation></PropertyGroup></Project>
'@
Set-Content -LiteralPath (Join-Path $p 'reader.csproj') -Value $csproj -Encoding utf8
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'PeCheck.cs') -Destination (Join-Path $p 'PeCheck.cs') -Force
$env:DOTNET_CLI_HOME=Join-Path $q 'scratch/dhome';$env:NUGET_PACKAGES=Join-Path $q 'scratch/p';$env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_NOLOGO='true'
Push-Location $q
try{ & dotnet restore 'pe/reader.csproj' --source 'scratch/empty-feed' --disable-build-servers; if($LASTEXITCODE){exit $LASTEXITCODE}; & dotnet build 'pe/reader.csproj' -c Release --no-restore --disable-build-servers; if($LASTEXITCODE){exit $LASTEXITCODE} }finally{Pop-Location}
& dotnet (Join-Path $p 'bin/Release/net8.0/reader.dll') (Join-Path $q 'r/ShelfOnly.dll') $Eager $Final
exit $LASTEXITCODE
