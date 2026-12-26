<#
.SYNOPSIS
  安装或更新 MiscCloud 到当前用户指定的文件夹。
.DESCRIPTION
  可在解压的发布包 scripts 目录中运行，也可在已安装目录里重新运行以更换位置。
  处理内容：识别轻量/自包含版、选择并校验安装目录、结束旧进程、复制程序和脚本、
  创建开始菜单快捷方式、保留/开启自启动、写卸载登记、清理旧安装目录。
.PARAMETER InstallDir
  目标文件夹；不传且不是 -NoPrompt 时会弹出文件夹选择器。
.PARAMETER AutoStart
  写入当前用户 Run 值，登录后带 --autostart 启动。
.PARAMETER SelfContained
  从发布包安装时强制选自带 .NET 的版本（否则自动检测 .NET 10 Desktop Runtime）。
.PARAMETER NoLaunch
  安装后不自动启动 MiscCloud。
.PARAMETER NoPrompt
  不弹选择器，直接采用建议/默认目录（用于脚本化安装）。
#>
[CmdletBinding()]
param(
    [string]$InstallDir,
    [switch]$AutoStart,
    [switch]$SelfContained,
    [switch]$NoLaunch,
    [switch]$NoPrompt
)

$ErrorActionPreference = 'Stop'

# ---- 路径与注册表位置 ----
$scriptDir = $PSScriptRoot
$root = Split-Path -Parent $scriptDir
$dist = Join-Path $root 'dist'
$light = Join-Path $dist 'MiscCloud.exe'
$full = Join-Path $dist 'MiscCloud-self-contained.exe'
$settingsKey = 'HKCU:\Software\MiscCloud'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MiscCloud'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$defaultDir = Join-Path $env:LOCALAPPDATA 'Programs\MiscCloud'
$pf86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')

# 读取注册表字符串；键/值不存在或读取失败时统一返回空。
function Get-RegString([string]$path, [string]$name) {
    try {
        $p = Get-ItemProperty -Path $path -Name $name -ErrorAction Stop
        return [string]$p.$name
    } catch { return $null }
}

# 优先用 WinForms FolderBrowserDialog 选目录；无图形环境时退回 Read-Host。
# 返回空表示用户取消，调用脚本会以 exit 0 退出。
function Select-InstallDirectory([string]$start) {
    try {
        Add-Type -AssemblyName System.Windows.Forms
        $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
        $dialog.Description = '选择 MiscCloud 的安装文件夹（可为空文件夹；选择后会安装到这里）'
        $dialog.ShowNewFolderButton = $true
        if (-not [string]::IsNullOrWhiteSpace($start)) {
            if (Test-Path -LiteralPath $start) { $dialog.SelectedPath = $start }
            else {
                $parent = Split-Path -Parent $start
                if ($parent -and (Test-Path -LiteralPath $parent)) { $dialog.SelectedPath = $parent }
            }
        }
        $result = $dialog.ShowDialog()
        if ($result -eq [System.Windows.Forms.DialogResult]::OK) { return $dialog.SelectedPath }
        return $null
    } catch {
        Write-Host ('无法显示文件夹选择窗口：' + $_.Exception.Message)
        $answer = Read-Host ('请输入安装文件夹（直接回车使用默认：' + $start + '）')
        if ([string]::IsNullOrWhiteSpace($answer)) { return $start }
        return $answer
    }
}

# 记住上次安装位置（新版来自设置，旧版来自卸载登记）；供改目录时建议目录和清理旧目录。
$previousDir = Get-RegString $settingsKey 'InstallDir'
if ([string]::IsNullOrWhiteSpace($previousDir)) { $previousDir = Get-RegString $uninstallKey 'InstallLocation' }
if ([string]::IsNullOrWhiteSpace($previousDir) -and (Test-Path -LiteralPath (Join-Path $defaultDir 'MiscCloud.exe'))) {
    $previousDir = $defaultDir
}

