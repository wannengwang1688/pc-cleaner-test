$ErrorActionPreference='Continue'
. .\probe-lib.ps1
Invoke-WebRequest 'https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.1.exe' -OutFile WeChatWin_4.2.1.exe
$p=Start-Process .\WeChatWin_4.2.1.exe -ArgumentList '/S' -PassThru -Wait; Log "install exit=$($p.ExitCode)"; Start-Sleep 5
KillWx
Log "run dual-test.ps1 visible"
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\dual-test.ps1; Log "dual exit=$LASTEXITCODE"
Snapshot 'P4_after' | Out-Null; Shot 'P4'
$log=Join-Path $env:APPDATA 'WangCleaner\wechat-dual.log'
if(Test-Path $log){ Log "DUALLOG:`n$(Get-Content $log -Raw)" } else { Log "NO DUAL LOG" }
KillWx
