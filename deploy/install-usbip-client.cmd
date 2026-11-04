@echo off
rem Double-click to install the usbip-win2 client driver (use devices shared by other PCs).
rem A reboot is required afterwards.
rem Clear PSModulePath so Windows PowerShell 5.1 does not load PowerShell 7 modules
rem when launched from a pwsh terminal.
set "PSModulePath="
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Usbipd.ps1" -Component Client %*
exit /b %ERRORLEVEL%
