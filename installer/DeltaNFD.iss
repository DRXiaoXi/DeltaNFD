; 三角帧不掉洲（Delta No FPS Drops / Delta NFD）安装脚本 · Inno Setup 6
; 编译：ISCC.exe DeltaNFD.iss（默认瘦身版：.NET 10 NativeAOT 前端 + 7 个 Rust 原生后端 + 微软官方源按需运行库）
; 离线完整版可传：ISCC.exe /DIncludeBundledRuntimes=true DeltaNFD.iss
; 产物：三角帧不掉洲_DeltaNFD_安装包_0.9702_x64.exe（目标机免装 .NET / VC++ 等前置依赖，LZMA2 固实高压缩）
;
; 当前源码版本：0.9702 / Alpha0.97-RC2。内部更新数值保持递增；显示为 Alpha0.97-RC2。
;
; 安装/卸载先封锁新启动，通知主程序排空执行者并退出，再逐项核对。
; 卸载保留已应用的持久设置和原数据目录，可另存校验副本；无需先完整恢复系统设置。
;   历史坑：0.82 的 unins000.exe 没有 [UninstallDelete] 段，卸载后 %APPDATA%\Delta NFD、
;   %APPDATA%\DeltaOptimizer、%LOCALAPPDATA%\Delta NFD 及登录任务全部残留。

#define MyAppName "三角帧不掉洲"
#define MyAppShortcutName "三角帧不掉洲"
#define MyAppShortName "Delta NFD"
#define MyAppEnglishName "Delta No FPS Drops"
#define MyAppDisplayName "三角帧不掉洲（Delta NFD）"
#define MyAppVersion "0.9702"
#define MyAppDisplayVersion "Alpha0.97-RC2"
#define MyAppExeName "DeltaNFD.exe"
; 登录任务名（与 AppControlService / FrameService 创建的一致）
#define AutoStartTaskName "DeltaNFD_AutoStart"
#define FrameTaskName "DeltaNFD_FrameMode"
; AppData 数据目录名（当前版 + 旧版）
#define DataDirName "Delta NFD"
#define LegacyDataDirName "DeltaOptimizer"
#ifndef PublishDir
  #define PublishDir "publish\DeltaNFD"
#endif
#ifndef IncludeBundledRuntimes
  #define IncludeBundledRuntimes "false"
#endif

