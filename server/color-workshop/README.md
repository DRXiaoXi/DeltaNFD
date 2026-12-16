# 自建颜色方案工坊 · v1

独立的 ICC、ICM、NVIDIA 便携 JSON 交换服务。每份投稿含文件、公开标题，以及新版客户端可选的单稿撤回凭证摘要；不登记账号或设备。新实例为空；目录确实来自这一实例的 SQLite，并非软件内的本地素材库。没有账号、远程管理员接口、通用密钥或自动应用色彩的动作。**同一台机器上的回环测试不等于多人公网部署；要让不同电脑互相取用，应让它们连接同一自建 HTTPS 地址。** 分享码在各实例之间不通用。本目录与现有软件更新、反馈服务独立，不需要也不读取它们的配置、凭证或数据。

## 先选用途

| 我想做什么 | 怎样启动 | 新投稿 |
|---|---|---|
| Windows x64，先在自己电脑试用 | 保持目录完整，双击 `start-personal.cmd`；软件的工坊选择「使用本机工坊」后刷新 | 验证通过立即上架，只监听 `127.0.0.1:18742` |
| 少数朋友／社区在不同电脑交换 | 自己的服务器运行下面的 Linux 服务，独立 HTTPS 域名反代；每台电脑在工坊内选择相同基址 | 默认待审核，管理员在服务器本机执行 `publish` |

本机地址为 `http://127.0.0.1:18742/api/color-workshop/v1/`。双击既不安装服务，也不配置开机启动或防火墙。窗口保持打开，Ctrl+C 结束；再次启动仍读原数据库。个人数据在 `%LOCALAPPDATA%\DeltaNFD-ColorWorkshop\instance`，与安装目录、客户端偏好分开。回环监听不是用户身份验证：共享电脑上的其他本机进程也可能连接同一端口；不要把即时模式用于多用户主机。端口占用时只报错，不结束占用者。为避免双监听，这版服务不复用固定端口：即使旧进程已退出、已无监听，旧 TCP 连接的 `TIME_WAIT` 也可能让同端口短时出现 `EADDRINUSE`（地址已在使用）。确认实际监听者和旧 PID；没有占用者时让 systemd 按 `RestartSec` 重试，或在维护窗口等系统释放端口，通常约一分钟、具体依平台与连接而异。不要因此强杀其它进程或全局调整 TCP 参数。

**运行环境**：Windows x64 便携交付使用相邻 `runtime/` 的官方 CPython，无需安装 Python/pip；只复制源码时需要 Python 3.10 或更新版本（包含 `sqlite3`、`unicodedata` 等标准库）。Linux 建议使用发行版仍支持的 Python 3.11+。无需 pip、云数据库、GPU 或显示器。数据目录须是服务账号独占、位于本机 NTFS/ext4 等支持 SQLite 锁和硬链接的文件系统；不要使用网络盘、FAT、同步盘、共享写目录或公开静态资源目录。空目录才能初始化；管理员命令不会按错路径自动创建实例。

## Windows 手动启动和审核

PowerShell 在本目录执行，`--data-dir` 一律在子命令前面。源码版可将 `& $Python` 换成 `py -3`。下面不用即时模式时两个独立客户端可测试先审后上架：

```powershell
$Python = (Resolve-Path .\runtime\python.exe).Path
$Data = Join-Path $env:LOCALAPPDATA 'DeltaNFD-ColorWorkshop\instance'
& $Python -I -B .\workshop.py --data-dir $Data serve --port 18742
# 需要个人即时模式时，改为 serve --port 18742 --publish-immediately
```

另开一个 PowerShell，进入本目录并设置相同 `$Data`、`$Python`：

```powershell
& $Python -I -B .\workshop.py --data-dir $Data list --state pending
$Id = '把这一项真实的32位小写十六进制分享码填在这里'
& $Python -I -B .\workshop.py --data-dir $Data review $Id
# 可选，本地人工查看原文件（使用新的文件名/与 kind 匹配的后缀，不覆盖旧文件）：
& $Python -I -B .\workshop.py --data-dir $Data export $Id .\review-copy.icc
& $Python -I -B .\workshop.py --data-dir $Data publish $Id
& $Python -I -B .\workshop.py --data-dir $Data unpublish $Id
```

