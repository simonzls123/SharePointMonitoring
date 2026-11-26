<#
.SYNOPSIS
查看/新增 agent_token（生产 Token 发放）。默认只列出现状；-CreateTokenFor 才写库。

.DESCRIPTION
中心用 SHA-256(小写 hex) 校验 agent token。归档 Agent 现场用的是演示 token（Agent 日志自己会告警），
生产必须换成专属 token。本脚本：
  - 不带参数：列出所有 token（agent_id / 启用 / 过期 / 绑定节点）
  - -CreateTokenFor <agentId>：生成 64 位随机 token、写入 agent_token、并打印明文（仅本次输出，请立即落到配置里）

.EXAMPLE
.\Sql-AgentTokens.ps1
.\Sql-AgentTokens.ps1 -CreateTokenFor DP-AGENT-1 -ServerNodeId 68 -ServerRole ARCHIVE
#>
[CmdletBinding()]
param(
    [string]$ConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=False',
    [string]$CreateTokenFor = '',
    [int]$ServerNodeId = 0,
    [string]$ServerRole = '',
    [string]$TokenFile = 'C:\SharePointMonitoring\tools\agent-token.txt',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sql-agent-tokens.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# agent_token " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
$cn.Open()
W ("已连接：{0}" -f $cn.DataSource)

function RunQuery([string]$sql) {
    $cmd = $cn.CreateCommand()
    $cmd.CommandText = $sql
    $cmd.CommandTimeout = 60
    $rd = $cmd.ExecuteReader()
    $lines = New-Object System.Collections.ArrayList
    $cols = @()
    for ($i = 0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
    [void]$lines.Add("  列: " + ($cols -join ' | '))
    while ($rd.Read()) {
        $vals = @()
        for ($i = 0; $i -lt $rd.FieldCount; $i++) {
            $vals += $(if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) })
        }
        [void]$lines.Add("  " + ($vals -join ' | '))
    }
    $rd.Close()
    return $lines
}

W "== 现有 agent_token =="
foreach ($line in (RunQuery 'SELECT id, agent_id, enabled, server_node_id, server_role, created_at, expires_at FROM agent_token ORDER BY id')) { W $line }

if ([string]::IsNullOrWhiteSpace($CreateTokenFor)) { W "（未指定 -CreateTokenFor，仅查看）"; $cn.Close(); W 'sql-agent-tokens-done'; return }

# 生成 + 写库（不覆盖旧 token：追加新行，便于平滑轮换/回滚）
$bytes = New-Object byte[] 32
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$plain = -join ($bytes | ForEach-Object { $_.ToString('x2') })
$sha = [System.Security.Cryptography.SHA256]::Create()
$hash = (($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($plain))) | ForEach-Object { $_.ToString('x2') }) -join ''

$existing = RunQuery ("SELECT COUNT(1) AS n FROM agent_token WHERE agent_id = '" + $CreateTokenFor.Replace("'", "''") + "'")
W ("为 {0} 生成新 token（该 agent_id 现有 {1} 条 token）" -f $CreateTokenFor, ($existing | Select-Object -Last 1))

$cmd = $cn.CreateCommand()
$cmd.CommandText = @'
INSERT INTO agent_token (agent_id, token_hash, enabled, server_node_id, server_role, created_at)
VALUES (@a, @h, 1, @n, @r, SYSUTCDATETIME())
'@
$null = $cmd.Parameters.AddWithValue('@a', $CreateTokenFor)
$null = $cmd.Parameters.AddWithValue('@h', $hash)
$null = $cmd.Parameters.AddWithValue('@n', $(if ($ServerNodeId -gt 0) { $ServerNodeId } else { [DBNull]::Value }))
$null = $cmd.Parameters.AddWithValue('@r', $(if ($ServerRole) { $ServerRole } else { [DBNull]::Value }))
$affected = $cmd.ExecuteNonQuery()
W ("已插入 {0} 行" -f $affected)
Set-Content -LiteralPath $TokenFile -Value ("agentId={0}`ntoken={1}`ncreated={2:yyyy-MM-dd HH:mm:ss}" -f $CreateTokenFor, $plain, (Get-Date)) -Encoding UTF8
W ("明文 token 已写入 {0}（请落到 agent 配置后按需删除该文件）" -f $TokenFile)
W ("明文（本次输出）: {0}" -f $plain)

$cn.Close()
W 'sql-agent-tokens-done'
