# SharePointMonitoring 部署文档增量覆盖

本覆盖包修正 README、部署文档，以及 `Install-MonitoringRole.ps1` 的说明文字。

`Install-MonitoringRole.ps1` 的执行逻辑与 r5 包一致，没有功能变化。

不包含：

- 程序 DLL。
- .NET 运行时。
- SQL 表结构。
- Windows 服务。
- IIS 配置。
- Agent Token 或真实账号密码。

覆盖后不需要重启服务，也不修改数据库、IIS 或计划任务。

## 适用版本

仅适用于已经解包的：

```text
2026.10.22-oneclick-singleaccount-r5
```

目标目录示例：

```text
C:\SharePointMonitoring\release\2026.10.22-oneclick-singleaccount-r5
```

## 1. 校验 ZIP

```powershell
$Zip = '.\SharePointMonitoring-2026.10.22-r5-Update.zip'
$Expected = ((Get-Content -LiteralPath ($Zip + '.sha256') -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
$Actual = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($Actual -ne $Expected) { throw '覆盖包哈希不一致' }
```

## 2. 解压覆盖工具

```powershell
$OverlayRoot = 'C:\SharePointMonitoring\incoming\r5-Update'
Expand-Archive -LiteralPath $Zip -DestinationPath $OverlayRoot -Force
```

## 3. 先检查

```powershell
& "$OverlayRoot\Apply-MonitoringOverlay.ps1" `
  -TargetRelease 'C:\SharePointMonitoring\release\2026.10.22-oneclick-singleaccount-r5' `
  -PlanOnly
```

预期：

```text
PLAN_READY
```

## 4. 覆盖

```powershell
& "$OverlayRoot\Apply-MonitoringOverlay.ps1" `
  -TargetRelease 'C:\SharePointMonitoring\release\2026.10.22-oneclick-singleaccount-r5'
```

预期：

```text
APPLIED
```

再次执行时显示 `ALREADY_CURRENT`，表示所有文档已是最新。

覆盖完成后无需重启任何服务。功能仍使用原来的 r5 程序二进制。
