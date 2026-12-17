Get-Process -Name "mirroring-manager", "MonitorReturn" -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "mirroring-manager" -ErrorAction SilentlyContinue
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "MonitorReturn" -ErrorAction SilentlyContinue
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class X { [DllImport("user32.dll")] public static extern int SetDisplayConfig(uint a, IntPtr b, uint c, IntPtr d, uint f); }'
[X]::SetDisplayConfig(0, [IntPtr]::Zero, 0, [IntPtr]::Zero, 0x84) | Out-Null
