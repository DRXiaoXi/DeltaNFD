# 帧格低占用生命周期检查（仅开发验收）

此目录不进入产品。生成的 `ShelfOnly.exe` 是隔离测试程序集，不是 DeltaNFD.exe，也不引用任何正式执行库或后台。脚本仅在工作区 `_buildcheck/frame-lite-20261202/qa` 写入；前一轮 `_buildcheck/desk-fold-20261202/qa` 与本地 SDK 包只读。测试偏好、失败记录和进程退出标记均带本轮随机 ID，**这些变量和命令行入口仅存在于测试程序**。

## 如何重现

Windows x64，Python（含 psutil），.NET SDK 8.0.425 / Runtime 8.0.31。解包的 NuGet 缓存与上一轮已接受的 WinUI 验收夹具必须在工作区现有位置，不从网络下载依赖。

1. 空证据目录首次建立旧 UI 对照时，在仓库根执行 `& _br222/s/tools/FrameLiteLifecycleChecks/build-probe.ps1 -Label baseline-1`；再运行 `python -B _br222/s/tools/FrameLiteLifecycleChecks/verify.py baseline baseline baseline`。已前进至当前产品源码阶段的目录会拒绝倒退。
2. 执行 `& _br222/s/tools/FrameLiteLifecycleChecks/build-probe.ps1 -Label fresh-run -Linked`（每次用新标签）。参考原生库是本次生产构建给定且固定 SHA 的 `native/build-1/DeltaNFD.FrameMini.dll`；最终生产来源更新时，先核对再将路径及 SHA 记录到本轮 `verified-mini.json`。
3. 在单个进程逐次运行 `python -B _br222/s/tools/FrameLiteLifecycleChecks/verify.py x normal button normal x normal preference-only cancel deny mini-unavailable changed-options drain-fail idle-owned exit-throw start-fail retry-stop session-end crash deployment repeat`，避免并行干扰内存比较。测量窗口与后台角色均进入本轮 kill-on-close Job，9 次采样只枚举该 Job；模块同时查 ToolHelp 与内存映射，以捕获托管映像。
4. `& _br222/s/tools/FrameLiteLifecycleChecks/inspect-pe.ps1 -Eager _bfl26/qi-20261202T145433358961Z/image/DeltaNFD.dll -Final _bfl26/qfr-r1-20261202T151918080347Z/image/DeltaNFD.dll` 只读 ECMA-335，不加载产品程序集。`python -B _br222/s/tools/FrameLiteLifecycleChecks/summarize.py _bfl26/qfr-r1-20261202T151918080347Z/image` 核对最终发行目录的库指纹、框架和真正参与测试的产品源指纹，不启动正式程序。输出根下得到 `result.json` 和 `验证报告.md`。阶段性图像或更早的测量与失败记录不冒充最终结果。

## 证据分级

- **实际执行的产品逻辑**：完整 `Program` 入口分支及 WinUI 首次初始化；WinUI 帧格总开关、偏好保存和确认、可见文本、锁内准入；真实 Win32 子进程/握手/父正常退出、窗口控件和重启聚焦、低占用宿主/引擎生命周期；实际完整壳与帧格页 XAML、恢复导航与 InfoBar。编译时只把 4 个实例原语、存在事件和部署标记改为本轮唯一名称，并把全局前台授权改为记录，不触碰用户运行的正式程序。
- **替身边界**：不加载真实执行器，不测试实际游戏、设备、账户、驱动、注册表或玩家已有操作。引擎使用两个真正独立的 .NET 8 基础进程来模拟必需的 CPU 和进程管理角色；它们和真实后台的业务内存不等同。旧主窗口退出使用实际 WinUI `Application.Current.Exit()`，测试路径不停止用户进程/托盘/计时器，故障用例能让这一调用入口抛错并验证撤销。
- **平台**：创建时即绑定一个不会切换到输入桌面的私有桌面，不向用户桌面发送键鼠或消息；仅定位 Job-owned PID 的窗口类及子控件。所谓注销/安装交接是本轮自有窗口消息/自有标记，不运行注销、更新或卸载。异常退出只终止已核验 PID/映像/Job 的测试子进程。
