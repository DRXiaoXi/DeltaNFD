# 低占用模式：完整界面确认与偏好隔离测试

从 `DeltaNFD.sln` 所在目录运行。将 `$out` 指向专用的本地测试目录；其中会保留每次运行的新夹具及最近一份结果。无需启动产品或连接后端。

```powershell
$out = 'D:\Temp\DeltaNFD-LowFrameUiChecks'
dotnet build tools/LowFrameUiChecks/LowFrameUiChecks.csproj -c Release --artifacts-path "$out/artifacts"
dotnet "$out/artifacts/bin/LowFrameUiChecks/release/LowFrameUiChecks.dll" (Get-Location).Path $out
```

测试直接编译生产的 `FrameModeFlow`、`LowFramePreference`（含服务内保存门禁）、`BackendOperationGate`、`BackendEvidenceFiles` 和 `AppDataPaths`。在读取数据前安装带独立标记的临时根；未知格式、文件锁、并发读写、陈旧代次和原子回读都用真实私有文件。旁边的非 JSON 哨兵用于验证未改写其他设置。

对话框答复、帧格/显示/风险回执、配置摘要及主窗口交接是进程内替身。覆盖普通开启、真实服务/适配器隔离、显式选择但未开启、主动取消、按规定回读、在途换页、旧记录、确认过程中选项或配置改变、拒入无降级、成功单次提交与旧窗口防重入。另有生产 XAML 结构和既有 UI 密度检查；这些不是桌面实绘、硬件或产品兼容性测试。
