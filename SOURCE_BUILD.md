# Alpha0.96-RC3 / 0.9603 源码构建说明

## 1. 环境要求（Windows x64）

- **操作系统**：Windows 10 1809（17763）或更高版本（x64）
- **.NET SDK**：`.NET 10 SDK`（编译 `src/DeltaNFD` NativeAOT 与 `tests/DeltaNFD.UnitTests`）+ `.NET 8 SDK`（编译 `tools/BackendSmokeTest` 与 `tools/DotNetLayoutCheck`）
- **Rust 工具链**：`rustup` / `cargo` stable（MSVC target `x86_64-pc-windows-msvc`，用于编译 `src/rust-backends` 下的 7 个原生后端与 Rust MCP 宿主）
- **Python 3.11+**：运行边界审计脚本 `tools/driver_payloads.py`、`tools/check_repository.py`
- **Inno Setup 6**：编译 `installer/DeltaNFD.iss`（可选，仅打包 `.exe` 安装程序时需要）

## 2. 瘦身版构建与打包（默认推荐）

瘦身版默认不随包打包 ~488 MB 的离线 VC++ / DirectX 运行库（运行库修复时按需从微软官方 HTTPS 地址下载并严格核验 SHA-256 与 Authenticode 签名）：

```powershell
# 1) 生成并校验瘦身发布布局（.NET 10 NativeAOT + 7 个 Rust 后端 + Rust MCP）
powershell -NoProfile -ExecutionPolicy Bypass -File installer\publish-selfcontained.ps1 `
  -OutDir _buildcheck\publish-rc3 -ArtifactsRoot _buildcheck\artifacts-rc3 `
  -PublishAot true -IncludeBundledRuntimes false -CleanStaging

# 2) 一键发布 + 编译 LZMA2/ultra64 固实安装包（~26 MB）
installer\make-installer.cmd
```

## 3. 离线全量版构建（可选）

如需构建随附完整离线运行库资源的安装包，先准备经哈希核验的运行库输入（详见 `tools/prepare-source-assets.py` 与 `tools/prepare-vc1452-media.py`，脚本均只做静态校验与提取，绝不执行任何厂商安装器），再运行：

```cmd
installer\make-installer.cmd --offline-full
```

## 4. 校验与测试

```powershell
# Rust 后端与 MCP 工作区单元测试
cargo test --manifest-path src/rust-backends/Cargo.toml --workspace

# .NET 10 单元测试
dotnet test tests/DeltaNFD.UnitTests/DeltaNFD.UnitTests.csproj -c Release -p:Platform=x64 -p:PublishAot=false

# 安装器安全与交接脚本检查
powershell -NoProfile -ExecutionPolicy Bypass -File tools/InstallerSafetyChecks.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools/Check-DeploymentScript.ps1

# 公开仓库边界与驱动载荷审计
python tools/driver_payloads.py audit-index
python tools/check_repository.py
```

## 5. 第三方驱动与公开源码边界

GitHub 公开源码不携带任何第三方内核驱动二进制（如 Thesycon DPC `.sys` / 原版 `.exe` 或旧自研测试驱动）、私有授权文件、离线厂商安装包、用户反馈数据或本地构建产物。详细边界见 [DRIVER_PAYLOADS.md](DRIVER_PAYLOADS.md) 与 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

`SOURCE_FILES_SHA256.json` 按 Git 索引对象内容记录公开源文件 SHA-256（不含自身），可用于核对源码树完整性。
