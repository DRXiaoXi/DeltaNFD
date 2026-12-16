using System.Buffers;
using System.Text;
using System.Text.Json;
using DeltaNFD.Backends;
using DeltaNFD.Services;
using DeltaNFD.Services.Backends;

namespace DeltaNFD.UnitTests.Contracts;

[Trait("Category", "Contracts")]
[Trait("LegacyCheck", "backend-contract-checks")]
public sealed class BackendProtocolTests
{
    [Fact]
    public void ReadsValidFramesAndRejectsInvalidFrames()
    {
        var session = Guid.NewGuid();
        var request = Guid.NewGuid();
        var frame = BackendMessages.EncodeProgress(BackendModules.Ace, session, request, new BackendProgress(42, "进行中", "scan"));

        // 1) 长度前缀为 4 字节小端，且与 payload 长度一致。
        var declared = (uint)(frame[0] | (frame[1] << 8) | (frame[2] << 16) | (frame[3] << 24));
        Assert.True(declared == frame.Length - 4, "帧长度前缀与 payload 长度一致");
        Assert.True(frame.Length > 4, "帧包含 payload");

        // 2) 流式读取：半帧 + 多帧不丢帧。
        var buffer = new ReadOnlySequence<byte>(frame);
        Assert.True(BackendProtocol.TryReadFrame(ref buffer, out var parsed), "可从缓冲区解析完整帧");
        Assert.True(parsed.Type == BackendFrameType.Progress && parsed.Module == BackendModules.Ace &&
              parsed.SessionId == session && parsed.RequestId == request, "解析出的帧字段与编码一致");
        Assert.True(BackendMessages.ParseProgress(parsed.Payload).Percent == 42, "progress 百分比回读一致");

        var half = frame[..(frame.Length / 2)];
        var rest = frame[(frame.Length / 2)..];
        var partial = new ReadOnlySequence<byte>(half);
        Assert.True(!BackendProtocol.TryReadFrame(ref partial, out _), "半帧不消费（返回 false）");
        var combined = new ReadOnlySequence<byte>(half.Concat(rest).ToArray());
        Assert.True(BackendProtocol.TryReadFrame(ref combined, out _) && combined.IsEmpty, "半帧补齐后可完整解析");

        // 3) 非法长度前缀被拒绝。
        Assert.True(Throws<BackendContractException>(() =>
        {
            var bad = new byte[4];
            var seq = new ReadOnlySequence<byte>(bad);
            BackendProtocol.TryReadFrame(ref seq, out _);
        }), "长度为 0 的帧被拒绝");

        // 4) 超长帧被拒绝。
        Assert.True(Throws<BackendContractException>(() => BackendProtocol.EncodeFrame(new string('a', BackendProtocol.MaxFrameBytes + 1))),
            "超长 payload 被拒绝");

        // 5) 重复属性被拒绝。
        var duplicate = """{"protocol":"1.0","protocol":"1.0","type":"ping","module":"ace","sessionId":"x","requestId":"y","payload":{}}""";
        Assert.True(Throws<BackendContractException>(() =>
        {
            var seq = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(duplicate));
            BackendProtocol.TryParseFrame(seq, out _);
        }), "重复属性被拒绝");

        // 6) 未知消息类型被拒绝。
        Assert.True(Throws<BackendContractException>(() => ParseRaw(session, request, "run-shell", BackendModules.Ace, "{}")),
            "未知消息类型被拒绝");

        // 7) 未知模块被拒绝。
        Assert.True(Throws<BackendContractException>(() => ParseRaw(session, request, "ping", "evil", "{}")),
            "未知模块被拒绝");

