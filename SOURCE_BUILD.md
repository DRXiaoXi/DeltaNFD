# Alpha0.96 / 0.9600：从公开源码构建 Windows x64 版

本标签 `v0.9600` 是内测预发布，基于 `v0.9502` 的公开源码，不替换 `main` 或公测通道。产品代码、安装脚本、依赖声明和可分发的运行素材与本次打包快照一致；此页和 CI 的内测专项是公开发布元数据。`SOURCE_RELEASE.md` 是本次说明，根目录的 `update.json` 为历史样例，不是在线更新清单。

## 构建

在 Windows x64 使用 .NET SDK **8.0.425**（`global.json` 禁用滚动）、Python 3.11+，以及系统 Windows PowerShell；制作安装包另需 **Inno Setup 6**。SDK 的 Roslyn 编译器和 Windows 自带的 .NET Framework 4.x 引用用于从源码编译本地介质导入工具；它不是第三方下载的 EXE。使用较短的工作目录，以免 WinUI 和历史厂商资源超过路径限制；所有 `dotnet` 命令在仓库根运行，先用 `dotnet --version` 核对 `8.0.425`。

1. 运行 `python tools/prepare-source-assets.py`。脚本从固定的 `0.9200`、`0.9299` 发行清单恢复所需的既有资源，逐项校验传输对象和展开后的长度/SHA-256；不运行厂商安装器。同一套清单还包含少量历史输入，安装器的范围以当前项目文件为准。此版本不恢复旧服务器的 DirectX 散装 DLL。
2. 14.52.37029 基线：从本项目 [v0.9392 发行页](https://github.com/DRXiaoXi/DeltaNFD/releases/tag/v0.9392) 下载 `vc_redist.14.52.37029.x86.exe` 和 `vc_redist.14.52.37029.x64.exe`。SHA-256 分别为 `7b0117e6e20e9e349029c000a8a2715a52cf37c15b6bb697b2908e8bc7066cdf`、`9c02c9ed120f671b900e6b9471d890e3b2414117a7e53f4ae2e855466fa2b7c9`。将 WiX **5.0.2** 的 `wix` 放入 PATH 后执行 `python tools/prepare-vc1452-media.py --x86 <x86原件路径> --x64 <x64原件路径>`；它静态恢复并校验 10 个输入，不运行原件，不修改系统运行库。
3. 在仓库根目录运行下列命令。发布脚本会构建前端、多进程运行时布局及 UI 资源，并校验生成的文件。最后一条只编译安装包，不执行它。`ISCC.exe` 需在 PATH 中，输出目录须为本次新目录。

   ```powershell
   $layout = Join-Path $PWD '_buildcheck/alpha096-layout'
   $art = Join-Path $PWD '_buildcheck/alpha096-artifacts'
   $pkg = Join-Path $PWD '_buildcheck/alpha096-package'
   $env:RuntimeFrameworkVersion = '8.0.31'
   & ./installer/publish-selfcontained.ps1 -OutDir $layout -ArtifactsRoot $art -Configuration Release
   if (-not $?) { throw '构建布局失败' }
   New-Item -ItemType Directory -Path $pkg -ErrorAction Stop | Out-Null
   & ISCC.exe "/O$pkg" '/FDeltaNFD_Setup_0.9600_x64' "/DPublishDir=$layout" ./installer/DeltaNFD.iss
   if ($LASTEXITCODE -ne 0) { throw '安装包编译失败' }
   ```

## 素材与依赖

- 颜色示例是 Wildfire Games 未修改的《0 A.D. – a rare sight》，1396 × 776、251871 字节，SHA-256 `d8cf84e32acf687c2abfc4e1b4390995da82d0e807ece4bd7f3ad3a097913e3b`。[原图与署名来源](https://commons.wikimedia.org/w/index.php?oldid=740095166)，[许可](https://creativecommons.org/licenses/by-sa/3.0/)。署名和许可全文在 `src/DeltaNFD/Assets/ColorStudio/`，与安装布局一致。未使用玩家的本地截图。
- 显示调色的 `NvAPIWrapper.Net` 固定为 **0.8.1.101**（[NuGet](https://www.nuget.org/packages/NvAPIWrapper.Net/0.8.1.101)、[对应源码](https://github.com/falahati/NvAPIWrapper/tree/2a41eb4d6b1bceff5dbb33a3b5ea70bd582214a7)）。原始 nupkg SHA-256 `69afe9073d22634b0ff40b7adf80030d31b0b27bf8513d660bba827097924b8e`，其中 `lib/netstandard2.0/NvAPIWrapper.dll` 为 `b1a320d22b2a33a32a17ebe8ac3192f35eab0f4aaed8ed6ecfae99b0d0da98eb`。构建由 NuGet 还原；公开源码不携带该 DLL 或 NVIDIA 驱动库。未修改的库可独立替换，见 `licenses/NvAPIWrapper-LGPL-3.0.txt`、`licenses/NvAPIWrapper-readme.txt`、`licenses/GPL-3.0.txt`。
- 安装包和源码均不随附 DirectX 离线 EXE、CAB 或 182 个旧的单独 DLL。启动软件或使用帧格不需要这些介质。只有需要可选的逐文件 DirectX 修复时才由用户从[微软的 June 2010 下载页](https://www.microsoft.com/en-us/download/details.aspx?id=8109)取得原件，按[本地导入说明](docs/DirectXMediaImport.md)显式导入。导入不运行离线原件或 DXSETUP。强校验的 C++ 媒体与该流程相互独立。
- 不带第三方 DPC 驱动、私有授权、原始 EXE、自研研究驱动、PoC 或成品研究插件。既有测试仍含插件接入的源码/模拟夹具，未分发其厂商载荷。详见 `DRIVER_PAYLOADS.md`。历史开发记录及独立实验目录不是本标签构建输入；旧文档所提到的历史笔记可查 `v0.9502`。颜色工坊客户端随工作台构建；单独部署的颜色工坊服务脚本、便携 Python 运行时与实例数据不属于桌面安装包或其公开源码投影。既有反馈服务的源码及测试由原 CI 使用；真实反馈、日志、密钥、私有构建归档都不在源码 ZIP 内。

## 完整性与验证范围

`DeltaNFD_Source_0.9600_Verified.zip` 按 Git blob 原字节生成；`SOURCE_FILES_SHA256.json` 包含除了清单自身以外的所有文件。Git checkout 或 GitHub 自动生成 ZIP 可能按 `.gitattributes` 转换换行；核对原始字节时使用 Verified ZIP 或 `git cat-file blob`。外部 SDK、NuGet 包、时间戳和工具链都可能影响生成文件；本标签不承诺安装器逐字节可重现。

工作流保留既有构建与回归，并追加工作台目录、变更预览、外观/工具目录及颜色联动的隔离夹具。颜色测试以模拟设备执行，不能替代真实显示器、游戏、安装或系统维护验收。具体远端结果请查看[该提交的 Actions 记录](https://github.com/DRXiaoXi/DeltaNFD/actions/workflows/build.yml)，不要把本地准备或其他标签的 CI 结论当成本次远端验证。
