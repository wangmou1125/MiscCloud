@echo off
chcp 65001 >nul
rem 安装入口：调用同目录的 install.ps1，并把全部参数（如 -InstallDir）原样转发；-STA 供文件夹选择器使用。
title MiscCloud 安装程序
powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -File "%~dp0install.ps1" %*
if errorlevel 1 pause
exit /b %errorlevel%
