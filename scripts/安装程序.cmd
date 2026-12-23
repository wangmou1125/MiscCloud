@echo off
chcp 65001 >nul
title MiscCloud 安装程序
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0install.ps1" %*
if errorlevel 1 pause
exit /b %errorlevel%
