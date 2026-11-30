# 三角帧不掉洲 · Delta NFD

**Alpha0.96（0.9600）｜Windows x64 内测预发布。** 这是可选更新；公测通道不变。玩家工作台 P4.2.1 会在「一键帧格」的总开关下列出已保存的分辨率、桌面准星和 ICC 校准曲线。即使帧格关闭，也能核对已选项；此处展示设置，不是实时显示器状态。

- **安装与校验**：[Alpha0.96 发行页](https://github.com/DRXiaoXi/DeltaNFD/releases/tag/v0.9600) 提供 Windows x64 全量安装包 `DeltaNFD_Setup_0.9600_x64.exe`、对应的 `.sha256` 和 Verified 源码 ZIP。安装包自带 .NET 运行时，手动安装本 Alpha 后客户端使用内测通道。详细变更见[本次发行说明](SOURCE_RELEASE.md)。
- **核对源码**：`SOURCE_FILES_SHA256.json` 逐项记录公开源文件（不含清单自身）。[构建说明](SOURCE_BUILD.md)列明 SDK、固定依赖、公开素材及测试范围。根目录 `update.json` 只保留为旧格式样例；它既不代表本次版本，也不用于推动公测用户更新。
- **可选修复介质**：正常使用工作台不需要额外下载。若需「非 C++ 运行库」逐文件修复，请依[本机导入说明](docs/DirectXMediaImport.md)从微软取得原件；本发行不带 DirectX 安装器、CAB 或散装 DLL。
- **许可**：项目原创代码采用 [GPL-3.0-only](LICENSE)；[版权](COPYRIGHT)与[第三方清单](THIRD-PARTY-NOTICES.md)分别说明外部组件。内置颜色示例由 Wildfire Games 创作，授权为 CC BY-SA 3.0，未使用玩家本地截图。DPC 第三方原件或研究驱动不在本发行内，见[驱动分发边界](DRIVER_PAYLOADS.md)。
