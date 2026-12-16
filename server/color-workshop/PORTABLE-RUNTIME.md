# Windows x64 私有运行时说明

便携版的 `runtime/` 是未经修改的 **Python Software Foundation 官方 CPython 3.14.10 Windows embeddable package (64-bit)**；系统和 Linux 源码版不需要这份目录。解释器只供本工坊使用，不安装到系统，不改 PATH。完整保留原包 37 份文件（含 `runtime/LICENSE.txt`、各动态库和原始隔离路径配置）；其许可证和第三方通知以该原件为准。工坊本身不需要安装 pip 包或启用用户 site-packages。此包不是 NVIDIA 或 Windows 驱动。

* [PSF 官方发布页及 SHA-256](https://www.python.org/downloads/release/python-31410/)
* [原始 64 位 embeddable ZIP](https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip)
* ZIP：12,619,664 字节；SHA-256 `90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159`。
* 本次核验原 ZIP 的 SHA-256、全部解包字节及 `python.exe` 的 Authenticode（Valid，Python Software Foundation）；解释器报告 `3.14.10`，SQLite `3.50.4`。这是文件来源/完整性核对，并非公共服务器运行状态证明。

只有重新构建独立服务包时才需要下载；日常双击不会下载运行时。校验上游文件方法示例：

```powershell
(Get-FileHash .\python-3.14.10-embed-amd64.zip -Algorithm SHA256).Hash
Get-AuthenticodeSignature .\runtime\python.exe | Select-Object Status,SignerCertificate
.\runtime\python.exe -I -B -c "import sys,sqlite3; print(sys.version); print(sqlite3.sqlite_version)"
```

更新运行时请使用官方仍受支持的同架构发行件，核对新版本官方摘要/签名，在**新目录**带工坊和备份恢复副本验证后再切换。不要混用不同版本的 DLL，也不要把测试数据库、私钥或网络配置放到运行时目录。nginx/systemd 是独立部署组件，此便携运行时未捆绑它们。
