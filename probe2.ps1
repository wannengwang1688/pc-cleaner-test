$ErrorActionPreference='Continue'
. .\probe-lib.ps1
$url='https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.1.exe'
Invoke-WebRequest $url -OutFile WeChatWin_4.2.1.exe
$p=Start-Process .\WeChatWin_4.2.1.exe -ArgumentList '/S' -PassThru -Wait; Log "install exit=$($p.ExitCode)"
Start-Sleep 5
$exe="$env:ProgramFiles\Tencent\Weixin\Weixin.exe"; $wd=Split-Path $exe
Log "EXE=$exe version=$((Get-Item $exe).VersionInfo.FileVersion)"
# E: one running fully, plain second launch
KillWx; Start-Process $exe -WorkingDirectory $wd; Start-Sleep 12; Snapshot 'E_one' | Out-Null
Start-Process $exe -WorkingDirectory $wd; Start-Sleep 8; $e=Snapshot 'E_plain_second'; Shot 'E_plain_second'
# F: one running, two rapid launches
Start-Process $exe -WorkingDirectory $wd; Start-Process $exe -WorkingDirectory $wd; Start-Sleep 8; $f=Snapshot 'F_rapid_two_more'; Shot 'F'
KillWx
# G: mutex via handle.exe
Invoke-WebRequest 'https://download.sysinternals.com/files/Handle.zip' -OutFile Handle.zip
Expand-Archive Handle.zip -DestinationPath handle -Force
$handle=(Get-ChildItem handle -Filter 'handle64.exe' -Recurse|Select-Object -First 1).FullName
if(-not $handle){$handle=(Get-ChildItem handle -Filter 'handle.exe' -Recurse|Select-Object -First 1).FullName}
Log "handle=$handle"
Start-Process $exe -WorkingDirectory $wd; Start-Sleep 12; Snapshot 'G_one' | Out-Null
$out=& $handle -accepteula -a -p Weixin 2>&1 | Out-String
Log "HANDLE DUMP:`n$out"
$lines=$out -split "`n" | Where-Object { $_ -match 'Mutant' }
foreach($l in $lines){ Log "MUTANT $l" }
KillWx
Log "RESULT E wins=$($e.wins) procs=$($e.procs) F wins=$($f.wins) procs=$($f.procs)"
