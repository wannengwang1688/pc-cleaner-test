$ErrorActionPreference='Continue'
function Log($m){ Write-Host "[$(Get-Date -Format HH:mm:ss)] $m" }
Add-Type @"
using System;using System.Runtime.InteropServices;using System.Text;using System.Collections.Generic;
public class W {
 public delegate bool EnumProc(IntPtr h, IntPtr l);
 [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h,StringBuilder s,int n);
 [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h,StringBuilder s,int n);
 public static List<string> Wins(HashSet<uint> pids){
  var r=new List<string>();
  EnumWindows((h,l)=>{ uint pid; GetWindowThreadProcessId(h,out pid);
   if(pids.Contains(pid)&&IsWindowVisible(h)){ var t=new StringBuilder(256);GetWindowText(h,t,256);var c=new StringBuilder(256);GetClassName(h,c,256);
    r.Add(pid+"|"+h+"|"+c+"|"+t); } return true; },IntPtr.Zero);
  return r;
 }
}
"@
function Snapshot($label){
 $ps=@(Get-Process Weixin,WeChat -ErrorAction SilentlyContinue)
 $pids=New-Object 'System.Collections.Generic.HashSet[uint32]'
 foreach($p in $ps){[void]$pids.Add([uint32]$p.Id)}
 $wins=[W]::Wins($pids)
 Log "SNAP $label procs=$($ps.Count) pids=$(($ps|%{$_.Id}) -join ',') visibleWins=$($wins.Count)"
 foreach($w in $wins){Log "  WIN $w"}
 foreach($p in $ps){Log "  PROC $($p.Id) path=$($p.Path) title=$($p.MainWindowTitle) handle=$($p.MainWindowHandle)"}
 return @{procs=$ps.Count;wins=$wins.Count}
}
function KillWx{ Get-Process Weixin,WeChat -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep 3 }
function Shot($name){
 try{ Add-Type -AssemblyName System.Windows.Forms,System.Drawing
  $b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp=New-Object System.Drawing.Bitmap $b.Width,$b.Height
  $g=[System.Drawing.Graphics]::FromImage($bmp);$g.CopyFromScreen($b.Location,[System.Drawing.Point]::Empty,$b.Size)
  New-Item -ItemType Directory -Force shots|Out-Null
  $bmp.Save("shots\$name.png");$g.Dispose();$bmp.Dispose();Log "SHOT $name"
 }catch{Log "SHOT FAIL $_"}
}
# download + silent install official
$url='https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.1.exe'
Log "download $url"
Invoke-WebRequest $url -OutFile WeChatWin_4.2.1.exe
Log "installer bytes=$((Get-Item WeChatWin_4.2.1.exe).Length)"
