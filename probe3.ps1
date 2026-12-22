$ErrorActionPreference='Continue'
. .\probe-lib.ps1
$url='https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.1.exe'
Invoke-WebRequest $url -OutFile WeChatWin_4.2.1.exe
$p=Start-Process .\WeChatWin_4.2.1.exe -ArgumentList '/S' -PassThru -Wait; Log "install exit=$($p.ExitCode)"
Start-Sleep 5
$exe="$env:ProgramFiles\Tencent\Weixin\Weixin.exe"; $wd=Split-Path $exe
Log "EXE=$exe version=$((Get-Item $exe).VersionInfo.FileVersion)"
Add-Type -TypeDefinition (Get-Content .\wxmutex.cs -Raw)
KillWx
Start-Process $exe -WorkingDirectory $wd; Start-Sleep 12; Snapshot 'H_one' | Out-Null
$ps=@(Get-Process Weixin -ErrorAction SilentlyContinue)
$log=New-Object 'System.Collections.Generic.List[string]'
$closed=[WxMutex]::CloseWeChatMutexes([int[]]@($ps|%{$_.Id}), $log)
foreach($l in $log){Log $l}
Log "closed=$closed"
Start-Process $exe -WorkingDirectory $wd; Start-Sleep 12; $h=Snapshot 'H_after_mutex_close_second'; Shot 'H_mutex'
# again: close mutexes in both, launch third
$ps=@(Get-Process Weixin -ErrorAction SilentlyContinue)
$log2=New-Object 'System.Collections.Generic.List[string]'
$closed2=[WxMutex]::CloseWeChatMutexes([int[]]@($ps|%{$_.Id}), $log2)
foreach($l in $log2){Log $l}
Log "closed2=$closed2"
Start-Process $exe -WorkingDirectory $wd; Start-Sleep 12; $h3=Snapshot 'H_third'; Shot 'H_third'
KillWx
Log "RESULT H wins=$($h.wins) procs=$($h.procs) H3 wins=$($h3.wins) procs=$($h3.procs) closed=$closed closed2=$closed2"
