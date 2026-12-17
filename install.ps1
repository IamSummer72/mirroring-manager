$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $dir "mirroring-manager.exe"
$log = Join-Path $dir "install.log"
$run = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
function W([string]$s) { "$(Get-Date -Format o) $s" | Out-File -FilePath $log -Append -Encoding utf8 }
Get-Process -Name "mirroring-manager", "MonitorReturn" -ErrorAction SilentlyContinue | ForEach-Object { W ("stop old instance " + $_.ProcessName + " pid=" + $_.Id); Stop-Process -Id $_.Id -Force }
Start-Sleep -Milliseconds 500
if ((Get-ItemProperty $run -ErrorAction SilentlyContinue).MonitorReturn) { Remove-ItemProperty -Path $run -Name "MonitorReturn"; W "removed legacy autostart MonitorReturn" }
New-ItemProperty -Path $run -Name "mirroring-manager" -Value ('"' + $exe + '"') -PropertyType String -Force | Out-Null
W ("autostart registered: " + (Get-ItemProperty $run)."mirroring-manager")
Start-Process -FilePath $exe
Start-Sleep -Seconds 2
W ("running: " + ((Get-Process -Name "mirroring-manager" -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }) -join ","))