# Works both from the extracted release package (scripts + dist) and from the
# installed folder (where MiscCloud.exe sits next to this script).
# 发布包模式：dist 下有两个 exe；否则视为已安装目录中的重装/移动。
$packageMode = (Test-Path -LiteralPath $light) -and (Test-Path -LiteralPath $full)
if ($packageMode) {
    $hasDotnet10 = $false
    try {
        $shared = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
        if (Test-Path -LiteralPath $shared) {
            $hasDotnet10 = @(Get-ChildItem -LiteralPath $shared -Directory | Where-Object { $_.Name -match '^10\.' }).Count -gt 0
        }
    } catch { }
    $useSelfContained = $SelfContained -or -not $hasDotnet10
    $source = if ($useSelfContained) { $full } else { $light }
} elseif (Test-Path -LiteralPath (Join-Path $scriptDir 'MiscCloud.exe')) {
    $source = Join-Path $scriptDir 'MiscCloud.exe'
    $useSelfContained = $null
    $packageMode = $false
} else {
    throw '找不到 MiscCloud 的程序文件。请在发布包的 scripts 文件夹中运行本脚本，或在已安装文件夹中运行。'
}

# ---- 决定目标目录；-NoPrompt 时不交互，直接使用建议的目录 ----
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $suggested = if (-not [string]::IsNullOrWhiteSpace($previousDir)) { $previousDir } else { $defaultDir }
    if ($NoPrompt) {
        $InstallDir = $suggested
    } else {
        $InstallDir = Select-InstallDirectory $suggested
        if ([string]::IsNullOrWhiteSpace($InstallDir)) {
            Write-Host '已取消安装。'
            exit 0
        }
    }
}

