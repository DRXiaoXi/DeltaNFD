# 第三方内容与历史授权

- **《颜色与显示》当前本地示例**：`Assets/ColorStudio/sample.jpg` 是用户在本次会话提供并指定用于本地预览的游戏截图，按附件原字节保存。提供者不等同于作者或游戏素材权利人；公开再分发许可尚未核实。制作公开版本前，须另行确认相应许可或更换为可分发资产。本项目代码的 GPL 及历史示例的 CC BY-SA 均不适用于此图。文件身份见 `Assets/ColorStudio/ATTRIBUTION.txt`。

- **历史示例：Wildfire Games /《0 A.D.》**：旧版曾随附未修改的 “0 A.D. – a rare sight”（Alpine Valleys），该图采用 [CC BY-SA 3.0 Unported](https://creativecommons.org/licenses/by-sa/3.0/)；[上游来源](https://commons.wikimedia.org/w/index.php?oldid=740095166)。旧版原图的权利与署名不变。本地新版已替换该图；保留的 `Assets/ColorStudio/CC-BY-SA-3.0.txt` 仅作历史许可记录。

- **Thesycon / DPC Latency Checker 1.4.0（原件不随产品分发）**：本项目仅提供原创接入代码和公开文件身份，Win10 玩家自行准备原版 EXE，确认后由工具运行和正常关闭该程序；原程序会自行加载其驱动。原程序内嵌条款要求再分发取得书面许可，未取得授权；其驱动另有 CVE-2025-51619。GitHub 源码及安装包排除其 SYS、EXE 和压缩副本。目录与工具不授予 Thesycon 内容的 GPL 权利，也不构成内核加载或反作弊兼容性承诺。厂商 https://www.thesycon.de/deu/latency_check.shtml ，漏洞记录 https://nvd.nist.gov/vuln/detail/CVE-2025-51619 。

- **ZstdSharp.Port 0.8.8**：NVPH 小缓存的只读、有界 Zstandard 解压使用该托管库，适用 MIT；许可证见 `licenses/ZstdSharp-MIT.txt`。上游 https://github.com/oleg-st/ZstdSharp ，对应提交 `2cd0c019693bc786a5fe5c3be94e107b24e7267e`。不加载或执行着色器载荷。
- **Rust 原生后端 / 更新器 / MCP 宿主静态链接依赖（MIT OR Apache-2.0）**：六个官方维护后端（`Backends/DeltaNFD.Backend.*.exe`）、文件级更新器（`Backends/DeltaNFD.FileUpdater.exe`）与本地 MCP 宿主（`Tools/Mcp/DeltaNFD.Mcp.exe`）均为 Rust 原生编译产物，静态链接以下直接依赖及其 `src/rust-backends/Cargo.lock` 中的传递依赖，全部保留各自上游的 MIT / Apache-2.0 双许可声明（本项目不对其重新授权）：
  - **serde 1.0**（MIT OR Apache-2.0）：https://github.com/serde-rs/serde
  - **serde_json 1.0**（MIT OR Apache-2.0）：https://github.com/serde-rs/json
  - **sha2 0.10**（MIT OR Apache-2.0）：https://github.com/RustCrypto/hashes
  - **uuid 1.0**（Apache-2.0 OR MIT）：https://github.com/uuid-rs/uuid
  - **base64 0.22**（MIT OR Apache-2.0）：https://github.com/marshallpierce/rust-base64
  - **windows-sys 0.59**（MIT OR Apache-2.0）：https://github.com/microsoft/windows-rs
  （注：历史版本曾附带 `NvAPIWrapper.dll` 与 C# `ModelContextProtocol` SDK，现已分别由原生 `nvapi64.dll` 直连与纯 Rust `mcp-host` 替代，不再随包分发。）

自 Alpha0.915 起，Delta NFD 原创代码采用 GPL-3.0-only。本次授权不对第三方材料重新授权，各组件及独立资源继续适用原许可证和声明。

- **Henry++ / Mem Reduct（设计参考）**：https://github.com/henrypp/memreduct 。感谢其内存压力触发、冷却及分类清理的设计参考。新版逐进程内存回收依据 Windows 接口独立实现，未复制、移植或集成 Mem Reduct / routine 的 GPL 源码或二进制；上游原始内容适用 GPLv3，本项目许可证不对其重新授权。

- **历史 Delta NFD 发布版**：历史版本已授予的 GPL 或其他授权继续适用，不追溯收回既有权利。当前 GPLv3 全文见 `LICENSE` 与 `licenses/GPL-3.0.txt`。
- **AtlasOS 电源计划**：`Assets/NoPowerSave-Scheme.pow` 基于 AtlasOS 导出的电源计划，使用时改名。该独立资源保留上游授权与署名。上游：https://github.com/Atlas-OS/Atlas 。相关 GPL-3.0 全文随附，感谢 AtlasOS 及其贡献者。
- **abbodi1406 / VisualCppRedist AIO（历史兼容材料）**：旧版全量修复曾调用筛选后的 `Installer.cmd`。当前“完整重装 C++ 运行库”只使用微软官方 C++ 原包，不再执行 AIO、VSTO 或旧 VB 辅助安装。历史材料保留上游声明；感谢 abbodi1406、@ricktendo64、@burfadel 及贡献者。上游仓库声明 Unlicense；本项目不重新授权第三方内容。
- **Microsoft Visual C++ / DirectX**：当前 C++ 安装基线支持微软官方 **14.44.35211**（默认）与 **14.52.37029**（可选）x64/x86，并支持官方 2005–2013 原包。默认瘦身版安装包不内置上述离线包，而在用户触发维护时从微软官方源按需下载并核验 SHA-256；可选离线完整版（`IncludeBundledRuntimes=true`）随包附带上述基线介质。所有微软安装包、MSI、CAB、DLL 与相关材料沿用微软原始条款，不改为 GPLv3 授权。2026-11-02 本地非 C++ 原型静态参考用户提供的 DirectX Repair 附件清单，仅复制 182 个签名有效的微软 DLL，不复制或调用第三方 EXE、代码、设置与日志；4 个 Windows 维护组件仅诊断；C++、UCRT/APISet 不由该模式覆盖。附件缺少可核实的完整再分发许可，正式打包或公开发布前必须另外核对微软原始分发条款；本地核验记录不构成公开分发授权。
- **.NET 10 NativeAOT、Windows App SDK、Windows SDK、CommunityToolkit.Mvvm**：前端默认使用 .NET 10 NativeAOT 静态编译（不随包携带 CoreCLR 运行时），保留各自上游 MIT / 微软许可证及随附声明。为避免覆盖运行时文件，项目许可证在安装目录命名为 `DELTA-NFD-LICENSE.txt`。
- **Microsoft .NET 8 x64 离线修复安装器（历史版本）**：历史版本曾携带微软原版 Runtime 8.0.31 安装器及自包含 CoreCLR 运行时，其内容沿用微软原始条款。当前默认 NativeAOT 发布已移除离线修复安装器与 CoreCLR 托管运行时；仅非 AOT 构建仍保留自包含 .NET 运行时及其声明。
- **Intel / PresentMon 2.6.0（本地稳帧研究工具）**：可选的只读帧事件采集器来自 https://github.com/GameTechDev/PresentMon ，按 MIT 许可证使用，声明保留于 `tools/FramePacingResearch/PresentMon-LICENSE.txt`。当前仅下载到忽略的本地研究目录，不纳入主程序或安装包；保留其 MIT 授权。
- **第三方名称、商标和独立素材**：不因被本项目使用而转移权利；已有独立声明优先适用。

系统设置事实、Windows 接口名称及其他不受著作权专有控制的内容，不因项目许可证产生额外排他权。第三方内容的遗漏可通过原项目仓库反馈补充，本清单不构成对未核实权利的额外授权。

## 游戏改动与卡顿分析

- XiaoXiDeltaGC 3.2.0（GPL-3.0），修改源码位于 tools/XiaoXiDeltaGC。集成版提供游戏日志分析、实时监测和对局对比。许可证随分析组件提供。
- XiaoXiFSR4Swap（逐梦之子-晓夕，GPL-3.0，https://github.com/DRXiaoXi/XiaoXiFSR4Swap ）特别感谢 9090XTX 对 FSR4 项目的支持。仅从用户指定目录读取固定版本的 AMD 官方文件，不随包分发 AMD DLL。
- Reflex 兼容设置依据用户提供的 DeltaForceReflexFix 1.0 界面规则独立实现，未打包原 EXE。
