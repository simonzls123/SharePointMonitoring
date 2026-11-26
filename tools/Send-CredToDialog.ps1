<#
.SYNOPSIS
用**系统级 SendInput（Unicode 按键）**把用户名/口令敲进当前前台凭据对话框。

.DESCRIPTION
现代"Windows 安全中心"凭据框是独立进程里的新式控件：WScript.Shell.SendKeys 与 WM_SETTEXT 都进不去
（实测：子控件里根本没有 Edit）。SendInput 是"真实键盘事件"，与用户手敲等价，会送到当前焦点控件。

用法：pwsh -File tools/Send-CredToDialog.ps1 -User 'CONTOSO\svc-monitoring' -Password '***'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$User,
    [Parameter(Mandatory = $true)][string]$Password,
    [string]$TitlePattern = '安全中心|Security|Windows Security',
    [switch]$NoEnter
)
$ErrorActionPreference = 'Stop'
Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices; using System.Collections.Generic;
public class KbSend {
  [StructLayout(LayoutKind.Sequential)] struct INPUT { public int type; public KEYBDINPUT ki; public int pad1; public int pad2; }
  [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  const int INPUT_KEYBOARD = 1; const uint KEYEVENTF_UNICODE = 0x0004; const uint KEYEVENTF_KEYUP = 0x0002;
  [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] p, int cb);
  [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
  delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hWnd);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int n);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  public static IntPtr Find(string pat) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => { int len = GetWindowTextLength(h); if (len > 0 && IsWindowVisible(h)) { var sb = new StringBuilder(len+2); GetWindowText(h, sb, sb.Capacity); if (System.Text.RegularExpressions.Regex.IsMatch(sb.ToString(), pat)) { found = h; return false; } } return true; }, IntPtr.Zero);
    return found;
  }
  public static string ForeTitle() { var h = GetForegroundWindow(); var sb = new StringBuilder(512); GetWindowText(h, sb, 512); return sb.ToString(); }
  static void Key(char c) {
    var arr = new INPUT[2];
    arr[0].type = INPUT_KEYBOARD; arr[0].ki.wScan = c; arr[0].ki.dwFlags = KEYEVENTF_UNICODE;
    arr[1].type = INPUT_KEYBOARD; arr[1].ki.wScan = c; arr[1].ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
    SendInput(2, arr, Marshal.SizeOf(typeof(INPUT)));
  }
  static void Vk(ushort vk) {
    var arr = new INPUT[2];
    arr[0].type = INPUT_KEYBOARD; arr[0].ki.wVk = vk;
    arr[1].type = INPUT_KEYBOARD; arr[1].ki.wVk = vk; arr[1].ki.dwFlags = KEYEVENTF_KEYUP;
    SendInput(2, arr, Marshal.SizeOf(typeof(INPUT)));
  }
  public static void TypeText(string s) { foreach (var c in s) { Key(c); System.Threading.Thread.Sleep(25); } }
  public static void Tab() { Vk(0x09); System.Threading.Thread.Sleep(200); }
  public static void Enter() { Vk(0x0D); }
}
"@

$h = [KbSend]::Find($TitlePattern)
if ($h -eq [IntPtr]::Zero) { Write-Output '找不到凭据对话框'; exit 2 }
Write-Output ("对话框 hwnd=" + $h)
[void][KbSend]::ShowWindow($h, 9)
[void][KbSend]::SetForegroundWindow($h)
Start-Sleep -Milliseconds 900
Write-Output ("当前前台窗口: " + [KbSend]::ForeTitle())
[KbSend]::TypeText($User)
Start-Sleep -Milliseconds 300
[KbSend]::Tab()
[KbSend]::TypeText($Password)
Start-Sleep -Milliseconds 300
if (-not $NoEnter) { [KbSend]::Enter() }
Write-Output '已用 SendInput 输入凭据'