        // 8) 非 UUID 会话被拒绝。
        Assert.True(Throws<BackendContractException>(() => ParseRaw(Guid.Empty, request, "ping", BackendModules.Ace, "{}")),
            "空 GUID 会话被拒绝");
    }

    [Fact]
    public void ValidatesMessagesAndPreservesResultFields()
    {
        var nonce = Convert.ToBase64String(new byte[32]);

        Assert.True(BackendMessages.IsThreePartVersion("0.90.1"), "三段版本被接受");
        Assert.True(!BackendMessages.IsThreePartVersion("Beta0.9") && !BackendMessages.IsThreePartVersion("0.90"),
            "非三段数字版本被拒绝");
        Assert.True(BackendMessages.IsNonce(nonce) && !BackendMessages.IsNonce("short"), "nonce 长度校验正确");
        Assert.True(BackendMessages.IsSha256(new string('a', 64)) && !BackendMessages.IsSha256("xyz"), "SHA256 十六进制校验正确");

        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseHello(Obj("""{"nonce":"bad","hostVersion":"0.90.1","dataDirectory":"C:\\x"}"""))),
            "hello：坏 nonce 被拒绝");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseHello(Obj($$"""{"nonce":"{{nonce}}","hostVersion":"0.90.1","dataDirectory":"relative"}"""))),
            "hello：相对数据目录被拒绝");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseHello(Obj($$"""{"nonce":"{{nonce}}","hostVersion":"Beta","dataDirectory":"C:\\x"}"""))),
            "hello：非三段宿主版本被拒绝");

        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseReady(Obj($$"""
            {"nonce":"{{nonce}}","module":"ace","moduleVersion":"0.90.1","protocolMinor":0,"pid":1,"startTimeUtcTicks":1,"imagePath":"C:\\a.exe","imageSha256":"zz"}
            """))), "ready：坏哈希被拒绝");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseReady(Obj($$"""
            {"nonce":"{{nonce}}","module":"ace","moduleVersion":"0.90.1","protocolMinor":99,"pid":1,"startTimeUtcTicks":1,"imagePath":"C:\\a.exe","imageSha256":"{{new string('a', 64)}}"}
            """))), "ready：协议次版本越界被拒绝");

        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseProgress(Obj("""{"percent":101,"message":"x","stage":""}"""))),
            "progress：百分比越界被拒绝");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseResult(Obj("""{"status":"maybe","code":"x","message":"y","pendingRestore":false}"""))),
            "result：未知状态被拒绝");
        var knownPartial = BackendMessages.ParseResult(Obj("""{"status":"partial","code":"x","message":"y","pendingRestore":false,"requiresReview":false}"""));
        Assert.True(!knownPartial.RequiresReview, "result：已知 partial 的 requiresReview=false 被保留");
        var legacyPartial = BackendMessages.ParseResult(Obj("""{"status":"partial","code":"x","message":"y","pendingRestore":false}"""));
        Assert.True(legacyPartial.RequiresReview, "result：旧 partial 缺少 requiresReview 时按需要复核处理");
        var knownOk = BackendMessages.ParseResult(Obj("""{"status":"ok","code":"x","message":"y","pendingRestore":false,"requiresReview":false}"""));
        Assert.True(!knownOk.RequiresReview, "result：成功结果不要求复核");
        var itemStatuses = BackendMessages.ParseResult(Obj("""{"status":"partial","code":"x","message":"y","pendingRestore":false,"requiresReview":false,"items":[{"id":"priority","status":"applied","message":""},{"id":"cpuSet","status":"rejected","message":"需要接管"},{"id":"x","status":"exited","message":""}]}"""));
        Assert.True(itemStatuses.Items.Select(i => i.Status).SequenceEqual(["applied", "rejected", "exited"]),
            "result：逐项 applied/rejected/exited 等命令专用状态被接受");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseResult(
                Obj("""{"status":"partial","code":"x","message":"y","pendingRestore":false,"items":[{"id":"a","status":"made-up","message":""}]}"""))),
            "result：未知逐项状态仍被拒绝");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseResult(
                Obj("""{"status":"ok","code":"x","message":"y","pendingRestore":false,"requiresReview":"no"}"""))),
            "result：requiresReview 非布尔被拒绝");
        Assert.True(Throws<BackendContractException>(() => BackendMessages.ParseCancel(Obj("""{"referencedRequestId":"nope"}"""))),
            "cancel：非 UUID 被拒绝");
    }

    [Fact]
    public void EnforcesModuleCommandContracts()
    {
        Assert.True(BackendModules.All.Count == 6, "仅注册现有仓库后端，独立预热不再注册");
        Assert.True(!BackendModules.All.ContainsKey(BackendModules.ShaderKiller) && BackendModules.Retired.ContainsKey(BackendModules.ShaderKiller)
            && !BackendModules.IsAllowed(BackendModules.ShaderKiller, BackendCommands.ShaderKillerStart), "旧预热模块只能核对记录，禁止启动");
        Assert.True(!BackendModules.All.ContainsKey("shaderstutter"), "发布版本排除卡顿检测执行者");
        Assert.True(!BackendModules.All.ContainsKey("diagnostics"), "已撤下的卡顿诊断后端不再注册");
        Assert.True(BackendModules.IsAllowed(BackendModules.Procman, BackendCommands.ProcmanSet), "procman.process.set 在白名单内");
        Assert.True(BackendModules.IsReadOnly(BackendModules.Procman, BackendCommands.ProcmanList), "procman.process.list 为只读");
        Assert.True(BackendModules.IsMutating(BackendModules.Procman, BackendCommands.ProcmanSet), "procman.process.set 视为写入");
        Assert.True(!BackendModules.RequiresWriteIntent(BackendModules.Procman, BackendCommands.ProcmanRecover),
            "procman.recover 属于恢复核对，不写新的执行意图");
        Assert.True(BackendModules.ReconcileCommand(BackendModules.Procman) == BackendCommands.ProcmanReconcile, "procman 核对命令已登记");
        Assert.True(BackendModules.RecoverCommand(BackendModules.Procman) == BackendCommands.ProcmanRecover, "procman 恢复命令已登记");
        foreach (var spec in BackendModules.All.Values)
        {
            Assert.True(spec.Commands.Count > 0, $"{spec.Id} 有非空命令白名单");
            foreach (var command in spec.ExitAfterCommands)
                Assert.True(spec.Commands.Contains(command), $"{spec.Id} 的退出命令 {command} 位于白名单内");
            Assert.True(spec.ExecutableName.EndsWith(".exe", StringComparison.Ordinal), $"{spec.Id} 的 EXE 名合法");
        }

        Assert.True(BackendModules.IsAllowed(BackendModules.Ace, BackendCommands.AceClean), "ace.clean 在白名单内");
        Assert.True(!BackendModules.IsAllowed(BackendModules.Ace, "cmd.exe /c whoami"), "任意 shell 命令不在白名单内");
        Assert.True(!BackendModules.IsAllowed(BackendModules.Ace, BackendCommands.GpuDriverApply), "跨模块命令不被允许");
        Assert.True(Throws<BackendContractException>(() => BackendModules.TimeoutFor(BackendModules.Ace, "nope")),
            "非白名单命令取超时被拒绝");
        Assert.True(BackendModules.TimeoutFor(BackendModules.Ace, BackendCommands.AceClean) >= TimeSpan.FromMinutes(10),
            "ACE 清理超时足够长");
    }

    [Fact]
    public void FailedStatusTakesPrecedenceOverSuccessfulPayload()
    {
        var contradictory = BackendResult.Ok("fixture", "", OperationResult.Ok("fixture")) with { Status = BackendResultStatuses.Failed };
        Assert.True(!BackendResults.Map(contradictory, "fixture").Success, "失败状态不能被 data.Success 覆盖成成功");
    }

    private static void ParseRaw(Guid session, Guid request, string type, string module, string payload)
    {
        var json = $$"""{"protocol":"{{BackendProtocol.ProtocolVersion}}","type":"{{type}}","module":"{{module}}","sessionId":"{{session:D}}","requestId":"{{request:D}}","payload":{{payload}}}""";
        var seq = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json));
        BackendProtocol.TryParseFrame(seq, out _);
    }

    private static JsonElement Obj(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static bool Throws<T>(Action action) where T : Exception => Record.Exception(action) is T;
}
