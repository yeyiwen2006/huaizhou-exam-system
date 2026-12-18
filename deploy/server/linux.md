# Linux 服务器安装与 Windows 混合主备

只部署一台服务器时，按下文准备本机，跳过建备库。两台服务器可以都用 Linux，也可以一台 Windows、一台 Linux。先指定初始主机 A 和备机 B。谁做主机都可以，只有 A 初始化空库。Windows 节点按 Windows 服务器包中的《部署指南》安装。学生端、考务端和考务 CLI 继续使用 Windows 包。

## 先确认服务器能否配对

- Linux 使用 glibc、systemd、polkit 规则、Bash、GNU coreutils、diffutils、ICU 和 OpenSSL。数据库使用带 `--with-systemd` 的 PostgreSQL 18，包含 `postgres`、`psql`、`pg_basebackup` 和 `pg_verifybackup`。用对应版本的 `pg_config --configure` 检查编译选项。示例用 `/usr/lib/postgresql/18/bin`，RPM 系统常见路径为 `/usr/pgsql-18/bin`。按本机实际路径修改。[PostgreSQL 的 systemd 启动方式](https://www.postgresql.org/docs/18/server-start.html)
- 默认包为 `Exam.server-linux-x64.zip`。ARM64 服务器用 `pwsh -File deploy/Publish-Deployment.ps1 -LinuxRuntime linux-arm64` 另行发布。两台做物理复制时用相同 CPU 架构和相同 PostgreSQL 18 补丁版本。Windows x64 应配 Linux x64。混合主备已在 Windows x64 与 WSL 2 中的 Ubuntu 24.04 x64、PostgreSQL 18.6 上双向演练。其他发行版和 ARM64 上线前按文末流程演练。[PostgreSQL 物理复制要求](https://www.postgresql.org/docs/18/warm-standby.html)
- 混合部署的新主库用 `initdb --locale=C --encoding=UTF8`，所有库都采用两端兼容的排序规则，避免外部表空间和仅单边可用的扩展。已有数据库先查 `SELECT datname, datcollate, datctype FROM pg_database;`。若另一系统缺少对应区域设置，先在独立新库做逻辑迁移演练，校对索引、排序和答卷，再安排停机迁移。不要在原库上重新运行 `initdb`。[initdb 文档](https://www.postgresql.org/docs/18/app-initdb.html)
- **每台保留自己的数据库配置。** 将 `postgresql.conf`、`pg_hba.conf`、数据库证书和密钥放在数据目录之外。Linux 的 `dynamic_shared_memory_type=posix` 会使 Windows 数据库启动失败。不要跨系统复制服务命令、路径或整份数据库配置。检查 `postgresql.auto.conf` 中是否留下仅适用于原机的设置，避免用 `ALTER SYSTEM` 保存本机专用路径。

## 准备 Linux 主机

下面的命令用于全新安装。解压 Linux 包到 `/srv/exam/apps`，让 root 拥有程序和脚本。为这套应用和专用数据库准备同一个非 root 账户 `examservice` 和同名组。不要让发行版自带的数据库服务同时管理这个数据目录或占用同一端口。

```bash
cd /srv/exam/apps
sudo chmod 0755 Exam.Server/Exam.Server Exam.Management/Exam.Management
sudo install -d -m 0750 -o root -g examservice /srv/exam/{protected,pgconf}
sudo install -d -m 0700 -o examservice -g examservice \
  /srv/exam/{configuration,data,management-operations,protected-logs,cache-keys,backups,restore-staging,backup-maintenance,state} \
  /srv/exam/state/{resources,confirmation,rebuild,wal,recovery-work}
```

数据库、重建目录和资源目录需要在同一本机文件系统上，允许服务账户重命名目录。WAL 归档目录需要支持硬链接。备份另存到独立介质。应用配置和证书仅供 root 及专用账户读取，私钥按 PostgreSQL 的权限要求安装。不要把口令、密钥或填写后的配置放回发布包和仓库。

## 配置两个程序

在受保护的临时目录用 `jq` 生成两份配置草稿。以下命令从包根目录执行。将示例里的 `synthetic-node`、`synthetic-standby`、`example.invalid` 和 `REPLACE_WITH_…` 换成实际值。先编辑公共配置，再合并，避免同机两份配置不一致。

```bash
umask 077
work=$(mktemp -d)
cp deploy/server/appsettings.cluster.linux.example.json "$work/cluster.json"
cp deploy/server/service-configuration.linux.example.json "$work/service.json"
# 现在编辑 cluster.json 和 service.json，再生成两份程序配置。
for name in business management; do
  jq -s '.[0] * .[1] * .[2]' deploy/server-capacity.example.json "$work/cluster.json" \
    "deploy/server/appsettings.$name.linux.example.json" > "$work/$name.json"
done
```

| 位置 | 填写方法 |
| --- | --- |
| 服务器和节点身份 | 两机共用一个 `ServerId`，各用不同 `NodeId`。本机的 `service.json`、业务 `ExamServer` 和管理 `Management` 必须一致。新部署代次为 1。管理的 `BusinessReadyEndpoint` 指向本机业务 `/health/ready`。 |
| `HighAvailability:Nodes` | 两机都写 A、B。每项写该节点的业务与管理 HTTPS 根地址、本机实际资源和确认目录、节点题包证书指纹、业务库和复制连接串。Windows 路径在 JSON 里写成 `D:\\Exam\\resources`。本机数据库用回环地址或本机 IP，对端用对端可达地址。 |
| `ConnectionStrings` | `Exam` 指向本机业务库，`ExamStandby` 指向初始 B。`ExamRecovery` 指向本机同名库的独立端口，例如 `127.0.0.1:55432`。各 `Timeline` 连接使用对应集群的复制账号。只有数据库连接字段可放 Npgsql 连接串，例如 `Host=127.0.0.1;Port=5432;Database=school_exam;Username=exam_app;Password=实际口令`。跨机连接用 `SSL Mode=VerifyFull;Root Certificate=本机CA路径`。 |
| `Confirmation` | 两端的 `PrimaryNodeId` 均填 A，`StandbyNodeId` 和 `StandbyHttpsUrl` 均指 B。`Directory` 与本机节点的 `ConfirmationDirectory` 一致。两机共享随机生成、至少 32 字符的 `PeerToken`。 |
| 证书 | 业务 HTTPS 填 `Kestrel:Certificates:Default:Path/Password`，管理 HTTPS 填 `Management:CertificatePath/CertificatePassword`。两机及 Windows 客户端都须信任签发机构，地址须在证书中。`PackageSecurity` 配置本机 RSA 题包私钥证书和密码、各节点的公开证书。节点 `CertificateThumbprint` 使用题包证书指纹。`StudentFailover:Nodes` 使用学生可达的地址和业务 HTTPS 证书的 `CertificateSha256`。 |
| 容量和目录 | `Database:Capacity` 与 PostgreSQL 的连接上限、保留数一致。示例为 100 和 3，连接池上限 32。连接串不要另写冲突的池大小。两份配置的 `Backup:PostgresBinDirectory` 填实际工具目录。 |

**从旧版升级**时一起更新业务和管理程序。两份配置的 `Recovery:SelectionPath` 必须指向同一个文件，示例为 `/srv/exam/configuration/recovery-selection.json`。旧模板只在管理端填写了这项，升级时请补到业务端。否则管理端已经选中恢复副本，业务进程仍可能打开原库。按 WAL 归档恢复时，两端的归档路径、集群标识、时间线和目标 LSN 也要一致。启用恢复副本后，业务就绪响应中的 `recoveryTargetVerified` 应为 `true`。

**单机**只在 `RequiredNodeIds`、`Nodes`、`StudentFailover:Nodes`、`RecipientCertificatePaths` 里保留本机。删除 `ExamStandby`、`ExamStandbyTimeline`、`StandbyNodeId`、`StandbyHttpsUrl` 和 `PeerToken`。保留本机确认目录、节点身份及恢复库配置。

**停库登录**需要含 RSA 私钥的管理证书和权限为 `0700` 的 `Management:OperatorCacheKeyDirectory`。在线核验后，本机可以在数据库不可用时核对最近 24 小时内验证过的账号。证书更换后先在线登录并演练停库认证。不需要离线认证时删除该配置项。[ASP.NET Core 密钥保护](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-10.0)

编辑好 `business.json` 和 `management.json` 后安装。下面的命令会替换程序自带的空白设置，已有部署请保留原配置并逐项合并。

```bash
sudo install -o root -g examservice -m 0640 "$work/business.json" Exam.Server/appsettings.json
sudo install -o root -g examservice -m 0640 "$work/management.json" Exam.Management/appsettings.json
sudo install -o examservice -g examservice -m 0600 "$work/service.json" /srv/exam/configuration/service.json
```

## 本机数据库和服务

在 `/srv/exam/pgconf/postgresql.conf` 指定本机监听地址、数据库 TLS 证书及私钥。可从下面的设置开始，按学校磁盘和最大断联时长调整 WAL 预算。归档命令由数据库 unit 传入。

```ini
listen_addresses = '127.0.0.1,192.168.10.20'
unix_socket_directories = ''
max_connections = 100
superuser_reserved_connections = 3
wal_level = replica
hot_standby = on
max_wal_senders = 10
max_replication_slots = 10
wal_keep_size = '4096MB'
max_slot_wal_keep_size = '8192MB'
fsync = on
full_page_writes = on
synchronous_commit = local
synchronous_standby_names = ''
ssl = on
ssl_cert_file = '/srv/exam/pgconf/server.crt'
ssl_key_file = '/srv/exam/pgconf/server.key'
```

在同目录的 `pg_hba.conf` 只允许本机和另一节点连接所需的业务库、`postgres` 库及 `replication`，使用 `scram-sha-256`。跨机只允许 `hostssl`，为本机管理和隔离恢复保留回环规则。`recovery.conf` 是单独的配置文件，至少写 `hba_file = '/srv/exam/pgconf/pg_hba.conf'` 和与原库匹配的 `max_connections`。隔离库只监听 `127.0.0.1`，禁用继承的流复制与归档命令。

让管理程序按本机配置生成两个数据库 unit。先检查内容、账户和路径，确认没有同名服务，再由管理员安装。不要手改生成的命令或添加覆盖文件。修改数据库路径、端口或恢复目标后，须重新生成相应 unit 并执行 `systemctl daemon-reload`。

```bash
sudo -u examservice ./Exam.Management/Exam.Management --print-postgres-service-command > "$work/huaizhou-postgres.service"
sudo -u examservice ./Exam.Management/Exam.Management --print-recovery-service-command > "$work/huaizhou-recovery.service"
sudo install -o root -g root -m 0644 "$work"/huaizhou-*.service /etc/systemd/system/
sudo bash deploy/server/install-systemd.sh /srv/exam/apps examservice \
  huaizhou-business huaizhou-management huaizhou-postgres huaizhou-recovery
```

安装器只为管理服务设置开机启动。polkit 只允许专用账户启停上述业务、数据库和隔离恢复服务。恢复库由管理程序按需启动，不能设为开机启动。确认配置已妥善保存后清理本次临时目录中的敏感草稿。

## 首次启动 A

仅在全新 Linux 主机 A 上初始化空库。已有服务器或备机 B 跳过这一步。

```bash
bin=/usr/lib/postgresql/18/bin
sudo -u examservice "$bin/initdb" -D /srv/exam/state/pgdata --locale=C --encoding=UTF8 \
  -U postgres -W --auth-host=scram-sha-256 --auth-local=peer
sudo systemctl enable --now huaizhou-postgres.service
```

数据库管理员建立业务账号及其拥有的空库，授予迁移、读写、执行 `pg_control_system()` 和 `pg_control_checkpoint()` 的权限。接管账号还要能执行 `pg_promote(boolean,integer)`。管理端查询双机复制状态的账号需要 `pg_read_all_stats`，否则看不到其他账号的复制进度。恢复库连接账号需要 `pg_read_all_settings` 才能读取实际数据目录。按用途授予相应账号。

复制账号需要 `LOGIN` 和 `REPLICATION`。在 `pg_hba.conf` 中允许它建立物理复制连接，也允许它连接 `postgres` 库。在该库授予执行 `pg_control_system()` 的权限。重建时管理端用此账号核对源集群、创建和清理本次重建的复制槽。`ReplicationConnectionString` 与同一节点的业务连接应使用相同的主机、端口和 TLS 模式。

手动和自动物理备份默认使用本机节点的 `ReplicationConnectionString`。也可以用 `ConnectionStrings:ExamBackup` 单独指定。激活恢复副本后，如恢复业务账号没有复制权限，请给 `ConnectionStrings:ExamRecoveryBackup` 指定复制账号，主机和端口与 `ExamRecovery` 一致。

仅在 A 的业务配置临时开启 `Database:ApplyMigrations` 和 `HighAvailability:BootstrapPrimary`。启动后检查业务就绪，立即将两个开关改回 `false`。B 始终关闭这两个开关。

```bash
sudo systemctl start huaizhou-management huaizhou-business
curl --fail https://primary.example.invalid/health/ready
```

核对返回的 `serverId` 和 `nodeId`。负责人先注册首个管理员并登录，再向其他考务人员开放。单机部署可直接进行考前演练。

## 首次建立 B

在 A 查询 `SELECT system_identifier::text FROM pg_control_system();`。**Windows 备机**使用 Windows 服务器包的 `deploy/postgresql/scripts/Initialize-Standby.ps1`，`-StandbyApplicationName` 填 B 的节点 ID。**Linux 备机**使用以下命令，替换主机 IP、端口、账号、集群标识、复制槽和 B 的节点 ID。数据库证书须覆盖该 IP。用权限为 `0600` 的专用 `pgpass` 文件提供对 `postgres` 和 `replication` 的口令，确保运行数据库的账户始终可读取。

```bash
sudo -u examservice env PGSSLMODE=verify-full PGSSLROOTCERT=/srv/exam/pgconf/ca.crt \
  PGPASSFILE=/srv/exam/pgconf/pgpass \
  bash deploy/postgresql/scripts/initialize-standby.sh \
  /usr/lib/postgresql/18/bin /srv/exam/state/pgdata 192.168.10.20 5432 \
  exam_replication 1234567890123456789 exam_standby synthetic-standby
sudo systemctl enable --now huaizhou-postgres.service
sudo systemctl start huaizhou-management huaizhou-business
```

脚本只接受新目录和未占用的槽。若中断，先查 A 上的 `pg_replication_slots` 和 B 的数据目录，确认失败的槽和文件归属后再处理。启动后，在 A 查询 `SELECT application_name,state FROM pg_stat_replication;`，应看到 B 的节点 ID 和 `streaming`。在 B 查询 `SELECT pg_is_in_recovery();` 应为真。在 A 查 `pg_stat_archiver`，确认有成功归档且没有未解决的失败。考务端显示“双节点保护正常”时，再按双机安排演练。

## 考前演练与故障处理

1. 在 Windows 考务电脑准备 `management-connection.json`。使用 `deploy/management/Export-AdminConnection.ps1` 时，给导出工具的配置副本仅保留两台的 `Management.ServerId/NodeId/HttpsPort` 和各节点 `BusinessHttpsUrl`。双机同时指定 `-PeerManagementConfigurationPath` 和 `-PeerHostName`。不要向考务端分发数据库口令或 PFX。
2. 在模拟考试中登录、导入含中文文件名的题包、答题和交卷，核对重试回执及成绩。先做一次物理备份并在隔离位置恢复。演练期间保留原库和原答卷。查看服务日志可用 `journalctl -u huaizhou-business -u huaizhou-management -u huaizhou-postgres`。
3. 切换前必须确认原主机已关机或业务网络已隔离。只断开主备复制连接时，原主机仍可能接收交卷。通过备机的独立管理入口执行接管，核对新主机身份和已确认的答卷。仅在原主机本地保存、尚未复制的写入需要保留原盘核对。
4. 旧主机保持业务隔离，在旧主机管理入口从现主机重建。等两机状态、流复制、资源和最新确认都追平，再在现主机恢复保护。遇到超时先按原请求号查询，避免重复提交。具体操作见包内 `docs/high-availability-management.md` 和 `docs/backup-and-failover-runbook.md`。
