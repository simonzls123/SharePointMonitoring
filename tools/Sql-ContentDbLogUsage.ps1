<#
.SYNOPSIS
内容库事务日志使用率：只读取证（默认），可选执行标准处置（BACKUP LOG / DBCC SHRINKFILE）。

.DESCRIPTION
背景（2026-09-23 现场）：中心预警报 `SQL_LOG_USAGE Red：WSS_Content 日志使用率 94%`。
查下来是 **FULL 恢复模型 + 从来没有日志备份**（msdb 备份历史里只有 8 月的测试库备份）——
日志无从截断、只会一直涨，涨满后 SharePoint 写入会直接失败。这是环境/DBA 问题，不是产品缺陷，
但产品把它**报出来了**，而且这里给出标准处置。

本脚本（在 SharePoint/SQL 同一侧执行，用集成认证）：
  1) 取证：恢复模型、日志总大小/已用、log_reuse_wait、最近一次日志备份时间、日志盘剩余空间；
  2) -Execute：执行 `BACKUP LOG <db> TO DISK`（**非破坏性**：只截断不活动的 VLF，不删数据），
     备份文件落在 SQL 实例的默认备份目录；
  3) -Shrink：备份后再 `DBCC SHRINKFILE(<log>, <TargetSizeMb>)` 把日志文件收缩回目标大小（可选）；
  4) 处置后再取证一遍。

.EXAMPLE
# 只看事实
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Sql-ContentDbLogUsage.ps1 -ScriptArguments '-Database WSS_Content' -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\sql-log-usage.log -LogDoneMarker sql-log-usage-done
# 实际处置
... -ScriptArguments '-Database WSS_Content -Execute -Shrink -TargetSizeMb 256'
#>
[CmdletBinding()]
param(
    [string]$Database = 'WSS_Content',
    [string]$SqlServer = '192.0.2.6',
    [switch]$Execute,
    [switch]$FullBackup,
    [switch]$Shrink,
    [int]$TargetSizeMb = 256,
    [string]$BackupDir = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sql-log-usage.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 内容库日志使用率 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME + " db=" + $Database) -Encoding UTF8
Add-Type -AssemblyName System.Data

function Sql([string]$q, [switch]$AsScalar) {
    $cs = "Server=$SqlServer;Database=master;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;Connect Timeout=10"
    $cn = New-Object System.Data.SqlClient.SqlConnection $cs
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand(); $cmd.CommandText = $q; $cmd.CommandTimeout = 600
        if ($AsScalar) { return $cmd.ExecuteScalar() }
        $rd = $cmd.ExecuteReader()
        $rows = @()
        while ($rd.Read()) {
            $row = [ordered]@{}
            for ($i = 0; $i -lt $rd.FieldCount; $i++) {
                # 防御：无别名的聚合列列名是空串，直接塞进 [pscustomobject] 会抛
                # "无法处理参数，因为参数 name 的值无效"（第一版写 SELECT TOP 1 CAST(...) 就踩了这个）
                $n = $rd.GetName($i)
                if ([string]::IsNullOrWhiteSpace($n)) { $n = 'col' + $i }
                $row[$n] = $rd.GetValue($i)
            }
            $rows += [pscustomobject]$row
        }
        $rd.Close()
        return $rows
    } finally { $cn.Close() }
}

