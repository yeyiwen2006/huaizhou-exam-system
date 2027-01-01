# 只有一台服务器时怎样安装

Linux 单机的数据库和系统服务安装见 [Linux 部署说明](../../deploy/server/linux.md)。本文的考务、学生电脑和考前演练步骤也适用于 Linux 服务器。

本文供单机部署使用。学校准备了两台服务器时，请按包内的《部署指南》配置两台机器，出故障时打开《故障排查》。

学校的一台 Windows 服务器保存试题、答卷和成绩。你自己的考务端、其他考务端和机房学生电脑，都连这台服务器。考试可以在校内局域网完成，无需公网域名。本指南用 `192.168.10.20` 和 `exam.campus.example` 举例，部署时换成学校分配的固定 IP 或校内域名。选择一个证书覆盖、办公网和机房网都能访问的地址。

## 1. 每台电脑拿哪个包

| 放在哪台电脑 | 解压哪个文件 | 启动方式 |
| --- | --- | --- |
| 学校的 Windows x64 服务器 | `Exam.server-win-x64.zip` → `C:\Exam\Server` | 管理员配置 PostgreSQL 和两个 Windows 服务 |
| 你自己及其他考务人员的 Windows x64 电脑 | `Exam.admin-win-x64.zip` → `C:\Exam\Admin` | 双击 `启动考务端.cmd` |
| 机房学生电脑，Windows 10 版本 2004 及以上或 Windows 11，x64 | `Exam.student-win-x64.zip` → `C:\Exam\Student` | 用参加考试的 Windows 用户双击 `启动学生端.cmd` |

完整解压对应的 ZIP，保留里面的目录结构。若要自己从源码生成，在装有项目指定 .NET SDK（版本见 `global.json`）和 PowerShell 7 的构建电脑上双击 `生成部署包.cmd`，从 `artifacts\deployment\日期时间` 取三个包。可以在能联网的电脑上打包，再带到学校。包内自带 .NET 运行时。需要现场编译 TeX 试题的考务端另装 XeLaTeX，学生端无需装 TeX、数据库或 Office。

## 2. 定好地址、端口和证书

| 从哪里连 | 连到哪里 | 学校网络需要放行什么 |
| --- | --- | --- |
| 考务端、机房学生电脑 | 业务服务 `https://exam.campus.example/` | 到服务器 TCP 443。开考通知使用同一端口的 WebSocket |
| 考务端 | 管理服务 `https://exam.campus.example:9443/` | 从指定考务端或考务网段到服务器 TCP 9443。学生端用不到它 |
| 学生端 | 各台已登录的考务端 | 仅在考试局域网内放行到考务端的 TCP 19741，用于直传答案 |
| 服务器上的业务和管理程序 | 同机的 PostgreSQL 18 | 通常连本机 5432，考务端和学生端都无需直连数据库 |

服务器监听实际网卡 IP 或 `0.0.0.0`。客户端填写固定 IP 或域名。`0.0.0.0` 是监听设置，`localhost` 和 `127.0.0.1` 在机房电脑上都指向学生端所在的电脑。办公网和机房网若分属不同 VLAN，请让网管按上表放行跨网段访问。自定义业务端口时，客户端写完整地址，例如 `https://exam.campus.example:8443`。

请网管签发覆盖实际地址的 HTTPS 证书。用域名连接，证书的“使用者可选名称”（SAN）就要列出域名，用 IP 连接则要列出该 IP。学校使用内部 CA 时，可通过学校策略把根证书和必要的中间证书分发到服务器、考务端和学生端。客户端只需公开的信任证书，带私钥的 PFX 留在服务器。

## 3. 在服务器上做首次安装

