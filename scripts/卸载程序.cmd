@echo off
chcp 65001 >nul
title MiscCloud 卸载程序
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0uninstall.ps1" %*
if errorlevel 1 pause
exit /b %errorlevel%
