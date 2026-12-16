# REFACTOR_TASKS.md — DeltaNFD 分阶段改良任务单

本任务单按 **风险从低到高、收益从快到深** 分为四个阶段。建议每次只向 Codex 派发 **1 个任务**，在本地审阅 `git diff` 并确认构建通过后，再推进下一个任务。

## 总览看板

| 编号 | 阶段 | 任务名称 | 风险等级 | 状态 |
| :--- | :--- | :--- | :--- | :--- |
| T01 | Phase 1 止血 | 清理生产 `ServiceLocator` 中的 `MockGpuOptimizer` | 低 | `[x]` 已完成 |
| T02 | Phase 1 止血 | 统一仓库门面、README 简介与版本号单一真相源 | 低 | `[ ]` 待开始（README 已由并行卫生分支先行处理） |
| T03 | Phase 1 止血 | 清理 `tools/` 临时草稿并按职责归档 | 低 | `[ ]` 待开始（待与 `SOURCE_FILES_SHA256.json` 同步收尾） |
| T04 | Phase 1 止血 | 统一 `.sln` 解决方案拓扑，消除游离项目 | 低 | `[x]` 已完成 |
| T05 | Phase 2 工程化 | 渐进迁移 `BackendSmokeTest` 至 xUnit 并精简 CI | 中 | `[x]` 首批已完成，后续批次待迁移 |
| T06 | Phase 2 工程化 | 治理关键路径上的宽泛/空 `catch` 异常吞咽 | 中 | `[ ]` 待开始 |
| T07 | Phase 3 架构攻坚 | 按职责拆分四大上帝类（`BxService` 等） | 中高 | `[ ]` 待开始 |
| T08 | Phase 3 架构攻坚 | 引入跨后端全局状态协调器并收敛 DWM/ACE 线上 Bug | 高 | `[ ]` 待开始 |
| T09 | Phase 3 架构攻坚 | 重构 UI/后端权限边界与后端进程拓扑 | 高 | `[ ]` 待开始 |
| T10 | Phase 4 UI/UX 瘦身 | 三步 UI/交互体验改良（通知收口、导航与控件语义、白话文案） | 中 | `[ ]` 待开始 |

## Phase 1：仓库卫生与低风险止血（建议优先连续完成）

### T01：清理生产环境中的 `MockGpuOptimizer` `[x]`

* **背景**：`src/DeltaNFD/Services/ServiceLocator.cs` 第 24 行至今仍直接挂载 `new MockGpuOptimizer()`（内含写死的假 RTX 4070 演示数据）。
* **目标文件**：
  * `src/DeltaNFD/Services/ServiceLocator.cs`
  * `src/DeltaNFD/Services/MockGpuOptimizer.cs`
  * 所有引用 `IGpuOptimizer` 或 `ServiceLocator.GpuOptimizer` 的前端视图/ViewModel
* **具体动作**：
  1. 全局检索 `MockGpuOptimizer` 与 `IGpuOptimizer` 的全部引用点，确认哪些 UI 页面仍在调用该接口。
  2. 若相关页面已废弃或被真实 GPU 后端替代，彻底移除死代码及 `MockGpuOptimizer.cs`；若仍需保留占位，将其改为仅在 `#if DEBUG` 显式开关下启用，或接入真实只读/后端实现，并在 UI 层明确标注未启用状态。
* **验收标准**：Release 构建下 `ServiceLocator.cs` 中不存在任何 `MockGpuOptimizer` 引用；主程序编译通过。

### T02：统一门面文档与版本号真相源

* **背景**：当前存在“三份文件三个版本”（`DeltaNFD.csproj` / `SOURCE_RELEASE.md` 为 `Beta0.95`，`README.md` 开头为 `# Alpha0.935 / 0.9350` 且缺少软件定位介绍，`update.json` 为 `Beta0.93-RC3`），且 GitHub 首页缺少 About 描述。
* **目标文件**：
  * `README.md`
  * `update.json`
  * `SOURCE_RELEASE.md`
  * `src/DeltaNFD/DeltaNFD.csproj`
* **具体动作**：
  1. 重写 `README.md` 顶部：补充清晰的软件简介（DeltaNFD 是什么、解决什么问题、适用系统、核心功能列表、安全与免责声明、源码构建快速入口），将过期的历史版本流水账迁移至 `CHANGELOG.md` 或 GitHub Releases。
  2. 对齐当前主分支在 `DeltaNFD.csproj`、`SOURCE_RELEASE.md` 与 `update.json` 中的版本策略（若 `update.json` 专用于线上稳定通道，需在文档与注释中写明其与开发分支版本的对应规则，避免歧义）。
  3. 产出一份简短的 GitHub 仓库 About 描述与 Topics 建议文案，供仓库管理员粘贴到 GitHub 设置页。