`review` 核对元数据、原字节长度、SHA-256、文件结构。`publish` 会在写事务内重新核验；`unpublish` 将可见项改回 `pending`，保留内容和分享码，后续列表、按码查询及下载均不再返回它。已经下载的副本不受影响，已开始的下载也可能完成。`list --state all --limit 20 --offset 0` 查看所有；`discard <id>` 仅能永久移除待审项，先备份。切换即时模式只影响后续投稿，不自动通过过去的待审项。未通过格式验证的文件从不进待审库。

## Linux + systemd + nginx

以下仅在**你决定部署的新主机或隔离位置**手动执行。后端固定 IPv4 回环，不提供对外明文监听选项。部署前准备自己的 DNS、有效的 HTTPS 证书与私钥。没有 nginx/sudo 时也可运行纯本机 HTTP：

```sh
python3 -I -B ./workshop.py --data-dir "$HOME/color-workshop-data" serve --port 18742
```

systemd 示例（按发行版调整系统账户的 `nologin` 路径）：

```sh
sudo useradd --system --no-create-home --shell /usr/sbin/nologin color-workshop # 已存在专用账户则略过
sudo install -d -m 0755 /opt/color-workshop
sudo install -m 0644 workshop.py workshop_http.py storage.py validation.py /opt/color-workshop/
sudo install -m 0644 deploy/color-workshop.service /etc/systemd/system/color-workshop.service
sudo systemctl daemon-reload
sudo systemctl enable --now color-workshop
curl --fail --silent --show-error 'http://127.0.0.1:18742/api/color-workshop/v1/presets?limit=1'
```

新库应返回 `{"items":[],"nextOffset":null}`。新服务以独立非特权账号运行，`StateDirectory=color-workshop` 由 systemd 创建，实例数据在 `/var/lib/color-workshop/active`。管理员可从服务器登录终端操作：

```sh
cw() { sudo -u color-workshop /usr/bin/python3 -I -B /opt/color-workshop/workshop.py --data-dir /var/lib/color-workshop/active "$@"; }
cw list --state pending
cw review "$ID"          # ID=本次投稿回执内的真实分享码
cw publish "$ID"
cw unpublish "$ID"
```

`deploy/color-workshop.nginx.conf` 是**新增独立 HTTPS 虚拟主机**的 `http {}` 上下文示例：先改 `workshop.example.invalid` 和两条证书路径，使用仅属本工坊的域名。不要原样替换现有站点、默认站点、更新或反馈配置。若复用一个现有 HTTPS 域名，备份已有配置，只由站点管理员合并限流区和精确的工坊 `location`，保留原有路由；不要复制示例的兜底 `location /`。上游 `Host` 固定为 `127.0.0.1:18742`，如改内部端口同时改 systemd、`proxy_pass` 和此 `Host`。代理仅转发大小、类型、工坊标题以及 `X-Workshop-Withdraw-Hash`、`X-Workshop-Withdraw-Key`。这两个新头需同时加入原有白名单，回执中的摘要响应头也须原样传给客户端；严禁在 nginx、CDN、调试代理或跟踪系统记录它们。保留完整路径和原始查询串（尤其 `owner=1`），关闭工坊缓存、调试请求日志与 POST 自动重放，不传 Cookie/Authorization/转发 IP。示例使用明确的文件长度，拒用分块上传。

```sh
sudo nginx -t                           # 使用改好域名和证书后的配置
sudo systemctl reload nginx              # 只在上一步成功、确认配置后执行
curl --fail 'https://你的工坊域名/api/color-workshop/v1/presets?limit=1'
```

设置正确后甲上传、管理员上架，乙在同一 HTTPS 基址刷新或输入分享码，比较下载的 SHA-256；导入草稿、应用到显示器仍由用户分别决定。按自己的证书续期流程测试 reload。服务不使用 ACME、不开公网测试、不分发 TLS 私钥。若不希望向所有可访问者开放，先在网络层限制到受信私网/VPN；客户端协议不含账户登录或站点管理权，即时模式不用于公共服务。

## 备份、升级、回滚

数据库元数据与不可变 BLOB 在同一 SQLite 事务内提交（DELETE 回滚日志，`synchronous=FULL`）。不要在运行时复制数据库与旁边临时日志当作一致快照。**备份在源实例在线时可用，恢复只写全新的目录，绝不覆盖在用的库。** 每个快照包含原字节/标题，应按私有数据保管。确保备份目录预先存在且仅管理员/服务账号可读写。

