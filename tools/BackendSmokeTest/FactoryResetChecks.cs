using System.Text.Json;
using DeltaNFD.Services;

internal static class FactoryResetChecks
{
    // Exercise the product entry point rather than exposing the post-recovery commit as an alternate entry.
    private static void AfterVerified(FactoryResetConfiguration config) => config.CommitAfterRecoveryAsync(
        () => Task.FromResult(OperationResult.Ok("verified fixture"))).GetAwaiter().GetResult();

    internal static async Task RunAsync()
    {
        var count = 0;
        void Check(bool ok, string message) { if (!ok) throw new Exception(message); count++; }
        bool Refused(Action action) { try { action(); return false; } catch { return true; } }
        var root = Path.Combine(Path.GetTempPath(), "DeltaNFD-factory-reset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string Make(string name)
        {
            var directory = Path.Combine(root, name); Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "settings.json"), JsonSerializer.Serialize(new AppSettings
            {
                FrameModeActive = true, GamePriorityEnabled = true, GameAffinityRuleEnabled = true,
                SingleCcdExcludeCpu0Enabled = true, DualCcdImmediateEnabled = true, DwmRestartOnGameStart = true,
                CloseToTrayEnabled = true, FrameAutomaticMemoryEnabled = true,
                BackgroundPath = @"D:\custom-background.png", GameRootOverride = @"D:\game", AccentColor = "#123456",
                TempSpoofRestorePending = true, TempSpoofRestorePath = "original-gpu-path", GameAffinityRuleMask = ulong.MaxValue,
            }));
            File.WriteAllText(Path.Combine(directory, "procman-rules.json"), "{\"SchemaVersion\":1,\"Rules\":[{\"ExecutablePath\":\"C:\\\\App.exe\",\"Capability\":\"priority\",\"Value\":\"High\"}]}");
            File.WriteAllText(Path.Combine(directory, "procman-background.json"), "{\"SchemaVersion\":1,\"MemoryPressurePercent\":92}");
            foreach (var file in new[] { "offline-mode.json", "procman-changes.json", "backups.json", "optimize_backup.json", "unknown-future-state.json" })
                File.WriteAllText(Path.Combine(directory, file), "ORIGINAL EVIDENCE: " + file);
            Directory.CreateDirectory(Path.Combine(directory, "logs"));
            File.WriteAllText(Path.Combine(directory, "logs", "original.log"), "retain original diagnostics");
            return directory;
        }
        byte[] Read(string directory, string name) => File.ReadAllBytes(Path.Combine(directory, name));
        AppSettings Settings(string directory) => JsonSerializer.Deserialize<AppSettings>(Read(directory, "settings.json"))!;
        var normalRoot = Make("normal");
        var originals = Directory.GetFiles(normalRoot).ToDictionary(file => Path.GetFileName(file)!, File.ReadAllBytes);
        var normal = new FactoryResetConfiguration(normalRoot);
        Check(Refused(() => AfterVerified(normal)), "没有备份不能直接恢复默认值");
        normal.Backup();
        Check(File.Exists(Path.Combine(normal.BackupDirectory, "manifest.json")), "配置重置前创建备份清单");
        foreach (var name in new[] { "settings.json", "procman-rules.json", "procman-background.json", "offline-mode.json", "procman-changes.json" })
            Check(Read(normal.BackupDirectory, name).SequenceEqual(originals[name]!), "原始配置与证据备份字节保持：" + name);
        normal.PauseAutomation();
        var paused = Settings(normalRoot);
        Check(!paused.FrameModeActive && !paused.GamePriorityEnabled && !paused.GameAffinityRuleEnabled && !paused.SingleCcdExcludeCpu0Enabled
            && !paused.DualCcdImmediateEnabled && !paused.DwmRestartOnGameStart && !paused.CloseToTrayEnabled
            && !paused.FrameAutomaticMemoryEnabled, "恢复前停用所有 CPU/帧格自动启动标记");
        Check(paused.GameAffinityRuleMask == ulong.MaxValue && paused.TempSpoofRestorePending && paused.TempSpoofRestorePath == "original-gpu-path",
            "暂停不丢 CPU 掩码、待恢复显卡状态和路径");
        Check(paused.BackgroundPath == @"D:\custom-background.png" && paused.AccentColor == "#123456", "恢复执行前不清空其他偏好");
        AfterVerified(normal);
        var defaults = Settings(normalRoot);
        Check(!defaults.FrameModeActive && !defaults.GamePriorityEnabled && !defaults.FrameAutomaticMemoryEnabled,
            "默认配置没有启用任何自动功能");
        Check(defaults.BackgroundPath == "" && defaults.GameRootOverride == "" && defaults.AccentColor == new AppSettings().AccentColor,
            "外观与目录偏好恢复产品默认值");
        using (var rules = JsonDocument.Parse(Read(normalRoot, "procman-rules.json")))
            Check(rules.RootElement.GetProperty("Rules").GetArrayLength() == 0 && rules.RootElement.GetProperty("SchemaVersion").GetInt32() == 1,
                "规则清空为有效文件，不删除文件让旧版迁移重新导入");
        var background = JsonSerializer.Deserialize<ProcmanBackgroundConfig>(Read(normalRoot, "procman-background.json"))!;
        Check(background.MemoryPressurePercent == 85 && background.ExcludedExecutablePaths.Count == 0
            && background.MemoryMode == ProcmanMemoryModes.Normal && background.MemoryBatchLimit == 5 && background.MemoryCooldownSeconds == 600,
            "后台详细参数与排除名单恢复默认值");
        foreach (var name in new[] { "offline-mode.json", "procman-changes.json", "backups.json", "optimize_backup.json", "unknown-future-state.json" })
            Check(Read(normalRoot, name).SequenceEqual(originals[name]!), "配置重置从不删改恢复或未知证据：" + name);
        Check(File.ReadAllText(Path.Combine(normalRoot, "logs", "original.log")) == "retain original diagnostics", "日志保持原样");
        Check(Read(Path.Combine(normal.BackupDirectory, "after-recovery"), "settings.json").SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(paused)),
            "原设置与恢复后安全配置分别备份");

        var failedRoot = Make("failed"); var failed = new FactoryResetConfiguration(failedRoot);
        failed.Backup(); failed.PauseAutomation();
        var beforeCommit = new[] { "settings.json", "procman-rules.json", "procman-background.json" }.ToDictionary(n => n, n => Read(failedRoot, n));
        failed.BeforeReplaceForTests = name => { if (name == "procman-background.json") throw new IOException("fixture disk failure"); };
        Check(Refused(() => AfterVerified(failed)), "第三项配置写入失败会停止重置");
        foreach (var name in beforeCommit.Keys)
            Check(Read(failedRoot, name).SequenceEqual(beforeCommit[name]), "部分配置重置失败时回退恢复后的安全值：" + name);
        Check(!Settings(failedRoot).FrameModeActive && Settings(failedRoot).TempSpoofRestorePending, "写入失败不会重新启用旧功能或丢失待恢复标记");
        failed.BeforeReplaceForTests = null; AfterVerified(failed);
        Check(Settings(failedRoot).AccentColor == new AppSettings().AccentColor, "原备份保留且配置事务可重试");

        var corruptRoot = Make("corrupt"); File.WriteAllText(Path.Combine(corruptRoot, "settings.json"), "{corrupt");
        var corrupt = new FactoryResetConfiguration(corruptRoot); corrupt.Backup();
        Check(Refused(corrupt.PauseAutomation) && File.ReadAllText(Path.Combine(corruptRoot, "settings.json")) == "{corrupt",
            "损坏设置保留原始文件，不能猜测待恢复选项");
        Check(File.ReadAllText(Path.Combine(corrupt.BackupDirectory, "settings.json")) == "{corrupt", "损坏原始配置也备份为原始字节");
        var missingRoot = Path.Combine(root, "missing"); Directory.CreateDirectory(missingRoot);
        var missing = new FactoryResetConfiguration(missingRoot); missing.Backup(); missing.PauseAutomation(); AfterVerified(missing);
        Check(new[] { "settings.json", "procman-rules.json", "procman-background.json" }.All(n => File.Exists(Path.Combine(missingRoot, n))),
            "首次运行或缺失配置可写入有效默认文件");
        var collisionRoot = Path.Combine(root, "collision"); Directory.CreateDirectory(collisionRoot);
        Directory.CreateDirectory(Path.Combine(collisionRoot, "settings.json"));
        Check(Refused(new FactoryResetConfiguration(collisionRoot).Backup), "同名目录不能作为设置文件覆盖");
        var raceRoot = Make("race"); var raced = new FactoryResetConfiguration(raceRoot); raced.Backup(); raced.PauseAutomation();
        raced.BeforeReplaceForTests = name => { if (name == "procman-background.json") File.WriteAllText(Path.Combine(raceRoot, name), "external changed"); };
        Check(Refused(() => AfterVerified(raced)) && File.ReadAllText(Path.Combine(raceRoot, "procman-background.json")) == "external changed",
            "重置中出现外部修改保留外部文件，不盲目覆盖");
        Check(!Settings(raceRoot).FrameModeActive && Settings(raceRoot).AccentColor == "#123456", "外部修改拒绝后其他已写配置回退");
        Check(!Directory.GetFiles(root, ".factory-reset-*.tmp", SearchOption.AllDirectories).Any(), "所有事务临时文件清理完成");
        foreach (var result in new[] { OperationResult.Fail("fixture restore failure"),
            new OperationResult { Success = true, IsPartial = true }, new OperationResult { Success = true, OutcomeUnknown = true } })
        {
            var blockedRoot = Make("restore-blocked-" + Guid.NewGuid().ToString("N"));
            var blockedReset = new FactoryResetConfiguration(blockedRoot); blockedReset.Backup(); blockedReset.PauseAutomation();
            var before = Read(blockedRoot, "procman-rules.json");
            var caught = false;
            try { await blockedReset.CommitAfterRecoveryAsync(() => Task.FromResult(result)); } catch (InvalidOperationException) { caught = true; }
            Check(caught && Read(blockedRoot, "procman-rules.json").SequenceEqual(before)
                && Settings(blockedRoot).AccentColor == "#123456", "恢复失败、部分或未知结果都不能进入默认配置提交");
        }
        var successfulRoot = Make("restore-complete");
        var successfulReset = new FactoryResetConfiguration(successfulRoot); successfulReset.Backup(); successfulReset.PauseAutomation();
        await successfulReset.CommitAfterRecoveryAsync(() => Task.FromResult(OperationResult.Ok("fixture verified")));
        Check(Settings(successfulRoot).AccentColor == new AppSettings().AccentColor, "恢复阶段确认完成后才允许提交默认配置");
        var guarded = Path.Combine(root, "write-guard.json");
        var unrelated = Path.Combine(root, "unrelated-settings.json");
        AppSettingsStore.Update(guarded, s => s.AccentColor = "#123456");
        using (var first = AppSettingsStore.BlockWritesForReset(guarded))
        {
            using (AppSettingsStore.BlockWritesForReset(guarded))
                Check(Refused(() => AppSettingsStore.Update(guarded, s => s.FrameModeActive = true)), "嵌套恢复门禁阻止旧服务回写开启状态");
            Check(Refused(() => AppSettingsStore.Update(guarded, s => s.FrameModeActive = true)), "释放内层门禁不能越过外层门禁");
            Check(!AppSettingsStore.Read(guarded).FrameModeActive, "拒绝旧回调没有改变已停用配置");
            AppSettingsStore.Update(unrelated, s => s.AccentColor = "#abcdef");
            Check(AppSettingsStore.Read(unrelated).AccentColor == "#abcdef", "配置写入门禁仅针对正在重置的文件");
        }
        AppSettingsStore.Update(guarded, s => s.AccentColor = "#654321");
        Check(AppSettingsStore.Read(guarded).AccentColor == "#654321", "恢复失败释放门禁后可以重试或调整配置");
        await DisplayPreferencesAsync(root, Make, Check, Refused);
        // Test only the saved client endpoint. Same-directory drafts/server files and vendor recovery evidence are not preferences.
        const string endpoint = "ColorWorkshop/endpoint.txt";
        var workshop = Make("workshop-reset");
        var clientDir = Path.Combine(workshop, "ColorWorkshop"); Directory.CreateDirectory(clientDir);
        File.WriteAllText(Path.Combine(workshop, endpoint), "http://127.0.0.1:18742/api/color-workshop/v1/");
        var address = Read(workshop, endpoint);
        string[] kept = ["ColorWorkshop/player.icm", "ColorWorkshop/workshop.sqlite3", "NvidiaColor/recovery.json"];
        foreach (string k in kept) { var p = Path.Combine(workshop, k); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, [0, 5, 42]); }
        var cw = new FactoryResetConfiguration(workshop); cw.Backup(); cw.PauseAutomation();
        Check(Read(cw.BackupDirectory, endpoint).SequenceEqual(address), "工坊地址在重置之前按原字节备份");
        await cw.CommitAfterRecoveryAsync(() => Task.FromResult(OperationResult.Ok("fixture")));
        Check(!File.Exists(Path.Combine(workshop, endpoint)) && kept.All(k => Read(workshop,k).SequenceEqual(new byte[]{0,5,42})), "只清客户端工坊地址，保留方案、数据库与显卡恢复记录");
        Console.WriteLine($"Factory reset configuration checks: {count} passed. All files isolated; no actual user settings or system state changed.");
    }

    private static async Task DisplayPreferencesAsync(string fixtureRoot, Func<string, string> make, Action<bool, string> check, Func<Action, bool> refused)
    {
        const string color = "ColorDisplay/frame-color.json", screen = "ScreenTools/preferences.json";
        string[] options = [color, screen];
        string[] receipts = ["ColorDisplay/SdrCalibration/lease-v1.bin", "ColorDisplay/SdrCalibration/kept-fixture.bin",
            "ColorDisplay/imported-profile.icc", "ScreenTools/resolution-active.json", "ScreenTools/resolution-kept-fixture.json",
            "ScreenTools/session.lock", "ScreenTools/future-format.json"];
        static byte[] Data(string kind) => System.Text.Encoding.UTF8.GetBytes("fixture/" + kind);
        static void Put(string dir, string name, byte[] value)
        { var p = Path.Combine(dir, name); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, value); }
        static bool Has(string dir, string name, byte[] value) => File.Exists(Path.Combine(dir, name)) && File.ReadAllBytes(Path.Combine(dir, name)).SequenceEqual(value);
        static bool Missing(string dir, string name) => !File.Exists(Path.Combine(dir, name));
        var originals = new Dictionary<string, byte[]>
        {
            [color] = Data("opaque, non-parseable serialized color preference"),
            [screen] = "{\"Schema\":1,\"FollowReticle\":true,\"FollowResolution\":true,\"Width\":\"1600\",\"Height\":\"900\"}"u8.ToArray(),
        };
        string WithOptions(string label)
        {
            var dir = make(label);
            foreach (var name in options) Put(dir, name, originals[name]);
            foreach (var name in receipts) Put(dir, name, Data(name));
            return dir;
        }
        var dir = WithOptions("display-opaque");
        var reset = new FactoryResetConfiguration(dir);
        // An exclusively open LUT lease and CCD journal prove the preference transaction does not even open them.
        using (File.Open(Path.Combine(dir, receipts[0]), FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(Path.Combine(dir, receipts[3]), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            reset.Backup(); reset.PauseAutomation();
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(reset.BackupDirectory, "manifest.json")));
            var rows = manifest.RootElement.EnumerateArray().ToDictionary(x => x.GetProperty("File").GetString()!);
            foreach (var name in options)
            {
                check(Has(reset.BackupDirectory, name, originals[name]), "初始显示偏好按原始字节备份：" + name);
                check(rows[name].GetProperty("Exists").GetBoolean() && rows[name].GetProperty("Sha256").GetString()
                    == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(originals[name])), "配置清单带相对路径与实际 SHA：" + name);
                check(Has(dir, name, originals[name]), "暂停自动化不提前清显示偏好：" + name);
            }
            check(receipts.All(n => !rows.ContainsKey(n)), "LUT、CCD、ICC、锁、历史和未知材料不纳入配置清单");
            await reset.CommitAfterRecoveryAsync(() => Task.FromResult(OperationResult.Ok("verified fixture")));
            foreach (var name in options)
            {
                check(Missing(dir, name), "完整恢复后回到偏好缺省（全部联动关闭）：" + name);
                check(Has(Path.Combine(reset.BackupDirectory, "after-recovery"), name, originals[name]), "提交前备份保留相对目录和原始配置：" + name);
            }
        }
        foreach (var name in receipts) check(Has(dir, name, Data(name)), "非偏好文件逐字节保留：" + name);

        var absent = make("display-absent"); var a = new FactoryResetConfiguration(absent); a.Backup(); a.PauseAutomation();
        await a.CommitAfterRecoveryAsync(() => Task.FromResult(OperationResult.Ok("verified")));
        foreach (var basis in new[] { absent, a.BackupDirectory, Path.Combine(a.BackupDirectory,"after-recovery") })
            check(!Directory.Exists(Path.Combine(basis,"ColorDisplay")) && !Directory.Exists(Path.Combine(basis,"ScreenTools")), "缺省偏好不为配置或备份新建空目录：" + basis);

        foreach (var outcome in new[] { OperationResult.Fail("failed"),new OperationResult { Success=true,IsPartial=true },new OperationResult { Success=true,OutcomeUnknown=true },new OperationResult { Success=true,IsSkipped=true } })
        {
            var blocked = WithOptions("display-blocked-" + Guid.NewGuid().ToString("N")); var tx = new FactoryResetConfiguration(blocked);
            tx.Backup(); tx.PauseAutomation(); var failed = false;
            try { await tx.CommitAfterRecoveryAsync(() => Task.FromResult(outcome)); } catch (InvalidOperationException) { failed = true; }
            check(failed && options.All(n => Has(blocked,n,originals[n])), "恢复失败、部分或结果未知均保留两份开启偏好");
        }
        foreach (var name in options)
        {
            var mixed = make("single-" + name.Split('/')[0]); Put(mixed,name,originals[name]); var tx=new FactoryResetConfiguration(mixed);
            tx.Backup(); tx.PauseAutomation(); await tx.CommitAfterRecoveryAsync(() => Task.FromResult(OperationResult.Ok("verified")));
            var other=options.Single(n=>n!=name); check(Missing(mixed,name) && !Directory.Exists(Path.Combine(mixed,other.Split('/')[0]))
               && !Directory.Exists(Path.Combine(tx.BackupDirectory,other.Split('/')[0])), "单独一种偏好存在时不制造另一种配置或备份目录："+name);
        }
        var recoveryChange=WithOptions("display-changed-during-recovery"); var tc=new FactoryResetConfiguration(recoveryChange);tc.Backup();tc.PauseAutomation();var refusedRecoveryChange=false;
        try { await tc.CommitAfterRecoveryAsync(()=> {Put(recoveryChange,screen,Data("external edit during handover"));return Task.FromResult(OperationResult.Ok("verified"));}); }
        catch(IOException){refusedRecoveryChange=true;}
        check(refusedRecoveryChange && Has(recoveryChange,screen,Data("external edit during handover")) && Has(recoveryChange,color,originals[color]),"显示偏好在备份后、恢复回调内变化时，事务不把新内容当作可清除的基线");

        foreach (var race in new[] { "ordinary-failure", "replace-last", "replace-first", "appear-last" })
        {
            var d=WithOptions("display-"+race);if(race=="appear-last") File.Delete(Path.Combine(d,screen));var tx=new FactoryResetConfiguration(d);tx.Backup();tx.PauseAutomation();
            var pre = new[]{"settings.json","procman-rules.json","procman-background.json"}.ToDictionary(n=>n,n=>File.ReadAllBytes(Path.Combine(d,n)));
            tx.BeforeReplaceForTests = n => {
                if(n!=screen) return;
                if(race=="ordinary-failure")throw new IOException("fixture failure in second P4 preference");
                if(race=="replace-last"||race=="appear-last")Put(d,screen,Data("new external prefs"));
                if(race=="replace-first")Put(d,color,Data("replacement after removal"));
            };
            check(refused(() => AfterVerified(tx)),"逐项事务拒绝并回退："+race);
            check(pre.All(p=>Has(d,p.Key,p.Value)),"三项既有配置回退至恢复后状态："+race);
            check(Has(d,color,race=="replace-first"?Data("replacement after removal"):originals[color]),"此前已移除偏好逐项复原，外部重建不覆盖："+race);
            check(Has(d,screen,race is "replace-last" or "appear-last"?Data("new external prefs"):originals[screen]),"较晚偏好与其外部值保持："+race);
            check(receipts.All(n=>Has(d,n,Data(n))),"回退不读取或改写显示恢复记录："+race);
        }
        var conflicting=make("display-parent-file");Put(conflicting,"ColorDisplay",Data("not a directory"));
        check(refused(new FactoryResetConfiguration(conflicting).Backup)&&Has(conflicting,"ColorDisplay",Data("not a directory")),"普通文件占用偏好父目录会停止，无覆盖");
        var links = make("display-linked-parent");
        var outside = Path.Combine(fixtureRoot, "display-external-sentinel");
        Directory.CreateDirectory(outside); Put(outside, "frame-color.json", Data("outside")); Put(outside, "preferences.json", Data("outside"));
        static void Link(string link, string target)
        {
            if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
            // Junctions work without enabling developer mode or the user's symlink privilege. Both paths
            // are generated under our unique temp fixture, not CLI/user input or an external location.
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
            };
            using var helper = System.Diagnostics.Process.Start(start) ?? throw new IOException("未能建立测试联接目录");
            if (!helper.WaitForExit(10000) || helper.ExitCode != 0 || !File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("临时 NTFS 联接夹具未就绪，测试未通过");
        }
        Link(Path.Combine(links,"ColorDisplay"), outside);
        check(refused(new FactoryResetConfiguration(links).Backup) && Has(outside,"frame-color.json",Data("outside")),"真实重解析父目录在读取备份前拒绝，外部普通文件保持");
        var linkedBackup=WithOptions("display-backup-link");Link(Path.Combine(linkedBackup,"factory-reset-backups"),outside);
        check(refused(new FactoryResetConfiguration(linkedBackup).Backup) && Directory.GetFileSystemEntries(outside).Length==2,"备份父目录联接拒绝，不向外部写入备份");
        var swapped=WithOptions("display-parent-swap");var sw=new FactoryResetConfiguration(swapped);sw.Backup();sw.PauseAutomation();
        var sourceParent=Path.Combine(swapped,"ScreenTools");var movedParent=Path.Combine(swapped,"original-screen-fixture");
        sw.BeforeReplaceForTests=n=>{if(n!=screen)return;Directory.Move(sourceParent,movedParent);Link(sourceParent,outside);};
        check(refused(()=>AfterVerified(sw)) && Has(outside,"preferences.json",Data("outside")) && Has(movedParent,"preferences.json",originals[screen])
            && Has(swapped,color,originals[color]),"写入期间父目录被换为联接，拒绝外部路径且回退先前偏好");
        var afterLink=WithOptions("display-after-link");var txLink=new FactoryResetConfiguration(afterLink);txLink.Backup();txLink.PauseAutomation();
        Link(Path.Combine(txLink.BackupDirectory,"after-recovery"),outside);
        check(refused(()=>AfterVerified(txLink)) && Directory.GetFileSystemEntries(outside).Length==2 && options.All(n=>Has(afterLink,n,originals[n])),"恢复后快照目录被换为联接，配置与外部哨兵均原样保留");
    }
}
