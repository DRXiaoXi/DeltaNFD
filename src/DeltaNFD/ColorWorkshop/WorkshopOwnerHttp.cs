using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace DeltaNFD.ColorWorkshop;

internal sealed partial class WorkshopHttp
{
    private const string CommitmentHeader = "X-Workshop-Withdraw-Hash";
    private const string OwnerKeyHeader = "X-Workshop-Withdraw-Key";

    internal async Task<bool> SupportsOwnerWithdrawalAsync(CancellationToken cancel) => (await OwnerCapabilitiesAsync(cancel).ConfigureAwait(false)).Withdraw;
    internal async Task<(bool Withdraw, bool Receipt)> OwnerCapabilitiesAsync(CancellationToken cancel)
    {
        using var req = Get("capabilities", json: true);
        var (body, status) = await SendAsync(req, Operation.Capabilities, 4096, cancel).ConfigureAwait(false);
        if (status != HttpStatusCode.OK) return (false, false);
        using var json = WorkshopRules.ReadJson(body); var e = json.RootElement; WorkshopRules.Object(e);
        bool V1(string name) => e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int version) && version == 1;
        return (V1("ownerWithdrawal"), V1("ownerReceipt"));
    }

    internal async Task<WorkshopEntry> CheckOwnerWireAsync(byte[] key, CancellationToken cancel)
    {
        using var req = OwnerProof("presets/owner-receipt", key);
        var (bytes, _) = await SendAsync(req, Operation.CheckOwner, 8192, cancel, WorkshopRules.Digest(key)).ConfigureAwait(false);
        using var doc = WorkshopRules.ReadJson(bytes); return WorkshopEntry.Parse(doc.RootElement, Source);
    }
    internal async Task WithdrawWireAsync(string id, byte[] key, CancellationToken cancel)
    {
        using var req = OwnerProof("presets/" + WorkshopRules.Id(id) + "/withdraw", key);
        var (bytes, _) = await SendAsync(req, Operation.Withdraw, 2048, cancel).ConfigureAwait(false);
        using var doc = WorkshopRules.ReadJson(bytes); var e = doc.RootElement;
        WorkshopRules.Object(e, "id", "withdrawn");
        if (e.GetProperty("id") is not { ValueKind: JsonValueKind.String } field || field.GetString() != id || e.GetProperty("withdrawn").ValueKind != JsonValueKind.True)
            throw new InvalidDataException("撤回回执未明确确认该分享码；请保留本机记录并核对状态。");
    }
    private HttpRequestMessage OwnerProof(string relative, byte[] key)
    {
        if (key.Length != 32) throw new InvalidDataException("本机归属收据无效。");
        var req = new HttpRequestMessage(HttpMethod.Post, new Uri(Source, relative)) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        req.Content.Headers.ContentLength = 0;
        req.Headers.Accept.Add(new("application/json"));
        // No generic default/singleton header, query, log, UI DTO or disk serialization contains this string.
        req.Headers.Add(OwnerKeyHeader, Convert.ToHexString(key).ToLowerInvariant());
        return req;
    }
}
