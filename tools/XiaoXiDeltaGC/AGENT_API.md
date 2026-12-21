# 晓夕洲GC检测工具 (`XiaoXiDeltaGC` v3.2.0) — Agent 本地控制接口文档

> **安全边界**：本接口仅绑定本机回环地址 `127.0.0.1`（局域网与公网均不可访问），默认免令牌直连，不触碰游戏进程与 ACE 反作弊。可通过软件左下角 **`更多与工具 ▾ → 本机 Agent API`** 随时一键启停，或通过启动参数 `--no-api` 关闭。

---

## 一、快速发现与连接

1. **默认地址**：`http://127.0.0.1:19731`（若端口被占用，自动向后顺延 `19731..19750`）。
2. **自定义端口 / 禁用**：
   - `XiaoXiDeltaGC.exe --api-port=19800`
   - `XiaoXiDeltaGC.exe --no-api`
3. **自动发现文件**（软件启动并开启 API 时自动写入，关闭或停止 API 时自动删除）：
   - 路径：`%LOCALAPPDATA%\XiaoXiDeltaGC\agent_api.json`
   - 内容示例：
     ```json
     {
       "app": "XiaoXiDeltaGC",
       "nameCn": "晓夕洲GC检测工具",
       "version": "3.2.0",
       "pid": 12345,
       "host": "127.0.0.1",
       "port": 19731,
       "url": "http://127.0.0.1:19731",
       "helpUrl": "http://127.0.0.1:19731/api/v1/help",
       "authRequired": false,
       "startedAt": "2026-12-16 14:30:00"
     }
     ```
4. **Agent 自探索入口**：直接 `GET http://127.0.0.1:19731/api/v1/help` 即可获取完整路由清单与参数说明。

---

### 本地 ETL 分析

POST /api/v1/etl/load 接收 UTF-8 JSON，例如 {"path":"D:\\traces\\game.etl","offsetSec":0,"autoFocus":false}。路径必须为本地 .etl 完整路径。偏移以秒为单位，正值后移游戏时间。请求等待扫描完成，大文件请预留足够时间。没有当前日志时独立分析。该接口仅打开已有文件，不会启动录制或申请管理员权限。

GET /api/v1/etl/summary 可附加 ?index=0 指定日志会话，独立分析请省略 index。成功时两个接口均返回 {"ok":true,"summary":{...}}，不含 ETL 文件名和路径。先检查 TimeRangeOverlapped 和 TimeMismatchMessage，再读取 WindowSummaries、BaselineSummary、BurstWindowSummary、GlobalTopHotspots 和 GlobalSummary。时间无交集时没有窗口，缺少通道时请检查 HasCpuScheduleData、HasReadyThread、HasSampledProfile、HasGpuChannel 和 HasDiskChannel。系统事件只用于同期对照。

参数错误返回 400，暂无报告返回 404，忙碌或取消返回 409，文件解析失败返回 422。

## 二、读取类接口 (`GET`)

| 路由 | 查询参数 | 说明 |
| :--- | :--- | :--- |
| `GET /api/v1/help` | 无 | 返回本服务的完整路由 Schema 与版本信息 |
| `GET /api/v1/status` | 无 | 返回软件运行状态：`busy`、当前页签、筛选条件、实时监听状态、浮窗状态、已加载会话数及当前会话名 |
| `GET /api/v1/sessions` | 无 | 返回当前已加载的全部日志会话摘要（CPU、显卡/伪装、`-corelimit`、全角参数告警、`NT`、GC P50/P90/Max、估算 FPS、Jank/微卡顿、周期性卡顿摘要、PSO、流送池、健康评级） |
| `GET /api/v1/session/current` | `?index=N`（可选） | 返回当前（或指定序号 `N`）会话的**完整结构化体检 JSON**：`meta`、`gc`、`fps`、`janks`、`periodicStutter`、`shaderStutter`（着色器卡顿占比与重预热界限）、`acePbcStorm`（后台突发卡顿簇）、`frameSpikes`、`heavyTasksTop`、`memory`、`diagnosis` |
| `GET /api/v1/events` | `?type=...&filter=...&limit=300&index=N` | 按类型读取明细数组：`type` 可选 `gc` / `fps` / `jank` / `spikes` / `purewait` / `heavy` / `pso` / `memory` / `hotplug`；`filter` 可选 `game30s` / `gameAll` / `all`；`limit` 上限 `5000` |
| `GET /api/v1/report/markdown` | `?compare=0\|1&raw=0\|1&index=N` | 获取当前会话体检报告或全会话对比 Markdown（`raw=1` 直接返回 `text/markdown`，默认返回 JSON `{ ok, markdown }`） |
| `GET /api/v1/prompt` | `?scenario=auto\|general\|external_wpr\|gc_cpu\|shader_vram\|web_chat\|remote_forensic&mode=local\|web&raw=0\|1&index=N` | 获取动态拼装的 AI Agent 联合排障提示词（自动按当前日志命中卡顿推荐最佳剧本，内含实测摘要、本机 API 地址与反作弊只读红线） |
| `GET /api/v1/screenshot` | `?target=main\|hud&format=png\|base64` | 截取当前主窗口（`main`）或置顶浮窗（`hud`）画面，支持二进制 PNG 或 Base64 JSON |