function Facts([string]$tag) {
    W ''
    W ("== " + $tag + " ==")
    # 注意：FILEPROPERTY('SpaceUsed') 只对**当前数据库**有效，在 master 上下文里查别的库会返回 NULL
    # （第一版就是这么写的，结果 "已用= MB"）。改用 DBCC SQLPERF(LOGSPACE)，它在任何上下文都能跨库取值。
    $d = Sql ("SELECT name, recovery_model_desc, log_reuse_wait_desc FROM sys.databases WHERE name = '$Database'")
    $mf = Sql ("SELECT physical_name, size*8/1024 AS log_size_mb FROM sys.master_files WHERE database_id = DB_ID('$Database') AND type_desc='LOG'")
    # 注意整数除法：size*8/1024/1024 全是 int → 小于 1GB 的库会打印成 0GB（第一版就是这个坑）
    $df = Sql ("SELECT physical_name, CAST(size*8/1024.0/1024 AS decimal(10,2)) AS data_size_gb FROM sys.master_files WHERE database_id = DB_ID('$Database') AND type_desc='ROWS'")
    $sp = Sql "DBCC SQLPERF(LOGSPACE)" | Where-Object { $_.'Database Name' -eq $Database }
    foreach ($r in $d) { W ("  恢复模型={0}  log_reuse_wait={1}" -f $r.recovery_model_desc, $r.log_reuse_wait_desc) }
    foreach ($r in @($sp)) { W ("  日志文件={0:n0} MB  使用率={1}%" -f $r.'Log Size (MB)', $r.'Log Space Used (%)') }
    foreach ($r in @($df)) { W ("  数据文件={0:n0} GB  路径={1}" -f $r.data_size_gb, $r.physical_name) }
    foreach ($r in @($mf)) { W ("  日志路径={0}（配置大小 {1:n0} MB）" -f $r.physical_name, $r.log_size_mb) }
    # 备份可行性：各盘剩余空间 + 默认备份目录所在盘
    try {
        # xp_fixeddrives 返回两列（"drive"、"MB free"）：逐列取值，别只读第一列
        foreach ($r in @(Sql "EXEC master.dbo.xp_fixeddrives")) {
            $vals = @($r.PSObject.Properties | ForEach-Object { [string]$_.Value })
            W ("  盘 {0} 剩余 {1} MB" -f $vals[0], $vals[1])
        }
    } catch { }
    try {
        $bdir = Sql "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))" -AsScalar
        if ($bdir) {
            $broot = [IO.Path]::GetPathRoot($bdir).TrimEnd(':', '\')
            $free = $null
            foreach ($r in @(Sql "EXEC master.dbo.xp_fixeddrives")) {
                $vals = @($r.PSObject.Properties | ForEach-Object { [string]$_.Value })
                if ($vals[0] -eq $broot) { $free = $vals[1] }
            }
            if ($free) { W ("  默认备份目录={0}（盘 {1} 剩余 {2} MB）" -f $bdir, $broot, $free) }
            else { W ("  默认备份目录={0}（盘 {1} 剩余未知）" -f $bdir, $broot) }
        }
    } catch { }
    $b = Sql ("SELECT TOP 1 type, backup_finish_date, CAST(backup_size/1048576.0 AS decimal(10,1)) AS size_mb FROM msdb.dbo.backupset WHERE database_name = '$Database' AND type = 'L' ORDER BY backup_finish_date DESC")
    if ($b) { W ("  最近一次**日志**备份：{0}（{1} MB）" -f $b[0].backup_finish_date, $b[0].size_mb) } else { W '  最近一次**日志**备份：从来没有（这就是日志涨不停的原因）' }
    $drv = ($f | Select-Object -First 1).log_path
    if ($drv) {
        $root = [IO.Path]::GetPathRoot($drv)
        try {
            $free = (Get-PSDrive -Name $root.TrimEnd(':', '\') -ErrorAction Stop).Free / 1GB
            W ("  日志所在盘 {0} 剩余 {1:n1} GB" -f $root, $free)
        } catch { }
    }
}

Facts '1. 处置前'

if ($Execute) {
    W ''
    W '== 2. 执行处置 =='
    if (-not $BackupDir) {
        $BackupDir = (Sql "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))" -AsScalar)
        if (-not $BackupDir) { $BackupDir = 'C:\SharePointMonitoring\sqlbackup' }
    }
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'

    # 2.0 完整备份（可选）：FULL 恢复模型下**没有完整备份就无法做日志备份**
    #     （现场实测报 "无法执行 BACKUP LOG，因为当前没有数据库备份"），
    #     而且没有完整备份 = 出事时没有任何还原点。备份是加法的，不会删数据。
    if ($FullBackup) {
        $bak = Join-Path $BackupDir ("{0}_full_{1}.bak" -f $Database, $stamp)
        W ("  完整备份到：{0}" -f $bak)
        try {
            Sql ("BACKUP DATABASE [$Database] TO DISK = N'$bak' WITH INIT, COMPRESSION, CHECKSUM, STATS = 10") | Out-Null
            # 备份文件在 **SQL 服务器**上，本脚本跑在 SharePoint 服务器上看不到它 →
            # 大小一律从 msdb 里读（第一版用 Get-Item，结果打印成 0 MB，容易让人误以为没备份成功）
            $sz = (Sql ("SELECT TOP 1 CAST(backup_size/1048576.0 AS decimal(10,1)) AS backup_mb FROM msdb.dbo.backupset WHERE database_name='$Database' AND type='D' ORDER BY backup_finish_date DESC") | Select-Object -First 1).backup_mb
            W ("  BACKUP DATABASE 完成，备份集大小 {0} MB" -f $sz)
        } catch { W ('  !!! BACKUP DATABASE 失败：' + $_.Exception.Message) }
    }

    $file = Join-Path $BackupDir ("{0}_log_{1}.trn" -f $Database, $stamp)
    W ("  备份到：{0}" -f $file)
    try {
        # STATS 的合法范围是 1–100（写 0 会直接报 "值 '0' 不在 STATS 参数的取值范围内"，
        # 第一版就踩了这个 —— 好在失败被显式打出来、没有静默放过）
        Sql ("BACKUP LOG [$Database] TO DISK = N'$file' WITH INIT, COMPRESSION, STATS = 10") | Out-Null
        W '  BACKUP LOG 完成'
    } catch { W ('  !!! BACKUP LOG 失败：' + $_.Exception.Message) }

    if ($Shrink) {
        W ("== 3. 收缩日志文件到 {0} MB（可选）==" -f $TargetSizeMb)
        $logical = (Sql ("SELECT name FROM sys.master_files WHERE database_id = DB_ID('$Database') AND type_desc = 'LOG'") | Select-Object -First 1).name
        try {
            # DBCC SHRINKFILE 必须在**目标库的上下文**里执行：直接在 master 里跑会报
            # "在 sys.database_files 中找不到数据库 master 的文件 WSS_Content_log"（第一版踩过）
            Sql ("USE [$Database]; DBCC SHRINKFILE (N'$logical', $TargetSizeMb);") | Out-Null
            W '  SHRINKFILE 完成'
        } catch { W ('  !!! SHRINKFILE 失败：' + $_.Exception.Message) }
    }
    Facts '4. 处置后'
} else {
    W ''
    W '（只读取证模式；要真正处置加 -Execute，必要时再加 -Shrink）'
}
W 'sql-log-usage-done'
