using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeltaNFD.ColorStudio;

namespace DeltaNFD.ColorWorkshop;

internal static class WorkshopRules
{
    internal const string DefaultEndpoint = "https://deltaxiaoxi.xin/api/color-workshop/v1/";
    internal const string LocalEndpoint = "http://127.0.0.1:18742/api/color-workshop/v1/";
    internal const int PageSize = 20, IccCap = 4 * 1024 * 1024, MetaCap = 64 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    // Require a non-secret, literal base URL. Only the app's fixed routes and validated fields are appended.
    // In particular Uri.IsLoopback includes host names: HTTP is reserved for a literal loopback IP, not DNS.
    internal static Uri Endpoint(string? text)
    {
        const string hint = "请输入自建工坊的 HTTPS 接口基址；本机可用 HTTP 回环 IP。请去掉凭据、参数和片段。";
        var s = text?.Trim();
        if (string.IsNullOrEmpty(s) || s.Length > 1024 || s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            s.IndexOfAny(['\\', '?', '#', '%', '@']) >= 0 || !Uri.TryCreate(s, UriKind.Absolute, out var u) ||
            !(u.Scheme is "https" or "http") || !s.StartsWith(u.Scheme + "://", StringComparison.OrdinalIgnoreCase) ||
            u.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || u.UserInfo.Length != 0 || u.Port is <= 0 or > 65535)
            throw new InvalidDataException(hint);
        var remainder = s[(u.Scheme.Length + 3)..];
        int slash = remainder.IndexOf('/');
        var authority = slash < 0 ? remainder : remainder[..slash];
        var path = slash < 0 ? "" : remainder[(slash + 1)..].TrimEnd('/');
        if (authority.Length == 0 || (path.Length != 0 && path.Split('/').Any(p => p.Length == 0 || p is "." or ".." ||
            p.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~'))))) throw new InvalidDataException(hint);
        if (u.Scheme == "http")
        {
            var rawIp = authority.StartsWith('[') && authority.Contains(']') ? authority[1..authority.IndexOf(']')] : authority.Split(':')[0];
            if (!IPAddress.TryParse(rawIp, out var ip) || !IPAddress.IsLoopback(ip) ||
                !string.Equals(ip.ToString(), rawIp, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(hint);
        }
        // Display the same unambiguous ASCII/IDN authority that the request will actually contact.
        return new UriBuilder(u.Scheme, u.IdnHost, u.IsDefaultPort ? -1 : u.Port, "/" + (path.Length == 0 ? "" : path + "/")).Uri;
    }

    internal static int Cap(string? kind) => kind switch { "icc" or "icm" => IccCap, "nvidia" => NvidiaColorPreset.MaxBytes,
        _ => throw new InvalidDataException("仅支持 ICC、ICM 和 NVIDIA 方案。") };
    internal static string KindLabel(string kind) => kind switch { "icc" => "ICC", "icm" => "ICM", "nvidia" => "NVIDIA", _ => throw new InvalidDataException("方案类型无效。") };
    internal static string Extension(string kind) => kind == "nvidia" ? ".nvcolor.json" : "." + KindLabel(kind).ToLowerInvariant();
    internal static string KindForFile(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".icc" => "icc", ".icm" => "icm", ".json" => "nvidia", _ => throw new InvalidDataException("请选择 .icc、.icm 或 NVIDIA 颜色方案 .json 文件。") };

    internal static string Title(string? value)
    {
        const string hint = "公开标题须为 1–64 个字符，不含控制字符。";
        if (value is null || value.Length > 512 || value.Any(char.IsControl)) throw new InvalidDataException(hint);
        var title = value.Trim();
        var rest = title.AsSpan(); int length = 0;
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out int used) != OperationStatus.Done || Rune.IsControl(rune) || ++length > 64)
                throw new InvalidDataException(hint);
            rest = rest[used..];
        }
        return length > 0 ? title : throw new InvalidDataException(hint);
    }

    // A title is never a path. Make layout/direction controls visible before displaying third-party
    // text next to a trusted type/host, rather than letting a title disguise its neighbour.
    internal static string DisplayText(string title)
    {
        var output = new StringBuilder(title.Length);
        foreach (var r in title.EnumerateRunes())
            if (Rune.GetUnicodeCategory(r) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                output.Append($"[U+{r.Value:X4}]");
            else output.Append(r.ToString());
        return output.ToString();
    }
    internal static bool Hex(string? text, int length) => text?.Length == length && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static string Id(string? id) => Hex(id, 32) ? id! : throw new InvalidDataException("分享码应为 32 位小写十六进制字符，不是网址。");
    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static string EncodeTitle(string title) => Convert.ToBase64String(Utf8.GetBytes(Title(title))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    internal static string SizeLabel(int size) => size < 1024 ? $"{size} B" : size < 1024 * 1024 ? $"{size / 1024d:0.#} KiB" : $"{size / 1048576d:0.##} MiB";

    internal static void CheckContent(string kind, byte[]? bytes)
    {
        int cap = Cap(kind);
        if (bytes is null || bytes.Length == 0 || bytes.Length > cap) throw new InvalidDataException($"{KindLabel(kind)} 文件为空或超过 {SizeLabel(cap)}。");
        if (kind == "nvidia")
        {
            try { _ = NvidiaColorPreset.Parse(bytes); }
            catch (InvalidDataException) { throw new InvalidDataException("文件不是有效的 NVIDIA 颜色方案。请用 NVIDIA 调色页导出的 JSON。"); }
        }
        else
        {
            try
            {
                // Hardware profiles are shared as the original ICC, not an exported SDR calibration.
                // Only an actual absence of MHC2 selects the ordinary editor; a malformed tag is an error.
                if (Mhc2Profile.TryImport(bytes) is null) _ = IccDocument.Import(bytes);
            }
            catch (NotSupportedException ex) { throw new InvalidDataException("工坊支持 ICC v2/v4 的 SDR RGB 矩阵显示配置和 Windows MHC2 显示原件。", ex); }
            catch (InvalidDataException ex) { throw new InvalidDataException("ICC / ICM 的结构、颜色数据或配置标识校验失败。", ex); }
        }
    }

    internal static JsonDocument ReadJson(byte[] bytes)
    {
        try { return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 }); }
        catch (JsonException) { throw BadReply(); }
    }
    internal static InvalidDataException BadReply() => new("服务响应与颜色工坊 v1 格式不符。请核对接口地址或服务版本。");
    internal static void Object(JsonElement obj, params string[] required)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw BadReply();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject()) if (seen.Count >= 32 || !seen.Add(p.Name)) throw BadReply();
        if (required.Any(k => !seen.Contains(k))) throw BadReply();
        // Unknown metadata (including URL, filename and command) is never used.
    }
}

