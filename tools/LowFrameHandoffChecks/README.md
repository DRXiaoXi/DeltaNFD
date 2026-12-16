# 帧格小窗父子交接检查（Windows x64）

这是独立的、不提权的 **WinExe** 测试程序。它只链接生产 `LowFrameHandoff.cs`，不引用产品、WinUI 或后端；成功分支也只写一项「假启动」观测。隐藏窗口只属于夹具自身。每个场景都有单独的工作目录，两个测试互斥量的名字也从该目录派生，不打开产品实例锁、设置或玩家数据。

## 重跑

从 `_br222/s` 以 PowerShell 运行。末尾使用真实夹具 apphost，不要用 `dotnet run` 或 `dotnet <dll>` 代替被测父进程。

```powershell
$out = Join-Path (Resolve-Path ../..) '_buildcheck/frame-lite-20261202/handoff'
New-Item -ItemType Directory -Force $out | Out-Null
dotnet build tools/LowFrameHandoffChecks/LowFrameHandoffChecks.csproj -c Release --artifacts-path "$out/artifacts" -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'fixture build failed' }
$exe = Join-Path $out 'artifacts/bin/LowFrameHandoffChecks/release/LowFrameHandoffChecks.exe'
$psi = [Diagnostics.ProcessStartInfo]::new($exe)
$psi.UseShellExecute = $false
$psi.ArgumentList.Add('run') # quick 只跑四个基础场景
$psi.ArgumentList.Add($out)
$p = [Diagnostics.Process]::Start($psi); $p.WaitForExit(); $p.ExitCode
```

完整运行含实际等待，约 45～55 秒。输出位于新建 `run-UTC-PID/results.json`；`latest-results.json` 指向最近一轮，既有证据不覆盖。故障注入及其参数仅在夹具内；生产代码没有由文件、环境变量或命令行控制的超时、nonce、目标映像、digest 或故障模式。

## 如何解释结果

- `PrepareAsync()` 只启动当前程序集所在目录的同名真实 apphost，命令行只有 `--frame-lite-handoff`，继承工作目录、环境和当前身份。匿名标准管道承载固定长度二进制帧（最大 96 字节）。不启用 shell/命令解释器、提权或命名监听服务。
- 双方校验系统读取的父 PID、实际进程映像绝对路径、会话、创建时间和活性。子保留同一个父进程内核对象，还核对两根管道两端的原始创建者。再用 32 字节父挑战、32 字节子挑战及分阶段 HMAC；任何认证数据都不落盘。
- `Accept()` 本身不代表开启。父在 15 秒内收到与本次挑战绑定的 READY 才取得 `Offer`；此 READY 仅表示子已创建隐藏 HWND。父应在最多 45 秒内复核实际配置和其他准入，失败就 `Dispose()`。未提交时 EOF 即取消。
- `Commit()` 把 64 个大写十六进制字符作为 **一次 proposal**；收到对应 ACK 后才写最终 SEAL。收执预算 3 秒；写 SEAL 成功是最后一项可失败的提交操作，没有「写了最终同意、却因等回执抛错」的窗口。传错 digest、收据损坏/丢失、取消或再次提交均不会生成另一张有效许可。
- `Commit()` 成功也不等于「帧格已开启」。子要求匹配 SEAL、原父进程以退出码 0 在有限时间内退出、并且管道在 SEAL 后精确 EOF。父退出预算 30 秒，于子发送 ACK 前锚定；暂停/延迟调度不会刷新期限。父退出回调失败时调用 `AbortFailedExit()`：尾随撤销字节让子即时丢弃；若撤销通道本身已坏，父在返回前等自建子退出或这次许可彻底过期。两条路都不强杀进程。
- 子验证通过才返回 digest。真正的主控还要在原 STA 线程同时获得既有的两把实例锁，并重算配置与检查运行条件；被另一实例抢锁或配置已变化都不应启帧格。本夹具只验证这一顺序和独立测试锁，不宣称模拟了真实后端、整套 GUI 或系统设置操作。

覆盖：WinExe→WinExe 真实握手、回执/撤销及竞争、未提交、重复提交和重复消费、通用宿主/外部父/同字节异目录、真父但第三进程创建的标准管道、单独或附加 CLI 参数、PID/创建时间/会话/nonce 篡改、过长消息、错误 READY/PROPOSE/ACK/SEAL、SEAL 丢失/迟到/带尾随、父非正常退出、旧 UI 退出异常及撤销写通道失效。另覆盖不发 READY、长期不提交、原父迟迟不退出，以及抢第二把锁。实际窗口确认与真实引擎写操作由别的针对性集成测试负责。
