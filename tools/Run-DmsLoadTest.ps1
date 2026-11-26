<#
.SYNOPSIS
在 Windows 工作站/服务器上对真实 SharePoint URL 执行一次小型 HTTP 负载并写入容量压测档案。

.DESCRIPTION
使用当前 Windows 身份（集成认证）发出 GET 请求，记录 P50/P75/P95/P99、错误数和实际 RPS。
这不是替代 2000/5000 目标压测的负载发生器；用于验证压测档案链、入口连通性和分档执行流程。

.EXAMPLE
.\Run-DmsLoadTest.ps1 -TargetUrl 'http://192.0.2.4/' -TargetConcurrentUsers 5000 -Concurrency 4 -DurationSeconds 30 -PercentOfTarget 1

.EXAMPLE
.\Run-DmsLoadTest.ps1 -TargetUrl 'http://192.0.2.4/' -Paths '/','/sites/CodexArchive/' -TargetConcurrentUsers 5000 -Concurrency 10 -DurationSeconds 20
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$TargetUrl,
    [string[]]$Paths = @(),
    [string]$ApiBase = 'http://192.0.2.3:5000',
    [string]$ApiUser = 'CONTOSO\svc-monitoring',
    [string]$ApiRole = 'SystemAdmin',
    [string]$RunName = '',
    [int]$TargetConcurrentUsers = 1,
    [int]$Concurrency = 1,
    [int]$DurationSeconds = 30,
    [int]$PercentOfTarget = 100,
    [long]$RunId = 0
)
$ErrorActionPreference = 'Stop'
if ($Concurrency -lt 1 -or $DurationSeconds -lt 1 -or $TargetConcurrentUsers -lt 1) {
    throw 'Concurrency、DurationSeconds、TargetConcurrentUsers 必须大于 0'
}
if ($PercentOfTarget -lt 1 -or $PercentOfTarget -gt 110) {
    throw 'PercentOfTarget 必须在 1..110 之间'
}
if (!$RunName) { $RunName = "DMS 真实入口 smoke $(Get-Date -Format 'yyyy-MM-dd HH:mm')" }
$requestUrls = @()
foreach ($path in @($Paths)) {
    if ([string]::IsNullOrWhiteSpace([string]$path)) { continue }
    $value = ([string]$path).Trim()
    if ($value -match '^https?://') { $requestUrls += $value }
    else { $requestUrls += ($TargetUrl.TrimEnd('/') + '/' + $value.TrimStart('/')) }
}
if ($requestUrls.Count -eq 0) { $requestUrls = @($TargetUrl) }

try {
    $httpAssembly = [System.Net.Http.HttpClient].Assembly
} catch {
    # Windows PowerShell 5.1 does not load System.Net.Http until requested.
    $httpAssembly = [System.Reflection.Assembly]::LoadWithPartialName('System.Net.Http')
}
if (-not $httpAssembly) { throw '无法加载 System.Net.Http' }
$typeReferences = @($httpAssembly.Location, 'System.Core.dll')
$loadTestSource = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

public sealed class DmsLoadResult
{
    public DmsLoadResult()
    {
        StatusCounts = new Dictionary<int, int>();
    }