---

## 三、操控类接口 (`POST`，Body 为 UTF-8 JSON)

| 路由 | JSON Body 示例 | 说明 |
| :--- | :--- | :--- |
| `POST /api/v1/scan` | `{ "wait": true, "timeoutSec": 120 }` | 触发自动扫描本机三角洲 `Saved\Logs` 目录并加载 |
| `POST /api/v1/load` | `{ "path": "C:\\Users\\...\\Logs.7z", "wait": true, "timeoutSec": 180 }` | 遥控加载指定 `.log` / `.zip` / `.7z` / `.rar` / 文件夹（支持中文路径，默认阻塞等待解析完成后返回全部会话摘要） |
| `POST /api/v1/session/select` | `{ "index": 0 }` 或 `{ "name": "DeltaForce.log" }` | 切换当前展示的日志会话（支持精确序号或文件名模糊匹配） |
| `POST /api/v1/tab` | `{ "tab": "overview\|gc\|fps\|jank\|events\|memory\|hardware\|agent\|compare" }` 或 `{ "index": 0..6 }` | 切换主界面导航及对应子视图（100% 向后兼容旧版 `0..5` 与 `gc/fps/jank/memory/hardware/agent`） |
| `POST /api/v1/filter` | `{ "gcFilter": "game30s\|gameAll\|all", "combatJankOnly": true }` | 切换 GC 时间线口径或 Jank/微卡顿的实战过滤开关 |
| `POST /api/v1/live` | `{ "action": "start\|stop", "path": "可选 DeltaForce.log 路径" }` | 开启或停止纯只读实时日志监听（省略 `path` 时自动定位本机最新 `DeltaForce.log`） |
| `POST /api/v1/hud` | `{ "visible": true, "clickThrough": false, "opacity": 0.85 }` | 遥控置顶迷你浮窗的显示/隐藏、鼠标穿透与透明度（`0.35`–`1.0`） |
| `POST /api/v1/export` | `{ "kind": "md\|compare_md\|csv\|png_gc\|png_fps\|png_mem\|png_hud\|png_main", "path": "D:\\out\\gc.png" }` | 将 Markdown 报告、CSV 明细、高清曲线 PNG 或窗口截图导出到指定路径（自动创建父目录） |
| `POST /api/v1/window` | `{ "action": "focus\|restore\|minimize\|close" }` | 遥控主窗口前置聚焦、还原、最小化或优雅退出 |

---

## 四、调用示例

### PowerShell 5.1 / 7+

```powershell
# 1. 自动读取发现文件获取当前端口
$cfg = Get-Content "$env:LOCALAPPDATA\XiaoXiDeltaGC\agent_api.json" -Raw | ConvertFrom-Json
$base = $cfg.url

# 2. 让软件加载一份 .7z / .zip / .log 并等待解析完成
$body = @{ path = "C:\Path\To\Logs.7z"; wait = $true } | ConvertTo-Json
$res = Invoke-RestMethod -Method Post -Uri "$base/api/v1/load" -ContentType "application/json; charset=utf-8" -Body ([System.Text.Encoding]::UTF8.GetBytes($body))
$res.sessions | Format-Table displayName, cpu, coreLimit, gcP50Ms, estFpsMean, combatRealJankCount

# 3. 读取完整体检 JSON（GC / FPS / Jank / 微卡顿 / 诊断建议）
$detail = Invoke-RestMethod "$base/api/v1/session/current"
$detail.session.diagnosis.headline
$detail.session.diagnosis.recommendedLaunchFlag

# 4. 切到「卡顿元凶 & Jank」页签、打开浮窗并导出 GC 曲线图
Invoke-RestMethod -Method Post -Uri "$base/api/v1/tab" -ContentType "application/json" -Body '{"tab":"jank"}'
Invoke-RestMethod -Method Post -Uri "$base/api/v1/hud" -ContentType "application/json" -Body '{"visible":true,"opacity":0.85}'
Invoke-RestMethod -Method Post -Uri "$base/api/v1/export" -ContentType "application/json" -Body '{"kind":"png_gc","path":"D:\\gc_chart.png"}'
```

### Python (`urllib` 零依赖)

```python
import json, os, urllib.request

disc = os.path.join(os.environ["LOCALAPPDATA"], "XiaoXiDeltaGC", "agent_api.json")
base = json.load(open(disc, encoding="utf-8"))["url"]

def api(path, payload=None):
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib.request.Request(
        base + path,
        data=data,
        headers={"Content-Type": "application/json; charset=utf-8"} if data else {},
        method="POST" if data is not None else "GET",
    )
    with urllib.request.urlopen(req, timeout=180) as r:
        return json.loads(r.read().decode("utf-8"))

print(api("/api/v1/status"))
print(api("/api/v1/load", {"path": r"C:\Path\To\Logs.7z", "wait": True}))
detail = api("/api/v1/session/current")["session"]
print("GC P50:", detail["gc"]["game30s"]["p50"], "ms")
print("建议:", detail["diagnosis"]["recommendedLaunchFlag"])
```
