using System;
using System.IO;
using System.Threading;

namespace XiaoXiDeltaGC
{
    internal sealed class LiveTailSnapshot
    {
        public SessionResult Session;
        public string StatusText;
        public bool IsWaitingForData;
        public bool GameRunning;
        public int NewEventsDelta;
        public long FileBytes;
        public DateTime LastPollTime;
    }

    internal sealed class LiveLogTailer : IDisposable
    {
        private readonly string _logPath;
        private readonly SynchronizationContext _uiCtx;
        private readonly Action<LiveTailSnapshot> _onUpdate;
        private readonly object _sync = new object();

        private Timer _timer;
        private StatefulGcStreamParser _parser;
        private long _offset;
        private DateTime _lastCreationUtc;
        private bool _disposed;
        private int _polling;

        public string LogPath { get { return _logPath; } }
        public bool IsRunning { get { return _timer != null && !_disposed; } }

        public LiveLogTailer(string logPath, SynchronizationContext uiCtx, Action<LiveTailSnapshot> onUpdate)
        {
            _logPath = logPath;
            _uiCtx = uiCtx;
            _onUpdate = onUpdate;
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed || _timer != null) return;
                ResetParser(0);
                _timer = new Timer(PollTick, null, 0, 500);
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (_timer != null)
                {
                    _timer.Dispose();
                    _timer = null;
                }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            Stop();
        }

        private void ResetParser(long fileLen)
        {
            _offset = 0;
            _parser = new StatefulGcStreamParser(Path.GetFileName(_logPath) + " [实时]", _logPath, null, fileLen);
        }

        private void PollTick(object state)
        {
            if (_disposed || Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
            try
            {
                bool gameRunning = LogDiscovery.IsGameRunning();
                if (!File.Exists(_logPath))
                {
                    Emit(new LiveTailSnapshot
                    {
                        Session = _parser != null ? _parser.Result : null,
                        StatusText = gameRunning ? "游戏已运行，正在等待 DeltaForce.log 创建..." : "未检测到日志文件，等待启动《三角洲行动》...",
                        IsWaitingForData = true,
                        GameRunning = gameRunning,
                        FileBytes = 0,
                        LastPollTime = DateTime.Now
                    });
                    return;
                }

                var fi = new FileInfo(_logPath);
                long curLen = fi.Length;
                DateTime cUtc = fi.CreationTimeUtc;

                bool restarted = false;
                if (_parser == null || curLen < _offset || (_lastCreationUtc != DateTime.MinValue && cUtc != _lastCreationUtc && curLen < _offset + 1024))
                {
                    ResetParser(curLen);
                    _lastCreationUtc = cUtc;
                    restarted = true;
                }
                else if (_lastCreationUtc == DateTime.MinValue)
                {
                    _lastCreationUtc = cUtc;
                }

                int added = 0;
                if (curLen > _offset)
                {
                    byte[] buf = new byte[Math.Min(4 * 1024 * 1024, Math.Max(65536, (int)Math.Min(int.MaxValue, curLen - _offset)))];
                    using (var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
                    {
                        fs.Seek(_offset, SeekOrigin.Begin);
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            added += _parser.FeedChunk(buf, n);
                            _offset += n;
                        }
                    }
                    _parser.Result.Meta.RawBytes = _offset;
                    if (added > 0 || restarted)
                    {
                        _parser.Result.RecomputeStats();
                    }
                }
                else if (restarted)
                {
                    _parser.Result.RecomputeStats();
                }

                string modeHint = _parser.Result.Meta.AllLogEnabled
                    ? "已开 -alllog（逐次 30s 实时落盘，排查完请关闭）"
                    : "标准日志（约 1–2 分钟批量刷新；临时加 -alllog -LOCALLOGTIMES 可逐次实时落盘）";
                string status = string.Format("{0} | 已读 {1:F2} MB | GC {2} 次 | {3}",
                    gameRunning ? "● 游戏运行中·只读追踪" : "○ 游戏未运行·追踪最新日志",
                    _offset / 1048576.0,
                    _parser.Result.GcEvents.Count,
                    modeHint);

                Emit(new LiveTailSnapshot
                {
                    Session = _parser.Result,
                    StatusText = status,
                    IsWaitingForData = _parser.Result.GcEvents.Count == 0,
                    GameRunning = gameRunning,
                    NewEventsDelta = added,
                    FileBytes = _offset,
                    LastPollTime = DateTime.Now
                });
            }
            catch (Exception ex)
            {
                Emit(new LiveTailSnapshot
                {
                    Session = _parser != null ? _parser.Result : null,
                    StatusText = "读取重试中: " + ex.Message,
                    IsWaitingForData = true,
                    GameRunning = LogDiscovery.IsGameRunning(),
                    LastPollTime = DateTime.Now
                });
            }
            finally
            {
                Interlocked.Exchange(ref _polling, 0);
            }
        }

        private void Emit(LiveTailSnapshot snap)
        {
            if (_disposed || _onUpdate == null) return;
            if (_uiCtx != null)
            {
                _uiCtx.Post(s =>
                {
                    if (!_disposed) _onUpdate((LiveTailSnapshot)s);
                }, snap);
            }
            else
            {
                _onUpdate(snap);
            }
        }
    }
}
