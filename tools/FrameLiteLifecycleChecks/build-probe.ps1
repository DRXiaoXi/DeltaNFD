param([ValidatePattern('^[a-z0-9-]{1,32}$')][string]$Label='baseline-1',[switch]$Linked)
$ErrorActionPreference='Stop'; $PSNativeCommandUseErrorActionPreference=$false
$tool=Get-Item -LiteralPath $PSScriptRoot
$w=$tool.Parent.Parent.Parent.Parent.FullName; $q=[IO.Path]::GetFullPath((Join-Path $w '_buildcheck/frame-lite-20261202/qa')); $fallback=(Resolve-Path (Join-Path $w '_buildcheck/desk-p2/visual/p')).Path
if(-not $tool.FullName.EndsWith('\_br222\s\tools\FrameLiteLifecycleChecks') -or -not $q.EndsWith('\_buildcheck\frame-lite-20261202\qa')){throw 'QA roots'}
$env:PYTHONDONTWRITEBYTECODE='1'; $how=@('prepare');if($Linked){$how+='--linked'};& python -B (Join-Path $tool 'prepare_probe.py') @how; if($LASTEXITCODE){exit $LASTEXITCODE}
$s=Join-Path $q scratch; foreach($n in 'tmp','dhome','http','nugtmp','plugins','empty-feed','p','appdata','localappdata'){[void](New-Item -ItemType Directory -Force (Join-Path $s $n))}; $e=Join-Path $q logs;[void](New-Item -ItemType Directory -Force $e)
$env:DOTNET_CLI_HOME=Join-Path $s dhome;$env:TEMP=Join-Path $s tmp;$env:TMP=$env:TEMP;$env:NUGET_PACKAGES=Join-Path $s p;$env:NUGET_HTTP_CACHE_PATH=Join-Path $s http;$env:NUGET_SCRATCH=Join-Path $s nugtmp;$env:NUGET_PLUGINS_CACHE_PATH=Join-Path $s plugins;$env:APPDATA=Join-Path $s appdata;$env:LOCALAPPDATA=Join-Path $s localappdata
if($Linked){$fallback=(Resolve-Path (Join-Path $env:USERPROFILE '.nuget/packages')).Path}; $env:DOTNET_NOLOGO='true';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='true';$env:DOTNET_CLI_TELEMETRY_OPTOUT='true';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false';$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='true';$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false';$env:MSBUILDDISABLENODEREUSE='1';$env:DOTNET_CLI_UI_LANGUAGE='en-US'
Push-Location $q
try {
  $log=Join-Path $e "$Label.log"; if(Test-Path -LiteralPath $log){throw 'use a fresh log label'}
  & dotnet restore 'f/ShelfOnly.csproj' --source (Join-Path $s empty-feed) --packages $env:NUGET_PACKAGES "-p:RestoreFallbackFolders=$fallback" -p:NuGetAudit=false --disable-build-servers *> $log; if($LASTEXITCODE){exit $LASTEXITCODE}
  & dotnet build 'f/ShelfOnly.csproj' --no-restore -c Release --disable-build-servers -m:1 -p:BuildInParallel=false -p:UseSharedCompilation=false *>> $log; if($LASTEXITCODE){exit $LASTEXITCODE}
  if($Linked){
    & dotnet restore 'worker/FrameLifeBackend.csproj' --source (Join-Path $s empty-feed) --packages $env:NUGET_PACKAGES "-p:RestoreFallbackFolders=$fallback" -p:NuGetAudit=false --disable-build-servers *>>$log;if($LASTEXITCODE){exit $LASTEXITCODE}
    & dotnet publish 'worker/FrameLifeBackend.csproj' -c Release --no-restore --disable-build-servers -p:UseSharedCompilation=false -o (Join-Path $q 'r/fixture-workers') *>>$log;if($LASTEXITCODE){exit $LASTEXITCODE}
  }
  & python -B (Join-Path $PSScriptRoot 'prepare_probe.py') stage;exit $LASTEXITCODE
} finally {Pop-Location}