```sh
sudo install -d -m 0700 -o color-workshop -g color-workshop /srv/color-workshop-backups
snap=/srv/color-workshop-backups/workshop-$(date +%Y%m%d-%H%M%S).sqlite3
cw backup "$snap"                      # 使用 SQLite online backup，再逐项验结构/哈希
cw verify                              # 只读核验当前库
restored=/var/lib/color-workshop/restored-$(date +%Y%m%d-%H%M%S)
sudo -u color-workshop /usr/bin/python3 -I -B /opt/color-workshop/workshop.py --data-dir "$restored" restore "$snap"
sudo -u color-workshop /usr/bin/python3 -I -B /opt/color-workshop/workshop.py --data-dir "$restored" verify
```

回滚切换：先验证恢复库，在维护窗口停止原服务；保留原程序目录和原库，使用 `systemctl edit color-workshop` 的 `[Service]` 段，先空行 `ExecStart=` 清除旧指令，再填完整 `ExecStart=/usr/bin/python3 -I -B /opt/color-workshop/workshop.py --data-dir /var/lib/color-workshop/restored-实际时间 serve --port 18742`。`daemon-reload` 后启动，只读验证列表和已知分享码/哈希，再开放反代。要撤销切换，恢复原 ExecStart、重载并启动；切换后产生的新投稿不会自动合并。升级前先备份，用新程序、恢复副本、不同回环端口验证再切换；遇到未知数据库版本、错误应用标识或不符的归属表结构将停止，不猜测或清空旧库。

**从数据库 v1 升到 v2（HTTP 基址仍为 v1）**：先在反代暂停新写请求，并让上一版请求结束、停服务，使用旧代码 `backup` 和 `verify`，保留只读原发布和私有快照。用**新版四个 Python 文件**对恢复到新私有目录的 v1 快照执行 `workshop.py --data-dir <恢复目录> serve --port <空闲回环端口>`。`serve` 在发送 ready/处理请求前，以同一 SQLite 写事务创建空的 `owner_receipts` 表并将 `user_version` 置为 2，既有 BLOB、标题、状态、分享码完全不改，旧稿不发权属。关联只在**新投稿的同一事务**与该稿一起创建。只读 `verify`、`backup`、`restore` 都保持快照原版本，不自动迁移。新版启动器、HTTP、存储和验证器应分别核 SHA 后**成组切换**。切换前核验 `GET capabilities`、严格模式丢头收到 400 且未入库、审核/下载/回执/撤回，检查旧条目与其它站点路由不变。不要在已对外写入之后再切向已落后的测试快照。

**回退决策**：旧 `storage.py` 不认识 v2，禁止手改 `user_version` 或从库里删归属表来强行启动。未产生新写入/撤回时，可停服后用完整旧代码和切换前已验 v1 快照（恢复到新目录）；所有旧原件和分享码保留。如果 v2 已经收到任何新投稿、审核或撤回，**不得还原旧快照覆盖这些操作**（尤其不要让已撤投稿重新上线）。紧急收缩功能而保留最新数据，可在维护窗口选择已验的“旧 `workshop.py` + 旧 `workshop_http.py` + **新 `storage.py` + 当前 `validation.py`**”组合，继续使用原 v2 库：只提供旧读/投稿/审核协议；旧客户端投稿没有所有者凭证，新客户端要求 `owner=1` 会被 400，不会静默生成不可撤稿。此时已有摘要仍然保存，撤回/找回路由临时 404；恢复完整新版后可原凭证操作。谨慎做法是该期间仅开放原来的 GET，保留 v2 快照、待恢复后再开写。恢复旧快照可能使快照时存在的已撤稿再现；除隔离演练外，务必先对账，不要公开恢复历史快照。`backup`/`verify` 核验底层表、外键、内容和结构；数据删除释放逻辑配额，历史备份/已下载副本或已开始的传输不会被追溯清除。

Windows 对应操作（对程序无写权限时将备份放在自己的私有目录；不要放进运行时目录）：

