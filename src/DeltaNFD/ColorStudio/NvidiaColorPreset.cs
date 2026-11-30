using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DeltaNFD.ColorStudio;

/// <summary>Portable control-panel parameters; never a device identity or an executable operation.</summary>
public sealed record NvidiaColorChannel(int Brightness, int Contrast, decimal Gamma)
{
    // JSON permits decimals finer than System.Decimal. Keep the exact accepted number when an
    // unrelated field is edited; the native-facing projection is used only for the actual controls.
    internal (decimal Projection, string Text)? ExactGamma { get; init; }
}

public sealed record NvidiaColorPreset(string Name, NvidiaColorChannel Red, NvidiaColorChannel Green,
    NvidiaColorChannel Blue, int DigitalVibrance, int Hue)
{
    public const int MaxBytes = 16 * 1024;
    public const string Format = "deltanfd.nvidia-color";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static NvidiaColorPreset Neutral { get; } = new("中性", new(50, 50, 1m), new(50, 50, 1m), new(50, 50, 1m), 50, 0);

    public static NvidiaColorPreset Parse(byte[] utf8)
    {
        if (utf8 is null || utf8.Length is 0 or > MaxBytes) throw Invalid("文件应为 1 字节至 16 KiB。");
        try
        {
            _ = StrictUtf8.GetCharCount(utf8); // Also reject invalid octets in names and property keys.
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 5 });
            var root = Fields(doc.RootElement, "format", "version", "name", "channels", "digitalVibrance", "hue");
            if (Text(root["format"]) != Format || Int(root["version"], 1, 1, "version") != 1)
                throw Invalid("格式标记或版本不匹配。");
            var ch = Fields(root["channels"], "red", "green", "blue");
            return new(NormalizeName(Text(root["name"])), Channel(ch["red"]), Channel(ch["green"]), Channel(ch["blue"]),
                Int(root["digitalVibrance"], 0, 100, "digitalVibrance"), Int(root["hue"], 0, 359, "hue"));
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException or InvalidOperationException or FormatException)
        { throw new InvalidDataException("NVIDIA 方案不是有效的 UTF-8 JSON。", e); }
    }

    public byte[] ToUtf8()
    {
        string name = NormalizeName(Name);
        using var output = new MemoryStream();
        using (var w = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject(); w.WriteString("format", Format); w.WriteNumber("version", 1); w.WritePropertyName("name");
            // Utf8JsonWriter's stock encoder expands supplementary scalars to 12-byte surrogate
            // escapes. Use a minimal, validated JSON string so a valid 16 KiB UTF-8 preset with
            // emoji can still be re-exported within the same wire limit. Names already exclude Cc.
            w.WriteRawValue("\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
            w.WriteStartObject("channels"); WriteChannel(w, "red", Red); WriteChannel(w, "green", Green); WriteChannel(w, "blue", Blue); w.WriteEndObject();
            w.WriteNumber("digitalVibrance", Quantized(DigitalVibrance, 0, 100, "digitalVibrance"));
            w.WriteNumber("hue", Quantized(Hue, 0, 359, "hue")); w.WriteEndObject();
        }
        if (output.Length > MaxBytes) throw Invalid("编码后超过 16 KiB。");
        return output.ToArray();
    }

    internal static string NormalizeName(string? name)
    {
        if (name is null || name.Any(char.IsControl)) throw Invalid("方案名称应为 1–64 个字符，不含控制字符。");
        name = name.Trim(); var remaining = name.AsSpan(); int count = 0;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int n) != OperationStatus.Done || ++count > 64)
                throw Invalid("方案名称应为 1–64 个有效 Unicode 字符。");
            remaining = remaining[n..];
        }
        return count > 0 ? name : throw Invalid("请输入方案名称。");
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement e, params string[] expected)
    {
        if (e.ValueKind != JsonValueKind.Object) throw Invalid("字段应为对象。");
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
        {
            var key = p.Name;
            if (!expected.Contains(key, StringComparer.Ordinal) || !result.TryAdd(key, p.Value))
                throw Invalid("存在未知或重复字段。");
        }
        if (result.Count != expected.Length) throw Invalid("缺少必需字段。");
        return result;
    }

    private static string Text(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw Invalid("字段应为字符串。");
    private static int Int(JsonElement e, int min, int max, string label) => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int n)
        ? Quantized(n, min, max, label) : throw Invalid($"{label} 应为整数。");
    private static int Quantized(int value, int min, int max, string label) => value >= min && value <= max ? value : throw Invalid($"{label} 应在 {min}–{max} 范围内。");
    private static InvalidDataException Invalid(string reason) => new("NVIDIA 方案：" + reason);

    private static NvidiaColorChannel Channel(JsonElement e)
    {
        var p = Fields(e, "brightness", "contrast", "gamma");
        var (projection, exact) = Gamma(p["gamma"]);
        return new NvidiaColorChannel(Int(p["brightness"], 0, 100, "brightness"), Int(p["contrast"], 0, 100, "contrast"), projection)
            { ExactGamma = exact is null ? null : (projection, exact) };
    }

    private static (decimal Projection, string? Exact) Gamma(JsonElement value)
    {
        // Check the *mathematical* interval before rounding, including 2.8000…001, huge exponents
        // and 0.2999…999. The JSON reader already verified the grammar. Work is linear in <=16 KiB.
        InvalidDataException Range() => Invalid("gamma 应为 0.30–2.80 的数值。");
        if (value.ValueKind != JsonValueKind.Number) throw Range();
        string raw = value.GetRawText(); if (raw[0] == '-') throw Range();
        int ei = raw.AsSpan().IndexOfAny('e', 'E'); int exponent = 0;
        if (ei >= 0)
        {
            var part = raw.AsSpan(ei + 1); bool minus = part[0] == '-';
            if (minus || part[0] == '+') part = part[1..];
            foreach (char digit in part) exponent = Math.Min(50_000, exponent * 10 + digit - '0');
            if (minus) exponent = -exponent;
        }
        string mantissa = ei < 0 ? raw : raw[..ei]; int point = mantissa.IndexOf('.');
        string digits = mantissa.Replace(".", ""); int first = 0;
        while (first < digits.Length && digits[first] == '0') first++;
        if (first == digits.Length) throw Range();
        int place = (point < 0 ? digits.Length : point) + exponent - first;
        digits = digits[first..].TrimEnd('0');
        if (place is not (0 or 1) || place == 0 && digits[0] < '3' || place == 1 &&
            (digits[0] > '2' || digits[0] == '2' && digits.Length > 1 && (digits[1] > '8' || digits[1] == '8' && digits.Length > 2))) throw Range();
        string canonical = place == 0 ? "0." + digits : digits.Length == 1 ? digits : digits.Insert(1, ".");
        // In this interval a single integral digit + 28 fractional digits always fits decimal.
        var projection = decimal.Parse(canonical.AsSpan(0, Math.Min(30, canonical.Length)), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return (projection, canonical.Length > 30 ? canonical : null);
    }

    private static void WriteChannel(Utf8JsonWriter w, string key, NvidiaColorChannel c)
    {
        if (c is null || c.Gamma is < 0.30m or > 2.80m) throw Invalid("通道或 gamma 参数无效。");
        w.WriteStartObject(key); w.WriteNumber("brightness", Quantized(c.Brightness, 0, 100, "brightness"));
        w.WriteNumber("contrast", Quantized(c.Contrast, 0, 100, "contrast"));
        if (c.ExactGamma is { } exact && exact.Projection == c.Gamma)
        { w.WritePropertyName("gamma"); w.WriteRawValue(exact.Text); }
        else w.WriteNumber("gamma", c.Gamma);
        w.WriteEndObject();
    }
}