* **验收标准**：新访客读完 `README.md` 前 30 行即可理解项目定位、架构边界与构建方式；各版本文件无自相矛盾。

### T03：清理 `tools/` 临时调试文件并规范目录

* **背景**：`tools/` 下混放了 23 个子目录与 40 余个散落脚本/资源，包含 `meta-old.txt`、`meta-new.txt`、`smoke-insert.txt`、`repro-applytasks.ps1`、`dump-*.ps1` 等临时产物。
* **目标文件**：`tools/`、`.gitignore`、`.github/workflows/build.yml`、`installer/`（检查脚本引用路径）
* **具体动作**：
  1. 盘点 `tools/` 根目录所有散落文件，列出“发布/审计必需脚本”“离线修复工具”“一次性调试临时产物”三张清单。
  2. 删除确认为一次性临时产物的文件（删除前先确认未被 CI、installer 或任何文档引用），并在 `.gitignore` 中补充临时调试文件忽略规则。
  3. 将保留的脚本按用途归类（例如 `tools/release/`、`tools/repair/`），并同步更新 CI 与打包脚本中的路径引用。
* **验收标准**：`tools/` 根目录不再存在无主临时文本/调试脚本；现有 CI 与打包脚本路径校验全部通过。

### T04：统一解决方案拓扑（修复 `.sln` 脱节） `[x]`

* **背景**：`DeltaNFD.sln` 目前仅收录 14 个项目，`DeltaNFD.Mcp`、`DeltaNFD.AgentBridge`、`DeltaNFD.FileUpdater`、`DeltaNFD.UpdateCore`、3 个插件项目及二十余个 `tools/*Checks` 项目均游离在外。
* **目标文件**：`DeltaNFD.sln`（及按需新增 `DeltaNFD.Tools.sln`）
* **具体动作**：
  1. 将所有核心运行时与插件项目（`DeltaNFD.Mcp`、`DeltaNFD.AgentBridge`、`DeltaNFD.FileUpdater`、`DeltaNFD.UpdateCore`、`Example.Plugin.HardwareReport`、`Plugin.DpcTimerHold`、`Plugin.WeakNetBoost`）按 Solution Folder（如 `01-App`、`02-Core`、`03-Backends`、`04-Mcp`、`05-Plugins`、`06-Updater`）统一纳入 `DeltaNFD.sln`（仅纳入 Git 已追踪项目）。
  2. 将 `tools/` 下的检查/测试工程归入 `07-Tests` / `08-Tools` 文件夹，确保任意契约改动都能被 IDE 全局重构覆盖。
* **验收标准**：`dotnet build DeltaNFD.sln` 可覆盖全部已追踪核心应用、后端、MCP、更新器、插件与工具项目且零编译错误。

## Phase 2：测试体系与可观测性升级

### T05：将 `tools/BackendSmokeTest` 渐进迁移至 xUnit 并精简 CI

* **背景**：`tools/BackendSmokeTest/Program.cs` 高达 1,738 行，依赖大量 `--xxx-checks` 分支；`.github/workflows/build.yml` 长达 381 行，靠手工串联 `dotnet run`。
* **目标文件**：
  * `tests/DeltaNFD.UnitTests/`（新建 xUnit 测试项目）
  * `tools/BackendSmokeTest/`
  * `.github/workflows/build.yml`
* **具体动作**：
  1. 建立标准 xUnit 测试工程（如 `tests/DeltaNFD.UnitTests` 与 `tests/DeltaNFD.IntegrationTests`），并纳入 `.sln`。
  2. 第一批先将 `BackendSmokeTest` 中不依赖管理员权限的纯逻辑/契约/协议校验分支迁移为带 `[Trait("Category", "...")]` 的 xUnit `[Fact]` / `[Theory]` 用例，保留原入口直到全部迁移完成。
  3. 改造 `.github/workflows/build.yml`，使用 `dotnet test --logger trx` 替代手工逐行 `dotnet run`，启用并行执行并上传测试报告产物。
* **验收标准**：新 xUnit 工程可通过 `dotnet test` 独立运行并输出标准测试报告；CI 配置文件行数显著下降，且保留全部原有检查覆盖率。

### T06：治理关键路径上的宽泛与空 `catch` 异常吞咽

* **背景**：`src/` 下存在大量宽泛 `catch (Exception)` 与空 `catch`，在多进程状态机场景下极易引发静默降级和幽灵状态。
* **目标文件**：优先治理以下核心路径，切勿一次性全仓机械替换：
  1. `src/DeltaNFD/Services/Backends/BackendClient.cs`
  2. `src/DeltaNFD.Execution/BackendHost.cs`
  3. `src/DeltaNFD.Execution/Execution/CpuFrame/OfflineCpuSetRecovery.cs`
  4. DWM / ACE / 注册表写入与恢复相关模块
