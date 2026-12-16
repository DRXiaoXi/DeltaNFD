# 帧格轻量窗口（Windows x64）

这是进程内的 Win32 C DLL，不是独立执行引擎。它只显示调用方提供的状态和一个「关闭帧格」按钮，不读写用户的帧格配置、设备或游戏。创建的线程独立等待系统消息或事件，没有定时器、动画、托盘图标、XAML、WPF、WebView 或常驻轮询。

## 构建和部署

- 构建机：Windows x64、MSVC x64 C++ 工具（含 `libcmt.lib`、`libvcruntime.lib`）和 Windows 10 SDK 10.0.26100.0。不下载或安装工具。已有 Developer PowerShell 的 `VCToolsInstallDir` 或 VS Installer 的 `vswhere` 可自动发现；也可显式选择套件（固定版本重建时建议显式指定）。
- 产品正常 `dotnet build` / `dotnet publish -r win-x64` 经 `FrameMini.targets` 在项目的中间目录编译，复制 `DeltaNFD.FrameMini.dll` **到实际 apphost 的根目录**，不是 Backends 或 PATH。x86/ARM64 仍可用原完整界面，当前不编入该 DLL；托管 `IsSupported` 仅检测平台（Windows 10 1809+/x64，不加载 DLL）。
- 手动检查：`powershell -NoProfile -File .\native\FrameMini\build.ps1 -VcToolsRoot "C:\...\VC\Tools\MSVC\14.44.35207" -OutDir .\out`。省略 `-OutDir` 时输出 `native/FrameMini/bin/x64`；也支持设置 `FRAME_MINI_VC_TOOLS`。已验证的工具为 MSVC 19.44.35230.0 / link 14.44.35230.0，SDK 10.0.26100.0；同工具、SDK、代码用 `/Brepro` 在不同路径生成字节一致的 x64 PE。仅复制 DLL，`.obj` 不随包分发。
- 导出为五个版本化的 Windows ABI（见 `FrameMini.h`）。运行时只从 `AppContext.BaseDirectory` 中的固定常规文件调用 `LoadLibraryExW`，依赖项限制为 `LOAD_LIBRARY_SEARCH_SYSTEM32`。不添加 DLL 搜索目录、不用当前目录、PATH、托管探测器或全进程 resolver。依赖为 Windows 的 KERNEL32、USER32、GDI32、ADVAPI32、DWMAPI；没有 VC Redistributable 或私人 DLL 的运行时依赖。

## 生命周期合同

```csharp
using var mini = DeltaNFD.Native.FrameMiniWindow.TryCreate(OnManualStop, OnConfirmedSessionEnd);
if (mini == null) { /* 保留完整界面，不交接 */ return; }
mini.SetState("帧格已开启", true);
// 仅在交接完成、引擎拥有本轮状态后显示，不因创建而抢前台。
mini.Show();
```

- 返回非空代表一个**已实际建好、最初隐藏**的顶级窗和两个子控件。两参重载可区分系统退出和手动操作；单参重载不把系统退出误作手动关闭。`Show` 不主动夺焦点；明确的 `Focus` 恢复窗口并请求焦点。系统前台激活限制仍有效。`Hide` 不销毁窗口，`Dispose` 不伪造手动停止请求。
- `SetState`、`Show`、`Focus`、`Hide`、`Dispose`、`IsAlive` 支持交叉线程。UI 线程掌管 HWND 和 GDI；其他线程只更新有界状态或发事件。状态最多 511 个 UTF-16 代码单元，超长时以省略号结尾且不拆开代理对。系统消息字体、每显示器 DPI、长状态自动换行、深浅色和高对比度专用系统色；降级时保留系统标题栏。
- 原生 `BUTTON` 支持鼠标、键盘 Space/Enter、可见焦点和标准辅助技术；X、系统菜单关闭和 Alt+F4 均投递同一个停止意图，不直接销毁。每次 `allowStop` 从 `false → true` 才重新允许一个请求。允许期间反复设置 `true` 或点击不会产生第二个回调。调用方依据真实结果处理后续状态/重试与返回完整 UI；**开始处理/失败后重试时要显式禁用再启用**。
- `IsAlive` 只读本模块的线程句柄和关闭事件，不枚举窗口或进程。窗口/消息线程意外消失时返回 `false`；调用方可按实际引擎义务收尾。正常释放从其它线程唤醒并等待工作线程退出；极端 OS 卡顿时等待有界，工作线程本身持有数据、事件和模块引用来避免提前卸载。
- 两类回调来自线程池，均非原生消息线程。`WM_QUERYENDSESSION` 快速返回 TRUE、暂时禁用停止，不关窗、不触发回调；`WM_ENDSESSION(FALSE)` 恢复原准入。`WM_ENDSESSION(TRUE)` 仅一次触发 `sessionEnding`，不触发手动关闭。此时宿主应停止并核对既有恢复流程，**不要启动完整 UI**；原生消息线程最多留 3500 ms，宿主收尾后的 `Dispose` 会提早唤醒。系统强终/断电时不承诺收尾完成，后续仍以原耐久恢复记录为准。

## 验证

从源码根运行以下命令。检查宿主仅用 BCL 和同一生产 C#/C 文件；只在新建的、从未切入的私有桌面启动自有测试子进程。输入消息以窗口 PID/线程确认归属，不发送系统输入，不读取用户窗口、抓屏、加载产品或调用维护后端。

```powershell
dotnet build tools/FrameMiniWindowChecks/FrameMiniWindowChecks.csproj -c Release
.\tools\FrameMiniWindowChecks\bin\Release\net8.0-windows\win-x64\FrameMiniWindowChecks.exe <新证据目录>
```

检查包括真 HWND 的按钮、标题栏关闭、Alt+F4、Enter、Space、最初隐藏、可见状态、单次停止/失败重试、动态 DPI、系统主题通知、取消/提交结束会话、丢失消息线程和并发释放。缺少或损坏部署 DLL 的两个负例在当前目录提供有效对照 DLL，仍必须回退。报告保留实际加载模块、当前进程工作集和私有字节五次原始样本，不把这个独立包装夹具（或 DLL 文件长度）当成整个产品的驻留内存。