# ---- 目录规范化与安全校验：禁止直接装到盘符根、系统目录或用户主目录 ----
$InstallDir = [Environment]::ExpandEnvironmentVariables($InstallDir).Trim()
if (-not [System.IO.Path]::IsPathRooted($InstallDir)) { $InstallDir = Join-Path (Get-Location).Path $InstallDir }
$InstallDir = [System.IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$destDir = $InstallDir
$dest = Join-Path $destDir 'MiscCloud.exe'

$driveRoot = [System.IO.Path]::GetPathRoot($InstallDir).TrimEnd('\')
$forbidden = @($driveRoot, $env:WINDIR, $env:ProgramFiles, $pf86, $env:USERPROFILE, $env:LOCALAPPDATA, $env:APPDATA, $env:ProgramData)
foreach ($f in $forbidden) {
    if ($f -and ($InstallDir.TrimEnd('\') -ieq $f.TrimEnd('\'))) {
        throw ('不能直接安装到这个系统文件夹：' + $InstallDir + '。请选择一个专用子文件夹。')
    }
}

# ---- 结束正在运行的旧实例，再复制当前版本与安装/卸载辅助脚本 ----
New-Item -ItemType Directory -Force -Path $destDir | Out-Null

Get-Process -Name MiscCloud -ErrorAction SilentlyContinue | ForEach-Object {
    try { $_.Kill() } catch { }
}
Start-Sleep -Milliseconds 500

if ([System.IO.Path]::GetFullPath($source) -ne [System.IO.Path]::GetFullPath($dest)) {
    Copy-Item -LiteralPath $source -Destination $dest -Force
}

# Keep a usable installer and uninstaller inside the installed folder too.
$aux = @('install.ps1', 'uninstall.ps1', '安装程序.cmd', '卸载程序.cmd')
foreach ($name in $aux) {
    $from = Join-Path $scriptDir $name
    $to = Join-Path $destDir $name
    if (-not (Test-Path -LiteralPath $from)) {
        if ([System.IO.Path]::GetFullPath($from) -eq [System.IO.Path]::GetFullPath($to)) { continue }
        throw ('缺少安装文件：' + $from)
    }
    if ([System.IO.Path]::GetFullPath($from) -eq [System.IO.Path]::GetFullPath($to)) { continue }
    Copy-Item -LiteralPath $from -Destination $to -Force
}

# ---- 开始菜单快捷方式（指向新 exe，工作目录为安装目录） ----
$programs = [Environment]::GetFolderPath('Programs')
$shortcutPath = Join-Path $programs 'MiscCloud.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $dest
$shortcut.WorkingDirectory = $destDir
$shortcut.Description = 'MiscCloud - 网易云音乐任务栏播控'
$shortcut.IconLocation = ($dest + ',0')
$shortcut.Save()

# 如果原来已开机启动（自动更新时）或本次传了 -AutoStart，就用新路径刷新 Run 值。
$existing = Get-ItemProperty -Path $runKey -Name MiscCloud -ErrorAction SilentlyContinue
if ($AutoStart -or $null -ne $existing) {
    Set-ItemProperty -Path $runKey -Name MiscCloud -Value ('"' + $dest + '" --autostart')
}

# Remember this location for future installs and Windows "Installed apps".
New-Item -Path $settingsKey -Force | Out-Null
Set-ItemProperty -Path $settingsKey -Name InstallDir -Value $destDir

# ---- 写“应用和功能”卸载登记：显示版本、图标、卸载/静默卸载命令等 ----
$psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$uninstallScript = Join-Path $destDir 'uninstall.ps1'
$uninstallCommand = '"' + $psExe + '" -NoProfile -ExecutionPolicy Bypass -File "' + $uninstallScript + '"'
$version = '1.0.1'
try {
    $pv = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($dest).ProductVersion
    if (-not [string]::IsNullOrWhiteSpace($pv)) { $version = ($pv -split '\+')[0] }
} catch { }
$estimatedKb = [int][Math]::Ceiling((Get-Item -LiteralPath $dest).Length / 1KB)

New-Item -Path $uninstallKey -Force | Out-Null
Set-ItemProperty -Path $uninstallKey -Name DisplayName -Value 'MiscCloud 网易云音乐任务栏播控'
Set-ItemProperty -Path $uninstallKey -Name DisplayVersion -Value $version
Set-ItemProperty -Path $uninstallKey -Name Publisher -Value 'MiscCloud'
Set-ItemProperty -Path $uninstallKey -Name InstallLocation -Value $destDir
Set-ItemProperty -Path $uninstallKey -Name DisplayIcon -Value $dest
Set-ItemProperty -Path $uninstallKey -Name UninstallString -Value $uninstallCommand
Set-ItemProperty -Path $uninstallKey -Name QuietUninstallString -Value ($uninstallCommand + ' -Silent')
Set-ItemProperty -Path $uninstallKey -Name NoModify -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name NoRepair -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name EstimatedSize -Value $estimatedKb -Type DWord

# If this run moved the installation, remove the files we own from the old
# location after this script has time to return (the launcher .cmd can briefly
# hold its own file in that folder).
if (-not [string]::IsNullOrWhiteSpace($previousDir)) {
    $prev = $previousDir.TrimEnd('\')
    if (($prev -ine $destDir) -and (Test-Path -LiteralPath $prev)) {
        $owned = @('MiscCloud.exe', 'MiscCloud-self-contained.exe', 'install.ps1', 'uninstall.ps1', '安装程序.cmd', '卸载程序.cmd')
        foreach ($name in $owned) {
            Remove-Item -LiteralPath (Join-Path $prev $name) -Force -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $prev) {
            $left = @(Get-ChildItem -LiteralPath $prev -Force -ErrorAction SilentlyContinue)
            if ($left.Count -eq 0) { Remove-Item -LiteralPath $prev -Force -ErrorAction SilentlyContinue }
        }
        if (Test-Path -LiteralPath $prev) {
            $q = $prev.Replace("'", "''")
            $cleanup = "Start-Sleep -Milliseconds 900; Remove-Item -LiteralPath '$q' -Recurse -Force -ErrorAction SilentlyContinue"
            Start-Process -FilePath 'powershell.exe' -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', $cleanup) | Out-Null
        }
    }
}

# ---- 安装完成，除非 -NoLaunch，否则启动新版本 ----
if (-not $NoLaunch) {
    Start-Process -FilePath $dest -WorkingDirectory $destDir
}

Write-Host ''
Write-Host 'MiscCloud 已安装。'
Write-Host ('  程序：' + $dest)
Write-Host ('  安装文件夹：' + $destDir)
if ($packageMode) {
    Write-Host ('  版本：' + $(if ($useSelfContained) { '自包含版（无需 .NET）' } else { '轻量版（使用已安装的 .NET 10 Desktop Runtime）' }))
}
Write-Host ('  开机自动启动：' + $(if ($null -ne (Get-ItemProperty -Path $runKey -Name MiscCloud -ErrorAction SilentlyContinue)) { '已开启' } else { '未开启（托盘右键菜单可开启）' }))
Write-Host '该文件夹里还带有「安装程序.cmd」（可重新选择安装文件夹）和「卸载程序.cmd」。'
Write-Host '卸载会清除安装文件、快捷方式、开机启动、托盘设置和本地日志等使用数据。'