* **具体动作**：
  1. 用静态扫描统计上述核心路径中的所有空 `catch` 与无日志 `catch (Exception)`。
  2. 区分“预期可忽略异常”（如进程已退出 `ArgumentException` / `InvalidOperationException`、注册表键不存在）与“非预期故障”：前者收窄为具体异常类型并加简短注释，后者必须记录带操作 ID、目标路径与异常堆栈的结构化日志并反馈至状态存储。
* **验收标准**：上述 4 个核心路径中空 `catch` 归零；所有保留的宽泛捕获均有明确日志记录或错误上抛；受影响模块测试全绿。

## Phase 3：核心架构债务与线上高优 Bug 攻坚

### T07：按职责拆分四大上帝类

* **背景**：`BxService.cs`（2,477 行）、`FrameService.cs`（1,788 行）、`UpdateService.cs`（1,699 行）、`MainWindow.xaml.cs`（1,411 行）职责过度集中，维护与测试成本极高。
* **执行策略**：**每次只拆 1 个类**（细分为 `T07a`、`T07b`、`T07c`、`T07d` 四个独立子任务），严禁在一个 PR 里同时动四个文件。
  * `T07a` 拆 `MainWindow.xaml.cs`：将导航/托盘/热键/更新提示/窗口状态持久化剥离到独立 Presenter/Coordinator，UI 代码后台只保留视图绑定与窗口消息转发。
  * `T07b` 拆 `UpdateService.cs`：拆分为通道元数据拉取与校验、下载与哈希校验、安装与回滚调度三层。
  * `T07c` 拆 `FrameService.cs`：拆分为进程目标识别、时钟精度/DPC 联动、帧格策略应用与还原。
  * `T07d` 拆 `BxService.cs`：按 Tweak 领域拆分注册表/服务/安全项执行器，并将元数据解析与写前备份逻辑抽离为共享基类或管线。
* **验收标准**：每次拆分不改变对外行为，原有测试与新增针对子服务的单元测试全部通过，单文件体积显著下降。

### T08：建立跨后端全局状态协调器并收敛线上高频 Bug

* **背景**：GitHub Issues 集中暴露了跨模块联动失配问题：未启动游戏时触发 DWM 重启导致频繁黑屏（#10）、多款含 ACE 游戏误判与检测反复横跳（#2、#9）、更新后掉帧（#11）。
* **目标文件**：`DwmWatchdog`、ACE 检测与清理模块、`FrameService`、`BackendClient`
* **具体动作**：
  1. 设计单一的 **Runtime State Coordinator（运行态协调器）**，统一维护“目标游戏精确进程身份（完整路径 + PID + 启动时间 + 存活状态）”“ACE 状态”“当前激活的优化项”。
  2. 为 DWM 干预和 ACE 处理加上严格的协调器前置守卫：目标游戏未处于已核验运行态时，绝对禁止触发 DWM 重启或激进清理。
  3. 针对 #10、#2、#9 编写可复现的单元测试/状态机回归测试（模拟游戏未启动、多款 ACE 游戏共存、进程瞬间退出等边界场景）。
* **验收标准**：新增状态机回归测试覆盖上述全部边界场景并稳定通过；确认不再在非目标游戏运行态触发 DWM 重启。

### T09：重构权限边界与后端进程拓扑（高风险，需先出 RFC）

* **背景**：当前前端 WinUI 3 进程以高完整性（管理员）运行，被迫在 `AgentPipe.cs` 中降低命名管道完整性标签供 MCP 连接；同时 6 个独立 `WinExe` 后端共享同一个 `DeltaNFD.Execution` 程序集，造成“运行时多进程开销 + 编译期未解耦”的矛盾。
* **具体动作**：**本任务第一步只产出一份设计文档 `docs/RFC-Privilege-And-Backend-Topology.md`，经人工评审通过后再分步编码**：
  1. 评估将 WinUI 3 前端降回普通用户（中等完整性）权限、仅对特权执行宿主按需提权（UAC / Windows Service）的可行性与交互改造成本。
  2. 在以下两条路线中二选一：
     * **路线 A（收拢进程）**：将共享 `DeltaNFD.Execution` 的薄壳后端合并为 1–2 个特权宿主进程，大幅降低 IPC、打包体积与维护成本。
     * **路线 B（真模块化）**：将 `DeltaNFD.Execution` 按领域拆分为独立程序集，使各后端只装载本领域代码。
