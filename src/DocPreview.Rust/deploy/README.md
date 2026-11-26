# DocPreview 独立部署

DocPreview 是独立的 Windows 文档预览与编辑应用。它由 Rust 网关、静态
Office 前端和快速预览资源组成，通过 HTTP API 与调用方连接。运行时不依赖
Node.js、Next.js 或 .NET；Node/pnpm 和 Rust 只用于构建。

## 运行结构

```text
DocPreview
├─ app
│  ├─ docpreview-gateway.exe
│  ├─ web                 Office 页面
│  ├─ assets              OnlyOffice 字体、SDK 和 WASM
│  ├─ fast-view           快速只读预览
│  ├─ config              AI/MCP 配置
│  └─ sdk                 AI 流式桥接插件
├─ config
│  └─ docpreview.json     非秘密配置
├─ secrets
│  ├─ secrets.json        API/会话/AI 密钥，限制为 SYSTEM 和管理员
│  └─ api-key.txt         调用方使用的 API Key
├─ data
│  ├─ sessions.sqlite3
│  ├─ temp
│  └─ audit
└─ logs
```

网关默认只监听 `127.0.0.1:8090`。跨机器部署时由安装参数改为
`0.0.0.0:8090`，并配置 Windows 防火墙或上层反向代理。

## 一、构建独立部署包

在仓库根目录执行：

```powershell
.\src\DocPreview.Rust\deploy\Build-StandalonePackage.ps1 -Version 1.0.0
```

脚本会依次执行前端构建、Rust 测试和 Release 构建，再生成：

```text
output\DocPreview-Standalone-1.0.0-<时间戳>.zip
```

已有前端和 Rust 产物时可跳过构建：

```powershell
.\src\DocPreview.Rust\deploy\Build-StandalonePackage.ps1 -SkipBuild
```

构建后可先做一次隔离启动检查：

```powershell
.\src\DocPreview.Rust\deploy\Test-StandalonePackage.ps1 `
  -PackagePath .\output\DocPreview-Standalone-1.0.0-<时间戳> `
  -Port 18090
```

测试脚本不会注册系统任务；检测到已有运行数据时会拒绝执行，避免误碰生产目录。

## 二、首次安装

以管理员身份打开 PowerShell，解压部署包后执行：

```powershell
.\deploy\Install-DocPreview.ps1 `
  -Source .\DocPreview-Standalone-1.0.0-<时间戳> `
  -InstallDir C:\WebApps\DocPreview `
  -Bind 0.0.0.0:8090 `
  -PublicBaseUrl http://docpreview.example.local:8090 `
  -AllowedHosts "files.example.local,*.example.local" `
  -CenterAppSettingsPath C:\WebApps\MonitoringCenter\appsettings.json `
  -CenterPublicBaseUrl http://center.example.local:5000 `
  -OpenFirewallPort
```

也可以直接把 `.zip` 传给 `-Source`。

安装脚本会：

1. 将程序部署到独立目录。
2. 自动生成 API Key 和 32 字节会话 Header 加密 Key。
3. 限制密钥目录 ACL。
4. 注册开机自动启动的计划任务 `DocPreview-Gateway`。
5. 启动并检查 `/health`。
6. 指定 `-CenterAppSettingsPath` 时自动写入中心的 `DocPreview` 配置。

所有调用方的 Host 都必须出现在 `AllowedHosts` 中，否则网关会拒绝以这些
地址读取业务文件。

## 三、查看与修改 Key

安装后 Key 位于：

```text
C:\WebApps\DocPreview\secrets\api-key.txt
```

首次安装若需要显示 Key：

```powershell
.\deploy\Install-DocPreview.ps1 -Source .\DocPreview-Standalone-1.0.0-<时间戳> -ShowApiKey
```

自动轮换 API Key，并同步中心配置：

```powershell
.\deploy\Update-DocPreviewConfig.ps1 `
  -InstallDir C:\WebApps\DocPreview `
  -RotateApiKey `
  -CenterAppSettingsPath C:\WebApps\MonitoringCenter\appsettings.json
```

指定调用方 Key：

```powershell
.\deploy\Update-DocPreviewConfig.ps1 `
  -InstallDir C:\WebApps\DocPreview `
  -ApiKey "<新的APIKey>" `
  -CenterAppSettingsPath C:\WebApps\MonitoringCenter\appsettings.json
