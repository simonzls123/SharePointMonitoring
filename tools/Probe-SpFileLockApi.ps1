<# .SYNOPSIS 反射查看本机 Microsoft.SharePoint.SPFile 的 Lock/Unlock/CheckOut 重载签名（只读）。 #>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\spfile-lock-api.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# SPFile API " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
try {
    # 直接用 snapin 载入的类型反射（SP2019 的程序集在 16 hive，15 hive 路径在本机不存在）
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $t = [Microsoft.SharePoint.SPFile]
    W ("程序集 = " + $t.Assembly.Location)
    W '== 所有含 lock 的方法（不区分大小写）=='
    foreach ($m in $t.GetMethods() | Where-Object { $_.Name -match '(?i)lock' }) {
        $ps = ($m.GetParameters() | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', '
        W ("   " + $m.ReturnType.Name + " " + $m.Name + "(" + $ps + ")")
    }
    foreach ($name in @('Lock', 'Unlock', 'CheckOut', 'UndoCheckOut', 'CheckIn')) {
        W ("== " + $name + " ==")
        foreach ($m in $t.GetMethods() | Where-Object { $_.Name -eq $name }) {
            $ps = ($m.GetParameters() | ForEach-Object { $_.ParameterType.Name + ' ' + $_.Name }) -join ', '
            W ("   " + $m.ReturnType.Name + " " + $m.Name + "(" + $ps + ")")
        }
    }
} catch { W ('!!! 反射失败: ' + $_.Exception.Message) }
W 'spfile-lock-api-done'
