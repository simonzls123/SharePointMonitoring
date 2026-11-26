<#
.SYNOPSIS
在中心库预配一台新服务器的 Agent 节点（server_node + agent_token），用于把 Agent 装到更多服务器。

.DESCRIPTION
Agent 首次心跳要求 Token 能解析出身份：Token 绑定 ServerNode（或按 AgentId 唯一匹配）。
本脚本一次性完成：
  1) 复用/新建 server_node（agent_id = 机器名）
  2) 生成 64 位随机 token，SHA-256(小写 hex) 写入 agent_token
  3) 明文 token 写到 -TokenFile，供随后的 Agent 部署脚本使用

.EXAMPLE
.\Provision-AgentNode.ps1 -AgentId WIN-BTK47LMFDFJ -ServerRole WFE -EnvironmentId 1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AgentId,
    [string]$ServerName = '',
    [string]$ServerRole = 'WFE',
    [long]$EnvironmentId = 1,
    [string]$IpAddress = '',
    [switch]$JoinExistingNode,
    [string]$ConnectionString,
    [string]$ConnectionStringFile,
    [string]$TokenFile = 'C:\SharePointMonitoring\tools\agent-token.txt',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\provision-agent-node.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 预配 Agent 节点 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
if ([string]::IsNullOrWhiteSpace($ServerName)) { $ServerName = $AgentId }
if ([string]::IsNullOrWhiteSpace($ConnectionString) -and $ConnectionStringFile) {
    if (-not (Test-Path -LiteralPath $ConnectionStringFile -PathType Leaf)) {
        throw "Connection string file does not exist: $ConnectionStringFile"
    }
    $connectionDocument = Get-Content -LiteralPath $ConnectionStringFile -Raw | ConvertFrom-Json
    $ConnectionString = [string]$connectionDocument.connectionString
}
if ([string]::IsNullOrWhiteSpace($ConnectionString)) {
    throw '-ConnectionString or -ConnectionStringFile is required'
}

Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
$cn.Open()

function Scalar([string]$sql) {
    $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 60
    $v = $c.ExecuteScalar()
    if ($null -eq $v -or $v -is [DBNull]) { return $null }
    return $v
}
function Exec([string]$sql) {
    $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 60
    return $c.ExecuteNonQuery()
}
function SqlStr([string]$s) { return "'" + $s.Replace("'", "''") + "'" }

W "== 环境表 =="
$c = $cn.CreateCommand(); $c.CommandText = 'SELECT id, name FROM environment ORDER BY id'
$rd = $c.ExecuteReader()
while ($rd.Read()) { W ("  environment {0} = {1}" -f $rd.GetValue(0), $rd.GetValue(1)) }
$rd.Close()

$nodeId = Scalar ("SELECT TOP 1 id FROM server_node WHERE agent_id = " + (SqlStr $AgentId) + " ORDER BY id")
if ($nodeId) {
    W ("已存在 server_node id={0}（agent_id={1}）——复用" -f $nodeId, $AgentId)
    Exec ("UPDATE server_node SET server_name={0}, server_role={1}, status='Unknown', machine_name={2} WHERE id={3}" -f (SqlStr $ServerName), (SqlStr $ServerRole), (SqlStr $ServerName), $nodeId) | Out-Null
} else {
    $sql = "INSERT INTO server_node (environment_id, server_name, server_role, agent_id, status, desired_config_version, machine_name{0}) " +
           "VALUES ({1}, {2}, {3}, {4}, 'Unknown', 0, {5}{6}); SELECT CAST(SCOPE_IDENTITY() AS bigint);"
    $sql = [string]::Format($sql,
        $(if ($IpAddress) { ', ip_address' } else { '' }),
        $EnvironmentId, (SqlStr $ServerName), (SqlStr $ServerRole), (SqlStr $AgentId), (SqlStr $ServerName),
        $(if ($IpAddress) { ', ' + (SqlStr $IpAddress) } else { '' }))
    $nodeId = Scalar $sql
    W ("已创建 server_node id={0}（agent_id={1}, env={2}, role={3}）" -f $nodeId, $AgentId, $EnvironmentId, $ServerRole)
}

$bytes = New-Object byte[] 32
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$plain = -join ($bytes | ForEach-Object { $_.ToString('x2') })
$sha = [System.Security.Cryptography.SHA256]::Create()
$hash = (($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($plain))) | ForEach-Object { $_.ToString('x2') }) -join ''
$tokenUpdate = "UPDATE agent_token SET token_hash={0}, enabled=1, server_node_id={1}, server_role={2} WHERE agent_id={3}" -f `
    (SqlStr $hash), $nodeId, (SqlStr $ServerRole), (SqlStr $AgentId)
$updated = Exec $tokenUpdate
if ($updated -eq 0) {
    Exec ("INSERT INTO agent_token (agent_id, token_hash, enabled, server_node_id, server_role, created_at) VALUES ({0}, {1}, 1, {2}, {3}, SYSUTCDATETIME())" -f (SqlStr $AgentId), (SqlStr $hash), $nodeId, (SqlStr $ServerRole)) | Out-Null
}
W ("已写入或更新 agent_token（绑定 server_node {0}）" -f $nodeId)
Set-Content -LiteralPath $TokenFile -Value ("agentId={0}`nserverNodeId={1}`ntoken={2}`ncreated={3:yyyy-MM-dd HH:mm:ss}" -f $AgentId, $nodeId, $plain, (Get-Date)) -Encoding UTF8
W ("明文 token 已写入 {0}" -f $TokenFile)
W ("token 已生成，长度 {0}；未输出明文前缀" -f $plain.Length)

$cn.Close()
W 'provision-agent-node-done'
