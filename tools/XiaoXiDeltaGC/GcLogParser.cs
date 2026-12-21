using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace XiaoXiDeltaGC
{
    internal sealed class StatefulGcStreamParser
    {
        private static readonly byte[][] RuntimeNeedles = new byte[][]
        {
            Encoding.ASCII.GetBytes("FHeavyTaskMonitor TaskKey"),
            Encoding.ASCII.GetBytes("LogGarbage:"),
            Encoding.ASCII.GetBytes("OnPostEnterGameFlow:"),
            Encoding.ASCII.GetBytes("OnPostLoadMap:"),
            Encoding.ASCII.GetBytes("RestStreamingConfig"),
            Encoding.ASCII.GetBytes("GPPostGarbageCollect"),
            Encoding.ASCII.GetBytes("OnTrimMemory"),
            Encoding.ASCII.GetBytes("SetThreadAffinityMask"),
            Encoding.ASCII.GetBytes("Found Jank"),
            Encoding.ASCII.GetBytes("OnProcessJank"),
            Encoding.ASCII.GetBytes("LogLuaPerfData:"),
            Encoding.ASCII.GetBytes("lua memory:"),
            Encoding.ASCII.GetBytes("OnDeviceEvent code:"),
            Encoding.ASCII.GetBytes("LogPerfGear:"),
            Encoding.ASCII.GetBytes("Overridden Preset"),
            Encoding.ASCII.GetBytes("RenderTargetPool"),
            Encoding.ASCII.GetBytes("Encountered a new graphics PSO"),
            Encoding.ASCII.GetBytes("Encountered a new compute PSO"),
            Encoding.ASCII.GetBytes("LuaMSystemSetting:"),
            Encoding.ASCII.GetBytes("CheckVideoMemory"),
            Encoding.ASCII.GetBytes("GPU_SYSTEM_DEDICATED_COMMITTED"),
            Encoding.ASCII.GetBytes("Shadow Cache: Scene Capture"),
            Encoding.ASCII.GetBytes("UGPGameViewportClient::InputKey"),
            Encoding.ASCII.GetBytes("WarehouseEquipSlotView:"),
            Encoding.ASCII.GetBytes("CommonDragDropLogic"),
            Encoding.ASCII.GetBytes("qqqqqq 3;"),
            Encoding.ASCII.GetBytes("log full"),
            Encoding.ASCII.GetBytes("Detected Windows OS version"),
            Encoding.ASCII.GetBytes("OnRefreshMaxFPS"),
            Encoding.ASCII.GetBytes("OnWindowDeactivated"),
            Encoding.ASCII.GetBytes("OnWindowActivated"),
            Encoding.ASCII.GetBytes("AkAudioDeviceEvent_SystemRemoval"),
            Encoding.ASCII.GetBytes("OverallProgress"),
            Encoding.ASCII.GetBytes("PrecompilePSOInLaunch"),
            Encoding.ASCII.GetBytes("OnBeginLoadingMapPrecompilePSOHD"),
            Encoding.ASCII.GetBytes("OnEndLoadingMapPrecompilePSOHD"),
            Encoding.ASCII.GetBytes("FShaderPipelineCache completed"),
            Encoding.ASCII.GetBytes("PSODone set")
        };

        private static readonly byte[] ResStreamingNeedle = Encoding.ASCII.GetBytes("LogResStreaming:");
        private static readonly byte[] StreamThrottleNeedle = Encoding.ASCII.GetBytes("LogStreaming: Throttling on");
        private static readonly byte[] LogCullTagPlainNeedle = Encoding.ASCII.GetBytes("------LogCullTag------");
        private static readonly byte[] LogCullTagXorNeedle = new byte[]
        {
            (byte)'q', (byte)'q', (byte)'q', (byte)'q', (byte)'q', (byte)'q',
            0x10, 0x33, 0x3B, 0x1F, 0x29, 0x30, 0x30, 0x08, 0x3D, 0x3B,
            (byte)'q', (byte)'q', (byte)'q', (byte)'q', (byte)'q', (byte)'q'
        };
        private static readonly byte[] TexPostLoadNeedle = Encoding.ASCII.GetBytes("Texture PostLoad");
        private static readonly byte[] AudioMediaPrepNeedle = Encoding.ASCII.GetBytes("OnMediaMemoryPrepared");
        private static readonly byte[] WidgetCreateNeedle = Encoding.ASCII.GetBytes("UserWidgetCreateInstance");
        private static readonly byte[] RtiCaptureNeedle = Encoding.ASCII.GetBytes("RTI_Capture");
        private static readonly byte[] CharCaptureNeedle = Encoding.ASCII.GetBytes("CharacterCaptureUtil");

        private static readonly byte[][] PlainMarkers = new byte[][]
        {
            Encoding.ASCII.GetBytes("LogInit:"),
            Encoding.ASCII.GetBytes("Log file open"),
            Encoding.ASCII.GetBytes("LogConfig:"),
            Encoding.ASCII.GetBytes("LogGarbage:"),
            Encoding.ASCII.GetBytes("LogHeavyTaskMonitor")
        };

        private static readonly Regex ReTs = new Regex(@"\[(\d{4}\.\d{2}\.\d{2}-\d{2}\.\d{2}\.\d{2}:\d{3})\]\[\s*(\d+)\]", RegexOptions.Compiled);
        private static readonly Regex ReHtmAny = new Regex(@"FHeavyTaskMonitor TaskKey\s+(\S+)\s*,TaskPath\s*(.*?)\s*,\s*TaskTime\s+([0-9.]+)", RegexOptions.Compiled);
        private static readonly Regex ReLgTotal = new Regex(@"LogGarbage:\s+([0-9.]+)\s+ms for GC::CollectGarbageInternal", RegexOptions.Compiled);
        private static readonly Regex ReLgMarkInfo = new Regex(@"MarkObjectsAsUnreachable\s+FirstGCIndex\s+(\d+)\s*,MaxNumberOfObjects\s+(\d+)\s*,NumThreads\s+(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReLgMarkMs = new Regex(@"for GC\s+([0-9.]+)\s+ms for Mark Phase\s*\((\d+)", RegexOptions.Compiled);
        private static readonly Regex ReLgReachMs = new Regex(@"After for GC\s+([0-9.]+)\s+ms for Reachability Analysis", RegexOptions.Compiled);
        private static readonly Regex ReLgPerfReach = new Regex(@"LogGarbage:\s+([0-9.]+)\s+ms for GC::PerformReachabilityAnalysis", RegexOptions.Compiled);
        private static readonly Regex ReLgDissolve = new Regex(@"LogGarbage:\s+([0-9.]+)\s+ms for GC::DissolveClusters", RegexOptions.Compiled);
        private static readonly Regex ReLgGather = new Regex(@"LogGarbage:\s+([0-9.]+)\s+ms for Gather Unreachable Objects\s*\((\d+)", RegexOptions.Compiled);
        private static readonly Regex ReAlive = new Regex(@"LastGCAliveObjectNum=(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReFlow = new Regex(@"OnPostEnterGameFlow:\s*EGameFlowStageType::(\w+)", RegexOptions.Compiled);
        private static readonly Regex ReMap = new Regex(@"OnPostLoadMap:\s*(\S+)", RegexOptions.Compiled);
        private static readonly Regex ReStreamCfg = new Regex(@"RestStreamingConfig ConfigName:\s*(\S+)", RegexOptions.Compiled);

        // v2.0 Runtime regexes
        private static readonly Regex ReJank = new Regex(@"Found Jank GFrameNumber:\s*(\d+).*?GMax-ThreadTime:\s*([0-9.]+)\s*ms,\s*JankEnd-JankBegin:\s*([0-9.]+)\s*ms", RegexOptions.Compiled);
        private static readonly Regex ReJankExclude = new Regex(@"ExcludeTag:(\S+)", RegexOptions.Compiled);
        private static readonly Regex ReLuaPerf = new Regex(@"AddFramePerfData FrameCount=(\d+),\s*Cost=([0-9.]+)ms", RegexOptions.Compiled);
        private static readonly Regex ReLuaMem = new Regex(@"lua memory:,\s*([0-9.]+),\s*MB,\s*uobject count:,\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReDevEvent = new Regex(@"OnDeviceEvent code:(\d+)\s+DeviceType:(\d+)\s+DeviceId:(\S+)", RegexOptions.Compiled);
        private static readonly Regex RePerfGear = new Regex(@"\[perfgear\]\s+([A-Za-z0-9_.]+)\s*:\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex RePerfGearCmd = new Regex(@"OnSetGroupQuality Command:\s*([A-Za-z0-9_.]+)\s+([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex RePerfGearGroup = new Regex(@"OnSetGroupQuality GroupName:\s*([A-Za-z0-9_]+)\s+Was Set To Level\s+(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReDlssPreset = new Regex(@"Using DRS Overridden Preset\s+([A-Za-z0-9_]+)", RegexOptions.Compiled);
        private static readonly Regex ReDlssVer = new Regex(@"DLSS\s+v([0-9]+\.[0-9]+\.[0-9]+)", RegexOptions.Compiled);

        // v2.1 Runtime regexes (PSO / VRAM / Streaming Pool / Video Settings / Input)
        private static readonly Regex RePsoNew = new Regex(@"Encountered a new (graphics|compute) PSO:\s*(\S+)", RegexOptions.Compiled);
        private static readonly Regex ReRtPoolMb = new Regex(@"=>\s*(\d+)\s*MB", RegexOptions.Compiled);
        private static readonly Regex ReVideoSetting = new Regex(@"LuaMSystemSetting:\s*Display:\s*([A-Za-z0-9_]+),\s*(\d+),\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReVideoClamped = new Regex(@"settingID clamped fromto,\s*([A-Za-z0-9_]+),\s*(\d+),\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReCheckVram = new Regex(@"EndStep\(\)\s*StepName:\s*CheckVideoMemory,\s*Result:\s*(\d+)(?:,\s*ErrorCode:\s*([^\r\n]*))?", RegexOptions.Compiled);
        private static readonly Regex ReGpuVramCommit = new Regex(@"GPU_SYSTEM_DEDICATED_COMMITTED\s*:\s*([0-9.]+),\s*GPU_GAME_DEDICATED_COMMITTED\s*:\s*([0-9.]+)", RegexOptions.Compiled);
        private static readonly Regex ReInputKey = new Regex(@"InputKey\(\),\s*([A-Za-z0-9_]+)\s*-\s*IE_Pressed", RegexOptions.Compiled);

        // Header regexes
        private static readonly Regex ReOsCpuGpu = new Regex(@"LogInit:\s*OS:.*CPU:\s*([^,\r\n]+),\s*GPU:\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReCmdLine = new Regex(@"LogInit:\s*Command Line:\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReComputer = new Regex(@"LogInit:\s*Computer:\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReCores = new Regex(@"LogInit:\s*CPU Page size=\d+,\s*Cores=(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReMem = new Regex(@"Memory total:[^\r\n]*Physical=([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReOpenTime = new Regex(@"Log file open,\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReAdapter = new Regex(@"LogD3D12RHI:\s+Adapter Name:\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReDriverVer = new Regex(@"LogD3D12RHI:\s+Driver Version:\s*([^\r\n]+)", RegexOptions.Compiled);
        private static readonly Regex ReVram = new Regex(@"Adapter has\s+(\d+)MB of dedicated video memory", RegexOptions.Compiled);
        private static readonly Regex ReTaskGraph = new Regex(@"LogTaskGraph:\s*Started task graph with\s+(\d+)\s+named threads and\s+(\d+)\s+total threads with\s+(\d+)\s+sets", RegexOptions.Compiled);
        private static readonly Regex ReCoreLimit = new Regex(@"-corelimit=(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RePhysCoreLimit = new Regex(@"-physicalcorelimit=(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ReFullWidthFlag = new Regex(@"(-[A-Za-z0-9_]+\uFF1D[^\s\r\n]*)", RegexOptions.Compiled);
        private static readonly Regex ReOsVersion = new Regex(@"Detected Windows OS version\s+([0-9.]+)", RegexOptions.Compiled);
        private static readonly Regex ReRefreshMaxFps = new Regex(@"OnRefreshMaxFPS\s+([0-9.]+)", RegexOptions.Compiled);
        private static readonly Regex ReOverallProgress = new Regex(@"OverallProgress[\"":\s]+(\d{1,3})", RegexOptions.Compiled);
        private static readonly Regex RePrecompileLaunch = new Regex(@"PrecompilePSOInLaunch[\"":\s]+(true|false)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RePsoCacheInvalid = new Regex(@"PSOCacheFileInvalid[\"":\s]+(true|false)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RePsoVerInvalid = new Regex(@"PSOVersionInvalid[\"":\s]+(true|false)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ReGpuDrvInvalid = new Regex(@"GPUDriverVersionInvalid[\"":\s]+(true|false)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ReNvCacheState = new Regex(@"""NVDriverCacheState""\s*:\s*""([^""]+)""", RegexOptions.Compiled);
        private static readonly Regex ReNvCacheSizeMb = new Regex(@"""NVDriverCacheSizeMB""\s*:\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex ReDxCacheKb = new Regex(@"""DXCacheSizeInKB""\s*:\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex RePsoLibKb = new Regex(@"""PSOLibrarySizeInKB""\s*:\s*(\d+)", RegexOptions.Compiled);

        public readonly SessionResult Result;

        private bool _encodingDetected;
        private bool _isXor;
        private long _bytesFed;
        private readonly MemoryStream _headerAccum = new MemoryStream();
        private bool _headerParsed;
        private byte[] _carry = new byte[0];

        private string _rawStage = "Startup";
        private StageCategory _stageCategory = StageCategory.Startup;
        private string _curMap = "Unknown";
        private string _streamCfg = "None";

        // Working state for in-progress GC cycle
        private int? _curMaxObjs;
        private int? _curNumThreads;
        private double? _curMarkMs;
        private double? _curReachOnlyMs;
        private double? _curPerfReachMs;
        private double? _curDissolveMs;
        private double? _curGatherMs;
        private int? _curUnreachCnt;
        private int? _curAliveObjs;
        private DateTime? _lastTrimMemoryTs;
        private DateTime? _mapPsoBeginTs;

        // Pending GC cycle tracker (recovers GC events whose closing CollectGarbageInternal line was culled by LogCullTag)
        private bool _gcPending;
        private string _gcPendingTsText;
        private DateTime? _gcPendingTsVal;
        private int _gcPendingStartMs;
        private int _gcPendingFrame = -1;
        private string _gcPendingRawStage;
        private StageCategory _gcPendingCategory = StageCategory.Startup;
        private string _gcPendingMap;
        private string _gcPendingStreamCfg;
        private DateTime? _gcPendingLastSameFrameTs;
        private bool _gcPendingSawMarker;
        private double _gcPendingLuaAroMs;

        // Zero-cost streaming FPS accumulator (2.0s buckets)
        private DateTime? _fpsPrevTs;
        private int _fpsPrevFrame = -1;
        private StageCategory _fpsBucketStage = StageCategory.Startup;
        private DateTime? _fpsBucketStartTs;
        private int _fpsBucketFrames;
        private double _fpsBucketSec;

        // v2.1 Zero-allocation per-frame wall-clock spike tracker (-alllog Game stage)
        private bool _ftActive;
        private int _ftFrame = -1;
        private int _ftYear, _ftMonth, _ftDay;
        private int _ftStartMs;
        private int _ftLastMs;
        private int _ftStartOffset = -1;
        private int _ftGameStartMs = -1;
        private int _ftLastFpsFeedMs = -1;
        private bool _ftHasGc;
        private int _ftPsoCount;
        private string _ftFirstPsoHash;
        private int _ftRtCreateCount;
        private int _ftRtMaxMb;
        private bool _ftSceneCapture;
        private string _ftInputKey;
        private bool _ftInventoryUi;
        private bool _ftDragDrop;
        private string _ftHeavyKey;
        private double _ftHeavyMs;

        // Lightweight early-session (55s..900s) df==1 stall tracker for time-agnostic burst cluster detection (Lobby & Game)
        private int _lwFrame = -1;
        private int _lwStartMs = -1;
        private int _lwLastMs = -1;
        private bool _lwHasGc;
        private int _lwStageChangeSec = -999;
        private StageCategory _lwLastStage = StageCategory.Startup;
        private DateTime? _firstLogTs;
        private DateTime? _lastLogTs;

        // v2.2 Alt-Tab background 5 FPS tracker
        private bool _isBg5Fps;
        private DateTime? _bg5FpsEndDt;
        private int _bg5FpsEndMs = -1;

        private readonly List<int> _lineStartsScratch = new List<int>(512);

        public StatefulGcStreamParser(string displayName, string sourcePath, string entryName, long rawBytes)
        {
            Result = new SessionResult
            {
                DisplayName = displayName
            };
            Result.Meta.SourcePath = sourcePath;
            Result.Meta.EntryName = entryName;
            Result.Meta.RawBytes = rawBytes;
        }

        public bool IsXorEncoded { get { return _isXor; } }
        public long BytesFed { get { return _bytesFed; } }

        public int FeedChunk(byte[] buffer, int count)
        {
            if (count <= 0) return 0;
            int prevGcCount = Result.GcEvents.Count;

            if (!_encodingDetected)
            {
                int probeLen = Math.Min(count, 32768);
                if (ContainsAnyMarker(buffer, 0, probeLen))
                {
                    _isXor = false;
                    _encodingDetected = true;
                }
                else
                {
                    byte[] copy = new byte[probeLen];
                    for (int i = 0; i < probeLen; i++) copy[i] = (byte)(buffer[i] ^ 0x5C);
                    if (ContainsAnyMarker(copy, 0, probeLen))
                    {
                        _isXor = true;
                        _encodingDetected = true;
                    }
                    else if (_bytesFed + count >= 8192)
                    {
                        _isXor = true;
                        _encodingDetected = true;
                    }
                }
                Result.Meta.IsXorEncoded = _isXor;
            }

            if (_isXor)
            {
                for (int i = 0; i < count; i++) buffer[i] ^= 0x5C;
            }

            if (!_headerParsed)
            {
                int need = 800 * 1024 - (int)_headerAccum.Length;
                if (need > 0)
                {
                    _headerAccum.Write(buffer, 0, Math.Min(need, count));
                }
                if (_headerAccum.Length >= 500 * 1024 || (_bytesFed == 0 && count < 65536))
                {
                    ParseHeader(_headerAccum.ToArray());
                    if (_headerAccum.Length >= 750 * 1024)
                    {
                        _headerParsed = true;
                        _headerAccum.SetLength(0);
                    }
                }
            }

            _bytesFed += count;

            byte[] work;
            int workLen;
            if (_carry.Length > 0)
            {
                workLen = _carry.Length + count;
                work = new byte[workLen];
                Buffer.BlockCopy(_carry, 0, work, 0, _carry.Length);
                Buffer.BlockCopy(buffer, 0, work, _carry.Length, count);
            }
            else
            {
                work = buffer;
                workLen = count;
            }

            int lastNl = LastIndexOfByte(work, workLen - 1, (byte)'\n');
            if (lastNl < 0)
            {
                if (workLen <= 1024 * 1024)
                {
                    _carry = new byte[workLen];
                    Buffer.BlockCopy(work, 0, _carry, 0, workLen);
                }
                else
                {
                    _carry = new byte[0];
                }
                return 0;
            }

            int processLen = lastNl + 1;
            int rem = workLen - processLen;
            if (rem > 0)
            {
                _carry = new byte[rem];
                Buffer.BlockCopy(work, processLen, _carry, 0, rem);
            }
            else
            {
                _carry = new byte[0];
            }

            // Fast byte count for LogResStreaming / LogStreaming: Throttling on without allocating strings
            if (Result.Meta.AllLogEnabled)
            {
                Result.Meta.ResStreamingCount += CountNeedleOccurrences(work, processLen, ResStreamingNeedle);
            }
            Result.Meta.StreamThrottleCount += CountNeedleOccurrences(work, processLen, StreamThrottleNeedle);
            Result.Meta.LogFullOverflowCount += CountNeedleOccurrences(work, processLen, _isXor ? LogCullTagXorNeedle : LogCullTagPlainNeedle);

            ScanMatchedLinesAndFps(work, processLen);
            _ftStartOffset = -1;
            return Result.GcEvents.Count - prevGcCount;
        }

        public void FlushCarryAndHeader()
        {
            if (!_headerParsed && _headerAccum.Length > 0)
            {
                ParseHeader(_headerAccum.ToArray());
                _headerParsed = true;
                _headerAccum.SetLength(0);
            }
            if (_carry.Length > 0)
            {
                string line = Encoding.UTF8.GetString(_carry, 0, _carry.Length).TrimEnd('\r', '\n');
                ProcessLine(line);
                _carry = new byte[0];
            }
            FlushPendingCulledGc(null);
            FlushFpsBucket();
            Result.Meta.RawBytes = Math.Max(Result.Meta.RawBytes, _bytesFed);
        }

        private void ParseHeader(byte[] data)
        {
            string head = Encoding.UTF8.GetString(data);
            var m = ReOsCpuGpu.Match(head);
            if (m.Success)
            {
                Result.Meta.CpuBrand = m.Groups[1].Value.Trim();
                Result.Meta.RealGpu = m.Groups[2].Value.Trim();
            }
            m = ReCmdLine.Match(head);
            if (m.Success)
            {
                string cl = m.Groups[1].Value.Trim();
                Result.Meta.CommandLine = cl;
                Result.Meta.AllLogEnabled = cl.IndexOf("-alllog", StringComparison.OrdinalIgnoreCase) >= 0;
                var mCl = ReCoreLimit.Match(cl);
                if (mCl.Success) Result.Meta.CoreLimit = int.Parse(mCl.Groups[1].Value, CultureInfo.InvariantCulture);
                var mPcl = RePhysCoreLimit.Match(cl);
                if (mPcl.Success) Result.Meta.PhysicalCoreLimit = int.Parse(mPcl.Groups[1].Value, CultureInfo.InvariantCulture);
                foreach (Match fw in ReFullWidthFlag.Matches(cl))
                {
                    string bad = fw.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(bad) && !Result.Meta.InvalidFullWidthFlags.Contains(bad))
                        Result.Meta.InvalidFullWidthFlags.Add(bad);
                }
            }
            m = ReComputer.Match(head);
            if (m.Success) Result.Meta.Computer = m.Groups[1].Value.Trim();
            m = ReCores.Match(head);
            if (m.Success) Result.Meta.ReportedCores = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            m = ReMem.Match(head);
            if (m.Success) Result.Meta.PhysicalMemory = m.Groups[1].Value.Trim();
            m = ReOpenTime.Match(head);
            if (m.Success) Result.Meta.OpenTime = m.Groups[1].Value.Trim();
            m = ReAdapter.Match(head);
            if (m.Success) Result.Meta.D3D12Adapter = m.Groups[1].Value.Trim();
            m = ReDriverVer.Match(head);
            if (m.Success) Result.Meta.GpuDriverVersion = m.Groups[1].Value.Trim();
            foreach (Match vm in ReVram.Matches(head))
            {
                int mb;
                if (int.TryParse(vm.Groups[1].Value, out mb) && mb > 1024)
                {
                    if (!Result.Meta.DedicatedVramMb.HasValue || mb > Result.Meta.DedicatedVramMb.Value)
                        Result.Meta.DedicatedVramMb = mb;
                }
            }
            m = ReTaskGraph.Match(head);
            if (m.Success)
            {
                int named = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int total = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                int sets = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                Result.Meta.TaskGraphTotalThreads = total;
                if (sets > 0 && total > named)
                {
                    Result.Meta.TaskGraphWorkers = (total - named) / sets;
                }
            }
            var mDv = ReDlssVer.Match(head);
            if (mDv.Success) Result.Meta.DlssVersion = mDv.Groups[1].Value;
            var mDp = ReDlssPreset.Match(head);
            if (mDp.Success) Result.Meta.DlssPreset = mDp.Groups[1].Value;
            var mOs = ReOsVersion.Match(head);
            if (mOs.Success) Result.Meta.OsVersion = mOs.Groups[1].Value.Trim();

            if (head.IndexOf("gc.AllowParallelGC:1", StringComparison.OrdinalIgnoreCase) >= 0) Result.Meta.AllowParallelGc = true;
            else if (head.IndexOf("gc.AllowParallelGC:0", StringComparison.OrdinalIgnoreCase) >= 0) Result.Meta.AllowParallelGc = false;
            if (head.IndexOf("gc.UseWorkSteal:1", StringComparison.OrdinalIgnoreCase) >= 0) Result.Meta.UseWorkSteal = true;
            if (head.IndexOf("gc.UseDedicatedThreadPool:1", StringComparison.OrdinalIgnoreCase) >= 0) Result.Meta.UseDedicatedThreadPool = true;
        }

        private void ScanMatchedLinesAndFps(byte[] work, int len)
        {
            _lineStartsScratch.Clear();
            for (int nIdx = 0; nIdx < RuntimeNeedles.Length; nIdx++)
            {
                byte[] needle = RuntimeNeedles[nIdx];
                int pos = 0;
                while (pos < len)
                {
                    int hit = IndexOfBytes(work, pos, len, needle);
                    if (hit < 0) break;
                    int ls = LastIndexOfByte(work, hit - 1, (byte)'\n') + 1;
                    _lineStartsScratch.Add(ls);
                    pos = hit + needle.Length;
                }
            }

            // Adaptive byte stride sampling for FPS estimation (zero string allocation)
            int fpsStride = (Result.Meta.AllLogEnabled || _bytesFed > 40L * 1024 * 1024) ? 65536 : 4096;
            _lineStartsScratch.Sort();

            int mIdx = 0;
            int mCount = _lineStartsScratch.Count;
            int nextSamplePos = 0;
            int prevProcessedLs = -1;
            int scanLinePos = 0;
            bool canFullGameScan = Result.Meta.AllLogEnabled || Result.Meta.RawBytes <= 180L * 1024 * 1024;
            bool inEarlyLobbyWindow = Result.Meta.AllLogEnabled
                && _stageCategory == StageCategory.Lobby
                && (!_firstLogTs.HasValue || !_lastLogTs.HasValue || (_lastLogTs.Value - _firstLogTs.Value).TotalSeconds <= 460.0);

            while (mIdx < mCount || nextSamplePos < len || (canFullGameScan && (_stageCategory == StageCategory.Game || inEarlyLobbyWindow) && scanLinePos < len))
            {
                inEarlyLobbyWindow = Result.Meta.AllLogEnabled
                    && _stageCategory == StageCategory.Lobby
                    && (!_firstLogTs.HasValue || !_lastLogTs.HasValue || (_lastLogTs.Value - _firstLogTs.Value).TotalSeconds <= 460.0);

                if (canFullGameScan && (_stageCategory == StageCategory.Game || inEarlyLobbyWindow))
                {
                    if (scanLinePos >= len) break;
                    int ls = scanLinePos;
                    int le = Array.IndexOf(work, (byte)'\n', ls, len - ls);
                    if (le < 0) le = len;
                    scanLinePos = (le < len) ? (le + 1) : len;

                    while (mIdx < mCount && _lineStartsScratch[mIdx] < ls) mIdx++;
                    bool isMatched = false;
                    while (mIdx < mCount && _lineStartsScratch[mIdx] == ls)
                    {
                        isMatched = true;
                        mIdx++;
                    }

                    int yr, mo, dy, tsMs, fSample;
                    if (TryParseFastDateMsAndFrame(work, ls, le, out yr, out mo, out dy, out tsMs, out fSample))
                    {
                        if (_stageCategory == StageCategory.Game)
                        {
                            AdvanceGameFrameTracker(work, ls, yr, mo, dy, tsMs, fSample);
                        }
                        AdvanceLaunchWindowTracker(yr, mo, dy, tsMs, fSample);
                    }

                    if (isMatched && ls != prevProcessedLs)
                    {
                        prevProcessedLs = ls;
                        int lineLen = le - ls;
                        if (lineLen > 0 && work[ls + lineLen - 1] == (byte)'\r') lineLen--;
                        if (lineLen > 0)
                        {
                            string line = Encoding.UTF8.GetString(work, ls, lineLen);
                            ProcessLine(line);
                        }
                    }

                    if (_stageCategory != StageCategory.Game && !inEarlyLobbyWindow)
                    {
                        nextSamplePos = scanLinePos;
                    }
                    continue;
                }

                int nextMatchLs = (mIdx < mCount) ? _lineStartsScratch[mIdx] : int.MaxValue;
                if (nextMatchLs <= nextSamplePos)
                {
                    int ls = nextMatchLs;
                    mIdx++;
                    if (ls == prevProcessedLs) continue;
                    prevProcessedLs = ls;

                    DateTime tsSample;
                    int fSample;
                    if (TryParseAsciiTimestampAndFrame(work, ls, len, out tsSample, out fSample))
                    {
                        TrackLogTimestampBounds(tsSample);
                        FeedFpsSample(tsSample, fSample);
                    }

                    int le = Array.IndexOf(work, (byte)'\n', ls, len - ls);
                    if (le < 0) le = len;
                    int lineLen = le - ls;
                    if (lineLen > 0 && work[ls + lineLen - 1] == (byte)'\r') lineLen--;
                    if (lineLen > 0)
                    {
                        string line = Encoding.UTF8.GetString(work, ls, lineLen);
                        ProcessLine(line);
                    }
                    if (_stageCategory == StageCategory.Game && canFullGameScan)
                    {
                        scanLinePos = (le < len) ? (le + 1) : len;
                    }
                    if (nextSamplePos < le) nextSamplePos = ls + fpsStride;
                }
                else
                {
                    // Sample timestamp/frame at stride boundary without allocating string
                    int nl = (nextSamplePos == 0) ? -1 : Array.IndexOf(work, (byte)'\n', nextSamplePos, len - nextSamplePos);
                    int ls = (nextSamplePos == 0) ? 0 : (nl >= 0 ? nl + 1 : len);
                    nextSamplePos += fpsStride;
                    if (ls >= len || ls == prevProcessedLs) continue;
                    DateTime tsSample;
                    int fSample;
                    if (TryParseAsciiTimestampAndFrame(work, ls, len, out tsSample, out fSample))
                    {
                        TrackLogTimestampBounds(tsSample);
                        FeedFpsSample(tsSample, fSample);
                    }
                }
            }
        }

        private void TrackLogTimestampBounds(DateTime dt)
        {
            if (!_firstLogTs.HasValue || dt < _firstLogTs.Value)
            {
                _firstLogTs = dt;
                Result.FirstLogTimestamp = dt;
            }
            if (!_lastLogTs.HasValue || dt > _lastLogTs.Value)
            {
                _lastLogTs = dt;
                Result.LastLogTimestamp = dt;
            }
        }

        private void AdvanceLaunchWindowTracker(int yr, int mo, int dy, int tsMs, int f)
        {
            DateTime curDt = MakeDateTime(yr, mo, dy, tsMs);
            if (curDt == DateTime.MinValue) return;
            TrackLogTimestampBounds(curDt);

            double relSec = _firstLogTs.HasValue ? (curDt - _firstLogTs.Value).TotalSeconds : 0.0;
            if (relSec > 460.0) return;

            if (_stageCategory != _lwLastStage)
            {
                _lwLastStage = _stageCategory;
                _lwStageChangeSec = (int)relSec;
                _lwFrame = f;
                _lwStartMs = tsMs;
                _lwLastMs = tsMs;
                _lwHasGc = false;
                return;
            }

            if (_lwFrame < 0)
            {
                _lwFrame = f;
                _lwStartMs = tsMs;
                _lwLastMs = tsMs;
                _lwHasGc = false;
                return;
            }

            if (f == _lwFrame)
            {
                int d = tsMs - _lwLastMs;
                if (d >= 0 || d < -43200000) _lwLastMs = tsMs;
                return;
            }

            int df = (f - _lwFrame + 1000) % 1000;
            int wallMs = tsMs - _lwStartMs;
            if (wallMs < -43200000) wallMs += 86400000;

            if (df == 1 && wallMs >= 18 && wallMs < 200 && !_lwHasGc && !IsInBg5FpsMs(_lwStartMs) && !IsInBg5FpsMs(tsMs))
            {
                bool pastStageWarmup = (relSec - _lwStageChangeSec) >= 15.0;
                if (relSec >= 55.0 && relSec <= 900.0 && pastStageWarmup && Result.LaunchWindowStalls.Count < 8000)
                {
                    Result.LaunchWindowStalls.Add(new LaunchWindowStall
                    {
                        RelSecFromOpen = relSec,
                        WallMs = wallMs,
                        Category = _stageCategory
                    });
                }
            }

            _lwFrame = f;
            _lwStartMs = tsMs;
            _lwLastMs = tsMs;
            _lwHasGc = false;
        }

        private void ResetGameFrameTracker()
        {
            _ftActive = false;
            _ftFrame = -1;
            _ftStartOffset = -1;
            _ftGameStartMs = -1;
            _ftLastFpsFeedMs = -1;
            ClearCurrentFrameFlags();
        }

        private void ClearCurrentFrameFlags()
        {
            _ftHasGc = false;
            _ftPsoCount = 0;
            _ftFirstPsoHash = null;
            _ftRtCreateCount = 0;
            _ftRtMaxMb = 0;
            _ftSceneCapture = false;
            _ftInputKey = null;
            _ftInventoryUi = false;
            _ftDragDrop = false;
            _ftHeavyKey = null;
            _ftHeavyMs = 0.0;
        }

        private void AdvanceGameFrameTracker(byte[] work, int ls, int yr, int mo, int dy, int tsMs, int f)
        {
            if (!_ftActive)
            {
                _ftActive = true;
                _ftFrame = f;
                _ftYear = yr;
                _ftMonth = mo;
                _ftDay = dy;
                _ftStartMs = tsMs;
                _ftLastMs = tsMs;
                _ftStartOffset = ls;
                if (_ftGameStartMs < 0) _ftGameStartMs = tsMs;
                _ftLastFpsFeedMs = tsMs;
                ClearCurrentFrameFlags();
                return;
            }

            if (f == _ftFrame)
            {
                int diff = tsMs - _ftLastMs;
                if (diff >= 0 || diff < -43200000) _ftLastMs = tsMs;
                return;
            }

            int df = (f - _ftFrame + 1000) % 1000;
            int wallMs = tsMs - _ftStartMs;
            if (wallMs < -43200000) wallMs += 86400000;

            // Flush any pending GC cycle whose closing CollectGarbageInternal summary was culled by LogCullTag
            if (_gcPending && _gcPendingFrame == _ftFrame)
            {
                int endMs = (df == 1 && wallMs >= 0 && wallMs < 5000) ? tsMs : _ftLastMs;
                int gcEst = endMs - _gcPendingStartMs;
                if (gcEst < -43200000) gcEst += 86400000;
                if (gcEst < 0) gcEst = 0;
                double est = Math.Max((double)gcEst, _gcPendingLuaAroMs);
                FlushPendingCulledGc(est);
            }

            bool inBg5Fps = IsInBg5FpsMs(_ftStartMs) || IsInBg5FpsMs(tsMs);
            int relMs = _ftStartMs - _ftGameStartMs;
            if (relMs < -43200000) relMs += 86400000;
            bool isWarmup = relMs < 25000;

            if (df == 1 && wallMs >= 0 && wallMs < 30000)
            {
                if (!inBg5Fps)
                {
                    if (wallMs < 5000 && !isWarmup) Result.GameDf1TotalCount++;

                    if (Result.Meta.AllLogEnabled)
                    {
                        if (wallMs < 5000)
                        {
                            int bin = wallMs < 512 ? wallMs : 511;
                            Result.GameFrameHistogram[bin]++;
                            Result.GameFrameTotalCount++;
                            if (!Result.GameFrameMaxMs.HasValue || wallMs > Result.GameFrameMaxMs.Value)
                                Result.GameFrameMaxMs = wallMs;
                        }

                        if (wallMs >= 25)
                        {
                            EmitFrameSpike(work, ls, wallMs, false);
                        }
                    }

                    // v2.2: Capture PureWait candidates on BOTH -alllog and standard logs for periodic stutter analysis
                    if (!isWarmup && !_ftHasGc && wallMs >= 18 && wallMs < 180)
                    {
                        int gtMs = _ftLastMs - _ftStartMs;
                        if (gtMs < -43200000) gtMs += 86400000;
                        if (gtMs < 0) gtMs = 0;
                        if (gtMs > wallMs) gtMs = wallMs;
                        int waitMs = wallMs - gtMs;
                        if (waitMs >= 18 && gtMs < 15 && Result.PureWaitSamples.Count < 25000)
                        {
                            DateTime pwDt = MakeDateTime(_ftYear, _ftMonth, _ftDay, _ftStartMs);
                            if (pwDt != DateTime.MinValue)
                            {
                                Result.PureWaitSamples.Add(new PureWaitSample
                                {
                                    TimestampText = FormatTimestamp(_ftYear, _ftMonth, _ftDay, _ftStartMs),
                                    Timestamp = pwDt,
                                    Frame = _ftFrame,
                                    WaitMs = waitMs,
                                    GameThreadMs = gtMs,
                                    WallMs = wallMs,
                                    Category = StageCategory.Game,
                                    IsStartupWarmup = false,
                                    HasPsoOrStream = _ftPsoCount > 0 || _ftRtCreateCount > 0 || _ftSceneCapture
                                });
                            }
                        }
                    }
                }
            }
            else if (df > 1 && df <= 10 && Result.Meta.AllLogEnabled && !inBg5Fps)
            {
                // Recover heavy intra-frame stalls when 1+ subsequent frame headers were dropped by log culling
                int intraMs = _ftLastMs - _ftStartMs;
                if (intraMs < -43200000) intraMs += 86400000;
                if (intraMs >= 25 && intraMs < 15000)
                {
                    EmitFrameSpike(work, ls, intraMs, true);
                }
            }

            // Feed FPS sampler periodically (~200ms) during Game stage
            int fpsGap = tsMs - _ftLastFpsFeedMs;
            if (fpsGap < -43200000) fpsGap += 86400000;
            if (fpsGap >= 200 || fpsGap < 0)
            {
                DateTime tsDt = MakeDateTime(_ftYear, _ftMonth, _ftDay, tsMs);
                if (tsDt != DateTime.MinValue) FeedFpsSample(tsDt, f);
                _ftLastFpsFeedMs = tsMs;
            }

            _ftFrame = f;
            _ftYear = yr;
            _ftMonth = mo;
            _ftDay = dy;
            _ftStartMs = tsMs;
            _ftLastMs = tsMs;
            _ftStartOffset = ls;
            ClearCurrentFrameFlags();
        }

        private void EmitFrameSpike(byte[] work, int curLs, int wallMs, bool isGapLowerBound)
        {
            int gtMs = _ftLastMs - _ftStartMs;
            if (gtMs < -43200000) gtMs += 86400000;
            if (gtMs < 0) gtMs = 0;
            if (gtMs > wallMs) gtMs = wallMs;
            int waitMs = isGapLowerBound ? 0 : (wallMs - gtMs);

            int relMs = _ftStartMs - _ftGameStartMs;
            if (relMs < -43200000) relMs += 86400000;
            double relSec = relMs / 1000.0;
            bool isWarmup = relSec < 25.0;

            // Inspect raw frame byte slice (only for rare >=25ms spike frames!)
            bool hasStreamThrottle = false;
            bool hasTexPostLoad = false;
            bool hasAudioPrep = false;
            bool hasWidgetCreate = false;
            bool hasRtiOrCharCap = false;
            if (_ftStartOffset >= 0 && _ftStartOffset < curLs)
            {
                int sliceEnd = Math.Min(curLs, _ftStartOffset + 65536);
                hasStreamThrottle = IndexOfBytes(work, _ftStartOffset, sliceEnd, StreamThrottleNeedle) >= 0;
                hasTexPostLoad = IndexOfBytes(work, _ftStartOffset, sliceEnd, TexPostLoadNeedle) >= 0;
                hasAudioPrep = IndexOfBytes(work, _ftStartOffset, sliceEnd, AudioMediaPrepNeedle) >= 0;
                hasWidgetCreate = IndexOfBytes(work, _ftStartOffset, sliceEnd, WidgetCreateNeedle) >= 0;
                hasRtiOrCharCap = IndexOfBytes(work, _ftStartOffset, sliceEnd, RtiCaptureNeedle) >= 0
                    || IndexOfBytes(work, _ftStartOffset, sliceEnd, CharCaptureNeedle) >= 0;
            }

            string culpritKey;
            var parts = new List<string>();

            if (_ftHasGc)
            {
                culpritKey = "GcFrameSpike";
                parts.Add("30秒GC垃圾回收");
                if (_ftPsoCount > 0) parts.Add(string.Format("新PSO×{0}", _ftPsoCount));
            }
            else if (_ftPsoCount > 0 && (waitMs >= 10 || (!_ftInventoryUi && !_ftDragDrop && string.IsNullOrEmpty(_ftInputKey) && !hasWidgetCreate)))
            {
                culpritKey = "PsoCompileSpike";
                parts.Add(string.Format("新PSO着色器现场编译×{0} ({1})", _ftPsoCount, _ftFirstPsoHash ?? "?"));
                if (_ftRtCreateCount > 0) parts.Add(string.Format("RT池新建×{0} ({1}MB)", _ftRtCreateCount, _ftRtMaxMb));
                if (_ftSceneCapture || hasRtiOrCharCap) parts.Add("3D图标/场景捕获");
                if (waitMs >= 15) parts.Add(string.Format("渲染等待 {0}ms", waitMs));
            }
            else if (_ftDragDrop || _ftInventoryUi || !string.IsNullOrEmpty(_ftInputKey) || hasWidgetCreate)
            {
                culpritKey = "UiCaptureSpike";
                if (_ftDragDrop) parts.Add("背包拖拽换枪/装备");
                else if (!string.IsNullOrEmpty(_ftInputKey)) parts.Add(string.Format("按键[{0}]触发UI/交互", _ftInputKey));
                else if (_ftInventoryUi) parts.Add("背包/舔包界面刷新");
                if (hasWidgetCreate) parts.Add("UMG控件实例化");
                if (_ftRtCreateCount > 0) parts.Add(string.Format("3D图标RT池新建×{0} ({1}MB)", _ftRtCreateCount, _ftRtMaxMb));
                else if (_ftSceneCapture || hasRtiOrCharCap) parts.Add("3D图标/场景捕获");
                if (_ftPsoCount > 0) parts.Add(string.Format("新PSO×{0}", _ftPsoCount));
                if (hasStreamThrottle) parts.Add("流送节流");
            }
            else if (_ftRtCreateCount > 0 || _ftSceneCapture || hasRtiOrCharCap || hasStreamThrottle || hasTexPostLoad || hasAudioPrep)
            {
                culpritKey = "StreamRtSpike";
                if (_ftRtCreateCount > 0) parts.Add(string.Format("RT池新建×{0} ({1}MB)", _ftRtCreateCount, _ftRtMaxMb));
                if (_ftSceneCapture || hasRtiOrCharCap) parts.Add("场景捕获/阴影缓存脏化");
                if (hasTexPostLoad) parts.Add("高清贴图加载(Texture PostLoad)");
                if (hasAudioPrep) parts.Add("批量音频资产加载");
                if (hasStreamThrottle) parts.Add("纹理流送节流(Throttling)");
                if (_ftPsoCount > 0) parts.Add(string.Format("新PSO×{0}", _ftPsoCount));
            }
            else
            {
                culpritKey = "RenderWaitSpike";
                if (!string.IsNullOrEmpty(_ftHeavyKey))
                    parts.Add(string.Format("{0} ({1:F0}ms)", TaskLocalizer.TranslateTask(_ftHeavyKey), _ftHeavyMs));
                else if (waitMs >= gtMs)
                    parts.Add(string.Format("渲染线程等待/GPU阻塞 (Wait {0}ms)", waitMs));
                else
                    parts.Add(string.Format("主线程逻辑瞬时尖峰 (GT {0}ms)", gtMs));
            }

            if (!string.IsNullOrEmpty(_ftHeavyKey) && culpritKey != "RenderWaitSpike" && culpritKey != "GcFrameSpike")
            {
                parts.Add(string.Format("重任务:{0}({1:F0}ms)", TaskLocalizer.TranslateTask(_ftHeavyKey), _ftHeavyMs));
            }

            DateTime dt = MakeDateTime(_ftYear, _ftMonth, _ftDay, _ftStartMs);
            string tsText = FormatTimestamp(_ftYear, _ftMonth, _ftDay, _ftStartMs);

            if (isGapLowerBound) parts.Add("跨帧跳号下界");

            Result.FrameSpikes.Add(new FrameSpikeEvent
            {
                TimestampText = tsText,
                Timestamp = dt != DateTime.MinValue ? (DateTime?)dt : null,
                Frame = _ftFrame,
                WallMs = wallMs,
                GameThreadMs = gtMs,
                WaitMs = waitMs,
                RelGameSeconds = Math.Round(relSec, 2),
                IsStartupWarmup = isWarmup,
                IsGapLowerBound = isGapLowerBound,
                Category = StageCategory.Game,
                DisplayStage = StageHelper.FormatStage(StageCategory.Game, _curMap, _streamCfg),
                CulpritKey = culpritKey,
                CulpritSummary = string.Join(" + ", parts)
            });
        }

        private static bool TryParseFastDateMsAndFrame(byte[] b, int o, int end, out int yr, out int mo, out int dy, out int tsMs, out int frame)
        {
            yr = 0; mo = 0; dy = 0; tsMs = 0; frame = -1;
            if (o + 30 > end) return false;
            if (b[o] != (byte)'[' || b[o + 5] != (byte)'.' || b[o + 8] != (byte)'.' || b[o + 11] != (byte)'-'
                || b[o + 14] != (byte)'.' || b[o + 17] != (byte)'.' || b[o + 20] != (byte)':'
                || b[o + 24] != (byte)']' || b[o + 25] != (byte)'[' || b[o + 29] != (byte)']')
                return false;

            int hh = (b[o + 12] - '0') * 10 + (b[o + 13] - '0');
            int mm = (b[o + 15] - '0') * 10 + (b[o + 16] - '0');
            int ss = (b[o + 18] - '0') * 10 + (b[o + 19] - '0');
            int ms = (b[o + 21] - '0') * 100 + (b[o + 22] - '0') * 10 + (b[o + 23] - '0');
            if ((uint)hh > 23 || (uint)mm > 59 || (uint)ss > 59 || (uint)ms > 999) return false;

            int f = 0;
            bool anyDigit = false;
            for (int i = 0; i < 3; i++)
            {
                byte c = b[o + 26 + i];
                if (c == (byte)' ') continue;
                int d = c - (byte)'0';
                if ((uint)d > 9) return false;
                f = f * 10 + d;
                anyDigit = true;
            }
            if (!anyDigit) return false;

            yr = ParseDigits(b, o + 1, 4);
            mo = ParseDigits(b, o + 6, 2);
            dy = ParseDigits(b, o + 9, 2);
            if (yr < 2020 || yr > 2099 || mo < 1 || mo > 12 || dy < 1 || dy > 31) return false;

            tsMs = ((hh * 60 + mm) * 60 + ss) * 1000 + ms;
            frame = f;
            return true;
        }

        private bool IsInBg5FpsMs(int tsMs)
        {
            if (_isBg5Fps) return true;
            if (_bg5FpsEndMs >= 0)
            {
                int gap = tsMs - _bg5FpsEndMs;
                if (gap < -43200000) gap += 86400000;
                if (gap >= -50 && gap <= 450) return true;
            }
            return false;
        }

        private bool IsInBg5FpsDt(DateTime? tsVal)
        {
            if (_isBg5Fps) return true;
            if (_bg5FpsEndDt.HasValue && tsVal.HasValue)
            {
                double sec = (tsVal.Value - _bg5FpsEndDt.Value).TotalSeconds;
                if (sec >= -0.05 && sec <= 0.45) return true;
            }
            return false;
        }

        private static DateTime MakeDateTime(int yr, int mo, int dy, int tsMs)
        {
            try
            {
                int rem = tsMs;
                int ms = rem % 1000; rem /= 1000;
                int ss = rem % 60; rem /= 60;
                int mm = rem % 60;
                int hh = rem / 60;
                return new DateTime(yr, mo, dy, hh, mm, ss, ms);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static string FormatTimestamp(int yr, int mo, int dy, int tsMs)
        {
            int rem = tsMs;
            int ms = rem % 1000; rem /= 1000;
            int ss = rem % 60; rem /= 60;
            int mm = rem % 60;
            int hh = rem / 60;
            return string.Format(CultureInfo.InvariantCulture, "{0:D4}.{1:D2}.{2:D2}-{3:D2}.{4:D2}.{5:D2}:{6:D3}", yr, mo, dy, hh, mm, ss, ms);
        }

        private void FeedFpsSample(DateTime ts, int frameMod)
        {
            if (frameMod < 0 || frameMod > 999) return;
            if (_stageCategory != StageCategory.Game)
            {
                if (_fpsBucketFrames > 0) FlushFpsBucket();
                _fpsPrevTs = ts;
                _fpsPrevFrame = frameMod;
                return;
            }

            if (_fpsPrevTs.HasValue && _fpsPrevFrame >= 0)
            {
                // Keep the .NET Framework tick conversion so borderline two-second buckets stay identical.
                double dt = (ts - _fpsPrevTs.Value).Ticks * 0.0000001;
                if (dt > 0.002 && dt <= 1.8)
                {
                    int df = (frameMod - _fpsPrevFrame + 1000) % 1000;
                    // Guard against wrap ambiguity or out-of-order async flush
                    double instFps = df / dt;
                    if (df > 0 && instFps <= 550.0)
                    {
                        if (!_fpsBucketStartTs.HasValue)
                        {
                            _fpsBucketStartTs = _fpsPrevTs.Value;
                            _fpsBucketStage = _stageCategory;
                        }
                        _fpsBucketFrames += df;
                        _fpsBucketSec += dt;

                        if (_fpsBucketSec >= 2.0)
                        {
                            FlushFpsBucket();
                        }
                    }
                }
                else if (dt > 1.8 || dt < -0.5)
                {
                    FlushFpsBucket();
                }
            }

            _fpsPrevTs = ts;
            _fpsPrevFrame = frameMod;
        }

        private void FlushFpsBucket()
        {
            if (_fpsBucketStartTs.HasValue && _fpsBucketSec >= 0.8 && _fpsBucketFrames >= 10)
            {
                double fps = _fpsBucketFrames / _fpsBucketSec;
                if (fps >= 5.0 && fps <= 550.0)
                {
                    Result.FpsPoints.Add(new FpsPoint
                    {
                        Timestamp = _fpsBucketStartTs.Value,
                        Fps = Math.Round(fps, 1),
                        Frames = _fpsBucketFrames,
                        WindowSeconds = Math.Round(_fpsBucketSec, 2),
                        Category = _fpsBucketStage,
                        MapLabel = StageHelper.FormatStage(_fpsBucketStage, _curMap, _streamCfg)
                    });
                }
            }
            _fpsBucketStartTs = null;
            _fpsBucketFrames = 0;
            _fpsBucketSec = 0.0;
        }

        // Fast zero-allocation parser for "[2026.12.13-17.29.48:613][523]"
        private static bool TryParseAsciiTimestampAndFrame(byte[] b, int o, int len, out DateTime ts, out int frame)
        {
            ts = DateTime.MinValue;
            frame = -1;
            if (o + 30 > len) return false;
            if (b[o] != (byte)'[' || b[o + 5] != (byte)'.' || b[o + 8] != (byte)'.' || b[o + 11] != (byte)'-'
                || b[o + 14] != (byte)'.' || b[o + 17] != (byte)'.' || b[o + 20] != (byte)':'
                || b[o + 24] != (byte)']' || b[o + 25] != (byte)'[' || b[o + 29] != (byte)']')
                return false;

            int yr = ParseDigits(b, o + 1, 4);
            int mo = ParseDigits(b, o + 6, 2);
            int dy = ParseDigits(b, o + 9, 2);
            int hh = ParseDigits(b, o + 12, 2);
            int mm = ParseDigits(b, o + 15, 2);
            int ss = ParseDigits(b, o + 18, 2);
            int ms = ParseDigits(b, o + 21, 3);
            if (yr < 2020 || yr > 2099 || mo < 1 || mo > 12 || dy < 1 || dy > 31 || hh > 23 || mm > 59 || ss > 59 || ms > 999)
                return false;

            int f = 0;
            bool anyDigit = false;
            for (int i = 0; i < 3; i++)
            {
                byte c = b[o + 26 + i];
                if (c == (byte)' ') continue;
                if (c < (byte)'0' || c > (byte)'9') return false;
                f = f * 10 + (c - (byte)'0');
                anyDigit = true;
            }
            if (!anyDigit) return false;

            try
            {
                ts = new DateTime(yr, mo, dy, hh, mm, ss, ms);
                frame = f;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int ParseDigits(byte[] b, int o, int count)
        {
            int v = 0;
            for (int i = 0; i < count; i++)
            {
                int d = b[o + i] - (byte)'0';
                if (d < 0 || d > 9) return -1;
                v = v * 10 + d;
            }
            return v;
        }

        private void ProcessLine(string line)
        {
            if (line.IndexOf("qqqqqq 3;", StringComparison.Ordinal) >= 0
                || line.IndexOf("------ log full ------", StringComparison.Ordinal) >= 0)
            {
                Result.Meta.LogFullOverflowCount++;
            }

            if (line.IndexOf("SetThreadAffinityMask", StringComparison.Ordinal) >= 0
                && (line.IndexOf("ErrorCode: 0057", StringComparison.Ordinal) >= 0 || line.IndexOf("Failed", StringComparison.Ordinal) >= 0))
            {
                Result.Meta.AffinityError0057Count++;
                return;
            }

            if (line.IndexOf("Detected Windows OS version", StringComparison.Ordinal) >= 0)
            {
                var mOs = ReOsVersion.Match(line);
                if (mOs.Success && string.IsNullOrEmpty(Result.Meta.OsVersion))
                    Result.Meta.OsVersion = mOs.Groups[1].Value.Trim();
                return;
            }

            if (line.IndexOf("AkAudioDeviceEvent_SystemRemoval", StringComparison.Ordinal) >= 0)
            {
                Result.Meta.AkAudioRemovalCount++;
                return;
            }

            if (line.IndexOf("FShaderPipelineCache completed", StringComparison.Ordinal) >= 0)
            {
                // Scope=1 is the full launch precompile; Scope=2/3 are incremental/per-map batches that also fire on 60% incomplete caches.
                int scIdx = line.IndexOf("Scope=1", StringComparison.Ordinal);
                if (scIdx >= 0)
                {
                    int nextIdx = scIdx + 7;
                    if (nextIdx >= line.Length || !char.IsDigit(line[nextIdx]))
                        Result.Meta.PsoLaunchPrecompileCompleted = true;
                }
                return;
            }

            if (line.IndexOf("PSODone set", StringComparison.Ordinal) >= 0)
            {
                if (line.IndexOf("0.0.0.0", StringComparison.Ordinal) < 0)
                    Result.Meta.PsoLaunchPrecompileCompleted = true;
                return;
            }

            if (line.IndexOf("OverallProgress", StringComparison.Ordinal) >= 0
                || line.IndexOf("PrecompilePSOInLaunch", StringComparison.Ordinal) >= 0)
            {
                var mProg = ReOverallProgress.Match(line);
                if (mProg.Success)
                {
                    int pct;
                    if (int.TryParse(mProg.Groups[1].Value, out pct) && pct >= 0 && pct <= 100)
                    {
                        // Take latest reported progress so a session that heals from 0% -> 100% is not stuck at 0%
                        Result.Meta.PsoOverallProgressPct = pct;
                    }
                }
                var mPre = RePrecompileLaunch.Match(line);
                if (mPre.Success)
                {
                    Result.Meta.PrecompilePsoInLaunch = mPre.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                }
                var mInvFile = RePsoCacheInvalid.Match(line);
                if (mInvFile.Success && mInvFile.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    Result.Meta.PsoCacheFileInvalid = true;
                else if (mInvFile.Success && !Result.Meta.PsoCacheFileInvalid.HasValue)
                    Result.Meta.PsoCacheFileInvalid = false;

                var mInvVer = RePsoVerInvalid.Match(line);
                if (mInvVer.Success && mInvVer.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    Result.Meta.PsoVersionInvalid = true;
                else if (mInvVer.Success && !Result.Meta.PsoVersionInvalid.HasValue)
                    Result.Meta.PsoVersionInvalid = false;

                var mInvDrv = ReGpuDrvInvalid.Match(line);
                if (mInvDrv.Success && mInvDrv.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
                    Result.Meta.GpuDriverVersionInvalid = true;
                else if (mInvDrv.Success && !Result.Meta.GpuDriverVersionInvalid.HasValue)
                    Result.Meta.GpuDriverVersionInvalid = false;

                var mNvState = ReNvCacheState.Match(line);
                if (mNvState.Success) Result.Meta.NvDriverCacheState = mNvState.Groups[1].Value.Trim();

                var mNvMb = ReNvCacheSizeMb.Match(line);
                int nvMb;
                if (mNvMb.Success && int.TryParse(mNvMb.Groups[1].Value, out nvMb)) Result.Meta.NvDriverCacheSizeMb = nvMb;

                var mDxKb = ReDxCacheKb.Match(line);
                int dxKb;
                if (mDxKb.Success && int.TryParse(mDxKb.Groups[1].Value, out dxKb)) Result.Meta.DxCacheSizeKb = dxKb;

                var mLibKb = RePsoLibKb.Match(line);
                int libKb;
                if (mLibKb.Success && int.TryParse(mLibKb.Groups[1].Value, out libKb)) Result.Meta.PsoLibrarySizeKb = libKb;

                if (line.IndexOf("LuaMSystemSetting:", StringComparison.Ordinal) < 0)
                    return;
            }

            if (line.IndexOf("Overridden Preset", StringComparison.Ordinal) >= 0)
            {
                var mp = ReDlssPreset.Match(line);
                if (mp.Success) Result.Meta.DlssPreset = mp.Groups[1].Value;
                var mv = ReDlssVer.Match(line);
                if (mv.Success) Result.Meta.DlssVersion = mv.Groups[1].Value;
                return;
            }

            if (line.IndexOf("RenderTargetPool", StringComparison.Ordinal) >= 0)
            {
                if (line.IndexOf("CreateNew", StringComparison.Ordinal) >= 0 || line.IndexOf("RHICreateTexture2D", StringComparison.Ordinal) >= 0)
                {
                    Result.Meta.RenderTargetCreateNewCount++;
                    int rtMb = 0;
                    var mRt = ReRtPoolMb.Match(line);
                    if (mRt.Success && int.TryParse(mRt.Groups[1].Value, out rtMb))
                    {
                        if (rtMb > Result.Meta.MaxRenderTargetPoolMb) Result.Meta.MaxRenderTargetPoolMb = rtMb;
                        if (_ftActive && rtMb > _ftRtMaxMb) _ftRtMaxMb = rtMb;
                    }
                    if (_ftActive) _ftRtCreateCount++;
                }
                return;
            }

            if (line.IndexOf("Shadow Cache: Scene Capture", StringComparison.Ordinal) >= 0)
            {
                if (_ftActive) _ftSceneCapture = true;
                return;
            }

            if (line.IndexOf("UGPGameViewportClient::InputKey", StringComparison.Ordinal) >= 0)
            {
                if (_ftActive)
                {
                    var mik = ReInputKey.Match(line);
                    if (mik.Success && string.IsNullOrEmpty(_ftInputKey)) _ftInputKey = mik.Groups[1].Value;
                }
                return;
            }

            if (line.IndexOf("WarehouseEquipSlotView:", StringComparison.Ordinal) >= 0)
            {
                if (_ftActive) _ftInventoryUi = true;
                return;
            }

            if (line.IndexOf("CommonDragDropLogic", StringComparison.Ordinal) >= 0)
            {
                if (_ftActive) _ftDragDrop = true;
                return;
            }

            if (line.IndexOf("GPU_SYSTEM_DEDICATED_COMMITTED", StringComparison.Ordinal) >= 0)
            {
                var mv = ReGpuVramCommit.Match(line);
                if (mv.Success)
                {
                    double sysMb = ParseDouble(mv.Groups[1].Value);
                    double gameMb = ParseDouble(mv.Groups[2].Value);
                    if (!Result.Meta.PeakSystemVramCommittedMb.HasValue || sysMb > Result.Meta.PeakSystemVramCommittedMb.Value)
                        Result.Meta.PeakSystemVramCommittedMb = sysMb;
                    if (!Result.Meta.PeakGameVramCommittedMb.HasValue || gameMb > Result.Meta.PeakGameVramCommittedMb.Value)
                        Result.Meta.PeakGameVramCommittedMb = gameMb;
                }
                return;
            }

            if (line.IndexOf("CheckVideoMemory", StringComparison.Ordinal) >= 0)
            {
                var mcv = ReCheckVram.Match(line);
                if (mcv.Success)
                {
                    int resCode;
                    if (int.TryParse(mcv.Groups[1].Value, out resCode))
                    {
                        Result.Meta.CheckVideoMemoryResult = resCode;
                        Result.Meta.CheckVideoMemoryError = mcv.Groups[2].Success ? mcv.Groups[2].Value.Trim() : "";
                    }
                }
                return;
            }

            if (line.IndexOf("LuaMSystemSetting:", StringComparison.Ordinal) >= 0)
            {
                var mcl = ReVideoClamped.Match(line);
                if (mcl.Success)
                {
                    string clampStr = string.Format("{0}: {1}->{2}", mcl.Groups[1].Value.Trim(), mcl.Groups[2].Value, mcl.Groups[3].Value);
                    if (!Result.Meta.ClampedVideoSettings.Contains(clampStr))
                        Result.Meta.ClampedVideoSettings.Add(clampStr);
                    return;
                }
                var mvs = ReVideoSetting.Match(line);
                if (mvs.Success)
                {
                    string vKey = mvs.Groups[1].Value.Trim();
                    string vVal = mvs.Groups[3].Value.Trim();
                    Result.Meta.VideoSettings[vKey] = vVal;
                }
                return;
            }

            if (line.IndexOf("LogPerfGear:", StringComparison.Ordinal) >= 0)
            {
                var mpg = RePerfGear.Match(line);
                if (mpg.Success)
                {
                    string key = mpg.Groups[1].Value.Trim();
                    string val = mpg.Groups[2].Value.Trim();
                    Result.Meta.PerfGearSettings[key] = val;
                    if (key.Equals("r.Streaming.PoolSize", StringComparison.OrdinalIgnoreCase))
                    {
                        int ps;
                        if (int.TryParse(val, out ps) && ps > 0) Result.Meta.EffectiveStreamingPoolMb = ps;
                    }
                    return;
                }
                var mpgGrp = RePerfGearGroup.Match(line);
                if (mpgGrp.Success)
                {
                    string gName = mpgGrp.Groups[1].Value.Trim();
                    int gLvl;
                    if (int.TryParse(mpgGrp.Groups[2].Value, out gLvl))
                    {
                        Result.Meta.PerfGearSettings["Group:" + gName] = "Level " + gLvl;
                        Result.Meta.PerfGearGroupLevels[gName] = gLvl;
                        if (gName.Equals("TextureQuality", StringComparison.OrdinalIgnoreCase))
                            Result.Meta.PerfGearTextureLevel = gLvl;
                        else if (gName.Equals("StreamingQuality", StringComparison.OrdinalIgnoreCase))
                            Result.Meta.PerfGearStreamingLevel = gLvl;
                    }
                    return;
                }
                var mpgCmd = RePerfGearCmd.Match(line);
                if (mpgCmd.Success)
                {
                    string key = mpgCmd.Groups[1].Value.Trim();
                    string val = mpgCmd.Groups[2].Value.Trim();
                    Result.Meta.PerfGearSettings[key] = val;
                    if (key.Equals("r.Streaming.PoolSize", StringComparison.OrdinalIgnoreCase))
                    {
                        int ps;
                        if (int.TryParse(val, out ps) && ps > 0) Result.Meta.EffectiveStreamingPoolMb = ps;
                    }
                    else if (key.Equals("r.Streaming.PoolSizeForMeshes", StringComparison.OrdinalIgnoreCase))
                    {
                        int mps;
                        if (int.TryParse(val, out mps)) Result.Meta.EffectiveMeshStreamingPoolMb = mps;
                    }
                    else if (key.Equals("r.MaxAnisotropy", StringComparison.OrdinalIgnoreCase))
                    {
                        int af;
                        if (int.TryParse(val, out af) && af > 0) Result.Meta.EffectiveMaxAnisotropy = af;
                    }
                    else if (key.Equals("m.StreamingLevelIndex", StringComparison.OrdinalIgnoreCase))
                    {
                        int sli;
                        if (int.TryParse(val, out sli)) Result.Meta.StreamingLevelIndex = sli;
                    }
                    else if (key.Equals("r.Decal.ParallelBuildVisible", StringComparison.OrdinalIgnoreCase))
                    {
                        int dpv;
                        if (int.TryParse(val, out dpv)) Result.Meta.DecalParallelBuildVisible = dpv;
                    }
                    else if (key.Equals("r.Decal.InstanceBatch", StringComparison.OrdinalIgnoreCase))
                    {
                        int dib;
                        if (int.TryParse(val, out dib)) Result.Meta.DecalInstanceBatch = dib;
                    }
                    else if (key.Equals("r.Streaming.MinTotalBudgetMB", StringComparison.OrdinalIgnoreCase))
                    {
                        int smb;
                        if (int.TryParse(val, out smb) && smb > 0) Result.Meta.StreamingMinTotalBudgetMb = smb;
                    }
                    else if (key.Equals("r.Streaming.MaxUnloadTexturesPerTick", StringComparison.OrdinalIgnoreCase))
                    {
                        int mut;
                        if (int.TryParse(val, out mut) && mut > 0) Result.Meta.MaxUnloadTexturesPerTick = mut;
                    }
                    else if (key.Equals("s.LevelStreamingActorsUpdateTimeLimit", StringComparison.OrdinalIgnoreCase))
                    {
                        double atl;
                        if (double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out atl) && atl > 0)
                            Result.Meta.StreamingActorsUpdateTimeLimitMs = atl;
                    }
                }
                return;
            }

            string tsText = null;
            DateTime? tsVal = null;
            int frame = 0;
            var mt = ReTs.Match(line);
            if (mt.Success)
            {
                tsText = mt.Groups[1].Value;
                DateTime parsed;
                if (DateTime.TryParseExact(tsText, "yyyy.MM.dd-HH.mm.ss:fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                {
                    tsVal = parsed;
                }
                int.TryParse(mt.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out frame);
            }

            if (line.IndexOf("OnRefreshMaxFPS", StringComparison.Ordinal) >= 0)
            {
                var mrf = ReRefreshMaxFps.Match(line);
                if (mrf.Success)
                {
                    double lim = ParseDouble(mrf.Groups[1].Value);
                    if (lim > 0.5 && lim <= 15.0)
                    {
                        _isBg5Fps = true;
                    }
                    else
                    {
                        if (_isBg5Fps && tsVal.HasValue)
                        {
                            _bg5FpsEndDt = tsVal;
                            _bg5FpsEndMs = ((tsVal.Value.Hour * 60 + tsVal.Value.Minute) * 60 + tsVal.Value.Second) * 1000 + tsVal.Value.Millisecond;
                        }
                        _isBg5Fps = false;
                    }
                }
                return;
            }

            if (line.IndexOf("OnWindowDeactivated", StringComparison.Ordinal) >= 0)
            {
                return;
            }

            if (line.IndexOf("OnWindowActivated", StringComparison.Ordinal) >= 0)
            {
                if (_isBg5Fps && tsVal.HasValue)
                {
                    _bg5FpsEndDt = tsVal;
                    _bg5FpsEndMs = ((tsVal.Value.Hour * 60 + tsVal.Value.Minute) * 60 + tsVal.Value.Second) * 1000 + tsVal.Value.Millisecond;
                }
                _isBg5Fps = false;
                return;
            }

            if (line.IndexOf("OnBeginLoadingMapPrecompilePSOHD", StringComparison.Ordinal) >= 0)
            {
                if (tsVal.HasValue && !_mapPsoBeginTs.HasValue)
                {
                    _mapPsoBeginTs = tsVal;
                }
                return;
            }

            if (line.IndexOf("OnEndLoadingMapPrecompilePSOHD", StringComparison.Ordinal) >= 0)
            {
                if (tsVal.HasValue && _mapPsoBeginTs.HasValue)
                {
                    double sec = (tsVal.Value - _mapPsoBeginTs.Value).TotalSeconds;
                    if (sec > 0.0 && sec < 300.0)
                    {
                        double rSec = Math.Round(sec, 2);
                        if (!Result.Meta.MapLoadPsoPrecompileSec.HasValue || rSec > Result.Meta.MapLoadPsoPrecompileSec.Value)
                            Result.Meta.MapLoadPsoPrecompileSec = rSec;
                    }
                    _mapPsoBeginTs = null;
                }
                return;
            }

            if (line.IndexOf("Encountered a new graphics PSO", StringComparison.Ordinal) >= 0
                || line.IndexOf("Encountered a new compute PSO", StringComparison.Ordinal) >= 0)
            {
                var mpso = RePsoNew.Match(line);
                if (mpso.Success)
                {
                    bool isComp = mpso.Groups[1].Value.Equals("compute", StringComparison.OrdinalIgnoreCase);
                    string hash = mpso.Groups[2].Value.Trim();
                    if (isComp) Result.Meta.PsoComputeTotalCount++;
                    else Result.Meta.PsoCompileTotalCount++;
                    if (_stageCategory == StageCategory.Game) Result.Meta.PsoCompileGameCount++;
                    if (_ftActive)
                    {
                        _ftPsoCount++;
                        if (string.IsNullOrEmpty(_ftFirstPsoHash)) _ftFirstPsoHash = hash;
                    }
                    bool isWarmupPso = false;
                    if (_stageCategory == StageCategory.Game)
                    {
                        if (_ftGameStartMs < 0)
                        {
                            isWarmupPso = true;
                        }
                        else
                        {
                            int curPsoMs = tsVal.HasValue
                                ? (tsVal.Value.Hour * 3600000 + tsVal.Value.Minute * 60000 + tsVal.Value.Second * 1000 + tsVal.Value.Millisecond)
                                : _ftStartMs;
                            int relPsoMs = curPsoMs - _ftGameStartMs;
                            if (relPsoMs < -43200000) relPsoMs += 86400000;
                            isWarmupPso = relPsoMs < 25000;
                        }
                    }
                    Result.PsoCompiles.Add(new PsoCompileEvent
                    {
                        TimestampText = tsText ?? "",
                        Timestamp = tsVal,
                        Frame = frame,
                        IsCompute = isComp,
                        PsoHash = hash,
                        IsStartupWarmup = isWarmupPso,
                        Category = _stageCategory,
                        DisplayStage = StageHelper.FormatStage(_stageCategory, _curMap, _streamCfg)
                    });
                }
                return;
            }

            if (line.IndexOf("OnTrimMemory", StringComparison.Ordinal) >= 0)
            {
                _lastTrimMemoryTs = tsVal;
                Result.Meta.TrimMemoryCount++;
                return;
            }

            if (line.IndexOf("OnPostEnterGameFlow:", StringComparison.Ordinal) >= 0)
            {
                var mf = ReFlow.Match(line);
                if (mf.Success)
                {
                    var prevCat = _stageCategory;
                    if (_stageCategory == StageCategory.Game) FlushFpsBucket();
                    _rawStage = mf.Groups[1].Value;
                    _stageCategory = ClassifyStage(_rawStage);
                    if (_stageCategory == StageCategory.Game && prevCat != StageCategory.Game)
                    {
                        ResetGameFrameTracker();
                    }
                    else if (prevCat == StageCategory.Game && _stageCategory != StageCategory.Game)
                    {
                        ResetGameFrameTracker();
                    }
                }
                return;
            }

            if (line.IndexOf("OnPostLoadMap:", StringComparison.Ordinal) >= 0)
            {
                var mm = ReMap.Match(line);
                if (mm.Success)
                {
                    _curMap = mm.Groups[1].Value;
                    if (_curMap.IndexOf("LoadingMap", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        FlushFpsBucket();
                        _stageCategory = StageCategory.Loading;
                    }
                }
                return;
            }

            if (line.IndexOf("RestStreamingConfig", StringComparison.Ordinal) >= 0)
            {
                var ms = ReStreamCfg.Match(line);
                if (ms.Success && !ms.Groups[1].Value.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    _streamCfg = ms.Groups[1].Value;
                }
                return;
            }

            if (line.IndexOf("GPPostGarbageCollect", StringComparison.Ordinal) >= 0)
            {
                var ma = ReAlive.Match(line);
                if (ma.Success)
                {
                    int alive = int.Parse(ma.Groups[1].Value, CultureInfo.InvariantCulture);
                    _curAliveObjs = alive;
                    Result.MemoryPoints.Add(new MemoryPoint
                    {
                        TimestampText = tsText ?? "",
                        Timestamp = tsVal,
                        LuaMemoryMb = null,
                        UObjectCount = alive,
                        Source = "GC后存活",
                        Category = _stageCategory
                    });
                }
                return;
            }

            if (line.IndexOf("lua memory:", StringComparison.Ordinal) >= 0)
            {
                var ml = ReLuaMem.Match(line);
                if (ml.Success)
                {
                    Result.MemoryPoints.Add(new MemoryPoint
                    {
                        TimestampText = tsText ?? "",
                        Timestamp = tsVal,
                        LuaMemoryMb = ParseDouble(ml.Groups[1].Value),
                        UObjectCount = int.Parse(ml.Groups[2].Value, CultureInfo.InvariantCulture),
                        Source = "UI内存采样",
                        Category = _stageCategory
                    });
                }
                return;
            }

            if (line.IndexOf("Found Jank", StringComparison.Ordinal) >= 0)
            {
                var mj = ReJank.Match(line);
                if (mj.Success)
                {
                    long gfn;
                    long.TryParse(mj.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out gfn);
                    double jDur = ParseDouble(mj.Groups[3].Value);
                    bool bgLow = IsInBg5FpsDt(tsVal);
                    Result.JankEvents.Add(new JankEvent
                    {
                        TimestampText = tsText ?? "",
                        Timestamp = tsVal,
                        GFrameNumber = gfn,
                        MaxThreadMs = ParseDouble(mj.Groups[2].Value),
                        JankDurationMs = jDur,
                        Category = _stageCategory,
                        DisplayStage = StageHelper.FormatStage(_stageCategory, _curMap, _streamCfg),
                        ExcludeTag = "",
                        IsBackgroundLowFps = bgLow
                    });
                }
                return;
            }

            if (line.IndexOf("OnProcessJank", StringComparison.Ordinal) >= 0)
            {
                var me = ReJankExclude.Match(line);
                if (me.Success && Result.JankEvents.Count > 0)
                {
                    var lastJ = Result.JankEvents[Result.JankEvents.Count - 1];
                    if (lastJ.Timestamp.HasValue && tsVal.HasValue && Math.Abs((tsVal.Value - lastJ.Timestamp.Value).TotalSeconds) < 0.2)
                    {
                        string tag = me.Groups[1].Value.Trim();
                        if (!string.IsNullOrEmpty(tag) && tag != "None") lastJ.ExcludeTag = tag;
                    }
                }
                return;
            }

            if (line.IndexOf("LogLuaPerfData:", StringComparison.Ordinal) >= 0)
            {
                var mlp = ReLuaPerf.Match(line);
                if (mlp.Success)
                {
                    Result.LuaSpikes.Add(new LuaSpikeEvent
                    {
                        TimestampText = tsText ?? "",
                        Timestamp = tsVal,
                        FrameCount = int.Parse(mlp.Groups[1].Value, CultureInfo.InvariantCulture),
                        CostMs = ParseDouble(mlp.Groups[2].Value),
                        Category = _stageCategory,
                        DisplayStage = StageHelper.FormatStage(_stageCategory, _curMap, _streamCfg)
                    });
                }
                return;
            }

            if (line.IndexOf("OnDeviceEvent code:", StringComparison.Ordinal) >= 0)
            {
                var md = ReDevEvent.Match(line);
                if (md.Success)
                {
                    int code = int.Parse(md.Groups[1].Value, CultureInfo.InvariantCulture);
                    int dtype = int.Parse(md.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (code == 33026) Result.Meta.AudioDisconnectCount++;
                    else if (code == 33025) Result.Meta.AudioReconnectCount++;
                    Result.DeviceHotplugEvents.Add(new DeviceHotplugEvent
                    {
                        TimestampText = tsText ?? "",
                        Timestamp = tsVal,
                        Code = code,
                        DeviceType = dtype,
                        DeviceId = md.Groups[3].Value,
                        Category = _stageCategory
                    });
                }
                return;
            }

            if (line.IndexOf("LogGarbage:", StringComparison.Ordinal) >= 0)
            {
                if (line.IndexOf("Collecting garbage", StringComparison.Ordinal) >= 0)
                {
                    FlushPendingCulledGc(null);
                    ResetCurGcCycle();
                    _gcPending = true;
                    _gcPendingTsText = tsText ?? "";
                    _gcPendingTsVal = tsVal;
                    _gcPendingStartMs = tsVal.HasValue
                        ? (tsVal.Value.Hour * 3600000 + tsVal.Value.Minute * 60000 + tsVal.Value.Second * 1000 + tsVal.Value.Millisecond)
                        : _ftStartMs;
                    _gcPendingFrame = frame;
                    _gcPendingRawStage = _rawStage;
                    _gcPendingCategory = _stageCategory;
                    _gcPendingMap = _curMap;
                    _gcPendingStreamCfg = _streamCfg;
                    _gcPendingLastSameFrameTs = tsVal;
                    _gcPendingSawMarker = false;
                    _gcPendingLuaAroMs = 0.0;
                    if (_ftActive) _ftHasGc = true;
                    _lwHasGc = true;
                }
                else if (line.IndexOf("MarkObjectsAsUnreachable", StringComparison.Ordinal) >= 0 && line.IndexOf("NumThreads", StringComparison.Ordinal) >= 0)
                {
                    if (_gcPending)
                    {
                        _gcPendingSawMarker = true;
                        if (frame == _gcPendingFrame && tsVal.HasValue) _gcPendingLastSameFrameTs = tsVal;
                    }
                    var mm = ReLgMarkInfo.Match(line);
                    if (mm.Success)
                    {
                        _curMaxObjs = int.Parse(mm.Groups[2].Value, CultureInfo.InvariantCulture);
                        int nt = int.Parse(mm.Groups[3].Value, CultureInfo.InvariantCulture);
                        _curNumThreads = nt;
                        Result.Meta.GcNumThreads = nt;
                    }
                }
                else if (line.IndexOf("for Mark Phase", StringComparison.Ordinal) >= 0)
                {
                    if (_gcPending)
                    {
                        _gcPendingSawMarker = true;
                        if (frame == _gcPendingFrame && tsVal.HasValue) _gcPendingLastSameFrameTs = tsVal;
                    }
                    var mm = ReLgMarkMs.Match(line);
                    if (mm.Success)
                    {
                        _curMarkMs = ParseDouble(mm.Groups[1].Value);
                        if (string.IsNullOrEmpty(Result.Meta.CommandLine)) Result.Meta.AllLogEnabled = true;
                    }
                }
                else if (line.IndexOf("incrementally unhashing", StringComparison.Ordinal) >= 0
                    || line.IndexOf("GC purged ", StringComparison.Ordinal) >= 0)
                {
                    if (_gcPending)
                    {
                        _gcPendingSawMarker = true;
                        if (frame != _gcPendingFrame || (tsVal.HasValue && _gcPendingTsVal.HasValue && (tsVal.Value - _gcPendingTsVal.Value).TotalSeconds >= 0.5))
                            FlushPendingCulledGc(null);
                    }
                }
                else if (line.IndexOf("for Reachability Analysis", StringComparison.Ordinal) >= 0)
                {
                    var mm = ReLgReachMs.Match(line);
                    if (mm.Success)
                    {
                        _curReachOnlyMs = ParseDouble(mm.Groups[1].Value);
                        if (string.IsNullOrEmpty(Result.Meta.CommandLine)) Result.Meta.AllLogEnabled = true;
                    }
                }
                else if (line.IndexOf("GC::PerformReachabilityAnalysis", StringComparison.Ordinal) >= 0)
                {
                    var mm = ReLgPerfReach.Match(line);
                    if (mm.Success)
                    {
                        _curPerfReachMs = ParseDouble(mm.Groups[1].Value);
                        if (string.IsNullOrEmpty(Result.Meta.CommandLine)) Result.Meta.AllLogEnabled = true;
                    }
                }
                else if (line.IndexOf("GC::DissolveClusters", StringComparison.Ordinal) >= 0)
                {
                    var mm = ReLgDissolve.Match(line);
                    if (mm.Success) _curDissolveMs = ParseDouble(mm.Groups[1].Value);
                }
                else if (line.IndexOf("Gather Unreachable Objects (", StringComparison.Ordinal) >= 0 && line.IndexOf("GatherUnreachableObjects", StringComparison.Ordinal) < 0)
                {
                    var mm = ReLgGather.Match(line);
                    if (mm.Success)
                    {
                        _curGatherMs = ParseDouble(mm.Groups[1].Value);
                        _curUnreachCnt = int.Parse(mm.Groups[2].Value, CultureInfo.InvariantCulture);
                    }
                }
                else if (line.IndexOf("GC::CollectGarbageInternal", StringComparison.Ordinal) >= 0)
                {
                    var mm = ReLgTotal.Match(line);
                    if (mm.Success)
                    {
                        RecordGcEvent(tsText, tsVal, frame, ParseDouble(mm.Groups[1].Value), true);
                    }
                }
                return;
            }

            if (line.IndexOf("FHeavyTaskMonitor TaskKey", StringComparison.Ordinal) >= 0)
            {
                var mh = ReHtmAny.Match(line);
                if (mh.Success)
                {
                    string key = mh.Groups[1].Value.Trim();
                    string path = mh.Groups[2].Value.Trim();
                    double ms = ParseDouble(mh.Groups[3].Value);
                    if (key.Equals("CollectGarbageInternal", StringComparison.Ordinal))
                    {
                        if (_ftActive) _ftHasGc = true;
                        RecordGcEvent(tsText, tsVal, frame, ms, false);
                    }
                    else if (key.Equals("IncrementalPurgeGarbage", StringComparison.Ordinal))
                    {
                        Result.PurgeEvents.Add(new PurgeEvent
                        {
                            TimestampText = tsText ?? "",
                            Timestamp = tsVal,
                            Frame = frame,
                            Category = _stageCategory,
                            DurationMs = ms
                        });
                    }
                    else
                    {
                        if (_gcPending && key.Equals("LuaStateAddReferencedObjects", StringComparison.Ordinal)
                            && (frame == _gcPendingFrame || (tsVal.HasValue && _gcPendingTsVal.HasValue && Math.Abs((tsVal.Value - _gcPendingTsVal.Value).TotalSeconds) < 0.25)))
                        {
                            _gcPendingSawMarker = true;
                            if (ms > _gcPendingLuaAroMs) _gcPendingLuaAroMs = ms;
                            if (frame == _gcPendingFrame && tsVal.HasValue) _gcPendingLastSameFrameTs = tsVal;
                        }
                        if (_ftActive && ms > _ftHeavyMs)
                        {
                            _ftHeavyKey = key;
                            _ftHeavyMs = ms;
                        }
                        Result.HeavyTasks.Add(new HeavyTaskEvent
                        {
                            TimestampText = tsText ?? "",
                            Timestamp = tsVal,
                            Frame = frame,
                            TaskKey = key,
                            TaskPath = path,
                            DurationMs = ms,
                            Category = _stageCategory,
                            DisplayStage = StageHelper.FormatStage(_stageCategory, _curMap, _streamCfg)
                        });
                    }
                }
            }
        }

        private void FlushPendingCulledGc(double? overrideEstMs)
        {
            if (!_gcPending) return;
            _gcPending = false;
            if (!_gcPendingSawMarker) return;

            double estMs = 0.0;
            if (overrideEstMs.HasValue && overrideEstMs.Value > 0.0)
            {
                estMs = overrideEstMs.Value;
            }
            else
            {
                if (_gcPendingLastSameFrameTs.HasValue && _gcPendingTsVal.HasValue)
                {
                    double span = (_gcPendingLastSameFrameTs.Value - _gcPendingTsVal.Value).TotalMilliseconds;
                    if (span > estMs) estMs = span;
                }
                if (_gcPendingLuaAroMs > estMs) estMs = _gcPendingLuaAroMs;
            }

            if (estMs < 1.0 || estMs >= 5000.0) return;

            if (Result.GcEvents.Count > 0)
            {
                var prev = Result.GcEvents[Result.GcEvents.Count - 1];
                if (prev.Frame == _gcPendingFrame && prev.Timestamp.HasValue && _gcPendingTsVal.HasValue
                    && Math.Abs((_gcPendingTsVal.Value - prev.Timestamp.Value).TotalSeconds) < 0.25)
                {
                    return;
                }
            }

            bool forcedTrim = false;
            if (_lastTrimMemoryTs.HasValue && _gcPendingTsVal.HasValue)
            {
                double gap = (_gcPendingTsVal.Value - _lastTrimMemoryTs.Value).TotalSeconds;
                if (gap >= -0.05 && gap <= 0.20) forcedTrim = true;
            }

            var ev = new GcEvent
            {
                TimestampText = _gcPendingTsText ?? "",
                Timestamp = _gcPendingTsVal,
                Frame = _gcPendingFrame,
                RawStage = _gcPendingRawStage,
                Category = _gcPendingCategory,
                MapName = _gcPendingMap,
                StreamConfig = _gcPendingStreamCfg,
                TotalMs = Math.Round(estMs, 2),
                IsForcedTrimMemory = forcedTrim,
                IsEstimatedFromCull = true
            };
            ApplyCurSubPhases(ev);
            Result.GcEvents.Add(ev);
            ResetCurGcCycle();
        }

        private void RecordGcEvent(string tsText, DateTime? tsVal, int frame, double totalMs, bool fromLogGarbage)
        {
            _gcPending = false;
            if (Result.GcEvents.Count > 0)
            {
                var prev = Result.GcEvents[Result.GcEvents.Count - 1];
                if (prev.Frame == frame && prev.Timestamp.HasValue && tsVal.HasValue
                    && Math.Abs((tsVal.Value - prev.Timestamp.Value).TotalSeconds) < 0.25)
                {
                    if (fromLogGarbage || prev.IsEstimatedFromCull)
                    {
                        if (fromLogGarbage) prev.LgMs = totalMs;
                        else prev.HtmMs = totalMs;
                        prev.TotalMs = totalMs;
                        prev.IsEstimatedFromCull = false;
                        ApplyCurSubPhases(prev);
                    }
                    else
                    {
                        prev.HtmMs = totalMs;
                    }
                    ResetCurGcCycle();
                    return;
                }
            }

            bool forcedTrim = false;
            if (_lastTrimMemoryTs.HasValue && tsVal.HasValue)
            {
                double gap = (tsVal.Value - _lastTrimMemoryTs.Value).TotalSeconds;
                if (gap >= -0.05 && gap <= 0.20) forcedTrim = true;
            }

            var ev = new GcEvent
            {
                TimestampText = tsText ?? "",
                Timestamp = tsVal,
                Frame = frame,
                RawStage = _rawStage,
                Category = _stageCategory,
                MapName = _curMap,
                StreamConfig = _streamCfg,
                TotalMs = totalMs,
                HtmMs = fromLogGarbage ? (double?)null : totalMs,
                LgMs = fromLogGarbage ? (double?)totalMs : null,
                IsForcedTrimMemory = forcedTrim
            };
            ApplyCurSubPhases(ev);
            Result.GcEvents.Add(ev);
            ResetCurGcCycle();
        }

        private void ApplyCurSubPhases(GcEvent ev)
        {
            if (_curMaxObjs.HasValue && !ev.MaxObjects.HasValue) ev.MaxObjects = _curMaxObjs;
            if (_curNumThreads.HasValue && !ev.NumThreads.HasValue) ev.NumThreads = _curNumThreads;
            if (_curMarkMs.HasValue && !ev.MarkMs.HasValue) ev.MarkMs = _curMarkMs;
            if (_curReachOnlyMs.HasValue && !ev.ReachOnlyMs.HasValue) ev.ReachOnlyMs = _curReachOnlyMs;
            if (_curPerfReachMs.HasValue && !ev.PerfReachMs.HasValue) ev.PerfReachMs = _curPerfReachMs;
            if (_curDissolveMs.HasValue && !ev.DissolveMs.HasValue) ev.DissolveMs = _curDissolveMs;
            if (_curGatherMs.HasValue && !ev.GatherMs.HasValue) ev.GatherMs = _curGatherMs;
            if (_curUnreachCnt.HasValue && !ev.UnreachableCount.HasValue) ev.UnreachableCount = _curUnreachCnt;
            if (_curAliveObjs.HasValue && !ev.AliveObjects.HasValue) ev.AliveObjects = _curAliveObjs;
        }

        private void ResetCurGcCycle()
        {
            _curMaxObjs = null;
            _curNumThreads = null;
            _curMarkMs = null;
            _curReachOnlyMs = null;
            _curPerfReachMs = null;
            _curDissolveMs = null;
            _curGatherMs = null;
            _curUnreachCnt = null;
            _curAliveObjs = null;
        }

        private static StageCategory ClassifyStage(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return StageCategory.Startup;
            if (raw.Equals("Game", StringComparison.OrdinalIgnoreCase)) return StageCategory.Game;
            if (raw.Equals("GameSettlement", StringComparison.OrdinalIgnoreCase)) return StageCategory.Settlement;
            if (raw.Equals("SafeHouse", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("ModeHall", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("Lobby", StringComparison.OrdinalIgnoreCase)) return StageCategory.Lobby;
            if (raw.IndexOf("To", StringComparison.Ordinal) >= 0 || raw.IndexOf("Load", StringComparison.OrdinalIgnoreCase) >= 0)
                return StageCategory.Loading;
            return StageCategory.Startup;
        }

        private static double ParseDouble(string s)
        {
            double v;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0.0;
        }

        private static bool ContainsAnyMarker(byte[] buf, int offset, int len)
        {
            int end = offset + len;
            for (int i = 0; i < PlainMarkers.Length; i++)
            {
                if (IndexOfBytes(buf, offset, end, PlainMarkers[i]) >= 0) return true;
            }
            return false;
        }

        private static int CountNeedleOccurrences(byte[] haystack, int end, byte[] needle)
        {
            int cnt = 0;
            int pos = 0;
            while (pos < end)
            {
                int idx = IndexOfBytes(haystack, pos, end, needle);
                if (idx < 0) break;
                cnt++;
                pos = idx + needle.Length;
            }
            return cnt;
        }

        private static int IndexOfBytes(byte[] haystack, int start, int end, byte[] needle)
        {
            int nLen = needle.Length;
            if (nLen == 0 || end - start < nLen) return -1;
            byte first = needle[0];
            int limit = end - nLen;
            int pos = start;
            while (pos <= limit)
            {
                int idx = Array.IndexOf(haystack, first, pos, limit - pos + 1);
                if (idx < 0) return -1;
                bool match = true;
                for (int j = 1; j < nLen; j++)
                {
                    if (haystack[idx + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return idx;
                pos = idx + 1;
            }
            return -1;
        }

        private static int LastIndexOfByte(byte[] data, int startIndex, byte target)
        {
            if (startIndex < 0) return -1;
            for (int i = startIndex; i >= 0; i--)
            {
                if (data[i] == target) return i;
            }
            return -1;
        }
    }

    internal static class GcLogLoader
    {
        private static readonly string[] ExternalArchiveExts = new string[] { ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".zst" };

        private static bool IsExternalArchive(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            for (int i = 0; i < ExternalArchiveExts.Length; i++)
            {
                if (ext.Equals(ExternalArchiveExts[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static List<SessionResult> LoadPath(
            string path,
            Action<string, int> progressCallback,
            CancellationToken cancelToken)
        {
            var results = new List<SessionResult>();
            if (string.IsNullOrWhiteSpace(path)) return results;

            if (File.Exists(path))
            {
                if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        LoadZip(path, results, progressCallback, cancelToken);
                    }
                    catch (InvalidDataException)
                    {
                        results.Clear();
                        LoadExternalArchive(path, results, progressCallback, cancelToken);
                    }
                }
                else if (IsExternalArchive(path))
                {
                    LoadExternalArchive(path, results, progressCallback, cancelToken);
                }
                else
                {
                    var res = ParseSingleLogFile(path, progressCallback, cancelToken);
                    if (res != null) results.Add(res);
                }
            }
            else if (Directory.Exists(path))
            {
                var files = LogDiscovery.ListLogFilesInDir(path);
                long totalBytes = files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
                long doneBytes = 0;
                for (int i = 0; i < files.Count; i++)
                {
                    if (cancelToken.IsCancellationRequested) break;
                    string file = files[i];
                    long fSize = 0;
                    try { fSize = new FileInfo(file).Length; } catch { }
                    if (progressCallback != null)
                    {
                        int pct = totalBytes > 0 ? (int)Math.Min(99, (doneBytes * 100) / totalBytes) : ((i * 100) / Math.Max(1, files.Count));
                        progressCallback(string.Format("正在解析 ({0}/{1}): {2}", i + 1, files.Count, Path.GetFileName(file)), pct);
                    }
                    var res = ParseSingleLogFile(file, null, cancelToken);
                    if (res != null) results.Add(res);
                    doneBytes += fSize;
                }
            }

            if (progressCallback != null) progressCallback("解析完成", 100);
            return results;
        }

        public static SessionResult ParseSingleLogFile(string filePath, Action<string, int> progressCallback, CancellationToken cancelToken)
        {
            var sw = Stopwatch.StartNew();
            long fLen = 0;
            try { fLen = new FileInfo(filePath).Length; } catch { }
            var parser = new StatefulGcStreamParser(Path.GetFileName(filePath), filePath, null, fLen);

            byte[] buf = new byte[8 * 1024 * 1024];
            long readTotal = 0;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536))
            {
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    if (cancelToken.IsCancellationRequested) break;
                    parser.FeedChunk(buf, n);
                    readTotal += n;
                    if (progressCallback != null && fLen > 0)
                    {
                        int pct = (int)Math.Min(99, (readTotal * 100) / fLen);
                        progressCallback(string.Format("正在解析 {0} ({1:F0}/{2:F0} MB)...", Path.GetFileName(filePath), readTotal / 1048576.0, fLen / 1048576.0), pct);
                    }
                }
            }
            parser.FlushCarryAndHeader();
            sw.Stop();
            parser.Result.Meta.ParseElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
            parser.Result.RecomputeStats();
            return parser.Result;
        }

        private static void LoadZip(string zipPath, List<SessionResult> results, Action<string, int> progressCallback, CancellationToken cancelToken)
        {
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var zf = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var entries = zf.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name)
                        && e.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                        && e.Name.IndexOf("cef", StringComparison.OrdinalIgnoreCase) < 0
                        && e.Name.IndexOf("ngx", StringComparison.OrdinalIgnoreCase) < 0
                        && e.Length > 0)
                    .OrderByDescending(e => e.LastWriteTime)
                    .ToList();

                long totalBytes = entries.Sum(e => e.Length);
                long doneBytes = 0;
                byte[] buf = new byte[8 * 1024 * 1024];

                for (int i = 0; i < entries.Count; i++)
                {
                    if (cancelToken.IsCancellationRequested) break;
                    var entry = entries[i];
                    var sw = Stopwatch.StartNew();
                    var parser = new StatefulGcStreamParser(entry.Name, zipPath, entry.FullName, entry.Length);

                    using (var es = entry.Open())
                    {
                        long entryRead = 0;
                        int n;
                        while ((n = es.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (cancelToken.IsCancellationRequested) break;
                            parser.FeedChunk(buf, n);
                            entryRead += n;
                            if (progressCallback != null && totalBytes > 0)
                            {
                                int pct = (int)Math.Min(99, ((doneBytes + entryRead) * 100) / totalBytes);
                                progressCallback(string.Format("流式解压解析 ({0}/{1}): {2} ({3:F0}/{4:F0} MB)...",
                                    i + 1, entries.Count, entry.Name, entryRead / 1048576.0, entry.Length / 1048576.0), pct);
                            }
                        }
                    }

                    parser.FlushCarryAndHeader();
                    sw.Stop();
                    parser.Result.Meta.ParseElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
                    parser.Result.RecomputeStats();
                    results.Add(parser.Result);
                    doneBytes += entry.Length;
                }
            }
        }

        private sealed class ExtArchiveEntry
        {
            public string EntryPath;
            public string FileName;
            public long Size;
            public string Modified;
        }

        private static void LoadExternalArchive(string archivePath, List<SessionResult> results, Action<string, int> progressCallback, CancellationToken cancelToken)
        {
            string sevenZip = FindSevenZipExe();
            if (!string.IsNullOrEmpty(sevenZip))
            {
                LoadWithSevenZipStreaming(sevenZip, archivePath, results, progressCallback, cancelToken);
                return;
            }

            string tarExe = FindWindowsTarExe();
            if (!string.IsNullOrEmpty(tarExe))
            {
                LoadWithTempExtract(tarExe, string.Format("-xf \"{0}\" -C \"{{TMP}}\" --include=\"*.log\"", archivePath), archivePath, results, progressCallback, cancelToken);
                return;
            }

            string unrarExe = FindUnrarExe();
            if (!string.IsNullOrEmpty(unrarExe) && archivePath.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
            {
                LoadWithTempExtract(unrarExe, string.Format("x -y -p- \"{0}\" *.log \"{{TMP}}\\\\\"", archivePath), archivePath, results, progressCallback, cancelToken);
                return;
            }

            throw new InvalidOperationException(
                "当前系统未检测到 7-Zip (7z.exe) 或支持 7z/rar 的系统 tar.exe。\n" +
                "请安装 7-Zip（或将 7z.exe 放在 XiaoXiDeltaGC.exe 同目录），或先手动解压后直接拖入 .log 文件/文件夹。");
        }

        private static void LoadWithSevenZipStreaming(string sevenZip, string archivePath, List<SessionResult> results, Action<string, int> progressCallback, CancellationToken cancelToken)
        {
            if (progressCallback != null) progressCallback("正在索引压缩包目录 (" + Path.GetFileName(archivePath) + ")...", 2);
            bool isSolid;
            var entries = ListSevenZipLogEntries(sevenZip, archivePath, cancelToken, out isSolid);
            if (entries.Count == 0) return;

            long totalBytes = entries.Sum(e => Math.Max(0L, e.Size));

            // For multi-file solid archives (<= 4 GB), single-pass extract is 5-10x faster than re-decompressing the solid block per entry
            if (isSolid && entries.Count > 1 && totalBytes <= 4L * 1024 * 1024 * 1024)
            {
                LoadWithTempExtract(sevenZip, string.Format("x -bd -y -p\"\" -o\"{{TMP}}\" \"{0}\" *.log -r", archivePath), archivePath, results, progressCallback, cancelToken);
                return;
            }

            long doneBytes = 0;
            byte[] buf = new byte[8 * 1024 * 1024];

            for (int i = 0; i < entries.Count; i++)
            {
                if (cancelToken.IsCancellationRequested) break;
                var entry = entries[i];
                var sw = Stopwatch.StartNew();
                var parser = new StatefulGcStreamParser(entry.FileName, archivePath, entry.EntryPath, entry.Size);

                var psi = new ProcessStartInfo
                {
                    FileName = sevenZip,
                    Arguments = string.Format("e -so -bd -y -p\"\" \"{0}\" \"{1}\"", archivePath, entry.EntryPath),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                var errSb = new StringBuilder();
                using (var proc = Process.Start(psi))
                {
                    proc.ErrorDataReceived += (s, ev) => { if (!string.IsNullOrEmpty(ev.Data)) errSb.AppendLine(ev.Data); };
                    proc.BeginErrorReadLine();

                    long entryRead = 0;
                    int n;
                    var stdout = proc.StandardOutput.BaseStream;
                    while ((n = stdout.Read(buf, 0, buf.Length)) > 0)
                    {
                        if (cancelToken.IsCancellationRequested)
                        {
                            try { proc.Kill(); } catch { }
                            break;
                        }
                        parser.FeedChunk(buf, n);
                        entryRead += n;
                        if (progressCallback != null && totalBytes > 0)
                        {
                            int pct = (int)Math.Min(99, ((doneBytes + entryRead) * 100) / totalBytes);
                            progressCallback(string.Format("7z 流式解析 ({0}/{1}): {2} ({3:F0}/{4:F0} MB)...",
                                i + 1, entries.Count, entry.FileName, entryRead / 1048576.0, Math.Max(entryRead, entry.Size) / 1048576.0), pct);
                        }
                    }

                    if (!cancelToken.IsCancellationRequested)
                    {
                        proc.WaitForExit();
                        if (proc.ExitCode != 0 && entryRead == 0)
                        {
                            throw new InvalidOperationException("7z 解压失败（压缩包可能带密码或已损坏）：\n" + errSb.ToString().Trim());
                        }
                    }
                }

                if (cancelToken.IsCancellationRequested) break;
                parser.FlushCarryAndHeader();
                sw.Stop();
                parser.Result.Meta.ParseElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
                parser.Result.RecomputeStats();
                results.Add(parser.Result);
                doneBytes += Math.Max(0L, entry.Size);
            }
        }

        private static List<ExtArchiveEntry> ListSevenZipLogEntries(string sevenZip, string archivePath, CancellationToken cancelToken, out bool isSolid)
        {
            isSolid = false;
            var psi = new ProcessStartInfo
            {
                FileName = sevenZip,
                Arguments = string.Format("l -slt -sccUTF-8 -p\"\" \"{0}\"", archivePath),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };

            string output;
            string err;
            using (var proc = Process.Start(psi))
            {
                var errTask = proc.StandardError.ReadToEndAsync();
                output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                err = errTask.Result;
                if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(output))
                {
                    throw new InvalidOperationException("无法读取压缩包目录（可能已加密或损坏）：\n" + err.Trim());
                }
            }

            var list = new List<ExtArchiveEntry>();
            int sepIdx = output.IndexOf("----------", StringComparison.Ordinal);
            if (sepIdx < 0) return list;

            string headerPart = output.Substring(0, sepIdx);
            if (headerPart.IndexOf("Solid = +", StringComparison.Ordinal) >= 0) isSolid = true;

            string body = output.Substring(sepIdx + 10).Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = body.Split('\n');

            string curPath = null;
            long curSize = 0;
            string curMod = "";
            bool isDir = false;

            Action flushEntry = () =>
            {
                if (!string.IsNullOrEmpty(curPath) && !isDir && curSize > 0)
                {
                    string fn = Path.GetFileName(curPath);
                    if (!string.IsNullOrEmpty(fn)
                        && fn.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
                        && fn.IndexOf("cef", StringComparison.OrdinalIgnoreCase) < 0
                        && fn.IndexOf("ngx", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        list.Add(new ExtArchiveEntry
                        {
                            EntryPath = curPath,
                            FileName = fn,
                            Size = curSize,
                            Modified = curMod
                        });
                    }
                }
                curPath = null;
                curSize = 0;
                curMod = "";
                isDir = false;
            };

            foreach (string raw in lines)
            {
                if (cancelToken.IsCancellationRequested) break;
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    flushEntry();
                    continue;
                }
                if (line.StartsWith("Path = ", StringComparison.Ordinal)) curPath = line.Substring(7).Trim();
                else if (line.StartsWith("Size = ", StringComparison.Ordinal)) long.TryParse(line.Substring(7).Trim(), out curSize);
                else if (line.StartsWith("Modified = ", StringComparison.Ordinal)) curMod = line.Substring(11).Trim();
                else if (line.StartsWith("Folder = +", StringComparison.Ordinal)) isDir = true;
                else if (line.StartsWith("Attributes = ", StringComparison.Ordinal) && line.Substring(13).IndexOf('D') >= 0) isDir = true;
            }
            flushEntry();

            return list.OrderByDescending(e => e.Modified, StringComparer.Ordinal).ToList();
        }

        private static void LoadWithTempExtract(string toolExe, string argTemplate, string archivePath, List<SessionResult> results, Action<string, int> progressCallback, CancellationToken cancelToken)
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "XiaoXiDeltaGC_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tmpDir);
            try
            {
                if (progressCallback != null) progressCallback("正在通过系统组件解压日志 (" + Path.GetFileName(archivePath) + ")...", 10);
                var psi = new ProcessStartInfo
                {
                    FileName = toolExe,
                    Arguments = argTemplate.Replace("{TMP}", tmpDir),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    var errTask = proc.StandardError.ReadToEndAsync();
                    proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit();
                    string err = errTask.Result;
                    if (proc.ExitCode != 0 && Directory.GetFiles(tmpDir, "*.log", SearchOption.AllDirectories).Length == 0)
                    {
                        throw new InvalidOperationException("解压失败（压缩包可能带密码或格式不受当前系统 tar 支持，建议安装 7-Zip）：\n" + err.Trim());
                    }
                }

                var logFiles = Directory.GetFiles(tmpDir, "*.log", SearchOption.AllDirectories)
                    .Where(f =>
                    {
                        string fn = Path.GetFileName(f);
                        return !string.IsNullOrEmpty(fn)
                            && fn.IndexOf("cef", StringComparison.OrdinalIgnoreCase) < 0
                            && fn.IndexOf("ngx", StringComparison.OrdinalIgnoreCase) < 0;
                    })
                    .OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc)
                    .ToList();

                for (int i = 0; i < logFiles.Count; i++)
                {
                    if (cancelToken.IsCancellationRequested) break;
                    string lf = logFiles[i];
                    if (progressCallback != null)
                        progressCallback(string.Format("正在解析 ({0}/{1}): {2}", i + 1, logFiles.Count, Path.GetFileName(lf)), 20 + (i * 75) / Math.Max(1, logFiles.Count));
                    var res = ParseSingleLogFile(lf, null, cancelToken);
                    if (res != null)
                    {
                        res.Meta.SourcePath = archivePath;
                        res.Meta.EntryName = lf.Substring(tmpDir.Length).TrimStart('\\', '/');
                        results.Add(res);
                    }
                }
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static string FindSevenZipExe()
        {
            var candidates = new List<string>();
            try
            {
                string appDir = AppDomain.CurrentDomain.BaseDirectory;
                candidates.Add(Path.Combine(appDir, "7z.exe"));
                candidates.Add(Path.Combine(appDir, "7za.exe"));
            }
            catch { }

            candidates.Add(@"C:\Program Files\7-Zip\7z.exe");
            candidates.Add(@"C:\Program Files (x86)\7-Zip\7z.exe");
            candidates.Add(@"C:\Program Files\7-Zip-Zstandard\7z.exe");
            candidates.Add(@"C:\Program Files\Bandizip\7z.exe");

            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\7-Zip"))
                {
                    string p = Convert.ToString(k != null ? k.GetValue("Path") : null);
                    if (!string.IsNullOrEmpty(p)) candidates.Add(Path.Combine(p, "7z.exe"));
                }
            }
            catch { }
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\7-Zip"))
                {
                    string p = Convert.ToString(k != null ? k.GetValue("Path") : null);
                    if (!string.IsNullOrEmpty(p)) candidates.Add(Path.Combine(p, "7z.exe"));
                }
            }
            catch { }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    candidates.Add(Path.Combine(dir.Trim(), "7z.exe"));
                    candidates.Add(Path.Combine(dir.Trim(), "7za.exe"));
                }
                catch { }
            }

            foreach (string c in candidates)
            {
                try { if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c; } catch { }
            }
            return null;
        }

        private static string FindWindowsTarExe()
        {
            string sysTar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe");
            if (!File.Exists(sysTar)) return null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = sysTar,
                    Arguments = "--version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    string ver = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(2000);
                    if (ver.IndexOf("liblzma", StringComparison.OrdinalIgnoreCase) >= 0) return sysTar;
                }
            }
            catch { }
            return null;
        }

        private static string FindUnrarExe()
        {
            string[] candidates =
            {
                @"C:\Program Files\WinRAR\UnRAR.exe",
                @"C:\Program Files (x86)\WinRAR\UnRAR.exe"
            };
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }
    }
}