```powershell
$Backup = Join-Path $env:LOCALAPPDATA ('DeltaNFD-ColorWorkshop\backup-' + (Get-Date -Format yyyyMMdd-HHmmss) + '.sqlite3')
& $Python -I -B .\workshop.py --data-dir $Data backup $Backup
$Recovered = Join-Path $env:LOCALAPPDATA ('DeltaNFD-ColorWorkshop\restored-' + (Get-Date -Format yyyyMMdd-HHmmss))
& $Python -I -B .\workshop.py --data-dir $Recovered restore $Backup
& $Python -I -B .\workshop.py --data-dir $Recovered verify
# 验证后在旧服务控制台按 Ctrl+C；使用新的路径启动，旧库仍保留。
& $Python -I -B .\workshop.py --data-dir $Recovered serve --publish-immediately
```

## HTTP 合同

基址尾部 `/api/color-workshop/v1/`。不重定向、不提供文件系统/通用代理/账户/远程审核路由；客户端无需发送账号、显示器编号、路径或设备信息。ICC 自带的标签可能含厂商、型号或描述；上传前应自行确认文件内容适合共享。标题作为不可信纯文本，永不作为文件路径。

| 请求（相对基址） | 返回 |
|---|---|
| `GET presets?offset=0&limit=20`；可加 `kind=icc`/`icm`/`nvidia` | `200 {"items":[...],"nextOffset":整数或null}`；按最近投稿优先，仅已上架。limit 1..100；更新期间按偏移翻页可能重复/跳过，刷新从 0 开始。 |
| `GET presets/<id>` | 当前已上架元数据；未知、待审与下架均 404。 |
| `GET presets/<id>/content` | `application/octet-stream`，原始完整字节；每次取用核对存储哈希。 |
| `GET capabilities` | `200 {"ownerWithdrawal":1,"ownerReceipt":1}`，不含条目或私有信息。旧实例为 404；网络错误不表示此实例支持。 |
| `POST presets?kind=<kind>` | 旧式投稿：原字节、明确 `Content-Length`、`Content-Type: application/octet-stream` 和 `X-Workshop-Title: <UTF-8的无填充base64url>`。标题去两端空白后为 1..64 个 Unicode 标量，无控制字符。无凭证头则保持匿名不可自助撤回，202 待审 / 201 即时上架，JSON 为原七字段。兼容过渡实现：如有**有效**摘要头，注册单稿凭证并在响应头回显；新版客户端始终使用下一行。 |
| `POST presets?kind=<kind>&owner=1` | 新版可撤稿路径。必须再有 `X-Workshop-Withdraw-Hash: <64位小写hex>`；缺失、非法或重复摘要头请求为 400 且不创建条目；旧服务会因未知参数 400。只在内容、配额和凭证一起成功提交后，201/202 响应的同名头确认该摘要。仍使用原七字段 JSON；同一在用摘要重复投稿 409，不改变任何稿、不返回其分享码。 |
| `POST presets/owner-receipt` | 凭**原密钥**私下找回本人这一稿的回执（可含待审稿）。无查询，`Content-Length: 0`，`X-Workshop-Withdraw-Key: <原32字节的小写64位hex>`；成功 200 原七字段元数据及 `X-Workshop-Withdraw-Hash` 摘要响应头。供原投稿回执丢失时单独核对，非重新投稿。 |
| `POST presets/<id>/withdraw` | 同一空体和密钥头，仅匹配本稿。待审和已上架都可永久撤回；成功为 200 `{"id":"<id>","withdrawn":true}`，释放本稿配额，同时删除原件行和对应摘要。无账号、批量删除、公开认领或 HTTP 管理接口。 |

**凭证约束**：客户端为每份新投稿用密码学随机发生器产生独立的 32 字节，不使用标题/设备码/文件指纹或公开分享码；对**这 32 个原始字节**算 SHA-256，以 64 位小写 hex 作承诺。原密钥仅保存在投稿者本地私有存储。上传时不发密钥，服务器只在数据库存 32 字节摘要，不持久化或回显明文密钥；公开元数据、目录、下载内容头、普通 CLI `list/review` 都不公开摘要。只在用户核对/撤回时，在同一原 HTTPS 工坊（本机可回环 HTTP）的私有请求头发送密钥，禁止跨域转发/跳转、查询串、请求正文、日志或截图传密钥。客户端只有同时核对状态、原字段、来源和摘要回显才应确认本机撤回权；服务支持检查失败不自动降级上传。分享码不是密钥，不能凭它或原文件重新认领。