[Setup]
MinVersion=10.0.17763
AppId={{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}
AppName={#MyAppDisplayName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoTextVersion={#MyAppDisplayVersion}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoProductTextVersion={#MyAppDisplayVersion}
AppVerName={#MyAppDisplayName} · {#MyAppEnglishName} · {#MyAppDisplayVersion}
AppPublisher=逐梦之子-晓夕
AppPublisherURL=https://space.bilibili.com/630440925
DefaultDirName={autopf}\{#MyAppShortName}
UsePreviousAppDir=no
DefaultGroupName={#MyAppShortcutName}
UsePreviousGroup=no
DisableProgramGroupPage=yes
UninstallDisplayName={#MyAppDisplayName}
UninstallDisplayIcon={app}\{#MyAppExeName}
; 安装程序自身也用应用图标
SetupIconFile=..\src\DeltaNFD\Assets\DeltaNFD.ico
#ifdef ValidateOnly
Output=no
#else
OutputDir=Output
#endif
OutputBaseFilename=三角帧不掉洲_DeltaNFD_安装包_{#MyAppVersion}_x64
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
PrivilegesRequired=admin
; 卸载时也要能删掉受保护/只读的残留文件
Uninstallable=yes
; 显式安全交接负责退出；Restart Manager 不得强杀恢复后端或插件。
CloseApplications=no
CloseApplicationsFilter=*.exe,*.dll,*.chm,*.pri
; 是否启动新版本由安装完成页的复选框决定，不自动恢复旧进程。
RestartApplications=no
Compression=lzma2/ultra64
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern
LicenseFile=..\LICENSE

[Languages]
Name: "chinese"; MessagesFile: "ChineseSimplified.isl"

[InstallDelete]
; Delete old executable/assembly and PRI files after safe handover has closed a previous instance.
Type: files; Name: "{app}\DeltaOptimizer.*"
; Remove the retired product-owned repair payload and shortcut on upgrade.
Type: filesandordirs; Name: "{app}\Assets\DotNetRepair"
Type: files; Name: "{group}\.NET 环境修复.lnk"
; Clean up obsolete .NET 8 CoreCLR / managed frontend assemblies when upgrading in-place to NativeAOT.
Type: files; Name: "{app}\DeltaNFD.dll"
Type: files; Name: "{app}\DeltaNFD.deps.json"
Type: files; Name: "{app}\DeltaNFD.runtimeconfig.json"
Type: files; Name: "{app}\DeltaNFD.Contracts.dll"
Type: files; Name: "{app}\DeltaNFD.Execution.dll"
Type: files; Name: "{app}\DeltaNFD.Inspection.dll"
Type: files; Name: "{app}\DeltaNFD.Shared.dll"
Type: files; Name: "{app}\DeltaNFD.UpdateCore.dll"
Type: files; Name: "{app}\DeltaNFD.AgentBridge.dll"
Type: files; Name: "{app}\coreclr.dll"
Type: files; Name: "{app}\clrjit.dll"
Type: files; Name: "{app}\clrgc.dll"
Type: files; Name: "{app}\clretwrc.dll"
Type: files; Name: "{app}\hostfxr.dll"
Type: files; Name: "{app}\hostpolicy.dll"
Type: files; Name: "{app}\mscordaccore.dll"
Type: files; Name: "{app}\mscordaccore_*.dll"
Type: files; Name: "{app}\mscordbi.dll"
Type: files; Name: "{app}\mscorrc.dll"
Type: files; Name: "{app}\createdump.exe"
Type: files; Name: "{app}\dbgshim.dll"
Type: files; Name: "{app}\Microsoft.DiaSymReader.Native.amd64.dll"
Type: files; Name: "{app}\System.dll"
Type: files; Name: "{app}\System.*.dll"
Type: files; Name: "{app}\Microsoft.CSharp.dll"
Type: files; Name: "{app}\Microsoft.VisualBasic*.dll"
Type: files; Name: "{app}\Microsoft.Win32.*.dll"
Type: files; Name: "{app}\mscorlib.dll"
Type: files; Name: "{app}\netstandard.dll"
Type: files; Name: "{app}\WindowsBase.dll"
Type: files; Name: "{app}\NvAPIWrapper.dll"
Type: files; Name: "{app}\WinRT.Runtime.dll"
Type: files; Name: "{app}\Microsoft.WinUI.dll"
Type: files; Name: "{app}\Microsoft.Windows.SDK.NET.dll"
Type: files; Name: "{app}\Microsoft.InteractiveExperiences.Projection.dll"
Type: files; Name: "{app}\Microsoft.*.Projection.dll"
Type: files; Name: "{app}\CommunityToolkit.Mvvm.dll"
Type: files; Name: "{app}\ZstdSharp.dll"
Type: files; Name: "{app}\msquic.dll"
Type: files; Name: "{app}\Microsoft.ML.OnnxRuntime.dll"
Type: files; Name: "{app}\Microsoft.WindowsAppRuntime.Bootstrap.Net.dll"
; Clean up excluded WinAppSDK ML/deployment payloads, debug symbols, and legacy PNG background.
Type: files; Name: "{app}\onnxruntime.dll"
Type: files; Name: "{app}\onnxruntime_providers_shared.dll"
Type: files; Name: "{app}\DirectML.dll"
Type: files; Name: "{app}\WindowsAppSdk.AppxDeploymentExtensions.Desktop.dll"
Type: files; Name: "{app}\Microsoft.Windows.AI.winmd"
Type: files; Name: "{app}\Microsoft.Windows.AI.*.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Vision*.winmd"
Type: files; Name: "{app}\Microsoft.Windows.Widgets.winmd"
Type: files; Name: "{app}\Assets\background.png"
Type: files; Name: "{app}\Views\GpuOptimizePage.xbf"
Type: files; Name: "{app}\licenses\NvAPIWrapper-*"
Type: files; Name: "{app}\*.pdb"
Type: filesandordirs; Name: "{app}\bin"
; Clean up obsolete .NET managed backend & MCP host runtime files (native Rust binaries ship standalone).
Type: files; Name: "{app}\Backends\*.dll"
Type: files; Name: "{app}\Backends\*.json"
Type: files; Name: "{app}\Backends\*.pdb"
Type: files; Name: "{app}\Backends\createdump.exe"
Type: filesandordirs; Name: "{app}\Backends\licenses"
Type: filesandordirs; Name: "{app}\Backends\ace"
Type: filesandordirs; Name: "{app}\Backends\cpuframe"
Type: filesandordirs; Name: "{app}\Backends\gpu"
Type: filesandordirs; Name: "{app}\Backends\procman"
Type: filesandordirs; Name: "{app}\Backends\runtime"
Type: filesandordirs; Name: "{app}\Backends\system"
Type: filesandordirs; Name: "{app}\Backends\updater"
Type: files; Name: "{app}\Tools\Mcp\*.dll"
Type: files; Name: "{app}\Tools\Mcp\*.json"
Type: files; Name: "{app}\Tools\Mcp\*.pdb"
Type: files; Name: "{app}\Tools\Mcp\createdump.exe"
; Clean up orphaned non-zh/en WinAppSDK MUI locale folders from older releases (only zh-CN, zh-TW, en-us ship).
Type: filesandordirs; Name: "{app}\af-ZA"
Type: filesandordirs; Name: "{app}\am-ET"
Type: filesandordirs; Name: "{app}\ar-SA"
Type: filesandordirs; Name: "{app}\as-IN"
Type: filesandordirs; Name: "{app}\az-Latn-AZ"
Type: filesandordirs; Name: "{app}\bg-BG"
Type: filesandordirs; Name: "{app}\bn-IN"
Type: filesandordirs; Name: "{app}\bs-Latn-BA"
Type: filesandordirs; Name: "{app}\ca-ES"
Type: filesandordirs; Name: "{app}\ca-Es-VALENCIA"
Type: filesandordirs; Name: "{app}\cs-CZ"
Type: filesandordirs; Name: "{app}\cy-GB"
Type: filesandordirs; Name: "{app}\da-DK"
Type: filesandordirs; Name: "{app}\de-DE"
Type: filesandordirs; Name: "{app}\el-GR"
Type: filesandordirs; Name: "{app}\en-GB"
Type: filesandordirs; Name: "{app}\es-ES"
Type: filesandordirs; Name: "{app}\es-MX"
Type: filesandordirs; Name: "{app}\et-EE"
Type: filesandordirs; Name: "{app}\eu-ES"
Type: filesandordirs; Name: "{app}\fa-IR"
Type: filesandordirs; Name: "{app}\fi-FI"
Type: filesandordirs; Name: "{app}\fil-PH"
Type: filesandordirs; Name: "{app}\fr-CA"
Type: filesandordirs; Name: "{app}\fr-FR"
Type: filesandordirs; Name: "{app}\ga-IE"
Type: filesandordirs; Name: "{app}\gd-gb"
Type: filesandordirs; Name: "{app}\gl-ES"
Type: filesandordirs; Name: "{app}\gu-IN"
Type: filesandordirs; Name: "{app}\he-IL"
Type: filesandordirs; Name: "{app}\hi-IN"
Type: filesandordirs; Name: "{app}\hr-HR"
Type: filesandordirs; Name: "{app}\hu-HU"
Type: filesandordirs; Name: "{app}\hy-AM"
Type: filesandordirs; Name: "{app}\id-ID"
Type: filesandordirs; Name: "{app}\is-IS"
Type: filesandordirs; Name: "{app}\it-IT"
Type: filesandordirs; Name: "{app}\ja-JP"
Type: filesandordirs; Name: "{app}\ka-GE"
Type: filesandordirs; Name: "{app}\kk-KZ"
Type: filesandordirs; Name: "{app}\km-KH"
Type: filesandordirs; Name: "{app}\kn-IN"
Type: filesandordirs; Name: "{app}\ko-KR"
Type: filesandordirs; Name: "{app}\kok-IN"
Type: filesandordirs; Name: "{app}\lb-LU"
Type: filesandordirs; Name: "{app}\lo-LA"
Type: filesandordirs; Name: "{app}\lt-LT"
Type: filesandordirs; Name: "{app}\lv-LV"
Type: filesandordirs; Name: "{app}\mi-NZ"
Type: filesandordirs; Name: "{app}\mk-MK"
Type: filesandordirs; Name: "{app}\ml-IN"
Type: filesandordirs; Name: "{app}\mr-IN"
Type: filesandordirs; Name: "{app}\ms-MY"
Type: filesandordirs; Name: "{app}\mt-MT"
Type: filesandordirs; Name: "{app}\nb-NO"
Type: filesandordirs; Name: "{app}\ne-NP"
Type: filesandordirs; Name: "{app}\nl-NL"
Type: filesandordirs; Name: "{app}\nn-NO"
Type: filesandordirs; Name: "{app}\or-IN"
Type: filesandordirs; Name: "{app}\pa-IN"
Type: filesandordirs; Name: "{app}\pl-PL"
Type: filesandordirs; Name: "{app}\pt-BR"
Type: filesandordirs; Name: "{app}\pt-PT"
Type: filesandordirs; Name: "{app}\quz-PE"
Type: filesandordirs; Name: "{app}\ro-RO"
Type: filesandordirs; Name: "{app}\ru-RU"
Type: filesandordirs; Name: "{app}\sk-SK"
Type: filesandordirs; Name: "{app}\sl-SI"
Type: filesandordirs; Name: "{app}\sq-AL"
Type: filesandordirs; Name: "{app}\sr-Cyrl-BA"
Type: filesandordirs; Name: "{app}\sr-Cyrl-RS"
Type: filesandordirs; Name: "{app}\sr-Latn-RS"
Type: filesandordirs; Name: "{app}\sv-SE"
Type: filesandordirs; Name: "{app}\ta-IN"
Type: filesandordirs; Name: "{app}\te-IN"
Type: filesandordirs; Name: "{app}\th-TH"
Type: filesandordirs; Name: "{app}\tr-TR"
Type: filesandordirs; Name: "{app}\tt-RU"
Type: filesandordirs; Name: "{app}\ug-CN"
Type: filesandordirs; Name: "{app}\uk-UA"
Type: filesandordirs; Name: "{app}\ur-PK"
Type: filesandordirs; Name: "{app}\uz-Latn-UZ"
Type: filesandordirs; Name: "{app}\vi-VN"

[CustomMessages]
chinese.CreateDesktopIcon=在桌面创建「三角帧不掉洲」快捷方式(&D)
chinese.AdditionalIcons=附加选项：
chinese.RunAfterInstall=安装完成后启动 {#MyAppDisplayName}

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "DeploymentControl.ps1"; Flags: dontcopy
#if IncludeBundledRuntimes == "true"
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,Assets\DotNetRepair\*,Assets\VCRedistRepair\*,Assets\VCRedistRepair_unpacked\*,Assets\Vc14Baseline14.42\*,Assets\Vc14FileRepair14.42\*,Assets\Vc14Baseline14.51\*,Assets\Vc14FileRepair14.51\*,Assets\VCRedist2015-2022-*.exe,Assets\VCRedistRepair.exe"; Flags: recursesubdirs createallsubdirs ignoreversion
#else
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,Assets\DotNetRepair\*,Assets\VCRedistRepair\*,Assets\VCRedistRepair_unpacked\*,Assets\Vc14Baseline14.42\*,Assets\Vc14FileRepair14.42\*,Assets\Vc14Baseline14.51\*,Assets\Vc14FileRepair14.51\*,Assets\VCRedist2015-2022-*.exe,Assets\VCRedistRepair.exe,Assets\Vc14Baseline14.44\*,Assets\Vc14Baseline14.52\*,Assets\Vc14FileRepair14.44\*,Assets\Vc14FileRepair14.52\*,Assets\Vc14OwnershipOriginals\*,Assets\RuntimeHighFps\*,Assets\RuntimeCppOfficial\*,Assets\DirectXRepair\*"; Flags: recursesubdirs createallsubdirs ignoreversion
#endif

[Icons]
Name: "{group}\{#MyAppShortcutName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppShortcutName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppShortcutName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; 应用清单要求管理员权限；沿用已提权安装器的令牌启动，避免以普通用户凭据启动失败。
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:RunAfterInstall}"; Flags: postinstall nowait skipifsilent unchecked runascurrentuser
; 静默安装不启动应用；交互安装仅在完成页由用户主动勾选后启动。

[Code]

const
  { 安装器自己的进度步骤（与 Inno 的 TSetupStep 不冲突） }
  AutoStartTaskName = '{#AutoStartTaskName}';
  FrameTaskName = '{#FrameTaskName}';
  LegacyAutoStartTaskName = '{#LegacyDataDirName}_AutoStart';
  LegacyFrameTaskName = '{#LegacyDataDirName}_FrameMode';
  { 与 AppDataPaths 保持一致的数据目录名 }
  DataDirName = '{#DataDirName}';
  LegacyDataDirName = '{#LegacyDataDirName}';
  ReparsePointAttribute = $400;

var
  { 卸载器自身路径：InitializeUninstall 时捕获，自删流程用（声明必须早于所有使用点） }
  UninstallerExePath: String;
  PreserveDeploymentHistory: Boolean;
  DeploymentDetail: String;
  VerifiedBackupDir: String;
  DeploymentMutex: THandle;

function CreateMutexW(Attributes: LongWord; InitialOwner: Boolean; Name: String): THandle;
  external 'CreateMutexW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Timeout: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function ReleaseMutex(Handle: THandle): Boolean;
  external 'ReleaseMutex@kernel32.dll stdcall';

procedure ReleaseDeploymentMutex();
begin
  if DeploymentMutex <> 0 then
  begin
    ReleaseMutex(DeploymentMutex);
    CloseHandle(DeploymentMutex);
  end;
  DeploymentMutex := 0;
end;

procedure DeinitializeSetup();
begin
  ReleaseDeploymentMutex();
end;

procedure DeinitializeUninstall();
begin
  ReleaseDeploymentMutex();
end;

function GetFileAttributesW(const FileName: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function EnumerationError(): LongWord;
  external 'GetLastError@kernel32.dll stdcall';

{ Refuse links anywhere along the path, including the cleanup root itself. }
function HasReparseAncestor(const Path: String): Boolean;
var
  Current, Parent: String;
  Attributes: LongWord;
begin
  Result := True;
  Current := ExpandFileName(Path);
  repeat
    Attributes := GetFileAttributesW(Current);
    if Attributes <> $FFFFFFFF then
      if (Attributes and ReparsePointAttribute) <> 0 then Exit;
    Parent := ExtractFileDir(Current);
    if Parent = Current then Break;
    Current := Parent;
  until Current = '';
  Result := False;
end;

{ ============================ 通用：任务 / 进程 / 目录 ============================ }

function TaskExists(const TaskName: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN "' + TaskName + '"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function CreateLogonTask(const TaskName, ExePath: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'),
    '/Create /TN "' + TaskName + '" /TR "\"' + ExePath + '\" --autostart" /SC ONLOGON /RL HIGHEST /F',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
  if Result then
    Result := TaskExists(TaskName);
end;

function DeleteTask(const TaskName: String): Boolean;
var
  ResultCode: Integer;
begin
  { 注意：旧版这里 Result 未赋初值，任务本就不存在时会返回随机值。 }
  Result := False;
  if not TaskExists(TaskName) then
  begin
    Result := True;
    Exit;
  end;
  Result := Exec(ExpandConstant('{sys}\schtasks.exe'),
    '/Delete /TN "' + TaskName + '" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and
    ((ResultCode = 0) or not TaskExists(TaskName));
end;

{ Windows 命令行中，引号前的反斜杠必须成对编码；保留目录尾部的斜杠。 }
function QuoteDeploymentArgument(const Value: String): String;
var
  I: Integer;
  Slashes: String;
begin
  Result := '"';
  Slashes := '';
  for I := 1 to Length(Value) do
  begin
    if Value[I] = '\' then
      Slashes := Slashes + '\'
    else
    begin
      if Value[I] = '"' then
        Result := Result + Slashes + '\';
      Result := Result + Slashes + Value[I];
      Slashes := '';
    end;
  end;
  Result := Result + Slashes + Slashes + '"';
end;

function DeploymentErrorExcerpt(const Lines: TArrayOfString): String;
var
  I, Count: Integer;
  Line, WriteErrorPrefix: String;
begin
  Result := '';
  Count := 0;
  WriteErrorPrefix := 'DELTANFD_REPORT_WRITE_FAILED ';
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if Pos(WriteErrorPrefix, Line) = 1 then
      Line := '保存安全交接报告失败：' + Copy(Line, Length(WriteErrorPrefix) + 1, 160)
    else if Line = 'DELTANFD_REPORT_PATH_MISSING' then
      Line := '安全交接缺少报告路径参数。';
    if Line <> '' then
    begin
      Result := Result + #13#10 + Copy(Line, 1, 320);
      Count := Count + 1;
      if Count = 3 then Break;
    end;
  end;
end;

{ 安装和卸载使用同一交接脚本：安全请求、原生路径身份核对、有界等待、逐项报告。 }
function PrepareDeployment(const Mode: String; ForUninstall: Boolean): Boolean;
var
  ScriptPath, ReportPath, Args: String;
  ResultCode, I: Integer;
  MutexWait: LongWord;
  Lines: TArrayOfString;
  Captured: TExecOutput;
  Launched: Boolean;
begin
  Result := False;
  DeploymentDetail := '';
  PreserveDeploymentHistory := False;
  if DeploymentMutex = 0 then
  begin
    DeploymentMutex := CreateMutexW(0, False, 'Local\DeltaNFD_7A3E9C4D_Deployment');
    if DeploymentMutex <> 0 then
    begin
      MutexWait := WaitForSingleObject(DeploymentMutex, 0);
      if (MutexWait <> 0) and (MutexWait <> $80) then
      begin
        CloseHandle(DeploymentMutex);
        DeploymentMutex := 0;
      end;
    end;
  end;
  if DeploymentMutex = 0 then
  begin
    DeploymentDetail := '无法建立安装/卸载交接门禁。';
    Exit;
  end;
  ScriptPath := ExpandConstant('{tmp}\DeploymentControl.ps1');
  ReportPath := ExpandConstant('{tmp}\DeltaNFD-deployment-report.txt');
  if FileExists(ReportPath) and not DeleteFile(ReportPath) then
  begin
    DeploymentDetail := '无法清理上次的安全交接临时报告，请重新启动安装器后再试。';
    ReleaseDeploymentMutex();
    Exit;
  end;
  if ForUninstall then
  begin
    if not CopyFile(ExpandConstant('{app}\Tools\DeploymentControl.ps1'), ScriptPath, False) then
    begin
      DeploymentDetail := '安全交接脚本缺失或无法复制。请在原安装目录修复安装后重试。';
      ReleaseDeploymentMutex();
      Exit;
    end;
  end
  else
    ExtractTemporaryFile('DeploymentControl.ps1');
  Args := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ' + QuoteDeploymentArgument(ScriptPath) +
    ' -InstallRoot ' + QuoteDeploymentArgument(ExpandConstant('{app}')) +
    ' -Mode ' + Mode + ' -ReportPath ' + QuoteDeploymentArgument(ReportPath);
  ResultCode := -1;
  Launched := False;
  try
    Launched := ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ResultCode, Captured);
    if not Launched then
      DeploymentDetail := '无法启动安全交接进程。Windows 错误 ' + IntToStr(ResultCode) + '：' + SysErrorMessage(ResultCode);
  except
    DeploymentDetail := '无法运行安全交接进程：' + GetExceptionMessage;
  end;
  if not Launched then
  begin
    Log('安装/卸载交接：' + DeploymentDetail);
    ReleaseDeploymentMutex();
    Exit;
  end;
  Result := (ResultCode = 0) or (ResultCode = 10);
  if LoadStringsFromFile(ReportPath, Lines) then
  begin
    for I := 0 to GetArrayLength(Lines) - 1 do
      DeploymentDetail := DeploymentDetail + Lines[I] + #13#10;
  end
  else
  begin
    Result := False;
    DeploymentDetail := '未能获得本次安全交接报告，退出码=' + IntToStr(ResultCode) +
      DeploymentErrorExcerpt(Captured.StdErr);
  end;
  if Trim(DeploymentDetail) = '' then
  begin
    Result := False;
    DeploymentDetail := '安全交接报告为空，尚未替换或删除程序。' + DeploymentErrorExcerpt(Captured.StdErr);
  end;
  PreserveDeploymentHistory := Result and (ForUninstall or (ResultCode = 10));
  if not Result then ReleaseDeploymentMutex();
  Log('安装/卸载交接：' + IntToStr(ResultCode) + '；' + DeploymentDetail);
end;

{ 递归删除目录（Win32 封装，对已不存在/部分损坏的目录不会抛异常）。 }
function DelTree(const Path, Root: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := True;
  if (Lowercase(AddBackslash(ExpandFileName(Path))) <> Lowercase(AddBackslash(ExpandFileName(Root)))) and
    (Pos(Lowercase(AddBackslash(ExpandFileName(Root))), Lowercase(AddBackslash(ExpandFileName(Path)))) <> 1) then
  begin
    Result := False;
    Exit;
  end;
  if HasReparseAncestor(Path) then
  begin
    Log('卸载：拒绝清理重解析路径 ' + Path);
    Result := False;
    Exit;
  end;
  if not DirExists(Path) then
    Exit;

  if FindFirst(AddBackslash(Path) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if (FindRec.Attributes and ReparsePointAttribute) <> 0 then
          begin
            Log('卸载：跳过重解析点 ' + AddBackslash(Path) + FindRec.Name);
            Result := False;
          end
          else if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if not DelTree(AddBackslash(Path) + FindRec.Name, Root) then Result := False;
          end
          else
          begin
            if not DeleteFile(AddBackslash(Path) + FindRec.Name) then
            begin
              Log('卸载：文件删除失败 ' + AddBackslash(Path) + FindRec.Name);
              Result := False;
            end;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  if not RemoveDir(Path) then Result := False;
end;

{ 复制完整数据树，逐文件校验；不覆盖、不跟随链接。 }
function PreserveBackupFiles(const SourceDir, DestDir: String): Boolean;
var
  FindRec: TFindRec;
  Src, Dst: String;
  Attributes, ReadError: LongWord;
begin
  Result := False;
  if HasReparseAncestor(SourceDir) or HasReparseAncestor(DestDir) then Exit;
  Attributes := GetFileAttributesW(SourceDir);
  if Attributes = $FFFFFFFF then
  begin
    ReadError := EnumerationError();
    Result := (ReadError = 2) or (ReadError = 3);
    Exit;
  end;
  if (Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then Exit;
  if not ForceDirectories(DestDir) then Exit;
  if FindFirst(AddBackslash(SourceDir) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if (FindRec.Attributes and ReparsePointAttribute) <> 0 then Exit;
          Src := AddBackslash(SourceDir) + FindRec.Name;
          Dst := AddBackslash(DestDir) + FindRec.Name;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if not PreserveBackupFiles(Src, Dst) then Exit;
          end
          else
          begin
            if HasReparseAncestor(Src) or HasReparseAncestor(Dst) then Exit;
            if not CopyFile(Src, Dst, True) then Exit;
            try
              if GetSHA256OfFile(Src) <> GetSHA256OfFile(Dst) then Exit;
            except
              Log('卸载：备份校验失败 ' + Src);
              Exit;
            end;
          end;
        end;
      until not FindNext(FindRec);
      if EnumerationError() <> 18 then Exit;
    finally
      FindClose(FindRec);
    end;
  end
  else
  begin
    ReadError := EnumerationError();
    if (ReadError <> 2) and (ReadError <> 18) then Exit;
  end;
  Result := True;
end;

function PreserveAllData(): Boolean;
begin
  VerifiedBackupDir := AddBackslash(ExpandConstant('{userdesktop}')) + DataDirName + ' 备份\'
    + GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
  while DirExists(VerifiedBackupDir) or FileExists(VerifiedBackupDir) do
    VerifiedBackupDir := VerifiedBackupDir + '-new';
  Result := PreserveBackupFiles(ExpandConstant('{userappdata}\') + DataDirName, VerifiedBackupDir + '\current') and
    PreserveBackupFiles(ExpandConstant('{userappdata}\') + LegacyDataDirName, VerifiedBackupDir + '\legacy') and
    PreserveBackupFiles(ExpandConstant('{localappdata}\') + DataDirName, VerifiedBackupDir + '\local-current') and
    PreserveBackupFiles(ExpandConstant('{localappdata}\') + LegacyDataDirName, VerifiedBackupDir + '\local-legacy');
  if Result then Log('卸载：全部数据备份已校验：' + VerifiedBackupDir);
end;

{ 删除一个目录下的全部空子目录（自底向上递归），目录本身为空时也一并删除。
  Inno 卸载只删"自己装过的文件"，createallsubdirs 建出的空目录骨架（几十个语言目录、
  Assets 子树等）会原样留下——VM 实测 0.83 卸载后安装目录里剩 260+ 个空目录即此根因。
  unins000.exe/dat 属于卸载器自身（由 SelfDeleteUninstaller 延迟处理），视为"透明"：
  只含卸载器文件的目录仍然可以删（rmdir 会在 unins000 未删前失败，属预期；
  cmd 兜底脚本最后会再 rmdir 一次）。其他任何文件 → 放弃该子树。 }
function RemoveEmptyTree(const Path: String): Boolean;
var
  FindRec: TFindRec;
  EntryPath: String;
begin
  Result := False;
  if HasReparseAncestor(Path) then Exit;
  if not DirExists(Path) then
    Exit;

  if FindFirst(AddBackslash(Path) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          EntryPath := AddBackslash(Path) + FindRec.Name;
          if (FindRec.Attributes and ReparsePointAttribute) <> 0 then Exit;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            RemoveEmptyTree(EntryPath)  { 递归删空子目录；返回值不阻断兄弟节点 }
          else if (FindRec.Name <> 'unins000.exe') and (FindRec.Name <> 'unins000.dat') then
          begin
            Result := False;
            Exit;  { 目录里有真实文件：不是空目录骨架，整个子树放弃 }
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  { 枚举完没有退出 = 没有真实文件（子目录已递归清空或只有卸载器文件）→ 尝试删除；
    unins000 仍在本目录时 RemoveDir 会失败（占用），由 SelfDeleteUninstaller 的 cmd 兜底再删 }
  Result := RemoveDir(Path);
end;

{ 卸载器自删：Inno 有自己的自删机制，但 VM 实测 0.83 卸载后 unins000.exe/dat 仍留在原地
  （机制失效场景未知，可能是收尾被杀软拦截）。这里加独立兜底：
  由 cmd 延迟数秒（等卸载器进程完全退出）后删除 unins000.exe/dat 并 rmdir 安装目录。
  cmd 是系统文件永远可用；若 Inno 自删已生效（文件不存在）则本过程静默跳过。 }
procedure SelfDeleteUninstaller();
var
  UninstallerDir, ScriptCmd: String;
  ResultCode: Integer;
begin
  if UninstallerExePath = '' then
    Exit;
  if not FileExists(UninstallerExePath) then
    Exit;  { Inno 自己的自删已成功，无需兜底 }

  UninstallerDir := ExtractFilePath(UninstallerExePath);

  { ping -n 6 ≈ 5 秒等待，覆盖卸载器收尾（完成对话框/日志/自删尝试）；
    最后 rmdir 只在安装目录已完全为空时成功（非空时静默失败 = 保守，不误删用户文件）。
    Exec 只支持 6 参数（无工作目录参数）；cmd /d 绕过 autorun，全部绝对路径。 }
  ScriptCmd := '/d /c ping -n 6 127.0.0.1 >nul'
    + ' & del /f /q "' + UninstallerExePath + '"'
    + ' & del /f /q "' + UninstallerDir + 'unins000.dat"'
    + ' & rmdir "' + UninstallerDir + '"';

  if Exec(ExpandConstant('{cmd}'), ScriptCmd, '', SW_HIDE, ewNoWait, ResultCode) then
    Log('卸载：已安排延迟自删 ' + UninstallerExePath)
  else
    Log('卸载：启动自删脚本失败，unins000 将留在安装目录（可手动删除）');
end;

{ ============================ 安装阶段 ============================ }

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  PreviousInstallDir: String;
begin
  Result := '';
  if RegQueryStringValue(HKLM64,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}_is1',
    'InstallLocation', PreviousInstallDir) and (PreviousInstallDir <> '') and
    (Lowercase(AddBackslash(PreviousInstallDir)) <> Lowercase(AddBackslash(ExpandConstant('{app}')))) and
    (FileExists(AddBackslash(PreviousInstallDir) + 'DeltaNFD.exe') or
     FileExists(AddBackslash(PreviousInstallDir) + 'DeltaOptimizer.exe')) then
  begin
    Result := '检测到旧版安装在 ' + PreviousInstallDir + '。为了避免跨目录升级留下两套程序和失效的卸载记录，请先在 Windows“已安装的应用”中卸载旧版，再重新运行安装包。旧版设置和备份保存在 AppData，不会随卸载删除。';
  end;
  if Result <> '' then Exit;
  if not PrepareDeployment('install', False) then
    Result := '安装前安全交接未完成，尚未替换文件。' + #13#10 + DeploymentDetail;
end;

function MigrateLogonTask(const LegacyName, NewName, LabelText, ExePath: String): String;
begin
  Result := '';
  if not TaskExists(LegacyName) and not TaskExists(NewName) then
    Exit;
  if not CreateLogonTask(NewName, ExePath) then
  begin
    Result := LabelText + '创建或更新失败';
    Exit;
  end;
  if not DeleteTask(LegacyName) then
    Result := LabelText + '的旧任务未能清理';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  NewExePath: String;
  TaskWarning: String;
  FrameWarning: String;
  OldRuntimeDir: String;
  RetiredIndex: Integer;
  ChannelInstallId: String;
begin
  if CurStep = ssPostInstall then
  begin
    NewExePath := ExpandConstant('{app}\{#MyAppExeName}');
    { Record only; never start the frontend to edit settings. The app consumes each install once. }
    ChannelInstallId := ExpandConstant('{tmp}') + '|' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
    if not RegWriteStringValue(HKLM64,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}_is1',
      'UpdateChannelInstallationVersion', '{#MyAppDisplayVersion}') then
      Log('更新通道：无法登记安装版本。');
    if Pos('alpha', Lowercase('{#MyAppDisplayVersion}')) = 1 then
      if not RegWriteStringValue(HKLM64,
        'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}_is1',
        'UpdateChannelAlphaInstallationId', ChannelInstallId) then
        Log('更新通道：无法登记 Alpha 安装批次。');
    { Keep the Alpha batch across Beta installs, including Alpha -> Beta without an intervening app launch. }
    if not RegWriteStringValue(HKLM64,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}_is1',
      'UpdateChannelInstallationId', ChannelInstallId) then
      Log('更新通道：无法登记安装批次。');
    TaskWarning := MigrateLogonTask(LegacyAutoStartTaskName, AutoStartTaskName,
      '开机自启动任务', NewExePath);
    FrameWarning := MigrateLogonTask(LegacyFrameTaskName, FrameTaskName,
      '帧格登录任务', NewExePath);
    if FrameWarning <> '' then
    begin
      if TaskWarning <> '' then TaskWarning := TaskWarning + '；';
      TaskWarning := TaskWarning + FrameWarning;
    end;
    if TaskWarning <> '' then
    begin
      Log('安装后任务迁移警告：' + TaskWarning);
      if not WizardSilent then
        MsgBox('新程序已安装，但' + TaskWarning + '。请在任务计划程序中检查登录任务。', mbError, MB_OK);
    end;
    { Files and task migration are complete. Release before [Run] starts the new GUI. }
#if IncludeBundledRuntimes == "true"
    for RetiredIndex := 0 to 9 do
#else
    for RetiredIndex := 0 to 17 do
#endif
    begin
      case RetiredIndex of
        0: OldRuntimeDir := ExpandConstant('{app}\Assets\VCRedistRepair');
        1: OldRuntimeDir := ExpandConstant('{app}\Assets\VCRedistRepair_unpacked');
        2: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14Baseline14.42');
        3: OldRuntimeDir := ExpandConstant('{app}\Assets\VCRedist2015-2022-x64.exe');
        4: OldRuntimeDir := ExpandConstant('{app}\Assets\VCRedist2015-2022-x86.exe');
        5: OldRuntimeDir := ExpandConstant('{app}\Assets\VCRedistRepair.exe');
        6: OldRuntimeDir := ExpandConstant('{app}\Assets\DirectXRepair_unpacked');
        7: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14FileRepair14.42');
        8: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14Baseline14.51');
        9: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14FileRepair14.51');
#if IncludeBundledRuntimes != "true"
        10: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14Baseline14.44');
        11: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14Baseline14.52');
        12: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14FileRepair14.44');
        13: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14FileRepair14.52');
        14: OldRuntimeDir := ExpandConstant('{app}\Assets\Vc14OwnershipOriginals');
        15: OldRuntimeDir := ExpandConstant('{app}\Assets\RuntimeHighFps');
        16: OldRuntimeDir := ExpandConstant('{app}\Assets\RuntimeCppOfficial');
        17: OldRuntimeDir := ExpandConstant('{app}\Assets\DirectXRepair');
#endif
      end;
      if FileExists(ExpandConstant('{userappdata}\Delta NFD\runtime-repair-active.json')) or
        FileExists(ExpandConstant('{userappdata}\Delta NFD\official-backend-unconfirmed\runtime.json')) then
        Log('旧操作尚待核对，暂时保留其安装资源证据：' + OldRuntimeDir)
      else if DirExists(OldRuntimeDir) then
      begin
        if not DelTree(OldRuntimeDir, OldRuntimeDir) then
          Log('退休的运行库资源未能完全清理：' + OldRuntimeDir);
      end
      else if FileExists(OldRuntimeDir) and not HasReparseAncestor(OldRuntimeDir) then
      begin
        if not DeleteFile(OldRuntimeDir) then
          Log('退休的运行库安装器未能清理：' + OldRuntimeDir);
      end;
    end;
    ReleaseDeploymentMutex();
  end;
end;

{ ============================ 卸载阶段 ============================ }

{ 原数据始终保留；用户仅选择是否额外导出桌面副本。 }
var
  UninstallKeepBackups: Boolean;

{ 卸载开始时初始化选择状态。
  注意：Inno 的 InitializeUninstall 必须是 function Boolean（返回 False 会取消卸载）。
  ⚠ 绝对不要在这里调用 CreateInputOptionPage —— 卸载阶段没有安装向导，
     调用会直接抛 "Cannot call CreateInputOptionPage function during Uninstall."
     （OpenAlphaV0.83 首个卸载器的真实事故）。卸载期只能通过
     GetUninstallProgressForm + MsgBox 询问用户。 }
function InitializeUninstall(): Boolean;
begin
  Result := True;
  UninstallKeepBackups := False;  { 静默卸载保留原目录，不依赖桌面导出 }
  { 提前捕获卸载器路径：usPostUninstall 阶段文件定位用 }
  UninstallerExePath := ExpandConstant('{uninstallexe}');
end;

{ 供进度窗口显示的一行中文提示（Inno Pascal 的 if 表达式不可用，故写成函数）。
  必须先于 AskWhatToKeep 声明：Pascal 不做前向引用。 }
function SelectUninstallHint(): String;
begin
  Result := '正在卸载程序（保留已应用设置和原始备份）…';
end;

{ 在卸载进度窗口上弹出二选一询问，并同步改进度窗口的文字。
  只有交互式卸载（非 /SILENT、非 /VERYSILENT）才会问；
  静默卸载始终保留原始数据，不依赖交互导出。 }
procedure AskWhatToKeep();
var
  Form: TUninstallProgressForm;
  Answer: Integer;
begin
  if UninstallSilent then
    Exit;

  Form := GetUninstallProgressForm;

  if Form <> nil then
  begin
    Form.PageNameLabel.Caption := '正在卸载 ' + ExpandConstant('{#MyAppDisplayName}');
    Form.PageDescriptionLabel.Caption := '保留已应用的设置及恢复备份';
  end;

  Answer := MsgBox(DeploymentDetail + #13#10 + #13#10 +
    '原始设置和恢复备份会保留在 AppData 的 Delta NFD / DeltaOptimizer 数据目录，机器级备份也不删除。'
    + #13#10 + '正在运行的临时功能按正常退出流程收尾，已应用的持久设置继续保留。'
    + #13#10#13#10 + '是否额外导出一份完整数据副本到桌面的「Delta NFD 备份」文件夹？'
    + #13#10 + '「是」= 另存并校验副本；「否」= 仅保留原数据目录。',
    mbConfirmation, MB_YESNO);

  UninstallKeepBackups := (Answer = idYes);

  if Form <> nil then
    Form.PageDescriptionLabel.Caption := SelectUninstallHint();
end;

{ 用户最终选择：额外导出桌面副本返回 True。 }
function ShouldKeepBackups(): Boolean;
begin
  Result := UninstallKeepBackups;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  CleanFailures: String;
begin
  { 卸载刚开始：先排空执行者，再询问是否额外导出副本。 }
  if CurUninstallStep = usUninstall then
  begin
    if not PrepareDeployment('uninstall', True) then
    begin
      if not UninstallSilent then
        MsgBox('卸载前安全交接未完成，程序和数据尚未删除。' + #13#10#13#10 + DeploymentDetail, mbError, MB_OK);
      Abort;
    end;
    AskWhatToKeep();
    { Export is optional: its failure never authorizes deleting the original data. }
    if ShouldKeepBackups() then
      if not PreserveAllData() then
      begin
        if not UninstallSilent then
          MsgBox('桌面副本未能完整复制或校验，将继续卸载程序。原始数据目录和恢复备份仍保留；本次桌面副本不应作为完整备份使用。', mbError, MB_OK);
        Log('卸载：桌面副本未完成，原始数据目录和恢复备份保留；不完整副本目录=' + VerifiedBackupDir);
      end;
    Exit;
  end;

  if CurUninstallStep <> usPostUninstall then
    Exit;

  CleanFailures := '';

  { 2. 登录任务：当前版 + 旧版命名，全部清掉。 }
  if not DeleteTask(AutoStartTaskName) then
    CleanFailures := CleanFailures + '开机自启动任务；';
  if not DeleteTask(FrameTaskName) then
    CleanFailures := CleanFailures + '帧格登录任务；';
  DeleteTask(LegacyAutoStartTaskName);
  DeleteTask(LegacyFrameTaskName);

  { 3. 保留新旧 AppData、LocalAppData 和机器级备份，也不递归删除安装目录内的旧数据。
       程序文件由 Inno 按安装清单删除；保留数据不表示系统设置已恢复。 }
  Log('卸载：已应用的持久设置和全部原数据目录保留；桌面副本目录（如选）=' + VerifiedBackupDir);

  { 5. 删不掉时明确告知用户，避免「以为卸干净了」 }
  if CleanFailures <> '' then
  begin
    Log('卸载清理失败项：' + CleanFailures);
    if not UninstallSilent then
      MsgBox('以下内容未能自动删除，请手动清理：' + #13#10 + CleanFailures + #13#10 +
        '可关闭占用这些文件的程序（杀毒软件有时会锁定）后重试。', mbError, MB_OK);
  end;

  { 记录一行日志，便于排障 }
  Log('卸载完成：程序和登录任务已清理，设置与恢复数据保留。');

  { 6. 注册表兜底：Inno 自己会删卸载登记项，这里显式再删一次，
       避免历史版本残留的 _is1 键在「已安装的应用」里留下幽灵条目。
       路径与 [Setup] 的 AppId 对应：实际 GUID 保留花括号，与安装阶段读写的键一致。 }
  if not RegDeleteKeyIncludingSubkeys(HKLM64,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7A3E9C4D-52B8-4E1F-9A6C-D0F1B2E3A4C5}_is1') then
    Log('卸载：注册表卸载登记项删除返回失败（可能已被 Inno 删除，通常无需处理）');

  { 7. 安装目录空目录骨架：Inno 卸载只删文件不删目录（createallsubdirs 的空目录全留下，
       VM 实测残留 260+ 个空目录）。这里自底向上清掉空目录树；
       RemoveDir 失败 = 目录非空或被占用，属正常情况（比如 unins000 自己还在里面）。 }
  if not RemoveEmptyTree(ExpandConstant('{app}')) then
    Log('卸载：安装目录仍有非空内容或暂时无法删除（正常，见下一条自删日志）');

  { 8. 卸载器自删：unins000.exe/dat 由 %TEMP% 副本在进程退出后延迟删除，
       否则它会永久留在安装目录（VM 实测残留）。 }
  SelfDeleteUninstaller();
end;
