using DeltaNFD.GcIpc;
using System.Text.Json;
using XiaoXiDeltaGC;

if (args is ["--describe"])
{
    Console.WriteLine("""{"module":"gc-analysis","protocol":1,"transport":"stdio","commands":["find","load","live","poll","stop","view","csv","markdown"]}""");
    return 0;
}
if (args is not ["--stdio-v1"]) return 2;
using var input = new BinaryReader(Console.OpenStandardInput());
using var output = new BinaryWriter(Console.OpenStandardOutput());
Console.SetOut(TextWriter.Null);
using var worker = new AnalysisWorker();
while (true)
{
    byte[] data;
    try { data = GcJson.Read(input, GcJson.MaxRequest); }
    catch (EndOfStreamException) { return 0; }
    catch (IOException) { return 1; }
    catch (InvalidDataException) { return 2; }
    try
    {
        var query = JsonSerializer.Deserialize(data, GcJson.Default.Query) ?? throw new InvalidDataException();
        var response = worker.Handle(query);
        GcJson.Send(output, JsonSerializer.SerializeToUtf8Bytes(response, GcJson.Default.Reply), GcJson.MaxReply);
    }
    catch (Exception e)
    {
        try
        {
            var error = new Reply { Error = e.Message };
            GcJson.Send(output, JsonSerializer.SerializeToUtf8Bytes(error, GcJson.Default.Reply), GcJson.MaxReply);
        }
        catch (IOException) { return 1; }
    }
}

internal sealed class AnalysisWorker : IDisposable
{
    private List<SessionResult> _sessions = [];
    private LiveLogTailer? _tailer;
    // The tailer owns its mutable parser. Only the latest frozen snapshot crosses threads.
    private SessionResult? _pending;
    private volatile string? _status;

    public Reply Handle(Query q)
    {
        var reply = new Reply();
        switch (q.Command)
        {
            case "find":
                reply.Path = q.Tab == 1
                    ? LogDiscovery.FindLiveLogFile(q.Path) ?? LogDiscovery.AutoDetectLogDirs()
                        .Select(LogDiscovery.FindLiveLogFile).FirstOrDefault(File.Exists)
                    : LogDiscovery.AutoDetectLogDirs().FirstOrDefault();
                return reply;
            case "load":
            case "live":
                if (_sessions.Count != 0 || _tailer != null) throw new InvalidOperationException("分析会话已打开。");
                if (string.IsNullOrWhiteSpace(q.Path) || !Path.IsPathFullyQualified(q.Path))
                    throw new IOException("请选择完整的日志路径。");
                reply.Scenarios = AgentPromptBuilder.AllScenarios.Select(x => x.Title).ToArray();
                if (q.Command == "live")
                {
                    if (!File.Exists(q.Path)) throw new IOException("找不到实时日志。");
                    Start(q.Path);
                    return reply;
                }
                _sessions = GcLogLoader.LoadPath(q.Path, null, CancellationToken.None);
                if (_sessions.Count == 0) throw new IOException("未找到可分析的游戏日志。");
                break;
            case "stop":
                Dispose();
                return reply;
            case "poll":
                reply.Status = _status;
                if (Interlocked.Exchange(ref _pending, null) is not { } latest) return reply;
                _sessions = [latest];
                break;
            case "view":
            case "csv":
            case "markdown":
                break;
            default: throw new InvalidDataException("不支持的分析请求。");
        }
        if ((uint)q.Index >= (uint)_sessions.Count) throw new IOException("请选择有效对局。");
        var s = _sessions[q.Index];
        if (q.Command == "csv") reply.Text = ReportExporter.BuildCsv(s);
        else if (q.Command == "markdown")
            reply.Text = q.Tab == 4 && _sessions.Count > 1 ? ReportExporter.BuildComparisonMarkdown(_sessions)
                : ReportExporter.BuildSessionMarkdown(s);
        else AnalysisView.Build(reply, q, s, _sessions);
        return reply;
    }

    private void Start(string path)
    {
        long bytes = -1;
        SessionResult? previous = null;
        _tailer = new LiveLogTailer(path, null, snap =>
        {
            _status = snap.StatusText;
            if (snap.Session == null || (bytes == snap.FileBytes && ReferenceEquals(previous, snap.Session))) return;
            Interlocked.Exchange(ref _pending, snap.Session.Snapshot());
            previous = snap.Session;
            bytes = snap.FileBytes;
        });
        _tailer.Start();
    }

    public void Dispose()
    {
        _tailer?.Dispose();
        _tailer = null;
        Interlocked.Exchange(ref _pending, null);
    }
}
