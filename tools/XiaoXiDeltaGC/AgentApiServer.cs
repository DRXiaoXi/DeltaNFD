using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace XiaoXiDeltaGC
{
    internal interface IAgentHost
    {
        T InvokeOnUi<T>(Func<T> func);
        void InvokeOnUi(Action action);

        Dictionary<string, object> GetUiStatusSnapshot();
        List<SessionResult> GetSessionsSnapshot();
        SessionResult GetSessionSnapshot(int? index);

        Task<bool> TriggerAutoScanAsync(int timeoutMs);
        Task<bool> TriggerLoadPathAsync(string path, int timeoutMs);
        bool SelectSessionByIndexOrName(int? index, string name);
        bool SwitchTabByNameOrIndex(string tabName, int? index);
        void SetFilters(string gcFilter, bool? combatJankOnly);
        Dictionary<string, object> ControlLiveMonitor(string action, string path);
        Dictionary<string, object> ControlHud(bool? visible, bool? clickThrough, double? opacity);
        string ExportArtifact(string kind, string outputPath);
        byte[] CaptureScreenshotPng(string target);
        void ControlWindow(string action);
    }

    internal sealed class AgentApiServer : IDisposable
    {
        public const int DefaultPort = 19731;
        private const int MaxFallbackPorts = 20;

        private readonly IAgentHost _host;
        private readonly JavaScriptSerializer _json;
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private bool _disposed;

        public bool IsRunning { get; private set; }
        public int Port { get; private set; }
        public string BaseUrl { get { return IsRunning ? string.Format("http://127.0.0.1:{0}", Port) : ""; } }
        public string DiscoveryFilePath { get; private set; }

        public AgentApiServer(IAgentHost host)
        {
            _host = host;
            _json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
            string lad = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            DiscoveryFilePath = Path.Combine(lad, "XiaoXiDeltaGC", "agent_api.json");
        }

        public bool Start(int preferredPort, bool strictPort, out string errorMsg)
        {
            errorMsg = null;
            if (IsRunning) return true;

            int startPort = preferredPort > 0 ? preferredPort : DefaultPort;
            int attempts = strictPort ? 1 : MaxFallbackPorts;

            Exception lastEx = null;
            for (int i = 0; i < attempts; i++)
            {
                int candidate = startPort + i;
                try
                {
                    var tcp = new TcpListener(IPAddress.Loopback, candidate);
                    tcp.Start();
                    _listener = tcp;
                    Port = candidate;
                    IsRunning = true;
                    _cts = new CancellationTokenSource();
                    WriteDiscoveryFile();
                    Task.Run(() => AcceptLoop(_cts.Token));
                    return true;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            errorMsg = lastEx != null ? lastEx.Message : "无法绑定本机端口";
            return false;
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            try { if (_cts != null) _cts.Cancel(); } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
            _listener = null;
            RemoveDiscoveryFileIfOwned();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }

        private void WriteDiscoveryFile()
        {
            try
            {
                string dir = Path.GetDirectoryName(DiscoveryFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var payload = new Dictionary<string, object>
                {
                    { "app", "XiaoXiDeltaGC" },
                    { "nameCn", "晓夕洲GC检测工具" },
                    { "version", "3.2.0" },
                    { "pid", Process.GetCurrentProcess().Id },
                    { "host", "127.0.0.1" },
                    { "port", Port },
                    { "url", BaseUrl },
                    { "helpUrl", BaseUrl + "/api/v1/help" },
                    { "authRequired", false },
                    { "startedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
                };
                File.WriteAllText(DiscoveryFilePath, _json.Serialize(payload), new UTF8Encoding(false));
            }
            catch { }
        }

        private void RemoveDiscoveryFileIfOwned()
        {
            try
            {
                if (!File.Exists(DiscoveryFilePath)) return;
                string txt = File.ReadAllText(DiscoveryFilePath, Encoding.UTF8);
                var obj = _json.DeserializeObject(txt) as Dictionary<string, object>;
                if (obj != null && obj.ContainsKey("pid"))
                {
                    int pid = Convert.ToInt32(obj["pid"]);
                    if (pid == Process.GetCurrentProcess().Id)
                        File.Delete(DiscoveryFilePath);
                }
            }
            catch { }
        }

        private void AcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                TcpClient client = null;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch
                {
                    if (ct.IsCancellationRequested || !IsRunning) break;
                    continue;
                }
                var c = client;
                Task.Run(() => HandleClient(c));
            }
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 10000;
                    using (var ns = client.GetStream())
                    {
                        string method, path, body;
                        Dictionary<string, string> query;
                        if (!ReadHttpRequest(ns, out method, out path, out query, out body))
                        {
                            WriteJson(ns, 400, "Bad Request", new Dictionary<string, object> { { "ok", false }, { "error", "Malformed HTTP request" } });
                            return;
                        }

                        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteEmpty(ns, 204, "No Content");
                            return;
                        }

                        DispatchRequest(ns, method, path, query, body);
                    }
                }
                catch { }
            }
        }

        private void DispatchRequest(NetworkStream ns, string method, string path, Dictionary<string, string> query, string body)
        {
            try
            {
                string normPath = (path ?? "/").TrimEnd('/');
                if (normPath.Length == 0) normPath = "/";

                if (method == "GET")
                {
                    if (normPath == "/" || normPath == "/api/v1/help" || normPath == "/api/v1")
                    {
                        WriteJson(ns, 200, "OK", BuildHelpSchema());
                        return;
                    }
                    if (normPath == "/api/v1/status")
                    {
                        var st = _host.InvokeOnUi(() => _host.GetUiStatusSnapshot());
                        st["apiUrl"] = BaseUrl;
                        st["apiPort"] = Port;
                        st["discoveryFile"] = DiscoveryFilePath;
                        WriteJson(ns, 200, "OK", st);
                        return;
                    }
                    if (normPath == "/api/v1/sessions")
                    {
                        var sessions = _host.InvokeOnUi(() => _host.GetSessionsSnapshot());
                        var list = new List<object>();
                        for (int i = 0; i < sessions.Count; i++) list.Add(SerializeSessionSummary(sessions[i], i));
                        WriteJson(ns, 200, "OK", new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "count", list.Count },
                            { "sessions", list }
                        });
                        return;
                    }
                    if (normPath == "/api/v1/session/current" || normPath == "/api/v1/session")
                    {
                        int? idx = TryGetIntQuery(query, "index");
                        var sess = _host.InvokeOnUi(() => _host.GetSessionSnapshot(idx));
                        if (sess == null)
                        {
                            WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "当前没有已加载的日志会话" } });
                            return;
                        }
                        WriteJson(ns, 200, "OK", new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "session", SerializeSessionDetail(sess) }
                        });
                        return;
                    }
                    if (normPath == "/api/v1/events")
                    {
                        int? idx = TryGetIntQuery(query, "index");
                        string type = GetQuery(query, "type", "gc").ToLowerInvariant();
                        string filter = GetQuery(query, "filter", "game30s").ToLowerInvariant();
                        int limit = TryGetIntQuery(query, "limit") ?? 300;
                        if (limit < 1) limit = 1;
                        if (limit > 5000) limit = 5000;

                        var sess = _host.InvokeOnUi(() => _host.GetSessionSnapshot(idx));
                        if (sess == null)
                        {
                            WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "当前没有已加载的日志会话" } });
                            return;
                        }
                        WriteJson(ns, 200, "OK", SerializeEvents(sess, type, filter, limit));
                        return;
                    }
                    if (normPath == "/api/v1/report/markdown")
                    {
                        bool compare = GetQuery(query, "compare", "0") == "1" || GetQuery(query, "compare", "").Equals("true", StringComparison.OrdinalIgnoreCase);
                        int? idx = TryGetIntQuery(query, "index");
                        string md = _host.InvokeOnUi(() =>
                        {
                            if (compare)
                            {
                                var all = _host.GetSessionsSnapshot();
                                return all.Count > 0 ? ReportExporter.BuildComparisonMarkdown(all) : null;
                            }
                            var s = _host.GetSessionSnapshot(idx);
                            return s != null ? ReportExporter.BuildSessionMarkdown(s) : null;
                        });
                        if (md == null)
                        {
                            WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "暂无可导出的会话报告" } });
                            return;
                        }
                        string raw = GetQuery(query, "raw", "0");
                        if (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteBytes(ns, 200, "OK", "text/markdown; charset=utf-8", Encoding.UTF8.GetBytes(md));
                        }
                        else
                        {
                            WriteJson(ns, 200, "OK", new Dictionary<string, object> { { "ok", true }, { "markdown", md } });
                        }
                        return;
                    }
                    if (normPath == "/api/v1/prompt")
                    {
                        int? idx = TryGetIntQuery(query, "index");
                        string scKey = GetQuery(query, "scenario", "auto");
                        string mode = GetQuery(query, "mode", "local").ToLowerInvariant();
                        string raw = GetQuery(query, "raw", "0");
                        bool useLocalApi = (mode != "web");

                        var sess = _host.InvokeOnUi(() => _host.GetSessionSnapshot(idx));
                        AgentPromptScenario rec = AgentPromptBuilder.RecommendScenario(sess);
                        AgentPromptScenario chosen = AgentPromptBuilder.ParseScenarioKey(scKey, sess);
                        var scInfo = AgentPromptBuilder.GetInfo(chosen);
                        string promptText = AgentPromptBuilder.BuildPrompt(sess, chosen, useLocalApi, BaseUrl, null);

                        if (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteBytes(ns, 200, "OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(promptText));
                        }
                        else
                        {
                            WriteJson(ns, 200, "OK", new Dictionary<string, object>
                            {
                                { "ok", true },
                                { "scenario", scInfo.Key },
                                { "recommendedScenario", AgentPromptBuilder.GetInfo(rec).Key },
                                { "mode", useLocalApi ? "local" : "web" },
                                { "title", scInfo.Title },
                                { "prompt", promptText }
                            });
                        }
                        return;
                    }
                    if (normPath == "/api/v1/update/check")
                    {
                        var cfg = AppUpdater.LoadConfig();
                        string overrideManifest = GetQuery(query, "manifestUrl", null);
                        if (!string.IsNullOrWhiteSpace(overrideManifest)) cfg.CustomManifestUrl = overrideManifest.Trim();
                        var res = AppUpdater.CheckForUpdate(cfg, CancellationToken.None);
                        object relObj = null;
                        if (res.Release != null)
                        {
                            relObj = new Dictionary<string, object>
                            {
                                { "version", res.Release.Version },
                                { "publishedAt", res.Release.PublishedAt },
                                { "notes", res.Release.Notes },
                                { "releasePageUrl", res.Release.ReleasePageUrl },
                                { "downloadUrl", res.Release.DownloadUrl },
                                { "assetName", res.Release.AssetName },
                                { "expectedSha256", res.Release.ExpectedSha256 },
                                { "expectedSize", res.Release.ExpectedSize },
                                { "sourceLabel", res.Release.SourceLabel }
                            };
                        }
                        WriteJson(ns, 200, "OK", new Dictionary<string, object>
                        {
                            { "ok", res.Success },
                            { "notConfigured", res.NotConfigured },
                            { "hasUpdate", res.HasUpdate },
                            { "currentVersion", res.CurrentVersion },
                            { "checkedVia", res.CheckedVia },
                            { "error", res.ErrorMessage },
                            { "release", relObj }
                        });
                        return;
                    }
                    if (normPath == "/api/v1/screenshot")
                    {
                        string target = GetQuery(query, "target", "main");
                        byte[] png = _host.InvokeOnUi(() => _host.CaptureScreenshotPng(target));
                        if (png == null || png.Length == 0)
                        {
                            WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "目标窗口未打开或无法截图: " + target } });
                            return;
                        }
                        string fmt = GetQuery(query, "format", "png");
                        if (fmt.Equals("base64", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteJson(ns, 200, "OK", new Dictionary<string, object>
                            {
                                { "ok", true },
                                { "target", target },
                                { "bytes", png.Length },
                                { "pngBase64", Convert.ToBase64String(png) }
                            });
                        }
                        else
                        {
                            WriteBytes(ns, 200, "OK", "image/png", png);
                        }
                        return;
                    }

                    WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "Unknown GET route: " + normPath } });
                    return;
                }

                if (method == "POST")
                {
                    var req = ParseJsonDict(body);

                    if (normPath == "/api/v1/scan")
                    {
                        bool wait = GetBool(req, "wait", true);
                        int timeoutMs = (GetInt(req, "timeoutSec") ?? 120) * 1000;
                        Task<bool> t = _host.TriggerAutoScanAsync(timeoutMs);
                        bool completed = !wait || t.GetAwaiter().GetResult();
                        var st = _host.InvokeOnUi(() => _host.GetUiStatusSnapshot());
                        WriteJson(ns, 200, "OK", new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "completed", completed },
                            { "status", st }
                        });
                        return;
                    }

                    if (normPath == "/api/v1/load")
                    {
                        string loadPath = GetStr(req, "path");
                        if (string.IsNullOrWhiteSpace(loadPath))
                        {
                            WriteJson(ns, 400, "Bad Request", new Dictionary<string, object> { { "ok", false }, { "error", "缺少参数 path（支持 .log / .zip / .7z / .rar / 文件夹）" } });
                            return;
                        }
                        if (!File.Exists(loadPath) && !Directory.Exists(loadPath))
                        {
                            WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "目标路径不存在: " + loadPath } });
                            return;
                        }
                        bool wait = GetBool(req, "wait", true);
                        int timeoutMs = (GetInt(req, "timeoutSec") ?? 180) * 1000;
                        Task<bool> t = _host.TriggerLoadPathAsync(loadPath, timeoutMs);
                        bool completed = !wait || t.GetAwaiter().GetResult();
                        var st = _host.InvokeOnUi(() => _host.GetUiStatusSnapshot());
                        var sessions = _host.InvokeOnUi(() => _host.GetSessionsSnapshot());
                        var summaries = new List<object>();
                        for (int i = 0; i < sessions.Count; i++) summaries.Add(SerializeSessionSummary(sessions[i], i));
                        WriteJson(ns, 200, "OK", new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "completed", completed },
                            { "sessionCount", summaries.Count },
                            { "sessions", summaries },
                            { "status", st }
                        });
                        return;
                    }

                    if (normPath == "/api/v1/session/select")
                    {
                        int? idx = GetInt(req, "index");
                        string name = GetStr(req, "name");
                        bool ok = _host.InvokeOnUi(() => _host.SelectSessionByIndexOrName(idx, name));
                        if (!ok)
                        {
                            WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "未找到匹配的会话 index/name" } });
                            return;
                        }
                        var cur = _host.InvokeOnUi(() => _host.GetSessionSnapshot(null));
                        WriteJson(ns, 200, "OK", new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "selected", cur != null ? cur.DisplayName : null },
                            { "session", cur != null ? SerializeSessionDetail(cur) : null }
                        });
                        return;
                    }

                    if (normPath == "/api/v1/tab")
                    {
                        string tab = GetStr(req, "tab");
                        int? idx = GetInt(req, "index");
                        bool ok = _host.InvokeOnUi(() => _host.SwitchTabByNameOrIndex(tab, idx));
                        if (!ok)
                        {
                            WriteJson(ns, 400, "Bad Request", new Dictionary<string, object> { { "ok", false }, { "error", "无效页签，可选: overview / gc / fps / jank / events / memory / hardware / agent / compare 或 0..6" } });
                            return;
                        }
                        WriteJson(ns, 200, "OK", new Dictionary<string, object> { { "ok", true }, { "status", _host.InvokeOnUi(() => _host.GetUiStatusSnapshot()) } });
                        return;
                    }

                    if (normPath == "/api/v1/filter")
                    {
                        string gcFilter = GetStr(req, "gcFilter");
                        bool? combatJankOnly = GetNullableBool(req, "combatJankOnly");
                        _host.InvokeOnUi(() => _host.SetFilters(gcFilter, combatJankOnly));
                        WriteJson(ns, 200, "OK", new Dictionary<string, object> { { "ok", true }, { "status", _host.InvokeOnUi(() => _host.GetUiStatusSnapshot()) } });
                        return;
                    }

                    if (normPath == "/api/v1/live")
                    {
                        string action = GetStr(req, "action") ?? "start";
                        string lpath = GetStr(req, "path");
                        var res = _host.InvokeOnUi(() => _host.ControlLiveMonitor(action, lpath));
                        WriteJson(ns, 200, "OK", res);
                        return;
                    }

                    if (normPath == "/api/v1/hud")
                    {
                        bool? visible = GetNullableBool(req, "visible");
                        bool? clickThrough = GetNullableBool(req, "clickThrough");
                        double? opacity = GetDouble(req, "opacity");
                        var res = _host.InvokeOnUi(() => _host.ControlHud(visible, clickThrough, opacity));
                        WriteJson(ns, 200, "OK", res);
                        return;
                    }

                    if (normPath == "/api/v1/export")
                    {
                        string kind = GetStr(req, "kind") ?? "md";
                        string outPath = GetStr(req, "path");
                        if (string.IsNullOrWhiteSpace(outPath))
                        {
                            WriteJson(ns, 400, "Bad Request", new Dictionary<string, object> { { "ok", false }, { "error", "缺少输出路径参数 path" } });
                            return;
                        }
                        string saved = _host.InvokeOnUi(() => _host.ExportArtifact(kind, outPath));
                        WriteJson(ns, 200, "OK", new Dictionary<string, object> { { "ok", true }, { "kind", kind }, { "path", saved } });
                        return;
                    }

                    if (normPath == "/api/v1/window")
                    {
                        string action = GetStr(req, "action") ?? "focus";
                        _host.InvokeOnUi(() => _host.ControlWindow(action));
                        WriteJson(ns, 200, "OK", new Dictionary<string, object> { { "ok", true }, { "action", action } });
                        return;
                    }

                    WriteJson(ns, 404, "Not Found", new Dictionary<string, object> { { "ok", false }, { "error", "Unknown POST route: " + normPath } });
                    return;
                }

                WriteJson(ns, 405, "Method Not Allowed", new Dictionary<string, object> { { "ok", false }, { "error", "Only GET and POST are supported" } });
            }
            catch (Exception ex)
            {
                WriteJson(ns, 500, "Internal Server Error", new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
            }
        }

        private Dictionary<string, object> BuildHelpSchema()
        {
            return new Dictionary<string, object>
            {
                { "app", "XiaoXiDeltaGC (晓夕洲GC检测工具)" },
                { "version", "3.2.0" },
                { "baseUrl", BaseUrl },
                { "discoveryFile", DiscoveryFilePath },
                { "auth", "none (127.0.0.1 loopback only)" },
                { "routes", new object[]
                    {
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/status" }, { "desc", "读取软件运行状态、页签、实时监听、浮窗与已加载会话数" } },
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/sessions" }, { "desc", "列出当前加载的全部日志会话及核心指标摘要（含周期卡顿、着色器重预热与后台突发卡顿簇）" } },
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/session/current" }, { "desc", "读取当前（或 ?index=N）会话的完整结构化体检 JSON（GC/FPS/Jank/周期卡顿/着色器/突发卡顿簇/元凶/内存/硬件/诊断）" } },
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/events" }, { "desc", "读取详细事件数组：?type=gc|fps|jank|spikes|purewait|heavy|pso|memory|hotplug&filter=game30s|gameAll|all&limit=300" } },
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/report/markdown" }, { "desc", "获取完整 Markdown 报告（?compare=1 获取多会话对比表，?raw=1 返回纯文本）" } },
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/prompt" }, { "desc", "获取场景化 AI Agent 排障提示词：?scenario=auto|general|external_wpr|gc_cpu|shader_vram|web_chat|remote_forensic&mode=local|web&raw=0|1" } },
                        new Dictionary<string, object> { { "method", "GET" }, { "path", "/api/v1/screenshot" }, { "desc", "截取主窗口或浮窗画面：?target=main|hud&format=png|base64" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/scan" }, { "body", "{ \"wait\": true }" }, { "desc", "触发自动扫描本机三角洲 Saved\\Logs 并加载" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/load" }, { "body", "{ \"path\": \"...\", \"wait\": true }" }, { "desc", "遥控加载指定 .log / .zip / .7z / .rar / 文件夹" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/session/select" }, { "body", "{ \"index\": 0 } 或 { \"name\": \"DeltaForce.log\" }" }, { "desc", "切换当前展示的日志会话" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/tab" }, { "body", "{ \"tab\": \"overview|gc|fps|jank|events|memory|hardware|agent|compare\" }" }, { "desc", "切换主界面导航及对应子视图（完全兼容旧版 0..5 与 gc/fps/jank/memory/hardware/agent）" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/filter" }, { "body", "{ \"gcFilter\": \"game30s|gameAll|all\", \"combatJankOnly\": true }" }, { "desc", "切换 GC 曲线筛选或 Jank 实战筛选" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/live" }, { "body", "{ \"action\": \"start|stop\", \"path\": \"可选DeltaForce.log路径\" }" }, { "desc", "开启或停止只读实时监听" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/hud" }, { "body", "{ \"visible\": true, \"clickThrough\": false, \"opacity\": 0.85 }" }, { "desc", "控制轻量置顶浮窗显示、穿透与透明度" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/export" }, { "body", "{ \"kind\": \"md|compare_md|csv|png_gc|png_fps|png_mem|png_hud|png_main\", \"path\": \"...\" }" }, { "desc", "将报告、CSV 或高清 PNG 图表导出到指定路径" } },
                        new Dictionary<string, object> { { "method", "POST" }, { "path", "/api/v1/window" }, { "body", "{ \"action\": \"focus|minimize|restore|close\" }" }, { "desc", "控制主窗口前置、最小化、还原或关闭" } }
                    }
                }
            };
        }

        private static Dictionary<string, object> SerializeSessionSummary(SessionResult s, int idx)
        {
            var m = s.Meta;
            var st = s.PrimaryInMatchStats;
            return new Dictionary<string, object>
            {
                { "index", idx },
                { "displayName", s.DisplayName },
                { "sourcePath", m.SourcePath },
                { "entryName", m.EntryName },
                { "rawMb", Math.Round(m.RawBytes / 1048576.0, 2) },
                { "cpu", m.CpuBrand },
                { "realGpu", m.RealGpu },
                { "d3d12Adapter", m.D3D12Adapter },
                { "isGpuSpoofed", m.IsGpuSpoofed },
                { "coreLimit", m.CoreLimit },
                { "gcNumThreads", m.EffectiveGcThreads },
                { "allLog", m.AllLogEnabled },
                { "primaryScope", s.PrimaryStatsScopeTag },
                { "gcCount", st != null ? st.Count : 0 },
                { "gcP50Ms", st != null ? (double?)Math.Round(st.P50, 2) : null },
                { "gcP90Ms", st != null ? (double?)Math.Round(st.P90, 2) : null },
                { "gcMaxMs", st != null ? (double?)Math.Round(st.Max, 2) : null },
                { "msPer100kAlive", s.MedianMsPer100kAlive },
                { "estFpsMean", s.GameFpsStats != null ? (double?)Math.Round(s.GameFpsStats.Mean, 1) : null },
                { "estFpsP10Low", s.GameFpsStats != null ? (double?)Math.Round(s.GameFpsStats.P10Low, 1) : null },
                { "combatRealJankCount", s.CombatRealJankCount },
                { "steadyFrameSpikeCount", s.SteadyFrameSpikeCount },
                { "steadyNonGcFrameSpikeCount", s.SteadyNonGcFrameSpikeCount },
                { "psoCompileGameCount", m.PsoCompileGameCount },
                { "psoOverallProgressPct", m.PsoOverallProgressPct },
                { "precompilePsoInLaunch", m.PrecompilePsoInLaunch },
                { "mapLoadPsoPrecompileSec", m.MapLoadPsoPrecompileSec },
                { "nvDriverCacheState", m.NvDriverCacheState },
                { "isShaderCacheIncomplete", s.ShaderStutter != null && s.ShaderStutter.IsCacheIncomplete },
                { "steadyNewPsoCount", s.ShaderStutter != null ? s.ShaderStutter.SteadyNewPsoCount : 0 },
                { "psoSpikeCount", s.ShaderStutter != null ? s.ShaderStutter.PsoSpikeCount : s.PsoSpikeGameCount },
                { "psoSpikeMsShareOfAllPct", s.ShaderStutter != null ? s.ShaderStutter.SpikeMsShareOfAllPct : 0.0 },
                { "psoSpikeMsShareOfNonGcPct", s.ShaderStutter != null ? s.ShaderStutter.SpikeMsShareOfNonGcPct : 0.0 },
                { "shaderPrewarmVerdict", s.ShaderStutter != null ? s.ShaderStutter.Verdict.ToString() : "Unavailable" },
                { "shaderStutterBadge", s.ShaderStutter != null ? s.ShaderStutter.BadgeText : "" },
                { "acePbcStormDetected", s.AcePbcStorm != null && s.AcePbcStorm.Detected },
                { "perfGearTextureLevel", m.PerfGearTextureLevel },
                { "effectiveTextureQuality", m.EffectiveTextureQualityLabel },
                { "effectiveStreamingPoolMb", m.EffectiveStreamingPoolMb },
                { "effectiveMeshStreamingPoolMb", m.EffectiveMeshStreamingPoolMb },
                { "effectiveMaxAnisotropy", m.EffectiveMaxAnisotropy },
                { "streamingLevelIndex", m.StreamingLevelIndex },
                { "decalParallelBuildVisible", m.DecalParallelBuildVisible },
                { "decalInstanceBatch", m.DecalInstanceBatch },
                { "streamingMinTotalBudgetMb", m.StreamingMinTotalBudgetMb },
                { "maxUnloadTexturesPerTick", m.MaxUnloadTexturesPerTick },
                { "hasTextureStreamingPoolMismatch", m.HasTextureStreamingPoolMismatch },
                { "hasLowTexture80MbTrap", m.HasLowTexture80MbTrap },
                { "hasLowStreamingReverseOpt", m.HasLowStreamingReverseOpt },
                { "invalidFullWidthFlags", m.InvalidFullWidthFlags },
                { "audioDisconnectCount", m.AudioDisconnectCount },
                { "akAudioRemovalCount", m.AkAudioRemovalCount },
                { "affinityError0057Count", m.AffinityError0057Count },
                { "hasPeriodicStutter", s.PeriodicStutter != null && s.PeriodicStutter.HasNonGcPeriodicStutter },
                { "periodicStutterBadge", s.PeriodicStutter != null ? s.PeriodicStutter.BadgeText : "" },
                { "periodicStutterPeriodSec", s.PeriodicStutter != null ? s.PeriodicStutter.DominantPeriodSeconds : null },
                { "pureWaitPerMin", s.PeriodicStutter != null ? s.PeriodicStutter.PureWaitPerMin : 0.0 },
                { "pureWaitRatioPct", s.PeriodicStutter != null ? s.PeriodicStutter.PureWaitRatioPct : 0.0 },
                { "externalWaitJankCount", s.PeriodicStutter != null ? s.PeriodicStutter.ExternalWaitJankCount : 0 },
                { "health", s.Diagnosis != null ? s.Diagnosis.OverallHealth.ToString() : "Unknown" },
                { "healthBadge", s.Diagnosis != null ? s.Diagnosis.HealthBadgeText : "" }
            };
        }

        private static Dictionary<string, object> SerializeSessionDetail(SessionResult s)
        {
            var m = s.Meta;
            var metaDict = new Dictionary<string, object>
            {
                { "displayName", s.DisplayName },
                { "sourcePath", m.SourcePath },
                { "entryName", m.EntryName },
                { "rawBytes", m.RawBytes },
                { "isXorEncoded", m.IsXorEncoded },
                { "openTime", m.OpenTime },
                { "computer", m.Computer },
                { "osVersion", m.OsVersion },
                { "cpu", m.CpuBrand },
                { "realGpu", m.RealGpu },
                { "d3d12Adapter", m.D3D12Adapter },
                { "isGpuSpoofed", m.IsGpuSpoofed },
                { "dedicatedVramMb", m.DedicatedVramMb },
                { "physicalMemory", m.PhysicalMemory },
                { "commandLine", m.CommandLine },
                { "coreLimit", m.CoreLimit },
                { "physicalCoreLimit", m.PhysicalCoreLimit },
                { "allLog", m.AllLogEnabled },
                { "reportedCores", m.ReportedCores },
                { "taskGraphTotalThreads", m.TaskGraphTotalThreads },
                { "gcNumThreads", m.EffectiveGcThreads },
                { "allowParallelGc", m.AllowParallelGc },
                { "useWorkSteal", m.UseWorkSteal },
                { "useDedicatedThreadPool", m.UseDedicatedThreadPool },
                { "affinityError0057Count", m.AffinityError0057Count },
                { "logFullOverflowCount", m.LogFullOverflowCount },
                { "dlssVersion", m.DlssVersion },
                { "dlssPreset", m.DlssPreset },
                { "gpuDriverVersion", m.GpuDriverVersion },
                { "invalidFullWidthFlags", m.InvalidFullWidthFlags },
                { "checkVideoMemoryResult", m.CheckVideoMemoryResult },
                { "checkVideoMemoryError", m.CheckVideoMemoryError },
                { "peakGameVramCommittedMb", m.PeakGameVramCommittedMb },
                { "peakSystemVramCommittedMb", m.PeakSystemVramCommittedMb },
                { "effectiveStreamingPoolMb", m.EffectiveStreamingPoolMb },
                { "effectiveMeshStreamingPoolMb", m.EffectiveMeshStreamingPoolMb },
                { "effectiveMaxAnisotropy", m.EffectiveMaxAnisotropy },
                { "streamingLevelIndex", m.StreamingLevelIndex },
                { "decalParallelBuildVisible", m.DecalParallelBuildVisible },
                { "decalInstanceBatch", m.DecalInstanceBatch },
                { "streamingMinTotalBudgetMb", m.StreamingMinTotalBudgetMb },
                { "maxUnloadTexturesPerTick", m.MaxUnloadTexturesPerTick },
                { "hasTextureStreamingPoolMismatch", m.HasTextureStreamingPoolMismatch },
                { "hasLowTexture80MbTrap", m.HasLowTexture80MbTrap },
                { "hasLowStreamingReverseOpt", m.HasLowStreamingReverseOpt },
                { "maxRenderTargetPoolMb", m.MaxRenderTargetPoolMb },
                { "streamThrottleCount", m.StreamThrottleCount },
                { "psoCompileTotalCount", m.PsoCompileTotalCount },
                { "psoCompileGameCount", m.PsoCompileGameCount },
                { "psoOverallProgressPct", m.PsoOverallProgressPct },
                { "precompilePsoInLaunch", m.PrecompilePsoInLaunch },
                { "psoCacheFileInvalid", m.PsoCacheFileInvalid },
                { "psoVersionInvalid", m.PsoVersionInvalid },
                { "gpuDriverVersionInvalid", m.GpuDriverVersionInvalid },
                { "nvDriverCacheState", m.NvDriverCacheState },
                { "nvDriverCacheSizeMb", m.NvDriverCacheSizeMb },
                { "dxCacheSizeKb", m.DxCacheSizeKb },
                { "psoLibrarySizeKb", m.PsoLibrarySizeKb },
                { "mapLoadPsoPrecompileSec", m.MapLoadPsoPrecompileSec },
                { "steadyNewPsoCount", s.ShaderStutter != null ? s.ShaderStutter.SteadyNewPsoCount : 0 },
                { "psoSpikeCount", s.ShaderStutter != null ? s.ShaderStutter.PsoSpikeCount : s.PsoSpikeGameCount },
                { "psoSpikeMsShareOfAllPct", s.ShaderStutter != null ? s.ShaderStutter.SpikeMsShareOfAllPct : 0.0 },
                { "psoSpikeMsShareOfNonGcPct", s.ShaderStutter != null ? s.ShaderStutter.SpikeMsShareOfNonGcPct : 0.0 },
                { "shaderPrewarmVerdict", s.ShaderStutter != null ? s.ShaderStutter.Verdict.ToString() : "Unavailable" },
                { "shaderStutterBadge", s.ShaderStutter != null ? s.ShaderStutter.BadgeText : "" },
                { "acePbcStormDetected", s.AcePbcStorm != null && s.AcePbcStorm.Detected },
                { "perfGearTextureLevel", m.PerfGearTextureLevel },
                { "effectiveTextureQuality", m.EffectiveTextureQualityLabel },
                { "psoComputeTotalCount", m.PsoComputeTotalCount },
                { "trimMemoryCount", m.TrimMemoryCount },
                { "resStreamingCount", m.ResStreamingCount },
                { "renderTargetCreateNewCount", m.RenderTargetCreateNewCount },
                { "audioDisconnectCount", m.AudioDisconnectCount },
                { "audioReconnectCount", m.AudioReconnectCount },
                { "akAudioRemovalCount", m.AkAudioRemovalCount },
                { "backgroundAltTabJankCount", m.BackgroundAltTabJankCount },
                { "videoSettings", m.VideoSettings },
                { "clampedVideoSettings", m.ClampedVideoSettings },
                { "perfGear", m.PerfGearSettings }
            };

            var gcDict = new Dictionary<string, object>
            {
                { "primaryScope", s.PrimaryStatsScopeTag },
                { "game30s", SerializeStats(s.Game30sStats) },
                { "gameClean", SerializeStats(s.GameCleanStats) },
                { "gameAll", SerializeStats(s.GameAllStats) },
                { "lobby", SerializeStats(s.LobbyStats) },
                { "subPhases", new Dictionary<string, object>
                    {
                        { "mark", SerializeStats(s.MarkStats) },
                        { "reachability", SerializeStats(s.ReachStats) },
                        { "gather", SerializeStats(s.GatherStats) },
                        { "other", SerializeStats(s.OtherStats) }
                    }
                },
                { "medianMsPer100kAlive", s.MedianMsPer100kAlive },
                { "medianAliveObjects", s.MedianAliveObjects },
                { "totalEvents", s.GcEvents.Count },
                { "purgeEventsCount", s.PurgeEvents.Count }
            };

            object fpsObj = null;
            if (s.GameFpsStats != null)
            {
                var f = s.GameFpsStats;
                fpsObj = new Dictionary<string, object>
                {
                    { "mean", Math.Round(f.Mean, 1) },
                    { "p50", Math.Round(f.P50, 1) },
                    { "p10Low", Math.Round(f.P10Low, 1) },
                    { "min", Math.Round(f.Min, 1) },
                    { "max", Math.Round(f.Max, 1) },
                    { "bucketCount", f.BucketCount },
                    { "trackedSeconds", f.TotalTrackedSeconds }
                };
            }

            var topJanks = s.JankEvents.Where(j => j.IsCombatRealJank).OrderByDescending(j => j.JankDurationMs).Take(20)
                .Select(j => new Dictionary<string, object>
                {
                    { "index", j.Index },
                    { "timestamp", j.TimestampText },
                    { "stage", j.DisplayStage },
                    { "gFrameNumber", j.GFrameNumber },
                    { "durationMs", Math.Round(j.JankDurationMs, 2) },
                    { "maxThreadMs", Math.Round(j.MaxThreadMs, 2) },
                    { "culpritCn", j.CorrelatedCulprit },
                    { "excludeTagCn", TaskLocalizer.TranslateExcludeTag(j.ExcludeTag) }
                }).ToList();

            var heavyTop = s.HeavyTaskSummaries.Take(20)
                .Select(h => new Dictionary<string, object>
                {
                    { "taskKey", h.TaskKey },
                    { "nameCn", TaskLocalizer.TranslateTask(h.TaskKey) },
                    { "gameCount", h.GameCount },
                    { "totalCount", h.TotalCount },
                    { "gameTotalMs", Math.Round(h.GameTotalMs, 2) },
                    { "p50Ms", Math.Round(h.P50Ms, 2) },
                    { "gameMaxMs", Math.Round(h.GameMaxMs, 2) },
                    { "maxMs", Math.Round(h.MaxMs, 2) },
                    { "samplePath", h.SamplePath }
                }).ToList();

            var memDict = new Dictionary<string, object>
            {
                { "peakUObjectCount", s.PeakUObjectCount },
                { "uObjectSlopePer10Min", s.UObjectSlopePer10Min },
                { "peakLuaMemoryMb", s.PeakLuaMemoryMb.HasValue ? (double?)Math.Round(s.PeakLuaMemoryMb.Value, 2) : null },
                { "luaMemSlopePer10Min", s.LuaMemSlopePer10Min },
                { "sampleCount", s.MemoryPoints.Count }
            };

            object diagObj = null;
            if (s.Diagnosis != null)
            {
                diagObj = new Dictionary<string, object>
                {
                    { "health", s.Diagnosis.OverallHealth.ToString() },
                    { "badge", s.Diagnosis.HealthBadgeText },
                    { "headline", s.Diagnosis.Headline },
                    { "recommendedLaunchFlag", s.Diagnosis.RecommendedLaunchFlag },
                    { "findings", s.Diagnosis.Findings.Select(f => new Dictionary<string, object>
                        {
                            { "severity", f.Severity.ToString() },
                            { "title", f.Title },
                            { "detail", f.Detail }
                        }).ToList()
                    }
                };
            }

            var topSpikes = s.FrameSpikes.Where(fs => !fs.IsStartupWarmup).OrderByDescending(fs => fs.WallMs).Take(20)
                .Select(fs => new Dictionary<string, object>
                {
                    { "index", fs.Index },
                    { "timestamp", fs.TimestampText },
                    { "stage", fs.DisplayStage },
                    { "frame", fs.Frame },
                    { "wallMs", Math.Round(fs.WallMs, 2) },
                    { "gameThreadMs", Math.Round(fs.GameThreadMs, 2) },
                    { "waitMs", Math.Round(fs.WaitMs, 2) },
                    { "culpritKey", fs.CulpritKey },
                    { "culpritCn", TaskLocalizer.TranslateTask(fs.CulpritKey) },
                    { "culpritSummary", fs.CulpritSummary }
                }).ToList();

            var frameSpikesDict = new Dictionary<string, object>
            {
                { "gameFrameTotalCount", s.GameFrameTotalCount },
                { "p50Ms", s.GameFrameP50Ms },
                { "p90Ms", s.GameFrameP90Ms },
                { "p99Ms", s.GameFrameP99Ms },
                { "p999Ms", s.GameFrameP999Ms },
                { "maxMs", s.GameFrameMaxMs },
                { "steadyCount", s.SteadyFrameSpikeCount },
                { "steadyNonGcCount", s.SteadyNonGcFrameSpikeCount },
                { "ge30MsCount", s.FrameSpike30MsCount },
                { "ge50MsCount", s.FrameSpike50MsCount },
                { "psoSpikeGameCount", s.PsoSpikeGameCount },
                { "topSpikes", topSpikes }
            };

            object periodicObj = null;
            if (s.PeriodicStutter != null)
            {
                var ps = s.PeriodicStutter;
                periodicObj = new Dictionary<string, object>
                {
                    { "hasNonGcPeriodicStutter", ps.HasNonGcPeriodicStutter },
                    { "severity", ps.Severity.ToString() },
                    { "badge", ps.BadgeText },
                    { "trackedGameMinutes", ps.TrackedGameMinutes },
                    { "gameDf1TotalCount", ps.GameDf1TotalCount },
                    { "pureWaitCount", ps.PureWaitCount },
                    { "pureWaitPerMin", ps.PureWaitPerMin },
                    { "pureWaitRatioPct", ps.PureWaitRatioPct },
                    { "externalWaitJankCount", ps.ExternalWaitJankCount },
                    { "burstClusterCount", ps.BurstClusterCount },
                    { "burstRatio", ps.BurstRatio },
                    { "dominantKind", ps.DominantKind },
                    { "dominantPeriodSec", ps.DominantPeriodSeconds },
                    { "patterns", ps.Patterns.Select(p => new Dictionary<string, object>
                        {
                            { "kind", p.Kind },
                            { "nameCn", p.NameCn },
                            { "severity", p.Severity.ToString() },
                            { "scope", p.Scope },
                            { "periodSec", p.PeriodSeconds },
                            { "rawEventCount", p.RawEventCount },
                            { "clusterCount", p.ClusterCount },
                            { "burstClusterCount", p.BurstClusterCount },
                            { "burstRatio", p.BurstRatio },
                            { "directHitCount", p.DirectHitCount },
                            { "harmonicHitCount", p.HarmonicHitCount },
                            { "harmonicHitRatio", p.HarmonicHitRatio },
                            { "zScore", p.ZScore },
                            { "ratePerMin", p.RatePerMin },
                            { "sampleRatioPct", p.SampleRatioPct },
                            { "medianDurationMs", p.MedianDurationMs },
                            { "maxDurationMs", p.MaxDurationMs },
                            { "summary", p.Summary },
                            { "likelyCause", p.LikelyCause },
                            { "suggestion", p.Suggestion }
                        }).ToList()
                    }
                };
            }

            object shaderObj = null;
            if (s.ShaderStutter != null)
            {
                var sh = s.ShaderStutter;
                shaderObj = new Dictionary<string, object>
                {
                    { "isAllLogAvailable", sh.IsAllLogAvailable },
                    { "isCacheIncomplete", sh.IsCacheIncomplete },
                    { "overallProgressPct", sh.OverallProgressPct },
                    { "precompilePsoInLaunch", sh.PrecompilePsoInLaunch },
                    { "psoCacheFileInvalid", sh.PsoCacheFileInvalid },
                    { "psoVersionInvalid", sh.PsoVersionInvalid },
                    { "gpuDriverVersionInvalid", sh.GpuDriverVersionInvalid },
                    { "nvDriverCacheState", sh.NvDriverCacheState },
                    { "dxCacheSizeKb", sh.DxCacheSizeKb },
                    { "psoLibrarySizeKb", sh.PsoLibrarySizeKb },
                    { "mapLoadPsoPrecompileSec", sh.MapLoadPsoPrecompileSec },
                    { "totalNewPsoCount", sh.TotalNewPsoCount },
                    { "gameNewPsoCount", sh.GameNewPsoCount },
                    { "steadyNewPsoCount", sh.SteadyNewPsoCount },
                    { "trackedGameMinutes", sh.TrackedGameMinutes },
                    { "steadyPsoPer10Min", sh.SteadyPsoPer10Min },
                    { "psoSpikeCount", sh.PsoSpikeCount },
                    { "psoSpike50MsCount", sh.PsoSpike50MsCount },
                    { "psoSpikeTotalMs", sh.PsoSpikeTotalMs },
                    { "psoSpikeMaxMs", sh.PsoSpikeMaxMs },
                    { "psoSpikeMaxWaitMs", sh.PsoSpikeMaxWaitMs },
                    { "psoCorrelatedJankCount", sh.PsoCorrelatedJankCount },
                    { "totalSteadySpikeCount", sh.TotalSteadySpikeCount },
                    { "totalSteadySpikeMs", sh.TotalSteadySpikeMs },
                    { "nonGcSteadySpikeCount", sh.NonGcSteadySpikeCount },
                    { "nonGcSteadySpikeMs", sh.NonGcSteadySpikeMs },
                    { "spikeCountShareOfAllPct", sh.SpikeCountShareOfAllPct },
                    { "spikeMsShareOfAllPct", sh.SpikeMsShareOfAllPct },
                    { "spikeCountShareOfNonGcPct", sh.SpikeCountShareOfNonGcPct },
                    { "spikeMsShareOfNonGcPct", sh.SpikeMsShareOfNonGcPct },
                    { "verdict", sh.Verdict.ToString() },
                    { "severity", sh.Severity.ToString() },
                    { "badge", sh.BadgeText },
                    { "verdictTitle", sh.VerdictTitle },
                    { "verdictReason", sh.VerdictReason },
                    { "actionSuggestion", sh.ActionSuggestion }
                };
            }

            object aceStormObj = null;
            if (s.AcePbcStorm != null)
            {
                var st = s.AcePbcStorm;
                aceStormObj = new Dictionary<string, object>
                {
                    { "evaluated", st.Evaluated },
                    { "detected", st.Detected },
                    { "severity", st.Severity.ToString() },
                    { "stormStallCount", st.StormStallCount },
                    { "stormPeakMs", st.StormPeakMs },
                    { "stormRatePerMin", st.StormRatePerMin },
                    { "baselineStallCount", st.BaselineStallCount },
                    { "baselineRatePerMin", st.BaselineRatePerMin },
                    { "burstMultiplier", st.BurstMultiplier },
                    { "firstStormRelSec", st.FirstStormRelSec },
                    { "lastStormRelSec", st.LastStormRelSec },
                    { "badge", st.BadgeText },
                    { "summary", st.Summary }
                };
            }

            return new Dictionary<string, object>
            {
                { "meta", metaDict },
                { "gc", gcDict },
                { "fps", fpsObj },
                { "janks", new Dictionary<string, object>
                    {
                        { "combatRealCount", s.CombatRealJankCount },
                        { "totalCount", s.JankEvents.Count },
                        { "externalWaitJankCount", s.PeriodicStutter != null ? s.PeriodicStutter.ExternalWaitJankCount : 0 },
                        { "backgroundAltTabJankCount", m.BackgroundAltTabJankCount },
                        { "topCombatJanks", topJanks }
                    }
                },
                { "periodicStutter", periodicObj },
                { "shaderStutter", shaderObj },
                { "acePbcStorm", aceStormObj },
                { "frameSpikes", frameSpikesDict },
                { "heavyTasksTop", heavyTop },
                { "memory", memDict },
                { "diagnosis", diagObj }
            };
        }

        private static Dictionary<string, object> SerializeEvents(SessionResult s, string type, string filter, int limit)
        {
            var items = new List<object>();
            if (type == "gc")
            {
                GcViewFilter f = filter == "gameall" ? GcViewFilter.GameAll : (filter == "all" ? GcViewFilter.AllEvents : GcViewFilter.GamePeriodic30s);
                foreach (var ev in s.GetFilteredEvents(f).Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "index", ev.Index }, { "timestamp", ev.TimestampText }, { "frame", ev.Frame },
                        { "stage", ev.DisplayStage }, { "dtSec", ev.DeltaSeconds }, { "totalMs", Math.Round(ev.TotalMs, 2) },
                        { "markMs", ev.MarkMs }, { "reachMs", ev.ReachOnlyMs }, { "gatherMs", ev.GatherMs },
                        { "aliveObjects", ev.AliveObjects }, { "numThreads", ev.NumThreads },
                        { "isPeriodic30s", ev.IsPeriodic30s }, { "isForcedTrimMemory", ev.IsForcedTrimMemory }, { "note", ev.Note }
                    });
                }
            }
            else if (type == "fps")
            {
                foreach (var p in s.FpsPoints.Where(x => filter == "all" || x.Category == StageCategory.Game).Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "timestamp", p.Timestamp.ToString("yyyy.MM.dd-HH.mm.ss") },
                        { "fps", p.Fps }, { "frames", p.Frames }, { "windowSec", p.WindowSeconds }, { "stage", p.MapLabel }
                    });
                }
            }
            else if (type == "jank")
            {
                foreach (var j in s.JankEvents.Where(x => filter == "all" || x.IsCombatRealJank).Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "index", j.Index }, { "timestamp", j.TimestampText }, { "stage", j.DisplayStage },
                        { "gFrameNumber", j.GFrameNumber }, { "durationMs", Math.Round(j.JankDurationMs, 2) },
                        { "maxThreadMs", Math.Round(j.MaxThreadMs, 2) }, { "culpritCn", j.CorrelatedCulprit },
                        { "excludeTag", j.ExcludeTag }, { "excludeTagCn", TaskLocalizer.TranslateExcludeTag(j.ExcludeTag) }
                    });
                }
            }
            else if (type == "heavy")
            {
                foreach (var h in s.HeavyTasks.Where(x => filter == "all" || x.Category == StageCategory.Game).Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "timestamp", h.TimestampText }, { "stage", h.DisplayStage },
                        { "taskKey", h.TaskKey }, { "nameCn", TaskLocalizer.TranslateTask(h.TaskKey) },
                        { "durationMs", Math.Round(h.DurationMs, 2) }, { "taskPath", h.TaskPath }
                    });
                }
            }
            else if (type == "memory")
            {
                foreach (var mp in s.MemoryPoints.Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "timestamp", mp.TimestampText }, { "source", mp.Source },
                        { "stage", StageHelper.FormatStage(mp.Category, null, null) },
                        { "uObjectCount", mp.UObjectCount }, { "luaMemoryMb", mp.LuaMemoryMb }
                    });
                }
            }
            else if (type == "spikes")
            {
                foreach (var fs in s.FrameSpikes.Where(x => filter == "all" || !x.IsStartupWarmup).Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "index", fs.Index }, { "timestamp", fs.TimestampText }, { "stage", fs.DisplayStage },
                        { "frame", fs.Frame }, { "wallMs", Math.Round(fs.WallMs, 2) },
                        { "gameThreadMs", Math.Round(fs.GameThreadMs, 2) }, { "waitMs", Math.Round(fs.WaitMs, 2) },
                        { "isStartupWarmup", fs.IsStartupWarmup }, { "culpritKey", fs.CulpritKey },
                        { "culpritCn", TaskLocalizer.TranslateTask(fs.CulpritKey) }, { "culpritSummary", fs.CulpritSummary }
                    });
                }
            }
            else if (type == "purewait")
            {
                foreach (var pw in s.PureWaitSamples.Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "timestamp", pw.TimestampText }, { "frame", pw.Frame },
                        { "waitMs", Math.Round(pw.WaitMs, 2) }, { "gameThreadMs", Math.Round(pw.GameThreadMs, 2) },
                        { "wallMs", Math.Round(pw.WallMs, 2) }, { "hasPsoOrStream", pw.HasPsoOrStream }
                    });
                }
            }
            else if (type == "pso")
            {
                foreach (var p in s.PsoCompiles.Where(x => filter == "all" || x.Category == StageCategory.Game).Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "timestamp", p.TimestampText }, { "frame", p.Frame }, { "isCompute", p.IsCompute },
                        { "psoHash", p.PsoHash }, { "stage", p.DisplayStage }
                    });
                }
            }
            else if (type == "hotplug")
            {
                foreach (var d in s.DeviceHotplugEvents.Take(limit))
                {
                    items.Add(new Dictionary<string, object>
                    {
                        { "timestamp", d.TimestampText }, { "code", d.Code },
                        { "actionCn", d.Code == 33026 ? "外设断开" : (d.Code == 33025 ? "外设重连" : "设备事件") },
                        { "deviceType", d.DeviceType }, { "deviceId", d.DeviceId }
                    });
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "type", type },
                { "filter", filter },
                { "count", items.Count },
                { "items", items }
            };
        }

        private static Dictionary<string, object> SerializeStats(GcStats st)
        {
            if (st == null) return null;
            return new Dictionary<string, object>
            {
                { "count", st.Count },
                { "min", Math.Round(st.Min, 2) },
                { "p50", Math.Round(st.P50, 2) },
                { "mean", Math.Round(st.Mean, 2) },
                { "p90", Math.Round(st.P90, 2) },
                { "p95", Math.Round(st.P95, 2) },
                { "max", Math.Round(st.Max, 2) }
            };
        }

        private bool ReadHttpRequest(NetworkStream ns, out string method, out string path, out Dictionary<string, string> query, out string body)
        {
            method = null;
            path = null;
            query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            body = "";

            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[4096];
                int headerEnd = -1;
                while (ms.Length < 65536)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    byte[] arr = ms.ToArray();
                    headerEnd = FindHeaderEnd(arr);
                    if (headerEnd >= 0) break;
                }
                if (headerEnd < 0) return false;

                byte[] all = ms.ToArray();
                string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
                string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return false;

                string[] reqLine = lines[0].Split(' ');
                if (reqLine.Length < 2) return false;
                method = reqLine[0].Trim().ToUpperInvariant();
                string rawTarget = reqLine[1].Trim();

                int qIdx = rawTarget.IndexOf('?');
                if (qIdx >= 0)
                {
                    path = Uri.UnescapeDataString(rawTarget.Substring(0, qIdx));
                    string qs = rawTarget.Substring(qIdx + 1);
                    foreach (string pair in qs.Split('&'))
                    {
                        if (string.IsNullOrEmpty(pair)) continue;
                        int eq = pair.IndexOf('=');
                        if (eq >= 0)
                            query[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                        else
                            query[Uri.UnescapeDataString(pair)] = "1";
                    }
                }
                else
                {
                    path = Uri.UnescapeDataString(rawTarget);
                }

                int contentLen = 0;
                for (int i = 1; i < lines.Length; i++)
                {
                    int col = lines[i].IndexOf(':');
                    if (col <= 0) continue;
                    string hName = lines[i].Substring(0, col).Trim();
                    string hVal = lines[i].Substring(col + 1).Trim();
                    if (hName.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(hVal, out contentLen);
                    }
                }

                if (contentLen > 4 * 1024 * 1024) return false;
                int bodyStart = headerEnd + 4;
                int already = all.Length - bodyStart;
                if (contentLen > 0)
                {
                    byte[] bodyBytes = new byte[contentLen];
                    int copyLen = Math.Min(already, contentLen);
                    if (copyLen > 0) Buffer.BlockCopy(all, bodyStart, bodyBytes, 0, copyLen);
                    int remain = contentLen - copyLen;
                    int pos = copyLen;
                    while (remain > 0)
                    {
                        int n = ns.Read(bodyBytes, pos, remain);
                        if (n <= 0) break;
                        pos += n;
                        remain -= n;
                    }
                    body = Encoding.UTF8.GetString(bodyBytes, 0, pos);
                }
                return true;
            }
        }

        private static int FindHeaderEnd(byte[] arr)
        {
            for (int i = 0; i <= arr.Length - 4; i++)
            {
                if (arr[i] == 13 && arr[i + 1] == 10 && arr[i + 2] == 13 && arr[i + 3] == 10)
                    return i;
            }
            return -1;
        }

        private void WriteJson(NetworkStream ns, int code, string reason, object obj)
        {
            string json = _json.Serialize(obj);
            WriteBytes(ns, code, reason, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        private static void WriteEmpty(NetworkStream ns, int code, string reason)
        {
            string hdr = string.Format(
                "HTTP/1.1 {0} {1}\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
                code, reason);
            byte[] hb = Encoding.ASCII.GetBytes(hdr);
            ns.Write(hb, 0, hb.Length);
            ns.Flush();
        }

        private static void WriteBytes(NetworkStream ns, int code, string reason, string contentType, byte[] data)
        {
            string hdr = string.Format(
                "HTTP/1.1 {0} {1}\r\nContent-Type: {2}\r\nContent-Length: {3}\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\nConnection: close\r\n\r\n",
                code, reason, contentType, data.Length);
            byte[] hb = Encoding.ASCII.GetBytes(hdr);
            ns.Write(hb, 0, hb.Length);
            if (data.Length > 0) ns.Write(data, 0, data.Length);
            ns.Flush();
        }

        private Dictionary<string, object> ParseJsonDict(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var raw = _json.DeserializeObject(body) as Dictionary<string, object>;
            if (raw == null) return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var ci = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in raw) ci[kv.Key] = kv.Value;
            return ci;
        }

        private static string GetQuery(Dictionary<string, string> q, string k, string defVal)
        {
            string v;
            return q.TryGetValue(k, out v) && !string.IsNullOrEmpty(v) ? v : defVal;
        }

        private static int? TryGetIntQuery(Dictionary<string, string> q, string k)
        {
            string v;
            int n;
            return q.TryGetValue(k, out v) && int.TryParse(v, out n) ? (int?)n : null;
        }

        private static string GetStr(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : null;
        }

        private static int? GetInt(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return null;
            int n;
            return int.TryParse(Convert.ToString(v), out n) ? (int?)n : null;
        }

        private static double? GetDouble(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return null;
            double n;
            return double.TryParse(Convert.ToString(v,System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out n) ? (double?)n : null;
        }

        private static bool GetBool(Dictionary<string, object> d, string k, bool defVal)
        {
            bool? b = GetNullableBool(d, k);
            return b.HasValue ? b.Value : defVal;
        }

        private static bool? GetNullableBool(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return null;
            if (v is bool) return (bool)v;
            bool b;
            if (bool.TryParse(Convert.ToString(v), out b)) return b;
            return null;
        }
    }
}