密钥不对/没有密钥、旧匿名稿、无此稿、已撤/管理员已删均返回同样的 `404 {"error":"not found"}`，不暴露是否存在。网络超时保留本地回执，不自动重传文件或宣告撤回；可由本人主动用 `owner-receipt` 核对尚存条目。404 **不是**之前撤回成功的证明；只有严格匹配本稿的 200 `{id,withdrawn:true}` 是本次完成确认。

元数据固定为 `id,title,kind,sha256,size,createdUtc,state`；ID 为随机 32 位小写十六进制，与文件名、IP 和设备信息无关；按码取用也核验状态。`sha256` 为实际原字节的小写 64 位 SHA-256。`state` 为 `pending` 或 `published`；默认新实例/服务为待审，不会把已有相同内容错认成同一投稿；同一实例内每项独立审核。来自应用的错误为非 2xx `{"error":"..."}`；代理或网络层可能更早以非 JSON 错误结束请求。

* ICC/ICM 最大 4 MiB：普通可编辑 SDR 分支只接收可逆 RGB 矩阵/有效单调 TRC，D50 XYZ PCS；不把普通 LUT/HDR 配置当成可编辑 SDR。独立的 Windows MHC2 原件分支允许 ICC v2/v4、RGB 显示器、XYZ/Lab PCS、合法 ST.2086 主色/亮度元数据、带符号非对角矩阵、单独为 0 的通道偏移以及合法附属 LUT 等。两路都核对目录、边界、部分重叠、v4 非零 Profile ID 等；只存取原件而不执行变换、写显示设置或重建缺失表。不承诺文件匿名，亦不保证某台显示器/系统采用原件。工坊不修改应用本地编辑器的 16 MiB 限制。
* NVIDIA 最大 16 KiB：严格 UTF-8 JSON（无 BOM），格式 `deltanfd.nvidia-color`，整数版本 `1`，`name` 同标题范围，`channels` 仅 red/green/blue；每通道 `brightness`/`contrast` 为整数 0..100，`gamma` 为十进制数 0.30..2.80；`digitalVibrance` 整数 0..100、`hue` 整数 0..359。拒收缺项、额外/重复字段、非有限数、路径/命令等扩展结构。NVIDIA 稿与 ICC 标签/色域描述并非同一格式。

## 容量和故障排查

| 默认限制 | 如何调整/处理 |
|---|---|
| 4,096 项、有效载荷合计 256 MiB，待审和上架都计数 | `serve --max-entries 4096 --max-bytes 268435456`；单写事务内核对，满时 507。先备份、下架、确认 `discard`；不会自动踢掉老条目。SQLite 可重用空闲页，删条目不保证立刻缩小文件。 |
| 8 个在途请求，每连接最长 30 秒、连续空闲最长 10 秒 | `--workers 8 --deadline 30`；过载 503。另限 16 KiB 请求头总长、4 KiB 单行、48 头、单连接一个请求，拒绝重复 Content-Length、压缩或分块体。 |
| 全实例 240 连接/分钟、12 次上传校验/分钟、独立 60 次凭证核对+撤回/分钟（令牌桶） | `--requests-per-minute 240 --uploads-per-minute 12 --owner-requests-per-minute 60`。所有连接共用总预算，私有请求不消耗上传预算。nginx 示例另以 TCP 来源分别限制投稿 6 次/分钟、核对和撤回合计 30 次/分钟（允许小幅突发）；代理前再有 CDN 时应单独配置可信来源，别信任任意 XFF。429 后稍后再试。 |
| SQLite 物理页数另设上限；正常还需日志/代理及备份空间 | 配额是内容上限，不是整块磁盘配额。预留 SQLite 页和索引、瞬时回滚日志、nginx body temp、并发上传、另存快照的空间；公网建议使用专用卷或 OS 磁盘配额及空间告警。文件库/备份不要置于站点根目录。 |

413=超过该类型大小；415=上传类型/编码错误；422=文件内容不受支持或损坏；404=没有上架或不是本实例的分享码；500=本机存储/哈希异常，不发送可疑字节，用 `verify` 和干净快照核对。端口、域名、证书、权限或反代问题应先分开核对回环和 HTTPS。应用不自动安装服务、不上传现有用户配置、不向任何生产站点部署。公共使用请及时更新受支持的 Python/nginx，并定期演练恢复。
