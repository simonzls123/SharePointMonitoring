<#
.SYNOPSIS
诊断"Agent 调中心 401"：打印 Agent 配置里的 Token/中心地址，并用该 Token 直接打两个 Agent 接口。
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\AgentSom\e2e-agent1.config.json',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agenttoken.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
if (-not (Test-Path -LiteralPath $ConfigPath)) { W "配置不存在：$ConfigPath"; W 'diag-agenttoken-done'; return }
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
W ("配置：AgentId={0} Center={1} Token=[{2}] len={3} SiteUrls={4}" -f $cfg.AgentId, $cfg.CenterBaseUrl, $cfg.Token, ($cfg.Token | Measure-Object -Character).Characters, ($cfg.SiteUrls -join ','))

$h = @{ 'X-Agent-Token' = $cfg.Token; 'X-User' = $cfg.AgentId }
foreach ($p in @("/api/archive/agent/policies?siteUrl=$([uri]::EscapeDataString($SiteUrl))", '/api/archive/agents/monitor')) {
    try {
        $r = Invoke-WebRequest -Uri ($cfg.CenterBaseUrl.TrimEnd('/') + $p) -Headers $h -UseBasicParsing -TimeoutSec 30 -SkipHttpErrorCheck
        $body = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { [string]$r.Content }
        W ("{0} => {1} | {2}" -f $p, [int]$r.StatusCode, $body.Substring(0, [Math]::Min(120, $body.Length)))
    } catch { W ("{0} => 异常 {1}" -f $p, $_.Exception.Message) }
}
W 'diag-agenttoken-done'
