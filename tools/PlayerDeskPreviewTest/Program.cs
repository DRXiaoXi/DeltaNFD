using DeltaNFD.Services;

var count = 0;
void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); count++; }
NvShaderCacheScope Game(string state, uint? size, string detail = "") => new("三角洲程序设置", state, size, detail);
NvShaderCacheScope Global(string state, uint? size) => new("全局设置", state, size, "只读测试值");
NvGpuEnvironmentInfo GPU(NvShaderCacheScope[] rows, bool locked = false, uint? driver = 77777, bool nvidia = true, bool api = true) => new()
{ IsNvidia = nvidia, NvApiAvailable = api, GpuName = "夹具 GPU", DrsFilesExist = true, DrsFilesLocked = locked, DriverVersion = driver, ShaderCache = new() { Scopes = [..rows] } };
var baseRow = Global("default", 4096); var custom = Game("custom", 512, "当前为 512 MB");
var initial = GPU([baseRow, custom]);
ShaderCacheChangePreview? View(NvGpuEnvironmentInfo env, string scope = "game", int choice = 0, long id = 3) => ShaderCacheChangePreview.From(env, scope, choice, id);
var p = View(initial)!;
Check(p.IsDedicatedGameOverride && p.Value is null && p.Current.Contains("512 MB") && p.Reach.Contains("其他游戏配置和缓存文件不变") && p.Undo.Contains("512 MB"), "game-only preview shows the exact previous size and scope");
Check(p.SameAs(View(GPU([custom, baseRow]))), "enumeration order does not invalidate the preview");
Check(!p.SameAs(View(GPU([baseRow, custom], driver: 88888))) && !p.SameAs(View(initial, id: 4)), "driver or target changes invalidate");
Check(!p.SameAs(View(GPU([Global("custom",1024), custom]))), "inherited context changing invalidates a game preview");
Check(!p.SameAs(View(initial, choice: 2)) && !p.SameAs(View(initial, scope: "global")) && !p.SameAs(null), "requested value and scope stay frozen");
Check(View(GPU([baseRow, Game("inherited", null)])) is { IsDedicatedGameOverride:false }, "game without a dedicated profile is not a recommendation");
Check(View(GPU([baseRow, Game("custom", 512, "继承全局/基础设置")])) is { IsDedicatedGameOverride:false }, "inherited nondefault value is not a game override");
Check(View(GPU([baseRow, Game("custom", 777)]))!.Undo.Contains("不在本页选项"), "unsupported original has no invented one-click undo");
Check(View(GPU([baseRow, Game("custom", 777)]))!.Current.Contains("777 MB（原始值 0x00000309）") && View(GPU([baseRow, Game("custom", 10240)]))!.Current.Contains("10 GB"), "empty detail still displays the actual previous numeric value");
Check(View(initial, scope: "global")!.Reach.Contains("其他游戏也会受影响"), "global scope is never presented as game-only");
foreach (var malformed in new[]{ GPU([custom, custom, baseRow]), GPU([baseRow]), GPU([baseRow,Game("unknown", 512)]), GPU([baseRow,Game("custom", null)]), GPU([baseRow,custom],locked:true), GPU([baseRow,custom],nvidia:false), GPU([baseRow,custom],api:false) })
    Check(View(malformed) is null, "missing, ambiguous, unsupported or locked observation blocks changes");
Check(View(initial, scope:"other") is null && View(initial, choice:-1) is null && View(initial,choice:11) is null, "invalid request rejected");
Check(View(GPU([baseRow,baseRow]),scope:"global") is null && View(GPU([baseRow,new("全局基础设置","unknown",null,"")]),scope:"global") is null, "global preview requires complete affected scopes");

async Task Simulate(ShaderPreviewStep expected, int reads, int prompts, int writes, bool allow = true, bool start = true, bool leaveAtConfirm = false, bool leaveAtRecheck = false, NvGpuEnvironmentInfo? before = null, NvGpuEnvironmentInfo? after = null, string scope="game", int choice=0, bool suggested=true)
{
    var nRead=0; var nConfirm=0; var nWrite=0; var taken=0; var live=start; var disposed=false;
    var (step,result) = await ShaderCacheReviewFlow.RunAsync(scope,choice,3,suggested,()=>live,
        () => { ++nRead; if(nRead==2 && leaveAtRecheck) live=false; return Task.FromResult(nRead==1 ? before ?? initial : after ?? initial); },
        review => { ++nConfirm; if(leaveAtConfirm) live=false; Check(review.Scope==scope && review.Choice==choice,"dialog shows frozen choice"); return Task.FromResult(allow); },
        () => { ++taken; return new AuditLease(()=>disposed=true); },
        (area,value) => { ++nWrite; Check(taken==1 && !disposed && nConfirm==1 && nRead==2 && live,"write only after recheck inside lease"); Check(area==scope && value==NvShaderCacheChoices.Values[choice],"writes exactly what was previewed"); return Task.FromResult(OperationResult.Ok("fixture")); });
    Check(step==expected && nRead==reads && nConfirm==prompts && nWrite==writes,$"{expected}: reads={nRead} prompts={nConfirm} writes={nWrite}");
    Check((result is not null)==(writes==1) && (taken==0 || disposed),"result and lease agree with the actual callback");
}
await Simulate(ShaderPreviewStep.Kept,1,1,0,allow:false);
await Simulate(ShaderPreviewStep.Unavailable,0,0,0,start:false);
await Simulate(ShaderPreviewStep.Unavailable,1,0,0,before:GPU([baseRow,Game("inherited",null)]));
await Simulate(ShaderPreviewStep.Stale,1,1,0,leaveAtConfirm:true);
await Simulate(ShaderPreviewStep.Stale,2,1,0,leaveAtRecheck:true);
await Simulate(ShaderPreviewStep.Stale,2,1,0,after:GPU([baseRow,Game("custom",1024)]));
await Simulate(ShaderPreviewStep.Stale,2,1,0,after:GPU([baseRow,custom],locked:true));
await Simulate(ShaderPreviewStep.Stale,2,1,0,after:GPU([Global("custom",0),custom]));
await Simulate(ShaderPreviewStep.Submitted,2,1,1);
await Simulate(ShaderPreviewStep.Submitted,2,1,1,scope:"global",choice:1,suggested:false);
Console.WriteLine($"改动预览：{count} 项断言通过。使用生产确认编排和实际合同，读取、弹窗、写入均为替身；未接触显卡或系统配置。");
sealed class AuditLease(Action close) : IDisposable { public void Dispose()=>close(); }
