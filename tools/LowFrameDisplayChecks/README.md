# 帧格分辨率确认框隔离检查

这是 UI 测试，不是分辨率试切器。测试项目只链接生产 `LowFrameDisplayConfirm.cs`，不引用产品、设备、后端、WinUI 或 Windows Desktop Framework。`1582 × 891` 只是测试问题中的文字。

从开发仓库根执行（64 位 Windows 交互会话、仓库锁定的 .NET 8 SDK）：

```powershell
$evidence = Join-Path $PWD 'artifacts-private-display-proof'
dotnet build tools/LowFrameDisplayChecks/LowFrameDisplayChecks.csproj -c Release --artifacts-path "$evidence/build" -p:NuGetAudit=false
& "$evidence/build/bin/LowFrameDisplayChecks/release/LowFrameDisplayChecks.exe" "$evidence/run"
```

运行生成的 EXE，不要改作 `dotnet ...dll`。父进程创建 GUID 命名的独立桌面（不申请 `DESKTOP_SWITCHDESKTOP`），将测试子进程的 `STARTUPINFO.lpDesktop` 指向它，从不把它切为输入桌面。子进程检查桌面名称和 `UOI_IO=0` 后才调用生产入口。所有窗口交互先核对当前测试进程 PID、桌面和控件归属；模拟 Windows 关机消息只发给本进程测试框，不向系统发起关机。标准按钮、Enter、Tab 和 Esc 都通过该框自己的消息队列处理，不模拟全局鼠标键盘。

- 避免把超时误报为“迟到按钮测试”：单一用例只对本进程私有对话框的 `DWLP_DLGPROC` 临时做观察。暂停其消息泵，让原绝对时限过去；在处理排队的关闭消息前，向同一个真实“保留”按钮派发 `BM_CLICK`。须实际观察到截止后 `BN_CLICKED` 且答案仍为 `false`。
- 一并检查并发、取消、退出、默认焦点、真实倒计时、DPI 上下文、原生窗口回收、重复打开的 GDI/USER 句柄，以及出现前／出现中／关闭后的本进程模块清单。系统主题、通用控件和无障碍 DLL 可能由 Windows 自行加载；它们不是 WinUI/XAML 或应用随包依赖。
- 图片取自本进程原生窗口：根窗口 `PrintWindow`，若私有桌面省略了子控件，则在测得的实际位置补入该真实子 HWND 的 `WM_PRINT` 绘制，并在每个文字区域检查对比像素。不抓取屏幕、游戏、桌面或其他进程。这是控件绘制证据，不是活动桌面合成、多个物理 DPI 或真实设备试切验收。

通过时生成 `display-result.json` 和原尺寸的 `own-dialog-client.bmp`，失败时写入 `display-error.json`。这些输出不是产品安装载荷。
