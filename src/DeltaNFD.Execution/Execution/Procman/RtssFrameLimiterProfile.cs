using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DeltaNFD.Services;

namespace DeltaNFD.Execution.Procman;

/// <summary>Edit only the RTSS application's framerate keys, without round-tripping the rest of the profile through an INI writer.</summary>
internal sealed class RtssFrameLimiterProfile
{
    private readonly record struct Line(string? Text, string? Ending);
    private static readonly string[] Keys = ["Limit", "LimitDenominator", "LimitTime", "SyncLimiter"];
    // Preserve both captures on the final terminated line. NonBacktracking can drop its text capture.
    private static readonly Regex Lines = new(@"([^\r\n]*)(\r\n|\n|\r|\z)");
    private readonly List<Line> _lines = [];
    private readonly Dictionary<string, (int Index, int EqualsAt, int Value)> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Encoding _encoding;
    private readonly byte[] _bom;
    private readonly int _end;
    private readonly bool _hasSection;
    private readonly int _limit, _denominator, _limitTime;
    internal RtssLimiterMode? Mode { get; }
    internal bool HasLimit => _limit != 0 || _limitTime != 0;
    internal int? Fps => _limitTime == 0 && _denominator > 0 && _limit % _denominator == 0 ? _limit / _denominator : null;
    internal string LimiterFingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join("\n", Keys.Select(key => key.ToUpperInvariant() + "=" +
            (_values.TryGetValue(key, out var entry) ? entry.Value.ToString(CultureInfo.InvariantCulture) : "<missing>"))))));
    internal string LimitLabel => _limitTime > 0 ? "使用帧时间上限" : _limit == 0 ? "已关闭上限"
        : ((decimal)_limit / _denominator).ToString("0.###", CultureInfo.InvariantCulture) + " FPS";

    internal RtssFrameLimiterProfile(byte[] bytes)
    {
        // Treat single-byte/UTF-8 profile contents as bytes; do not guess a locale or rewrite other text.
        (_encoding, var prefixLength) = bytes.AsSpan() switch
        {
            [0xff, 0xfe, ..] => (new UnicodeEncoding(false, false, true), 2),
            [0xfe, 0xff, ..] => (new UnicodeEncoding(true, false, true), 2),
            [0xef, 0xbb, 0xbf, ..] => (Encoding.Latin1, 3),
            _ => (Encoding.Latin1, 0),
        };
        _bom = bytes[..prefixLength];
        var text = _encoding.GetString(bytes.AsSpan(prefixLength));
        if (text.Contains('\0')) throw new InvalidDataException("RTSS 配置编码无法确认。");
        var inFramerate = false;
        var end = -1;
        foreach (Match match in Lines.Matches(text))
        {
            if (match.Length == 0) continue;
            var index = _lines.Count;
            var line = match.Groups[1].Value;
            _lines.Add(new(line, match.Groups[2].Value));
            var trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                if (!trimmed.EndsWith(']')) throw new InvalidDataException("RTSS 配置的节格式不受支持。");
                if (inFramerate) end = index;
                inFramerate = trimmed[1..^1].Trim().Equals("Framerate", StringComparison.OrdinalIgnoreCase);
                if (inFramerate && _hasSection) throw new InvalidDataException("RTSS 配置出现重复的 Framerate 节。");
                _hasSection |= inFramerate;
                continue;
            }
            var equals = line.IndexOf('=');
            if (!inFramerate || equals < 0) continue;
            var key = line[..equals].Trim();
            if (!Keys.Contains(key, StringComparer.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(line.AsSpan(equals + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                || !_values.TryAdd(key, (index, equals, value)))
                throw new InvalidDataException("RTSS 锁帧键重复或不是有效整数：" + key);
        }
        _end = end < 0 ? _lines.Count : end;
        _limit = Value("Limit", 0);
        _denominator = Value("LimitDenominator", 1);
        _limitTime = Value("LimitTime", 0);
        var mode = Value("SyncLimiter", -1);
        // Some RTSS builds persist a zero denominator while the cap is disabled. It is inert
        // only when both limit values are zero; active configurations must have a valid divisor.
        if (_limit < 0 || _denominator < 0 || _denominator == 0 && (_limit != 0 || _limitTime != 0)
            || _limitTime < 0 || mode < -1 || mode >= 0 && !Enum.IsDefined((RtssLimiterMode)mode))
            throw new InvalidDataException("RTSS 配置含有不受支持的锁帧档位、负数或分母。");
        Mode = mode >= 0 ? (RtssLimiterMode)mode : null;
    }

    private int Value(string key, int fallback) => _values.TryGetValue(key, out var entry) ? entry.Value : fallback;

    /// <summary>仅把四个锁帧键恢复到基线；配置的其他游戏设置及并行外部编辑保持原样。</summary>
    internal byte[] RestoreLimiterKeysFrom(RtssFrameLimiterProfile baseline)
    {
        var lines = new List<Line>(_lines);
        var newline = _lines.FirstOrDefault(l => l.Ending.Length > 0).Ending ?? "\r\n";
        var additions = new List<Line>();
        if (!_hasSection && Keys.Any(baseline._values.ContainsKey)) additions.Add(new("[Framerate]", newline));
        foreach (var key in Keys)
        {
            if (baseline._values.TryGetValue(key, out var original))
                Set(key, original.Value);
            else
                Remove(key);
        }
        if (additions.Count > 0)
        {
            if (_end > 0 && lines[_end - 1].Ending.Length == 0) lines[_end - 1] = lines[_end - 1] with { Ending = newline };
            lines.InsertRange(_end, additions);
        }
        return [.. _bom, .. _encoding.GetBytes(string.Concat(lines.Where(l => l.Text is not null).Select(l => l.Text + l.Ending)))];

        void Set(string key, int value)
        {
            if (!_values.TryGetValue(key, out var old)) additions.Add(new($"{key}={value.ToString(CultureInfo.InvariantCulture)}", newline));
            else if (old.Value != value) lines[old.Index] = lines[old.Index] with
            {
                Text = lines[old.Index].Text[..(old.EqualsAt + 1)] + value.ToString(CultureInfo.InvariantCulture),
            };
        }
        void Remove(string key)
        {
            if (_values.TryGetValue(key, out var old)) lines[old.Index] = default;
        }
    }

    internal byte[] Apply(RtssFrameLimiterChange change)
    {
        if (!change.IsValid) throw new ArgumentException("帧率上限、锁帧模式或配置校验值无效。", nameof(change));
        var lines = new List<Line>(_lines);
        var newline = _lines.FirstOrDefault(l => l.Ending.Length > 0).Ending ?? "\r\n";
        var additions = new List<Line>();
        if (!_hasSection) additions.Add(new("[Framerate]", newline));
        Set("Limit", change.Fps);
        // RTSS supports fractional FPS and a separate frame-time limit. Our input is always whole FPS.
        if (change.Fps > 0) Set("LimitDenominator", 1);
        Set("LimitTime", 0);
        if (change.Mode is { } mode) Set("SyncLimiter", (int)mode);
        if (additions.Count > 0)
        {
            if (_end > 0 && lines[_end - 1].Ending.Length == 0) lines[_end - 1] = lines[_end - 1] with { Ending = newline };
            lines.InsertRange(_end, additions);
        }
        return [.. _bom, .. _encoding.GetBytes(string.Concat(lines.Select(l => l.Text + l.Ending)))];

        void Set(string key, int value)
        {
            if (!_values.TryGetValue(key, out var old)) additions.Add(new($"{key}={value.ToString(CultureInfo.InvariantCulture)}", newline));
            else if (old.Value != value) lines[old.Index] = lines[old.Index] with
            {
                Text = lines[old.Index].Text[..(old.EqualsAt + 1)] + value.ToString(CultureInfo.InvariantCulture),
            };
        }
    }
}