**准备数据库和存储。** 安装 PostgreSQL 18，令其 Windows 服务随系统启动。由数据库管理员新建专用登录角色和由它拥有的空库，例如 `exam_app` 和 `school_exam`。两个宿主的 `ConnectionStrings:Exam` 都指向这个库，格式如 `Host=127.0.0.1;Port=5432;Database=school_exam;Username=exam_app;Password=实际口令`。运行角色需有迁移时建表、业务读写及执行 `pg_control_system()`、`pg_control_checkpoint()` 的权限。保留 `fsync=on`、`full_page_writes=on`、`synchronous_commit=local` 和空的 `synchronous_standby_names`。管理服务用 `pg_basebackup` 做物理备份，它使用的数据库角色还要有复制权限，并由 `pg_hba.conf` 允许本机复制连接。具体设置见服务器包内 `deploy\postgresql\README.md`。[PostgreSQL 18 物理备份说明](https://www.postgresql.org/docs/18/app-pgbasebackup.html)

程序放在 `C:\Exam\Server`。另建专用目录保存配置、考试数据、加密资源、确认记录和备份，例如 `C:\Exam\configuration`、`C:\Exam\data`、`C:\Exam\resources`、`C:\Exam\confirmation`、`C:\Exam\backups`。给运行 Windows 服务的账户授予“作为服务登录”权限，以及访问证书私钥、读写相应数据目录的权限。Windows 服务账户用于启动程序，数据库角色用于访问 PostgreSQL，考务人员另外在考务端注册自己的账号。

**填写配置。** 下表的相对路径都从 `C:\Exam\Server` 算起。先复制三个基础模板，再把单机模板中相应的配置节合并进去。程序不会自动读取 `samples` 下的示例。

| 模板 | 保存位置与用途 |
| --- | --- |
| `samples\service-management\appsettings.business.example.json` | `Exam.Server\appsettings.json`。填写业务服务名、服务器和节点标识、数据库连接与业务 HTTPS 证书 |
| `samples\service-management\appsettings.management.example.json` | `Exam.Management\appsettings.json`。填写管理服务名、要控制的业务服务名、证书、业务就绪地址、备份及日志目录 |
| `samples\service-management\service-configuration.example.json` | 例如 `C:\Exam\configuration\service.json`。填写同一组 `serverId`、`nodeId`，以及 `bindAddress`、`httpsPort` 和 `dataDirectory`。单台服务器可将 `highAvailabilityEnabled` 设为 `false`。两个宿主的 `Management:ServiceConfigurationPath` 都指向这个文件 |
| `samples\service-management\appsettings.single-node.example.json` | 将身份、数据库、`HighAvailability` 和 `Confirmation` 等相关节填入两个宿主。业务端还要填 `StudentFailover:Nodes`。单台部署时节点列表只填本机 |
| `deploy\server-capacity.example.json` | 把 `Database` 和 `RequestCapacity` 合入业务配置。`PostgresMaxConnections` 填数据库的 `SHOW max_connections` 结果，`PostgresReservedConnections` 填 `superuser_reserved_connections` 与 `reserved_connections` 之和 |

将 `C:\ExamSynthetic`、`REPLACE_WITH_…` 和 `.invalid` 示例地址换成实值。以下四处直接影响发卷、交卷和备份。

- **单机身份和确认目录。** 例如服务器标识填 `school-exam`，节点标识填 `school-01`。`HighAvailability:RequiredNodeIds`、`HighAvailability:Nodes` 和 `StudentFailover:Nodes` 只列 `school-01`。`Confirmation:Directory` 与该节点的 `ConfirmationDirectory` 指向同一可写目录。清空业务、管理模板中的 `StandbyNodeId` 和 `StandbyHttpsUrl`。单机无需对端令牌。节点的数据库和资源目录与实际业务配置一致。
- **服务和地址。** `Management:BusinessServiceName` 填业务配置的 `ExamServer:WindowsServiceName`。`Management:BindAddress` 可填 `0.0.0.0`，`Management:HttpsPort` 例为 `9443`。`Management:BusinessReadyEndpoint` 填服务器自身也能解析的 `https://exam.campus.example/health/ready`。业务端口由共享的 `service.json` 设置，移除重复指定监听端口的 `Urls` 或 `Kestrel:Endpoints`。
- **两种证书。** 业务 HTTPS 在 `Kestrel:Certificates:Default` 填 PFX 的 `Path` 和 `Password`。管理 HTTPS 在 `Management` 填 `CertificatePath`、`CertificatePassword`，或用 Windows 本机证书库中的 `CertificateThumbprint`。另在两个宿主的 `PackageSecurity` 配置节点的 RSA 私钥证书，用来解开题包。业务端的 `PackageSecurity:RecipientCertificatePaths:school-01` 可指向其公开 CER 文件，用来发卷。节点配置的 `CertificateThumbprint` 对应题包证书，学生连接的 `CertificateSha256` 对应业务 HTTPS 证书。完整字段见服务器包内 `deploy\server\README.md`。
- **资源和备份。** 两个宿主的 `Backup:VersionedResourcesDirectory` 要指向同一份加密资源。管理配置还要填 PostgreSQL 18 的 `bin` 目录、允许存放备份的根目录、恢复暂存目录和存放受保护材料的 `Backup:ProtectedConfigurationDirectory`。确认记录、数据库、资源和备份分目录保存。证书密码和数据库口令放在服务器受保护的配置中。

**仅在首次启用全新空库时**，在这台业务服务器设置 `Database:ApplyMigrations=true`、`HighAvailability:BootstrapPrimary=true`、`ExamServer:ServerEpoch=1`，让服务建立表和第一台主机的身份。升级已有考试库时，保留原身份和代次，数据库迁移另安排维护时间。

打开服务器上的**管理员 PowerShell 7**，在凭据窗口输入用于运行服务的 Windows 账户。安装脚本完成注册后，手动启动两个服务。

```powershell
Set-Location C:\Exam\Server
$serviceAccount = Get-Credential
.\deploy\server\Install-WindowsServices.ps1 -DeploymentDirectory $PWD.Path -ServiceCredential $serviceAccount
$business = (Get-Content .\Exam.Server\appsettings.json -Raw -Encoding UTF8 | ConvertFrom-Json).ExamServer.WindowsServiceName
$management = (Get-Content .\Exam.Management\appsettings.json -Raw -Encoding UTF8 | ConvertFrom-Json).Management.ServiceName
Start-Service -Name $business
Start-Service -Name $management
Get-Service -Name $business,$management
Invoke-RestMethod 'https://exam.campus.example/health/ready'
```

把最后一行换成实际业务地址。两个服务应显示 `Running`，就绪地址应返回 `status` 为 `ready`。确认建库完成后，把 `ApplyMigrations` 和 `BootstrapPrimary` 改回 `false`。管理服务安装为自动启动，业务服务安装为手动启动。学校服务器重启后，要确认业务已启动、`/health/ready` 已恢复，再通知机房开考。

## 4. 配好考务端、学生端，走通一次试考

**考务端。** 在服务器运行下面两行，主机名换成管理证书覆盖的实际地址。把生成的 `C:\Exam\AdminConnection\management-connection.json` 放到每台考务端的 `Exam.Admin.exe` 旁。文件只含管理地址和节点身份，可以分发给多台考务机。

```powershell
New-Item -ItemType Directory -Path C:\Exam\AdminConnection -Force
C:\Exam\Server\deploy\management\Export-AdminConnection.ps1 -ManagementConfigurationPath C:\Exam\Server\Exam.Management\appsettings.json -AdminDirectory C:\Exam\AdminConnection -HostName exam.campus.example
```

双击 `启动考务端.cmd`，登录页填写**业务地址**。新系统的第一个注册账号成为管理员，请由考务负责人先注册。其他人员各自注册后，由管理员审核。登录后打开“服务器管理”能看到管理状态。业务停机时，在同一登录页输入原考务账号和口令，可以转入独立管理服务。若数据库也停机，只有管理服务此前核实并缓存的账号才能离线登录。

**机房学生电脑。** 可以在登录页直接填业务地址，也可以把以下内容以 UTF-8 保存为 `Exam.Student.exe` 旁的 `server.json`，跟干净的学生端程序一起分发。这个例子使用 Windows 信任的校内证书。学校选择固定证书指纹时，再填 `certificateSha256`，使用实际业务证书的 SHA-256 指纹。示例文件里的全零值不能用于实机。

```json
{
  "formatVersion": 1,
  "host": "exam.campus.example",
  "port": 443
}
```

学生首次使用时会在当前 Windows 用户下建立本机身份。制作机房镜像时只分发程序和公共连接配置。`%LOCALAPPDATA%\HuaizhouExam\Student` 含本机身份和答卷恢复数据，不能把已登录的用户目录克隆给其他电脑。有还原卡或重启还原软件的机房，要让这个目录在考试及交卷确认期间保留写入。

**从真实座位试考。** 考务负责人建一场测试考试，导入一名测试学生并发布试题。先让这名学生在机房电脑输入名单中的姓名、班级和准考证号，保留准考证号前导零。学生进入候考页后，考务再开考，观察学生能否收到通知、进入试卷。答一道题并交卷，学生端看到服务器回执后，在另一台考务端核对这份答卷，完成计分并导出成绩。

## 5. 留下第一份备份

管理服务的手工备份要求考试业务已经停止，PostgreSQL 和管理服务仍需运行。把第一次备份安排在试考结束、学生端都已收到回执之后。先在考务端用 PowerShell 登录管理服务。

```powershell
$cli = 'C:\Exam\Admin\cli\Exam.Cli.exe'
$connection = Get-Content C:\Exam\Admin\management-connection.json -Raw -Encoding UTF8 | ConvertFrom-Json
$env:EXAM_MANAGEMENT_URL = $connection.address
$env:EXAM_SERVER_ID = $connection.serverId
$env:EXAM_NODE_ID = $connection.nodeId
& $cli management login
& $cli management status
```

在服务器的管理员 PowerShell 中运行 `Stop-Service -Name $business`（`$business` 在第 3 节读取，另开窗口时重新读取），确认业务服务已停止。回到考务端，在刚才的窗口执行下面的命令。目标是**服务器**上备份根目录下一个尚未使用的子目录。

```powershell
$backup = [ordered]@{
    requestId = [guid]::NewGuid().ToString('N')
    destinationDirectory = 'C:\Exam\backups\first-install'
    actorId = Read-Host '输入刚才登录的考务用户名'
}
$requestFile = Join-Path $env:TEMP ('exam-backup-' + $backup.requestId + '.json')
[IO.File]::WriteAllText($requestFile, ($backup | ConvertTo-Json))
& $cli management backup --input $requestFile
& $cli management backup-info --source-directory $backup.destinationDirectory
```

备份成功后，记下最后一条返回的 `backupId` 和目录。考务端可以直接用下面的命令启动业务，再确认 `/health/ready` 返回 `ready`。日后服务器重启，也可以用同一流程恢复业务。若要单独检查历史备份，在管理配置填好 `Backup:StartupVerificationBackupId`、`Backup:StartupVerificationDirectory`，使配置生效后执行 `management backup-verify`。大备份的完整核验安排在考试时段以外。

```powershell
& $cli management login
$start = [ordered]@{ requestId = [guid]::NewGuid().ToString('N'); serverId = $connection.serverId; nodeId = $connection.nodeId }
$startFile = Join-Path $env:TEMP ('exam-start-' + $start.requestId + '.json')
[IO.File]::WriteAllText($startFile, ($start | ConvertTo-Json))
& $cli management start --input $startFile
```

备份或启动命令超时，保留对应的请求文件，用 `& $cli management operation --request-id $backup.requestId` 或 `& $cli management operation --request-id $start.requestId` 查询原任务。定期把可恢复的备份存到服务器以外的受控存储。其他启停、日志和隔离恢复命令见考务包内 `docs\cli-usage.md`。

## 6. 出问题时从哪里查

**考务端上的 Agent 有两种运维权限。** 只有考试系统的管理 CLI 时，Agent 应使用已登录该节点的 Windows 用户，从 `management status`、`ha-local-status`、`runtime-logs` 和原 `requestId` 查原因。管理 HTTPS 可用时，Agent 可以重启已停的业务、重查原操作、安排备份和受控恢复。普通启停中断后，查询原请求或发起新的适用操作会核对服务控制器的实际状态。重建、隔离恢复继续按原请求办理。

如果管理 HTTPS 自身已经停机，考试系统的 CLI 无法连接。希望 Agent 在考务机上处理这种故障的学校，可以预先单独授权受限 Windows 远程运维，例如通过 JEA 只开放读取相关事件日志、查询指定服务及重启管理服务的命令。需要 Agent 启动 PostgreSQL 时，再授权固定的 PostgreSQL 服务。学校管理员负责配置受托身份、来源和审计。主备接管仍由考务确认旧主已经断电或隔离全部业务网络。机器断电或运维网络中断时，由现场人员处理。

学校选用 JEA 时，记录两台节点各自的管理主机名、会话配置名和实际服务名。用 Agent 所在的 Windows 用户从考务机连接。下面是学校已配置 WinRM HTTPS 和受限会话后的查询示例，`ExamSyntheticManagement` 换成该节点配置的管理服务名。

```powershell
$examNode = Read-Host '目标节点的管理主机名'
$examEndpoint = Read-Host '学校配置的 JEA 会话名'
$examAdmin = Get-Credential
Invoke-Command -ComputerName $examNode -UseSSL -ConfigurationName $examEndpoint -Credential $examAdmin -ScriptBlock { Get-Service -Name ExamSyntheticManagement }
```

在试考中让管理服务停止一次，使用同一受限会话对该服务执行学校批准的 `Start-Service`，随后用考试 CLI 读取该节点状态。两台服务器分别演练。需要处理配置错误时，可单独授权恢复预先批准的配置副本，并保留变更记录。

**先从发生故障的那台电脑测。** 在机房电脑执行前两行，在考务端还可以执行第三行。替换成学校实际的地址和端口。

```powershell
Test-NetConnection exam.campus.example -Port 443
Invoke-RestMethod 'https://exam.campus.example/health/ready'
Test-NetConnection exam.campus.example -Port 9443
```

| 看到的现象 | 怎么定位和处理 |
| --- | --- |
| `TcpTestSucceeded` 为 `False`，或只有一个机房连不上 | 在服务器用 `Get-Service` 看业务服务是否已启动，核对监听网卡和端口。服务器本机能连而机房不能连时，从出问题的网段检查 DNS 解析、Windows 防火墙入站规则和 VLAN 访问规则 |
| 443 能连，却提示证书不受信任、名称不符或证书过期 | 核对客户端地址与证书 SAN、学校 CA 信任链、证书有效期以及电脑日期。只有固定指纹的学生端报错时，核对换证后的 `server.json` 和服务器下发的 `StudentFailover:Nodes` |
| `/health/live` 有响应，`/health/ready` 返回 503 | 业务进程已监听，但还不能接学生。读返回的 `reason` 和业务日志，再检查 PostgreSQL 是否启动、连接配置及容量是否与实库一致、数据和确认目录是否可写、服务账户能否读取题包私钥 |
| 能进考务端，“服务器管理”打不开 | 从该考务机测 9443，查管理服务、管理证书和 `Exam.Admin.exe` 旁的 `management-connection.json`。如果管理页可用而学生不能登录，在管理页分别看业务进程和业务就绪状态 |
| 单台操作正常，全班同时下载、保存或交卷时变慢 | 记下操作、人数和时间。在已登录业务端的考务 CLI 执行一次 `& $cli api GET /api/v1/diagnostics/runtime`。查看 `requests` 里的排队数和拒绝数，并在服务器任务管理器查看 CPU、磁盘和网卡占用。交卷者用原机查询回执，考务端核对收卷人数 |
| 考务账号待审核，或学生报姓名、准考证不匹配 | 待审核账号由管理员批准。学生由考务核对该场已发布考试的名单、姓名、班级及准考证号前导零。若提示设备冲突，查明原座位，在考务端处理设备仲裁 |
| 能登录，进不了试卷或收不到开考通知 | 考务核对场次、发布时间、开考时间及开考状态。若只在某个机房出现，查它到业务服务的网络，有代理或网关时查 WebSocket 转发。若整场无法发卷或解开题包，查题包公钥、对应 RSA 私钥和服务账户读权限 |
| 答题中断网，或交卷停在“待同步” | 保留原电脑、原 Windows 用户和学生端数据，恢复连接后让程序用原提交记录重试，再看服务器回执和考务收卷记录。不要清缓存、还原镜像或让学生另开一份答卷。若提示本机写入失败，先保留现场，查该用户目录权限和剩余空间 |
| 创建备份失败，或 `management backup-verify` 报备份无效 | 查操作结果、选定目录及实际 `backupId`，再看服务器磁盘、服务账户权限、`pg_basebackup.exe`、`pg_verifybackup.exe` 的位置及数据库本机复制权限。恢复操作先写隔离目录，保留原库和考试数据 |

**留取现场记录。** 在出问题的学生电脑上，用参加考试的同一 Windows 用户运行 `收集错误记录.cmd`。桌面“学生端错误记录”内有 `本机存储状态.json` 和已有的崩溃日志。考务侧记下出错时间、机位、当时界面和提示。服务器侧查 `Management:ProtectedBusinessLogPath` 指向的业务日志，或在已登录管理的 CLI 执行 `& $cli management runtime-logs`。Windows 服务本身起不来时，打开“事件查看器 → Windows 日志 → 系统”，按时间查 Service Control Manager 事件。给排障人员的材料里不要附口令、私钥或学生答卷。

**试考结束后关闭临时服务。** 确认学生已拿到回执、考务已核对收卷数，再退出两端。在试考服务器上用第 3 节的管理员 PowerShell 窗口运行下面三行。两项都显示 `Stopped` 后，试考业务和管理服务已退出。同机还有正式考试时，先核对这里的两个服务名属于试考环境。

```powershell
Stop-Service -Name $business
Stop-Service -Name $management
Get-Service -Name $business,$management
```

业务和管理服务各自的受保护运行日志只写警告及以上事件。每个来源的日志写满 8 MiB 后保留一份上一卷，两卷合计最多 16 MiB。若磁盘仍持续变满，先看增长的是哪个目录。PostgreSQL 的事务日志目录 `pg_wal`、数据库备份以及手工重定向的控制台输出各有自己的用途和保留方式。将数据库目录交给数据库管理员处理，保留学生端上的答卷恢复数据。

**单台服务器发生硬件故障。** 考务端无法接替单台服务器。机房应保留学生端上的数据，由管理员修复原服务器，或在替换服务器上从备份恢复数据库、配套资源和密钥，再核对业务就绪状态和实际收卷数。以后若加第二台服务器，从当前主机建立副本。双机故障接管前要实际关闭旧主或隔离其业务网络，接管后按考务包内 `docs\high-availability-management.md` 将旧主重建为备机。