```

同步更新中心配置并显示一次 Key：

```powershell
.\deploy\Update-DocPreviewConfig.ps1 -InstallDir C:\WebApps\DocPreview -RotateApiKey -ShowApiKey
```

轮换时服务会短暂重启。未指定 `-CenterAppSettingsPath` 时，中心配置中的
`DocPreview:ApiKey` 必须同步修改。密钥不会写入日志。

## 四、常用配置

配置文件：

```text
C:\WebApps\DocPreview\config\docpreview.json
```

推荐通过脚本修改，避免遗漏中心配置同步：

```powershell
# 开放编辑和写回
.\deploy\Update-DocPreviewConfig.ps1 -InstallDir C:\WebApps\DocPreview -Edit enabled

# 只读部署
.\deploy\Update-DocPreviewConfig.ps1 -InstallDir C:\WebApps\DocPreview -Edit disabled

# 修改监听地址与公开地址
.\deploy\Update-DocPreviewConfig.ps1 `
  -InstallDir C:\WebApps\DocPreview `
  -Bind 0.0.0.0:8090 `
  -PublicBaseUrl http://docpreview.example.local:8090

# 修改允许访问的业务 Host
.\deploy\Update-DocPreviewConfig.ps1 `
  -InstallDir C:\WebApps\DocPreview `
  -AllowedHosts "sharepoint.example.local,fs01.example.local"
```

主要字段：

| 字段 | 作用 |
| --- | --- |
| `service.bind` | 网关监听地址 |
| `service.publicBaseUrl` | 调用方访问网关使用的地址 |
| `service.taskName` | Windows 计划任务名称 |
| `security.caller` | 与该 API Key 绑定的调用方名称 |
| `security.allowedHosts` | 允许下载和写回的业务文件 Host |
| `documents.editEnabled` | 是否允许编辑写回 |
| `documents.maxBytes` | 源文件/写回大小上限 |
| `ai.enabled` | 是否启用 AI 文档能力 |

## 五、AI Key

AI 是可选功能，默认关闭。启动 AI 后可以配置远程兼容接口的 Bearer Key：

```powershell
.\deploy\Update-DocPreviewConfig.ps1 `
  -InstallDir C:\WebApps\DocPreview `
  -Ai enabled `
  -AiProvider ollama `
  -AiBaseUrl http://ai.example.local:11434 `
  -AiModel deepseek-v4-flash `
  -AiApiKey "<AI服务Key>"
```

AI Key 保存在受 ACL 保护的 `secrets.json`，不放入普通配置文件。

## 六、升级

再次执行安装脚本并指向新部署包：

```powershell
.\deploy\Install-DocPreview.ps1 `
  -Source .\DocPreview-Standalone-1.1.0-<时间戳>.zip `
  -InstallDir C:\WebApps\DocPreview
```

升级会保留 `config`、`secrets`、`data` 和 `logs`，旧 `app` 会保留为
`app.bak-<时间戳>`。建议确认新版本健康后，再按保留策略清理旧版本目录。

## 七、运维命令

```powershell
# 状态
Get-ScheduledTask -TaskName DocPreview-Gateway

# 启动
Start-ScheduledTask -TaskName DocPreview-Gateway

# 停止
Stop-ScheduledTask -TaskName DocPreview-Gateway

# 健康检查
Invoke-RestMethod http://127.0.0.1:8090/health

# 日志
Get-Content C:\WebApps\DocPreview\logs\gateway.stderr.log -Tail 100
```

健康检查失败时依次核对：

1. 计划任务状态和 `gateway.stderr.log`。
2. `service.bind` 对应端口是否被占用。
3. `app\web\editor.html` 和 `app\fast-view\viewer.html` 是否存在。
4. 业务 Host 是否在 `allowedHosts`。
5. 中心 `DocPreview:BaseUrl` 与 `DocPreview:ApiKey` 是否匹配。
6. 写回失败时同时检查中心公开地址和业务系统访问权限。

## 八、生产部署建议

- 网关最好只允许中心服务器和受信任网段访问，不要直接暴露到互联网。
- 对外入口使用 HTTPS 反向代理，并保留 `/health` 监控。
- `data` 和 `logs` 放在容量可监控、可备份的数据盘。
- 密钥目录只允许 `SYSTEM` 和管理员读取，API Key 不进入聊天、日志或交付文档。
- 升级前备份 `config`、`secrets` 和 `sessions.sqlite3`。
- 部署包包含第三方许可文件；发布前由产品与法务确认文档渲染资源的再分发要求。
