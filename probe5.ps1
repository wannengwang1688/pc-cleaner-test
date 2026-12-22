$ErrorActionPreference='Continue'
$url="https://dldir1v6.qq.com/weixin/Universal/Windows/WeChatWin_4.2.1.exe"
Invoke-WebRequest -Uri $url -OutFile WeChatWin_4.2.1.exe
$p=Start-Process .\WeChatWin_4.2.1.exe -ArgumentList '/S' -PassThru -Wait
Write-Host "install exit $($p.ExitCode)"
$exe="$env:ProgramFiles\Tencent\Weixin\Weixin.exe"
Write-Host "version $((Get-Item $exe).VersionInfo.FileVersion)"
function WxCount{ @(Get-Process Weixin -ErrorAction SilentlyContinue | Where-Object {$_.MainWindowHandle -ne 0}).Count }
function KillWx{ Get-Process Weixin -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 3 }
function Trial($name,$batText){
  for($i=1;$i -le 3;$i++){
    KillWx
    $bat="$env:TEMP\dual-$name.bat"
    [IO.File]::WriteAllText($bat,$batText,[Text.Encoding]::GetEncoding(936))
    Start-Process $bat
    $end=(Get-Date).AddSeconds(45)
    while((Get-Date) -lt $end -and (WxCount) -lt 2){ Start-Sleep -Milliseconds 500 }
    Start-Sleep 3
    Write-Host "TRIAL $name #$i windows=$(WxCount) pids=$((Get-Process Weixin -ErrorAction SilentlyContinue).Id -join ',')"
  }
}
$head="@echo off`r`nset `"WX=$exe`"`r`n"
Trial "A2lines" ($head+"start `"`" `"%WX%`"`r`nstart `"`" `"%WX%`"`r`n")
Trial "Bsameline" ($head+"start `"`" `"%WX%`" & start `"`" `"%WX%`"`r`n")
Trial "C4lines" ($head+("start `"`" `"%WX%`"`r`n"*4))
Trial "Dforloop" ($head+"for /l %%i in (1,1,4) do start `"`" `"%WX%`"`r`n")
KillWx
Write-Host "PROBE DONE"
