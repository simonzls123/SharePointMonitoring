# 手工部署说明

## 适用版本

- 应用：`2026.10.22-final`
- Schema：`69_shared_agent_sql_login.sql`
- 机器：`EXAMPLE`
- 本包已生成 WfeAgent、SqlCollector、FarmInventory 的 ID 和 Token。
- `00-Register-Secrets.sql` 与各 `appsettings.json` 中的 Token 完全一致。

## 1. 先执行 SQL

在 Monitoring 数据库中执行：

```text
00-Register-Secrets.sql
```

脚本会创建或更新：

- `EXAMPLE`：WfeAgent。
- `SQLCOLLECTOR-EXAMPLE`：SqlCollector。
- `ACCESS-EXAMPLE`：FarmInventory。
- 上述三个角色的 Token。
- 当前 SQL 账号的入库绑定。

Token 已经写进 `appsettings.json`，不要手工重新生成。

## 2. 关闭 Center 登录框

在 IIS 管理器中打开 Center 站点：

1. 打开“身份验证”。
2. 启用“匿名身份验证”。
3. 禁用“Windows 身份验证”。
4. 回收 `MonitoringCenterPool`。

Center 的 `appsettings.json` 保持：

```json
"DisableNegotiateAuth": true
```

页面身份由前端现有请求头 `X-User` 和 `X-Role` 传递，不再触发 Windows 登录框。

进程活动手工采样权限在 Center 配置：

```json
"ProcessActivity": {
  "Operators": [],
  "OperatorGroups": ["SystemAdmin"]
}
```

## 3. 允许 TrustServerCertificate=True

WfeAgent 和 SqlCollector 已取消对 `TrustServerCertificate=True` 的强制拒绝。

可直接配置：

```text
Encrypt=True;TrustServerCertificate=True
```

`RequireSecureSqlTransport` 和 `RequireSecureWriteTransport` 可继续为 `true`，此时只要求启用加密，不再要求服务器证书必须受信任。

## 4. 只修改连接字符串

各角色目录中已经放入 `appsettings.json`：

```text
Center\appsettings.json
Worker\appsettings.json
WfeAgent\appsettings.json
SqlCollector\appsettings.json
FarmInventory\accesscollector.config.json
```

只需要把 `<SQL_CONNECTION_STRING>` 替换为现有 SQL 连接串：

```text
Server=SQL主机;Database=SharePointMonitoring;User ID=账号;Password=密码;Encrypt=True;TrustServerCertificate=True
```

其他 ID、Token、ServerNode 绑定均由 SQL 脚本和本包自动对应。

## 5. 替换文件

手工替换时保留当前 `appsettings.json`，先修改并核对占位值，再替换对应角色目录中的程序文件。

| 角色 | 默认运行目录 |
|---|---|
| Center | `C:\SharePointMonitoring\releases\Center\2026.10.22-final` |
| Worker | `C:\SharePointMonitoring\releases\Worker\2026.10.22-final` |
| WfeAgent | `C:\SharePointMonitoring\releases\WfeAgent\2026.10.22-final` |
| SqlCollector | `C:\SharePointMonitoring\releases\SqlCollector\2026.10.22-final` |
| FarmInventory | `C:\SharePointMonitoring\releases\FarmInventory\2026.10.22-final` |

服务 ImagePath 或计划任务要指向新目录，不能继续指向旧版本目录。

## 6. 启动顺序

1. Center：回收应用池，打开首页和进程活动页面，不允许弹出 Windows 登录框。
2. Worker：启动服务，检查心跳。
3. WfeAgent：启动服务，检查进程活动和性能数据更新。
4. SqlCollector：启动服务，检查 SQL 数据更新。
5. FarmInventory：运行一次计划任务，检查平台健康快照。

## 7. 验收

- `/api/health/full` 返回 `HEALTHY`。
- schema 为 `69_shared_agent_sql_login.sql`。
- 进程活动页面无 Windows 登录框。
- 归档页面无 `Negotiate/NTLM` 登录框。
- Agent 和 SqlCollector 使用 `TrustServerCertificate=True` 时服务能启动并持续写入。