internal sealed record WorkshopEntry(Uri Source, string Id, string Title, string Kind, string Sha256, int Size, DateTimeOffset CreatedUtc, string State)
{
    public string DisplayTitle => WorkshopRules.DisplayText(Title);
    public string Summary => $"{WorkshopRules.KindLabel(Kind)}  ·  {WorkshopRules.SizeLabel(Size)}  ·  {CreatedUtc.LocalDateTime:yyyy-MM-dd}";
    public override string ToString() => DisplayTitle + "  ·  " + Summary;
    internal static WorkshopEntry Parse(JsonElement e, Uri source)
    {
        WorkshopRules.Object(e, "id", "title", "kind", "sha256", "size", "createdUtc", "state");
        string Field(string k) => e.GetProperty(k) is { ValueKind: JsonValueKind.String } raw && raw.GetString() is { } s ? s : throw WorkshopRules.BadReply();
        var id = Field("id"); var sha = Field("sha256"); var kind = Field("kind"); var state = Field("state"); var title = Field("title"); var date = Field("createdUtc");
        if (!WorkshopRules.Hex(id, 32) || !WorkshopRules.Hex(sha, 64) || state is not ("pending" or "published") ||
            kind is not ("nvidia" or "icc" or "icm") || e.GetProperty("size") is not { ValueKind: JsonValueKind.Number } n ||
            !n.TryGetInt32(out var size) || size <= 0 || size > WorkshopRules.Cap(kind) || (kind != "nvidia" && size < 132) ||
            !(date.EndsWith('Z') || date.EndsWith("+00:00", StringComparison.Ordinal)) || !e.GetProperty("createdUtc").TryGetDateTimeOffset(out var created) || created.Offset != TimeSpan.Zero)
            throw WorkshopRules.BadReply();
        try { if (WorkshopRules.Title(title) != title) throw WorkshopRules.BadReply(); }
        catch (ArgumentException) { throw WorkshopRules.BadReply(); }
        return new(source, id, title, kind, sha, size, created, state);
    }
}

internal sealed record WorkshopPage(IReadOnlyList<WorkshopEntry> Items, int? NextOffset);

// The two buffers are owned snapshots. Editing a draft after staging or importing it after download cannot
// change the bytes on the wire, the verified cached download or a subsequent save.
internal sealed class WorkshopDraft
{
    private readonly byte[] _data;
    internal string Kind { get; }
    internal int Size => _data.Length;
    internal string Sha256 { get; }
    internal WorkshopDraft(string kind, byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0 || bytes.Length > WorkshopRules.Cap(kind)) throw new InvalidDataException("文件为空或超过工坊的类型大小上限。");
        _data = (byte[])bytes.Clone(); WorkshopRules.CheckContent(kind, _data); Kind = kind; Sha256 = WorkshopRules.Digest(_data);
    }
    internal byte[] Copy() => (byte[])_data.Clone();
}

internal sealed class WorkshopDownload
{
    private readonly byte[] _data;
    internal WorkshopEntry Entry { get; }
    private WorkshopDownload(WorkshopEntry entry, byte[] owned) { Entry = entry; _data = owned; }
    internal static WorkshopDownload Verify(WorkshopEntry entry, byte[] owned)
    {
        if (owned.Length != entry.Size || WorkshopRules.Digest(owned) != entry.Sha256) throw new InvalidDataException("下载的大小或 SHA-256 与所选方案不符；文件已丢弃。");
        WorkshopRules.CheckContent(entry.Kind, owned);
        return new(entry, owned);
    }
    internal byte[] Copy() => (byte[])_data.Clone();
}
