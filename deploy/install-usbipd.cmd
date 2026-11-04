@echo off
rem Double-click to install usbipd-win. Extra arguments are passed through, e.g.:
rem   install-usbipd.cmd -AllowedRemoteAddress 192.168.1.20
rem Clear PSModulePath so Windows PowerShell 5.1 does not load PowerShell 7 modules
rem when launched from a pwsh terminal.
set "PSModulePath="
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Usbipd.ps1" %*
exit /b %ERRORLEVEL%
