# FrameLiteWireChecks（仅 QA，不随产品发布）

验证**实际交付/候选前端程序集**的轻量执行控制路径。不要把此处的受限宿主改成产品命令行入口，也不要把任一测试文件放入日常应用目录。测试不会启动正式应用、维护后端、真实游戏、更新器或安装器。

## 条件与运行

- Windows x64，非管理员账户，可创建独立桌面、运行本用户命名管道；.NET SDK `8.0.425`、runtime `8.0.31`、Python 3。CLI 使用仅本轮目录的 NuGet.Config（无源）、已安装 SDK 和包缓存；外部网络无需使用。
- 运行目录为仓库根。输入为本轮不可变的 **frontend-only** 编译/交付映像（`DeltaNFD.dll`、`DeltaNFD.FrameMini.dll`、实际 UI/SDK 依赖）。所有构建及测试数据限定在 `_buildcheck/frame-lite-20261202/wire/<标签>/`；必须用新标签，不覆盖已记录的结果。

```powershell
$env:PYTHONUTF8='1'; $env:PYTHONDONTWRITEBYTECODE='1'
$tools='_br222/s/tools/FrameLiteWireChecks'
python "$tools/prepare.py" '<候选或交付前端目录>' 'q-example'
$stage='_buildcheck/frame-lite-20261202/wire/q-example'
python "$tools/observe.py" "$stage/original" natural
foreach ($case in 'default','legitimate','failure','preexisting','old-game-journal','jit','steady') {
    python "$tools/observe.py" "$stage/single-probe" $case
    if ($LASTEXITCODE) { throw "查看该场景的 result.json 和 error.json：$case" }
}
```

## 真实性、限制与证据口径

- 准备器仅按白名单复制顶层程序集、静态 WinMD/PRI/XBF 与 DLL，不复制任何生产 EXE、官方后端、插件或可执行载荷目录；`BackendPaths.Resolve()` 必须正向解析到两个已知惰性 apphost，启动前锁定并核验它们的哈希。目录里包含可正常加载的 WinUI/XAML 文件；「未映射」不是因为把 UI DLL 从测试目录删掉。自包含投影使用交付的宿主配置和本地 CoreCLR，两个惰性后端使用机器已安装的同版本 8.0.31。
- `original` 中的前端、原生小窗、Shared、Contracts 等产品 DLL 字节不变。`single-probe` 与之相比，只有 `DeltaNFD.Shared.dll` 使用相同开发源码重编且**只替换管理员谓词体**；仅私有 marker、私有宿主、真实非管理员令牌同时存在时才能进入该分支。两个惰性子进程始终使用原始 Shared。在所有分支中，`DeltaNFD.dll` 和 `DeltaNFD.FrameMini.dll` 的 SHA 均与所测原件一致，未改主 EXE、IL、JIT 或系统令牌。
- 独立观察器在从未显示/切换的 GUID Win32 桌面上启动受限 QA WinExe。宿主在第一个产品数据服务前调用真正的 `ConfigureIsolatedDataRoot`，使用真实 Win32 小窗、LiveOperations、BackendClient 及命名管道；启动前验证零参与显示项，绝不初始化 App/WinUI、调用分辨率/时钟/硬件功能或访问网络。点击是向本进程真实小窗发送其正常 `WM_COMMAND/BN_CLICKED`，验证原生事件经过托管回调到 `StopAsync`；不是对玩家桌面的物理输入，也不替代完整界面交接视觉测试。
- 惰性子进程编译未经改动的 `BackendHost.cs`；使用真实 Contracts、CurrentUserOnly 管道、nonce、PID/启动时间/版本/映像路径/哈希等全部握手校验。仅标准 DTO 本地内存替代设备/进程操作；在后台 QA 进程内对 shutdown-order 的自进程属性设置为空实现，不修改真实进程设置。唯一后台持久写是本轮证据，产品前端仍按合同写其隔离设置/恢复证据。所有未知命令固定失败。`*.jsonl` 记录全部命令、结果、会话/请求 ID、送至管道的快照、还原/退出与同时间私有帧格标志。
- `natural` 证明原非管理员门禁实际生效且不启动后端；`default` 验证新用户默认配置，`legitimate` 模拟一个游戏目标正常持有 CPU/IO/内存三份优先级原值（真实后台把 Held 与 Unreconciled 都计为 3）及一份游戏节能原值。`failure` 注入 Procman 还原失败，要求独立 CPU 还原、标记和模块恢复证据保留；`preexisting` 反证不能把旧会话的未还原原值当作当前游戏状态；`old-game-journal` 反证本地非空的旧节能原值在进入后台前受保护。`jit` 另开诊断进程记录 CLR JIT 145 事件；其内存不作为常态结果。`steady` 保持相同默认配置及两路 IPC 超过 30 秒，宿主以 2 秒间隔读取真实状态，不额外发执行命令；观测时以阻塞事件让测量宿主休眠而不是忙轮询。
- 外部观察器使用 `VirtualQueryEx` / `GetMappedFileNameW` 遍历真实地址空间，同时包含 `MEM_IMAGE` 与 `MEM_MAPPED`，以免漏报托管 CLR 文件映射；另记录托管加载的程序集。分别报告 WinUI/XAML、Windows App SDK 基础 DLL、托管 WinRT 投影、.NET 主机/运行时、原生小窗。未映射是对观测时刻的描述，不将不同概念混为「不用 .NET」。内存为同一阶段 5 次 `GetProcessMemoryInfo` 的中位，Private Bytes=`PrivateUsage`，Working Set=`WorkingSetSize`；进程树用关联 PPID 与经路径检查、一直持有的子进程句柄验证。树工作集为相加，可能重复计算共享页，不声称是物理 RAM 独占用量。
- 主要证据：`projection.json`、`build-inputs.json`、各 `run-*/result.json`（命令时序和中位内存）、`observation-*.json`（映射/单次计数与句柄）、`phase-*.json`（实际 UI 和客户状态）、`start.json`、`stop.json`、`jit-events.json`、`<GUID>/official-backend-unconfirmed/procman.json`。本测试不是游戏内优化效果、玩家硬件/实际维护后端内存或完整返回壳层认证。
