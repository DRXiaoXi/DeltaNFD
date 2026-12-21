using System.Diagnostics;
using System.Text.Json;
using DeltaNFD.GcIpc;

namespace DeltaNFD.Services;

// One child owns one analysis session. A replacement load never mutates the current session.
internal sealed class GcAnalysisClient : IDisposable
{
    private readonly Process _child;
    private readonly BinaryReader _input;
    private readonly BinaryWriter _output;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _closed;

    internal GcAnalysisClient()
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "Backends", "DeltaNFD.Backend.GcAnalysis.exe");
        _child = Process.Start(new ProcessStartInfo(exe, "--stdio-v1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        }) ?? throw new IOException("无法启动卡顿分析后端。");
        _input = new(_child.StandardOutput.BaseStream);
        _output = new(_child.StandardInput.BaseStream);
    }

    internal async Task<Reply> SendAsync(Query query, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0) throw new IOException("卡顿分析已结束，请重新打开日志。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(query.Command == "load" ? 10 : 1));
            using var registration = deadline.Token.Register(Dispose);
            Reply result;
            try
            {
                result = await Task.Run(() =>
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(query, GcJson.Default.Query);
                    GcJson.Send(_output, bytes, GcJson.MaxRequest);
                    var response = GcJson.Read(_input, GcJson.MaxReply);
                    return JsonSerializer.Deserialize(response, GcJson.Default.Reply) ?? throw new InvalidDataException();
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Dispose();
                token.ThrowIfCancellationRequested();
                throw new IOException(deadline.IsCancellationRequested ? "分析超时，请重新打开日志。"
                    : "卡顿分析后端连接中断，请重新打开日志。", ex);
            }
            if (result.Error != null) throw new IOException(result.Error);
            return result;
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { if (!_child.HasExited) _child.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        _child.Dispose();
        _ = CloseStreamsAsync();
    }

    private async Task CloseStreamsAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _input.Dispose(); _output.Dispose(); }
        catch (IOException) { }
        finally { _gate.Release(); }
    }
}
