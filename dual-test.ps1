$ErrorActionPreference='SilentlyContinue'
$exe0='C:\Program Files\Tencent\Weixin\Weixin.exe'
$logFile=Join-Path $env:APPDATA 'WangCleaner\wechat-dual.log'
function WLog($m){ try{ Add-Content -Path $logFile -Value ("["+(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')+"] "+$m) -Encoding UTF8 }catch{} }
function ExeInDir($d){
 if(-not $d){return $null}
 if(Test-Path $d -PathType Leaf){ if($d -match '(Weixin|WeChat)\.exe$'){return $d}; return $null }
 if(-not (Test-Path $d)){return $null}
 foreach($n in @('Weixin.exe','WeChat.exe')){ $p=Join-Path $d $n; if(Test-Path $p){return $p} }
 $best=$null;$bt=[datetime]::MinValue
 foreach($sf in Get-ChildItem $d -Directory -ErrorAction SilentlyContinue){
  foreach($n in @('Weixin.exe','WeChat.exe')){ $p=Join-Path $sf.FullName $n
   if(Test-Path $p){ $t=(Get-Item $p).LastWriteTime; if($t -gt $bt){$bt=$t;$best=$p} } }
 }
 return $best
}
function FindWeChat{
 $r=ExeInDir $exe0; if($r){return $r}
 try{ $r=ExeInDir (Get-ItemProperty 'HKCU:\Software\WangCleaner' -ErrorAction Stop).WeChatExePath; if($r){return $r} }catch{}
 foreach($k in @('HKCU:\Software\Tencent\Weixin','HKCU:\Software\Tencent\WeChat','HKLM:\SOFTWARE\Tencent\Weixin','HKLM:\SOFTWARE\WOW6432Node\Tencent\Weixin','HKLM:\SOFTWARE\Tencent\WeChat')){
  try{ $r=ExeInDir (Get-ItemProperty $k -ErrorAction Stop).InstallPath; if($r){return $r} }catch{}
 }
 foreach($d in Get-PSDrive -PSProvider FileSystem){
  foreach($rel in @('Program Files\Tencent\Weixin','Program Files (x86)\Tencent\Weixin','Program Files\Tencent\WeChat','Program Files (x86)\Tencent\WeChat','Tencent\Weixin','Tencent\WeChat','Weixin','WeChat')){
   $r=ExeInDir (Join-Path $d.Root $rel); if($r){return $r}
  }
  # 自定义目录一层：如 D:\VX\Weixin\Weixin.exe
  foreach($sf in Get-ChildItem $d.Root -Directory -ErrorAction SilentlyContinue){
   $r=ExeInDir (Join-Path $sf.FullName 'Weixin'); if($r){return $r}
   $r=ExeInDir (Join-Path $sf.FullName 'WeChat'); if($r){return $r}
  }
 }
 return $null
}
function WxWins{ @(Get-Process Weixin,WeChat -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 }) }
function Launch($exe){ Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) }
function WaitCount($target,$sec){
 $end=(Get-Date).AddSeconds($sec)
 while((Get-Date) -lt $end){ if((WxWins).Count -ge $target){return $true}; Start-Sleep -Milliseconds 500 }
 return ((WxWins).Count -ge $target)
}
$exe=FindWeChat
WLog "start exe=$exe wins=$((WxWins).Count)"
if(-not $exe){
 Add-Type -AssemblyName System.Windows.Forms
 [System.Windows.Forms.MessageBox]::Show("没找到微信。`r`n请先安装微信（工具里「应用安装」装微信，官网版），装完再点一下工具里的“微信双开”。",'微信双开') | Out-Null
 exit 1
}
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class WxMutex {
 [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
 [DllImport("ntdll.dll")] static extern int NtQueryObject(IntPtr h, int cls, IntPtr buf, int len, out int ret);
 [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
 [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, uint access, bool inherit, uint options);
 [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
 [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
 [StructLayout(LayoutKind.Sequential)]
 struct Entry { public IntPtr Object; public IntPtr Pid; public IntPtr Handle; public uint GrantedAccess; public ushort Creator; public ushort TypeIndex; public uint Attrs; public uint Reserved; }
 static string QueryString(IntPtr h, int cls) {
   int len = 1024;
   while (len <= 65536) {
     IntPtr buf = Marshal.AllocHGlobal(len);
     try {
       int ret; int st = NtQueryObject(h, cls, buf, len, out ret);
       if (st == 0) {
         ushort slen = Marshal.ReadInt16(buf, 0) == 0 ? (ushort)0 : (ushort)Marshal.ReadInt16(buf, 0);
         IntPtr ptr = Marshal.ReadIntPtr(buf, IntPtr.Size);
         if (slen == 0 || ptr == IntPtr.Zero) return "";
         return Marshal.PtrToStringUni(ptr, slen / 2);
       }
       if (ret > len) { len = ret + 256; continue; }
       return null;
     } finally { Marshal.FreeHGlobal(buf); }
   }
   return null;
 }
 public static int CloseWeChatMutexes(int[] pids, List<string> log) {
   var pidSet = new HashSet<int>(pids);
   int len = 1 << 20; IntPtr buf = IntPtr.Zero; int closed = 0;
   try {
     while (true) {
       buf = Marshal.AllocHGlobal(len);
       int ret; int st = NtQuerySystemInformation(64, buf, len, out ret);
       if (st == 0) break;
       Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
       if (ret > len) { len = ret + (1 << 20); continue; }
       if (log != null) log.Add("NtQuerySystemInformation status=" + st.ToString("X8"));
       return -1;
     }
     long count = Marshal.ReadIntPtr(buf, 0).ToInt64();
     int entrySize = Marshal.SizeOf(typeof(Entry));
     IntPtr first = new IntPtr(buf.ToInt64() + IntPtr.Size * 2);
     var srcProcs = new Dictionary<int, IntPtr>();
     try {
       for (long i = 0; i < count; i++) {
         Entry e = (Entry)Marshal.PtrToStructure(new IntPtr(first.ToInt64() + i * entrySize), typeof(Entry));
         int pid = e.Pid.ToInt32();
         if (!pidSet.Contains(pid)) continue;
         IntPtr srcProc;
         if (!srcProcs.TryGetValue(pid, out srcProc)) { srcProc = OpenProcess(0x0040, false, pid); srcProcs[pid] = srcProc; }
         if (srcProc == IntPtr.Zero) continue;
         IntPtr dup;
         if (!DuplicateHandle(srcProc, e.Handle, GetCurrentProcess(), out dup, 0, false, 0x00000002)) continue;
         try {
           string type = QueryString(dup, 2);
           if (type != "Mutant") continue;
           string name = QueryString(dup, 1);
           if (name == null) continue;
           if (log != null && name.Length > 0) log.Add("mutant pid=" + pid + " handle=" + e.Handle.ToInt64().ToString("X") + " name=" + name);
           if (name.EndsWith("XWeChat_App_Instance_Identity_Mutex_Name") || name.EndsWith("XWeChat_XWEB_Instance_Identity_Mutex_Name") || name.EndsWith("_WeChat_App_Instance_Identity_Mutex_Name")) {
             IntPtr dup2;
             bool ok = DuplicateHandle(srcProc, e.Handle, GetCurrentProcess(), out dup2, 0, false, 0x00000001 | 0x00000002);
             if (ok) { CloseHandle(dup2); closed++; if (log != null) log.Add("CLOSED " + name); }
             else if (log != null) log.Add("close failed " + name + " err=" + Marshal.GetLastWin32Error());
           }
         } finally { CloseHandle(dup); }
       }
     } finally { foreach (var kv in srcProcs) if (kv.Value != IntPtr.Zero) CloseHandle(kv.Value); }
   } finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
   return closed;
 }
}
'@
function CloseMutex{
 $pids=@(Get-Process Weixin,WeChat -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
 if($pids.Count -eq 0){return 0}
 $lg=New-Object 'System.Collections.Generic.List[string]'
 $n=[WxMutex]::CloseWeChatMutexes([int[]]$pids,$lg)
 foreach($l in $lg){ WLog $l }
 WLog "closed mutex=$n"
 return $n
}
$before=(WxWins).Count
$ok=$false
try{
 if($before -eq 0){
  # 没开：两次紧挨着启动（实测 4.2.1 出两个登录窗口）；不够再关互斥体补一个
  Launch $exe; Launch $exe
  $ok=WaitCount 2 25
  if(-not $ok){ CloseMutex | Out-Null; Launch $exe; $ok=WaitCount 2 25 }
 } else {
  # 已开着：普通再启动只会激活旧窗口（实测），先关单实例互斥体再启动才多一个
  CloseMutex | Out-Null; Launch $exe
  $ok=WaitCount ($before+1) 25
  if(-not $ok){ CloseMutex | Out-Null; Launch $exe; $ok=WaitCount ($before+1) 25 }
 }
}catch{ WLog "error $_" }
$after=(WxWins).Count
WLog "done before=$before after=$after ok=$ok"
if(-not $ok){
 Add-Type -AssemblyName System.Windows.Forms
 [System.Windows.Forms.MessageBox]::Show("微信双开没成功：现在有 $after 个微信窗口。`r`n路径：$exe`r`n打开工具重新点一下“微信双开”再试；还不行把这个提示截图发给卖家。",'微信双开') | Out-Null
 exit 1
}