    public long RequestCount { get; set; }
    public long ErrorCount { get; set; }
    public decimal RpsAvg { get; set; }
    public int P50Ms { get; set; }
    public int P75Ms { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public Dictionary<int, int> StatusCounts { get; set; }
}

public static class DmsLoadRunner
{
    public static async Task<DmsLoadResult> RunAsync(string[] urls, int concurrency, int durationSeconds)
    {
        if (urls == null || urls.Length == 0) throw new ArgumentException("urls is empty");
        var latencies = new List<int>();
        long errors = 0;
        var requestIndex = 0;
        var gate = new object();
        var statusCounts = new Dictionary<int, int>();
        var stop = DateTime.UtcNow.AddSeconds(durationSeconds);
        var handler = new HttpClientHandler { UseDefaultCredentials = true, AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SharePointMonitoring-Capacity/1.0");
        var started = Stopwatch.StartNew();
        var tasks = Enumerable.Range(0, concurrency).Select(async _ =>
        {
            while (DateTime.UtcNow < stop)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var current = Interlocked.Increment(ref requestIndex);
                    var url = urls[(current & int.MaxValue) % urls.Length];
                    using (var response = await client.GetAsync(url).ConfigureAwait(false))
                    {
                        var status = (int)response.StatusCode;
                        if (status >= 400) Interlocked.Increment(ref errors);
                        int count;
                        lock (gate)
                            statusCounts[status] = statusCounts.TryGetValue(status, out count) ? count + 1 : 1;
                    }
                    sw.Stop();
                    lock (gate) latencies.Add((int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds));
                }
                catch
                {
                    Interlocked.Increment(ref errors);
                    int count;
                    lock (gate)
                    {
                        latencies.Add((int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds));
                        statusCounts[0] = statusCounts.TryGetValue(0, out count) ? count + 1 : 1;
                    }
                }
            }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        started.Stop();
        client.Dispose();
        lock (gate)
        {
            latencies.Sort();
            var result = new DmsLoadResult
            {
                RequestCount = latencies.Count,
                ErrorCount = errors,
                RpsAvg = started.Elapsed.TotalSeconds > 0
                    ? Math.Round((decimal)latencies.Count / (decimal)started.Elapsed.TotalSeconds, 3) : 0,
                StatusCounts = statusCounts
            };
            result.P50Ms = At(latencies, 0.50);
            result.P75Ms = At(latencies, 0.75);
            result.P95Ms = At(latencies, 0.95);
            result.P99Ms = At(latencies, 0.99);
            return result;
        }
    }

    private static int At(List<int> values, double p)
    {
        if (values.Count == 0) return 0;
        var index = (int)Math.Ceiling(values.Count * p) - 1;
        if (index < 0) index = 0;
        if (index >= values.Count) index = values.Count - 1;
        return values[index];
    }
}
'@
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    Add-Type -ReferencedAssemblies $typeReferences -TypeDefinition $loadTestSource
} else {
    # PowerShell 7 supplies the shared-framework references (including LINQ and collections).
    Add-Type -TypeDefinition $loadTestSource
}

$headers = @{ 'X-User' = $ApiUser; 'X-Role' = $ApiRole }
if ($RunId -le 0) {
    $createBody = @{
            name = $RunName
            targetUrl = $TargetUrl
            targetConcurrentUsers = $TargetConcurrentUsers
            scenarioJson = (@{ type = 'smoke'; method = 'GET'; paths = $requestUrls; note = 'real entrance; not a formal 2000/5000 test' } | ConvertTo-Json -Compress)
            notes = 'Run-DmsLoadTest.ps1; result represents this real HTTP sample only'
        } | ConvertTo-Json -Depth 5
    $created = Invoke-RestMethod -Uri ($ApiBase.TrimEnd('/') + '/api/load-tests') -Method Post -Headers $headers `
        -ContentType 'application/json; charset=utf-8' -Body ([System.Text.Encoding]::UTF8.GetBytes($createBody))
    $RunId = [long]$created.id
}
Invoke-RestMethod -Uri ($ApiBase.TrimEnd('/') + "/api/load-tests/$RunId/start") -Method Post -Headers $headers | Out-Null
Write-Host ("运行压测 RunId={0} target={1} concurrency={2} duration={3}s percent={4}" -f $RunId, $TargetUrl, $Concurrency, $DurationSeconds, $PercentOfTarget)
$stepStartedUtc = (Get-Date).ToUniversalTime()
$result = [DmsLoadRunner]::RunAsync([string[]]$requestUrls, $Concurrency, $DurationSeconds).GetAwaiter().GetResult()
$stepFinishedUtc = (Get-Date).ToUniversalTime()
$statusText = ($result.StatusCounts.GetEnumerator() | Sort-Object Key |
    ForEach-Object { "{0}={1}" -f $_.Key, $_.Value }) -join ','
$step = @{
    percentOfTarget = $PercentOfTarget
    concurrency = $Concurrency
    durationSeconds = $DurationSeconds
    startedUtc = $stepStartedUtc.ToString('o')
    finishedUtc = $stepFinishedUtc.ToString('o')
    requestCount = $result.RequestCount
    errorCount = $result.ErrorCount
    rpsAvg = $result.RpsAvg
    p50Ms = $result.P50Ms
    p75Ms = $result.P75Ms
    p95Ms = $result.P95Ms
    p99Ms = $result.P99Ms
    status = if ($result.ErrorCount -eq 0) { 'Pass' } else { 'Degraded' }
    notes = "real HTTP GET; concurrency=$Concurrency; paths=$($requestUrls.Count); target=$TargetConcurrentUsers; status=$statusText; not a formal 2000/5000 test"
} | ConvertTo-Json
$stepBody = [System.Text.Encoding]::UTF8.GetBytes($step)
Invoke-RestMethod -Uri ($ApiBase.TrimEnd('/') + "/api/load-tests/$RunId/steps") -Method Post -Headers $headers `
    -ContentType 'application/json; charset=utf-8' -Body $stepBody | Out-Null
$finishBody = @{ status = if ($result.ErrorCount -eq 0) { 'Completed' } else { 'Failed' }; notes = 'real HTTP smoke completed' } | ConvertTo-Json
Invoke-RestMethod -Uri ($ApiBase.TrimEnd('/') + "/api/load-tests/$RunId/finish") -Method Post -Headers $headers `
    -ContentType 'application/json; charset=utf-8' -Body ([System.Text.Encoding]::UTF8.GetBytes($finishBody)) | Out-Null
Write-Host ("完成：requests={0} errors={1} rps={2} p50={3} p75={4} p95={5} p99={6}" -f $result.RequestCount, $result.ErrorCount, $result.RpsAvg, $result.P50Ms, $result.P75Ms, $result.P95Ms, $result.P99Ms)
Write-Host ("archive: {0}/api/load-tests/{1}" -f $ApiBase.TrimEnd('/'), $RunId)
