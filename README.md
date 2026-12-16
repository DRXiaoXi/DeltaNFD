# 三角帧不掉洲 · Delta NFD (`Alpha0.96-RC3` / `0.9603`)

面向《三角洲行动》的 Windows x64 性能优化与环境维护工具（WinUI 3 + .NET 10 NativeAOT 前端 + 7 个原生无 GC Rust 后端 + 原生 Rust MCP 宿主）。

## 当前架构亮点（Alpha0.96-RC3）

- **全原生轻量化架构**：
  - 前端升级为 **.NET 10 NativeAOT**（零 CoreCLR，零 `.pdb` 符号文件），搭配瘦身裁剪后的 Windows App SDK。
  - 6 个官方维护后端（`Ace` / `Gpu` / `Runtime` / `SystemMaintenance` / `CpuFrame` / `Procman`）与文件更新器 `FileUpdater` 全部由 **原生 Rust** 实现，独立进程隔离并通过签名/身份校验命名管道通信。
  - 本地 Agent 桥接宿主 `DeltaNFD.Mcp.exe` 采用 **原生 Rust**（约 337 KB），内置 112 项动作目录。
- **瘦身压缩安装器（~26 MB）**：
  - 运行库修复（VC++ 14.44 / 14.52、VC++ 2005–2013、DirectX June 2010）默认改为**按需从微软官方 CDN 下载并严格核验 SHA-256 与微软签名**，移除 ~488 MB 离线运行库随包冗余。
  - Inno Setup 6 采用 `lzma2/ultra64` 固实压缩，安装前布局约 **96 MB（200 个文件）**，安装包仅 **~26 MB**；原地覆盖升级自动清理旧版 `.NET 8` / CoreCLR 残留并保留全部用户设置与备份。
- **全面转向软锁核（Windows CPU Sets）**：
  - 取消硬亲和性（`SetProcessAffinityMask`），统一使用 Windows 原生软锁核（`SetProcessDefaultCpuSetMasks` / Win10 `SetProcessDefaultCpuSets`），涵盖双 CCD 专属调度、单 CCD 排除 CPU0、进程管理手动设置与持久规则（旧版硬亲和性规则自动按软锁核执行，已有历史备份仍可安全还原）。
- **其他重要更新**：
  - 暂时停用三角洲游戏版本更新自动检测与弹窗提醒（保留底层记录器代码便于后续恢复）。
  - 图形与显示维护：着色器健康检测（含 621.00+ 容量规则与独立手动 ASD 判定）、NVIDIA 桌面颜色直连 `nvapi64.dll`（零反射）、原生 MHC2 / ICC 颜色配置与线上颜色工坊、RTSS 锁帧维护与游戏目录维护。
  - 帧格模式与系统维护：自动内存回收、DWM 异常监控、游戏电源限制、无省电电源计划、扩展优化库、蓝屏诊断、原生轻量托盘与安全交接卸载（保留已应用设置与原始备份）。

## 源码构建（Windows x64）

所需环境：
- **Windows 10 1809+ / Windows 11 x64**
- **.NET 10 SDK**（前端与单元测试）与 **.NET 8 SDK**（`BackendSmokeTest`）
- **Rust stable toolchain**（`cargo` + MSVC 链接器，用于编译 `src/rust-backends`）
- **Python 3.11+** 与 **Inno Setup 6**（仅生成安装包时需要）

一键构建瘦身安装包：

```cmd
installer\make-installer.cmd
```

如需构建含离线运行库的完整版安装包，可传入：

```cmd
installer\make-installer.cmd --offline-full
```

详细构建输入、第三方载荷安全边界与自检脚本说明见 [SOURCE_BUILD.md](SOURCE_BUILD.md)、[DRIVER_PAYLOADS.md](DRIVER_PAYLOADS.md) 与 [docs/MCP本地Agent接入.md](docs/MCP本地Agent接入.md)。

## 开源许可与第三方声明

- 原创代码采用 **GPL-3.0-only**，详见 [LICENSE](LICENSE) 与 [COPYRIGHT](COPYRIGHT)。
- 第三方组件、微软运行库及历史内容声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
- 公开仓库不包含任何第三方内核驱动二进制（如 DPC `.sys` / 原版 `.exe`）、凭据、本地日志或构建产物。
