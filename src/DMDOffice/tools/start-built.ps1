param(
    [int]$Port = 3000,
    [string]$Prefix = "/office",
    [string]$Root = ""
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$repo = Split-Path -Parent (Split-Path -Parent $projectRoot)
$serveRoot = if ($Root) { (Resolve-Path -LiteralPath $Root).Path } else { Join-Path $projectRoot "out" }
$logDir = Join-Path $repo "output\playwright"
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$process = Start-Process `
    -FilePath "node" `
    -ArgumentList @(
        (Join-Path $PSScriptRoot "serve-built.mjs"),
        $serveRoot,
        "$Port",
        $Prefix
    ) `
    -WorkingDirectory $repo `
    -PassThru `
    -WindowStyle Hidden `
    -RedirectStandardOutput (Join-Path $logDir "dms-static.out.log") `
    -RedirectStandardError (Join-Path $logDir "dms-static.err.log")
$process.Id | Set-Content -LiteralPath (Join-Path $logDir "dms-static.pid")

$deadline = (Get-Date).AddSeconds(15)
$ready = $false
do {
    Start-Sleep -Milliseconds 300
    try {
        $response = Invoke-WebRequest "http://127.0.0.1:$Port$Prefix/editor.html?new=docx" `
            -UseBasicParsing `
            -TimeoutSec 2
        $ready = $response.StatusCode -eq 200
    } catch {
    }
} while (-not $ready -and (Get-Date) -lt $deadline)

@{ pid = $process.Id; ready = $ready; port = $Port; prefix = $Prefix } |
    ConvertTo-Json