* **验收标准**：形成包含迁移路径、回滚方案、对 MCP 与插件影响评估的完整 RFC 文档，获确认后再立项实施。

## Phase 4：UI/UX 与人机交互瘦身（对应 Alpha0.96 与 Issue #8/#9 反馈）

### T10：三步 UI/交互体验改良（按 `T10a` → `T10b` → `T10c` 分拆执行）

* **背景**：`Alpha0.96` 存在满屏不可关 `InfoBar`（“牛皮癣”）、新旧双轨导航超过 20 个入口、系统优化页“拨动开关不生效”、以及底层术语与免责长文堆砌等问题（对应 GitHub Issue #8、#9）。**无需推倒重画主题，按以下三步分拆实施：**

#### T10a：收口全局通知条，消除“牛皮癣”并修复导航坏点
* **目标文件**：
  * `src/DeltaNFD/MainWindow.xaml`（及对应 ViewModel/代码后台）
  * `src/DeltaNFD/Views/DashboardPage.xaml`
  * 低内存配置引导页相关视图与导航命令
* **具体动作**：
  1. 将 `MainWindow.xaml` 顶部的 8 个堆叠 `InfoBar` 整合为**同一时间最多展示 1 条最高优先级横幅**，其余提示收敛至右上角“通知中心”抽屉/角标。
  2. 移除 `DashboardPage.xaml` 中对建议类 `InfoBar`（如 `TimerWarning`、`LowMemoryWarning`）写死的 `IsClosable="False"`，支持用户关闭并持久化“不再提醒”偏好。
  3. 排查并修复 Issue #9 反馈的【低内存配置引导】中“返回主页”按钮点击无响应问题。
* **验收标准**：首页首屏顶部不再出现多条 `InfoBar` 叠罗汉；建议类提示均可关闭并持久化；低内存引导页返回主页按钮恢复正常；现有 UI 密度检查通过。

#### T10b：收拢双轨导航并修正反直觉控件语义
* **目标文件**：
  * `src/DeltaNFD/MainWindow.xaml`
  * `src/DeltaNFD/Views/SystemOptimizePage.xaml`
  * 设置页（专家模式开关）
* **具体动作**：
  1. 将底部折叠的 12 项“经典目录”（`ClassicToolsNavigationItem`）默认隐藏，收进软件设置中的**“显示经典/专家目录”**开关；默认侧边栏只保留玩家工作台 5–6 个核心入口。
  2. 改造 `SystemOptimizePage.xaml` 的“草稿待提交”交互：将“拨动后并不生效”的 `ToggleSwitch` 改为明确的 **`CheckBox`（待变更勾选框）+ 底部浮动保存栏（显示“已选 N 项变更 / 撤销 / 一键应用”）**，消除“拨了开关以为生效”的心理落差。
* **验收标准**：默认启动时侧边栏不再出现新旧双轨 20+ 入口；系统优化页控件语义与实际提交行为一致；导航与设置项测试通过。

#### T10c：重写玩家向“人话”文案层并折叠技术细节
* **目标文件**：
  * `src/DeltaNFD/Views/DashboardPage.xaml`
  * `src/DeltaNFD/Views/FramePage.xaml`
  * `src/DeltaNFD/Views/OptimalClockPage.xaml`
  * 相关字符串资源/ViewModel 提示文案
* **具体动作**：
  1. 按“**作用 + 预期效果**”原则重写首页、一键帧格页和钟摆计划页的主界面文案，每张功能卡片主文本控制在 1–2 句白话，去除冗余防御性套话。
  2. 将注册表键名（如 `GlobalTimerResolutionRequests`）、底层工具名（`DPC 1.4.0 EXE`）、精细毫秒档位（`0.5000~0.5500 ms`）以及长段免责说明统一折叠进“查看技术细节 / 风险说明”展开区或详情弹窗，并精简 `OptimalClockPage.xaml` 的多层 `Expander` 嵌套。
* **验收标准**：普通玩家在不展开技术详情的情况下能直接看懂每个核心按钮的用途与风险；不丢失任何必要的安全风险提示；文案与 UI 密度检查全绿。

## 给 Codex 的标准启动口令（直接复制使用）

每次开启一个任务时，只需在本地仓库根目录对 Codex 说：

> 请先阅读根目录的 `AGENTS.md` 和 `REFACTOR_TASKS.md`。本轮严格按照 `AGENTS.md` 的红线和工作流，**只执行任务 `T05`**（或指定子任务如 `T10a`）。先向我汇报你查到的引用点和修改计划，确认无误后再动手修改，完成后跑完验证并按 `AGENTS.md` 第 4 节格式输出交接报告。
