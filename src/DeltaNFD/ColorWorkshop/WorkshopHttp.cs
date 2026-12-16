using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DeltaNFD.ColorWorkshop;

internal sealed class WorkshopNetworkException(string message, bool retriable = false) : Exception(message)
{
    internal bool Retriable { get; } = retriable;
}

/// <summary>No startup connection, discovery, authentication, redirects, automatic retries or server-supplied destinations.</summary>
internal sealed partial class WorkshopHttp
{
    private static readonly Lazy<HttpClient> Shared = new(() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false,
        Credentials = null, PreAuthenticate = false, ActivityHeadersPropagator = null, MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(5), MaxConnectionsPerServer = 2,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30), PooledConnectionLifetime = TimeSpan.FromMinutes(3)
    }) { Timeout = Timeout.InfiniteTimeSpan });
    internal Uri Source { get; }
    internal WorkshopHttp(Uri source) => Source = WorkshopRules.Endpoint(source.AbsoluteUri);

    internal async Task<WorkshopPage> ListAsync(string? kind, int offset, CancellationToken cancel)
    {
        if (kind is not null) _ = WorkshopRules.Cap(kind);
        if (offset < 0 || offset > int.MaxValue - WorkshopRules.PageSize) throw new InvalidDataException("目录页码无效。");
        string route = $"presets?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={WorkshopRules.PageSize}" + (kind == null ? "" : "&kind=" + kind);
        using var req = Get(route, json: true);
        var (body, _) = await SendAsync(req, Operation.List, WorkshopRules.MetaCap, cancel).ConfigureAwait(false);
        using var doc = WorkshopRules.ReadJson(body);
        var e = doc.RootElement; WorkshopRules.Object(e, "items", "nextOffset");
        if (e.GetProperty("items") is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() > WorkshopRules.PageSize) throw WorkshopRules.BadReply();
        var items = new List<WorkshopEntry>(arr.GetArrayLength()); var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in arr.EnumerateArray())
        {
            var entry = WorkshopEntry.Parse(item, Source);
            if (entry.State != "published" || kind != null && entry.Kind != kind || !ids.Add(entry.Id)) throw WorkshopRules.BadReply();
            items.Add(entry);
        }
        var cursor = e.GetProperty("nextOffset"); int? next = null;
        if (cursor.ValueKind != JsonValueKind.Null)
        {
            if (cursor.ValueKind != JsonValueKind.Number || !cursor.TryGetInt32(out int n) || items.Count == 0 || n != offset + items.Count || n > int.MaxValue - WorkshopRules.PageSize) throw WorkshopRules.BadReply();
            next = n;
        }
        return new(items, next);
    }

    internal async Task<WorkshopEntry> FindAsync(string code, CancellationToken cancel)
    {
        string id = WorkshopRules.Id(code);
        using var req = Get("presets/" + id, json: true);
        var (body, _) = await SendAsync(req, Operation.Find, 8192, cancel).ConfigureAwait(false);
        using var doc = WorkshopRules.ReadJson(body);
        var entry = WorkshopEntry.Parse(doc.RootElement, Source);
        return entry.Id == id && entry.State == "published" ? entry : throw WorkshopRules.BadReply();
    }

    internal async Task<WorkshopDownload> DownloadAsync(WorkshopEntry entry, CancellationToken cancel)
    {
        if (Source != entry.Source || entry.State != "published" || entry.Size <= 0 || entry.Size > WorkshopRules.Cap(entry.Kind))
            throw new InvalidDataException("所选方案已失效，请在当前工坊重新选择。");
        using var req = Get("presets/" + WorkshopRules.Id(entry.Id) + "/content", json: false);
        var (body, _) = await SendAsync(req, Operation.Content, entry.Size, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        return WorkshopDownload.Verify(entry, body);
    }

    // Legacy wire contract. No local ownership is created or inferred for these uploads.
    internal Task<WorkshopEntry> UploadAsync(WorkshopDraft draft, string publicTitle, CancellationToken cancel) => UploadCoreAsync(draft, publicTitle, null, cancel);
    internal async Task<WorkshopEntry> UploadCoreAsync(WorkshopDraft draft, string publicTitle, string? commitment, CancellationToken cancel)
    {
        string title = WorkshopRules.Title(publicTitle); _ = WorkshopRules.Cap(draft.Kind);
        if (commitment != null && !WorkshopRules.Hex(commitment, 64)) throw WorkshopRules.BadReply();
        // If an origin is downgraded between the probe and the POST, an old v1 rejects the extra
        // query argument; a new origin rejects owner=1 unless the hash is present. Never downgrade.
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Source, "presets?kind=" + draft.Kind + (commitment == null ? "" : "&owner=1")));
        req.Headers.Accept.Add(new("application/json")); req.Headers.Add("X-Workshop-Title", WorkshopRules.EncodeTitle(title));
        if (commitment != null) req.Headers.Add(CommitmentHeader, commitment);
        // The request is never multipart: no local filename, path, image, machine ID or operator token.
        req.Content = new ByteArrayContent(draft.Copy()); req.Content.Headers.ContentType = new("application/octet-stream");
        req.Content.Headers.ContentLength = draft.Size;
        var (body, status) = await SendAsync(req, Operation.Upload, 8192, cancel, commitment).ConfigureAwait(false);
        using var doc = WorkshopRules.ReadJson(body); var entry = WorkshopEntry.Parse(doc.RootElement, Source);
        if (entry.Sha256 != draft.Sha256 || entry.Kind != draft.Kind || entry.Size != draft.Size || entry.Title != title ||
            (status == HttpStatusCode.Accepted) != (entry.State == "pending")) throw new InvalidDataException("收件回执与本次上传不符；请先向工坊核对，不要重复提交。");
        return entry;
    }

    private HttpRequestMessage Get(string route, bool json)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, new Uri(Source, route));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(json ? "application/json" : "application/octet-stream"));
        return req;
    }
    private enum Operation { List, Find, Content, Upload, Capabilities, CheckOwner, Withdraw }
    private async Task<(byte[] Bytes, HttpStatusCode Status)> SendAsync(HttpRequestMessage req, Operation operation, int max, CancellationToken cancel, string? expectedCommitment = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(25)); // Include the body, not just SendAsync(ResponseHeadersRead).
        try
        {
            using var response = await Shared.Value.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (operation == Operation.Capabilities && status is 404 or 405 or 501) return ([], response.StatusCode);
            if (operation == Operation.Upload ? status is not (201 or 202) : status != 200)
                throw ServiceFailure(status, operation);
            if (expectedCommitment != null && (!response.Headers.TryGetValues(CommitmentHeader, out var values) ||
                !values.SequenceEqual(new[] { expectedCommitment }, StringComparer.Ordinal)))
                throw new InvalidDataException("工坊未确认这次投稿的撤回凭证。请保留本机记录并核对，勿重复提交。");
            var type = response.Content.Headers.ContentType?.MediaType;
            if (response.Content.Headers.ContentEncoding.Any(v => !v.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                !string.Equals(type, operation == Operation.Content ? "application/octet-stream" : "application/json", StringComparison.OrdinalIgnoreCase))
                throw WorkshopRules.BadReply();
            long? expected = response.Content.Headers.ContentLength;
            if (expected is < 0 || expected > max || operation == Operation.Content && expected.HasValue && expected != max)
                throw new InvalidDataException("服务返回的文件或目录长度与限制不符，已停止读取。");
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = await WorkshopFiles.ReadBoundedAsync(stream, max, expected, deadline.Token).ConfigureAwait(false);
            return (bytes, response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new WorkshopNetworkException("连接或读取工坊超时。请检查网络及自建服务后重试。", true); }
        catch (HttpRequestException) { throw new WorkshopNetworkException("未连接到工坊。请检查网络、接口地址、证书以及服务是否已部署。", true); }
        catch (IOException) { throw new WorkshopNetworkException("接收中断。请检查网络和工坊状态后重试。", true); }
    }
    private static WorkshopNetworkException ServiceFailure(int status, Operation operation) => new(status switch
    {
        >= 300 and < 400 => "工坊返回了重定向。请直接填写真实接口基址；没有跟随跳转。",
        404 when operation is Operation.CheckOwner or Operation.Withdraw => "工坊未找到可匹配的本人投稿。记录可能尚未收件、已移除或凭证不匹配；这不是撤回成功的证明。本机记录保留。",
        404 when operation is Operation.Find or Operation.Content => "未找到已上架的方案。请核对工坊地址与分享码；待审核或已下架的内容不可取用。",
        404 or 405 => "此地址尚未提供颜色工坊接口。请先部署服务，或在“工坊地址”选择其他自建工坊。",
        400 or 413 or 415 or 422 => $"工坊未接受此次请求（HTTP {status}）。请核对格式、标题和大小。",
        401 or 403 => "此工坊未开放此操作。客户端不发送管理凭据。",
        429 => "工坊当前请求过多。请稍后重试。",
        507 => "工坊存储空间或配额已满。请联系该工坊的管理员。",
        _ => $"工坊返回 HTTP {status}。请核对服务状态后重试。"
    }, status == 429 || status is >= 500 and <= 599);
}
