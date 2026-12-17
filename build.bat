@echo off
cd /d "%~dp0"
taskkill /im mirroring-manager.exe /f >nul 2>&1
timeout /t 1 /nobreak >nul
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:winexe /optimize+ /out:mirroring-manager.exe /win32icon:mirroring-manager.ico /resource:mirroring-manager.ico,mirroring-manager.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll mirroring-manager.cs > build.txt 2>&1
echo exit=%ERRORLEVEL% >> build.txt
