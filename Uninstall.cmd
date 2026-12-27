@echo off
title XBwake
rem Runs scripts\uninstall.ps1. The execution policy is only bypassed for this one script.
if not exist "%~dp0scripts\uninstall.ps1" goto packed
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\uninstall.ps1"
goto end
:packed
echo The other XBwake files are missing. If you opened this inside the ZIP file,
echo close it, right-click the ZIP, choose "Extract All" and try again from the new folder.
:end
echo.
pause
