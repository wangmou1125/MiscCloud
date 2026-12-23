@echo off
chcp 65001 >nul
rem 卸载入口：调用同目录的 uninstall.ps1，并把全部参数（如 -Silent）原样转发；-STA 供确认对话框使用。
title MiscCloud 卸载程序
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0uninstall.ps1" %*
if errorlevel 1 pause
exit /b %errorlevel%
