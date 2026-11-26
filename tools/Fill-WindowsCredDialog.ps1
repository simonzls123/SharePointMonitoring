<#
.SYNOPSIS
把用户名/口令填进 Windows 凭据对话框（"Windows 安全中心 → 输入您的凭据"）。

.DESCRIPTION
现场用它复现/验证"WebDAV/Office 打开归档文件时弹账号框"这一步：
找到标题含"安全中心"/"Security"的顶层对话框 → 置顶 → 输入 用户名 → TAB → 口令 → ENTER。
SendKeys 对 `!` 等字符需要转义，这里做了转义处理。

用法：pwsh -File tools/Fill-WindowsCredDialog.ps1 -User 'CONTOSO\svc-monitoring' -Password '***'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$User,
    [Parameter(Mandatory = $true)][string]$Password,
    [string]$TitlePattern = '安全中心|Security|Windows Security|连接到'
)
$ErrorActionPreference = 'Stop'
Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices; using System.Collections.Generic;
public class CredDlg {
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
  delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hWnd);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int n);
  public static List<string> Titled() {
    var res = new List<string>();
    EnumWindows((h, l) => { int len = GetWindowTextLength(h); if (len > 0 && IsWindowVisible(h)) { var sb = new StringBuilder(len+2); GetWindowText(h, sb, sb.Capacity); res.Add(h.ToInt64() + "|" + sb.ToString()); } return true; }, IntPtr.Zero);
    return res;
  }
}
"@

Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices; using System.Collections.Generic;
public class CredKids {
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumWindowsProc lpEnumFunc, IntPtr lParam);
  delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern int GetClassName(IntPtr hWnd, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr w, string l);
  [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
  public static List<string> Kids(long parent) {
    var res = new List<string>();
    EnumChildWindows(new IntPtr(parent), (h, l) => {
      var t = new StringBuilder(512); GetWindowText(h, t, 512);
      var c = new StringBuilder(256); GetClassName(h, c, 256);
      res.Add(h.ToInt64()+"|"+c.ToString()+"|"+(IsWindowVisible(h)?"VIS":"HID")+"|"+t.ToString());
      return true;
    }, IntPtr.Zero);
    return res;
  }
}
"@
$hit = [CredDlg]::Titled() | Where-Object { $_ -match $TitlePattern } | Select-Object -First 1
if (-not $hit) { Write-Output '找不到凭据对话框（窗口标题不匹配）'; exit 2 }
$parts = $hit -split '\|', 2
$hwnd = [IntPtr][int64]$parts[0]
Write-Output ("命中对话框：{0}（hwnd={1}）" -f $parts[1], $hwnd)
[void][CredDlg]::ShowWindow($hwnd, 9)
[void][CredDlg]::SetForegroundWindow($hwnd)
Start-Sleep -Milliseconds 800

$kids = [CredKids]::Kids($hwnd.ToInt64())
Write-Output '--- 子控件 ---'
$kids | ForEach-Object { Write-Output ("  " + $_) }

$edits = @($kids | Where-Object { $_ -match '\|Edit\|VIS\|' })
if ($edits.Count -ge 2) {
  $uH = [IntPtr][int64](($edits[0] -split '\|')[0])
  $pH = [IntPtr][int64](($edits[1] -split '\|')[0])
  [void][CredKids]::SendMessage($uH, 0x000C, [IntPtr]::Zero, $User)      # WM_SETTEXT
  [void][CredKids]::SendMessage($pH, 0x000C, [IntPtr]::Zero, $Password)
  Write-Output ("已写入用户名/口令（Edit 数={0}）" -f $edits.Count)
  $ok = @($kids | Where-Object { $_ -match '\|Button\|VIS\|' -and $_ -match '确定|OK|是\(&Y\)' }) | Select-Object -First 1
  if ($ok) {
    $bH = [IntPtr][int64](($ok -split '\|')[0])
    [void][CredKids]::SendMessage($bH, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)   # BM_CLICK
    Write-Output ("已点击按钮: " + ($ok -split '\|')[3])
  } else { Write-Output '没找到确定按钮' }
} else {
  Write-Output ("Edit 控件不足（{0} 个），回退 SendKeys" -f $edits.Count)
  function Esc([string]$s) { $s -replace '([+^%~(){}\[\]])', '{$1}' -replace '!', '{!}' }
  $wsh = New-Object -ComObject WScript.Shell
  [void]$wsh.SendKeys((Esc $User)); Start-Sleep -Milliseconds 300
  [void]$wsh.SendKeys('{TAB}'); Start-Sleep -Milliseconds 300
  [void]$wsh.SendKeys((Esc $Password)); Start-Sleep -Milliseconds 300
  [void]$wsh.SendKeys('{ENTER}')
  Write-Output '已用 SendKeys 填入并回车'
}
