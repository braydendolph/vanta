@echo off
rem Installs Vanta for this user (no admin needed). See install.ps1 for options.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
if errorlevel 1 pause
