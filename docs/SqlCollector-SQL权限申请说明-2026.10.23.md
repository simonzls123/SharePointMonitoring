# SQL 监控权限申请说明

请把下面的权限授予**现有 SQL 登录** `[监控登录名]`，不要为此新建 SQL 账号。密码继续使用现有账号的密码，不需要提供额外账号。

## 1. 连接与权限范围

SqlCollector 使用两个连接：

1. `SqlCollector:ConnectionString`：连接被监控 SQL 实例的 `master`，只执行服务器状态、DMV、数据库容量和备份历史查询。
2. `SqlCollector:MonitoringConnectionString`：连接监控库 `SharePointMonitoring`，只负责写入监控数据。

连接 `master` 不等于需要 `master` 的 `db_owner`。`master` 只是执行实例级授权和查询的入口。

当前被监控实例为 SQL Server 2019 时，应使用 `VIEW SERVER STATE`。该服务器级权限已经覆盖数据库级的 `VIEW DATABASE STATE`，不需要在每个数据库重复授予 `VIEW DATABASE STATE`。

## 2. 必须授予的权限

### A. 被监控 SQL 实例

使用 SQL Server 管理员账号执行：

```sql
USE [master];
GO

-- 只给已有登录增加服务器状态只读权限，不加入 sysadmin、serveradmin、securityadmin
GRANT VIEW SERVER STATE TO [监控登录名];
GO
```

### B. 每个需要采集的 SharePoint 数据库

对以下数据库逐个执行：

- SharePoint 配置库：`SharePoint_Config*`
- SharePoint 管理内容库：`SharePoint_AdminContent_*`
- 所有 SharePoint 内容库：`WSS_Content*`
- 实际清单以 SharePoint 管理中心“管理内容数据库”为准

```sql
USE [这里替换为具体数据库名];
GO

-- 如果该库还没有这个登录对应的数据库用户，由 DBA 映射已有登录；不是新建 SQL 登录
IF USER_ID(N'监控登录名') IS NULL
    CREATE USER [监控登录名] FOR LOGIN [监控登录名];
GO

-- 允许连接该数据库，使 HAS_DBACCESS 返回 1
GRANT CONNECT TO [监控登录名];

-- 允许读取索引、统计信息等对象元数据；不授予表数据 SELECT
GRANT VIEW DEFINITION TO [监控登录名];
GO
```

每个数据库只授予 `CONNECT` 和 `VIEW DEFINITION`。不授予 `SELECT`、`INSERT`、`UPDATE`、`DELETE`、`db_datareader`、`db_datawriter` 或 `db_owner`，因此不能读取或修改业务表数据。

### C. msdb 备份历史

用于“备份历史”模块，只需读取备份记录表：

```sql
USE [msdb];
GO

IF USER_ID(N'监控登录名') IS NULL
    CREATE USER [监控登录名] FOR LOGIN [监控登录名];
GO

GRANT CONNECT TO [监控登录名];
GRANT SELECT ON [dbo].[backupset] TO [监控登录名];
GO
```

不需要 `SQLAgentReaderRole`、`db_owner`、`db_backupoperator`，也不需要执行备份或恢复的权限。

### D. 监控库 SharePointMonitoring

如果安装和运行都使用同一个现有账号，该账号可在 `SharePointMonitoring` 中保留 `db_owner`，用于：

- 首次部署时创建表、存储过程和监控角色。
- 执行采集数据写入存储过程。
- 登记 SqlCollector 与其 SQL ServerNode 的绑定关系。

如果 DBA 要求安装后降权，可改为使用发布包已有的 `monitoring_sql_collector_ingest` 角色；但这必须完成在安装、绑定和验收之后，不能提前降权，否则首次部署会失败。

监控库的 `db_owner` 不会自动获得源实例的 `VIEW SERVER STATE`，也不会自动获得 `msdb` 或内容库的权限，因此上述 A、B、C 仍必须单独授予。

## 3. 权限与页面功能对应

| 权限 | 能采集的功能 |
|---|---|
| `VIEW SERVER STATE` | SQL CPU/内存、连接数、活跃请求、阻塞、Wait、文件 I/O、TempDB、死锁、Top SQL、索引相关 DMV、AlwaysOn |
| 每个目标库的 `CONNECT` | 让该库进入按库统计、容量和日志监控范围 |
| 每个目标库的 `CONNECT + VIEW DEFINITION` | 完整采集该库的索引碎片和过期统计信息，不读取表数据 |
| `msdb` 的 `backupset SELECT` | 备份历史、备份时长、备份过期判断 |
| `SharePointMonitoring` 的 `db_owner` | 首次建表、写入监控数据、登记 Collector 和 ServerNode |

如果只给 `VIEW SERVER STATE`，SQL 实例级 CPU、内存、连接、等待等基础指标仍可采集；但内容库的逐库容量、日志、索引健康以及备份历史会不完整。

## 4. 明确的禁止项

源 SQL 实例不需要、也不应授予：

- `sysadmin`
- `serveradmin`
- `securityadmin`
- `VIEW ANY DEFINITION`
- `CONNECT ANY DATABASE`
- 源内容库 `db_owner`
- 源内容库业务表 `SELECT`

以上权限对 SQL 性能监控没有必要。

## 5. 连接字符串

源实例连接串必须连接 `master`：

```text
Data Source=<被监控SQL实例>;
Initial Catalog=master;
Integrated Security=False;
User ID=<现有监控登录名>;
Password=<现有密码>;
Connect Timeout=15;
Encrypt=True;
TrustServerCertificate=True
```

监控库连接串使用同一个账号，但数据库改为 `SharePointMonitoring`：

```text
Data Source=<监控库所在SQL实例>;
Initial Catalog=SharePointMonitoring;
Integrated Security=False;
User ID=<现有监控登录名>;
Password=<现有密码>;
Connect Timeout=15;
Encrypt=True;
TrustServerCertificate=True
```

如果生产 SQL Server 证书已经受信任，可把 `TrustServerCertificate=True` 改为 `False`。如果当前使用自签名证书，必须保留 `True`，否则会因证书链不受信任而连接失败。
