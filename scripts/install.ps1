[CmdletBinding()]
param(
    [string]$InstallDir,
    [switch]$AutoStart,
    [switch]$SelfContained,
    [switch]$NoLaunch,
    [switch]$NoPrompt
)

$ErrorActionPreference = 'Stop'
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

function Get-RegString([string]$path, [string]$name) {
    try {
        $p = Get-ItemProperty -Path $path -Name $name -ErrorAction Stop
        return [string]$p.$name
    } catch { return $null }
}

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

$previousDir = Get-RegString $settingsKey 'InstallDir'
if ([string]::IsNullOrWhiteSpace($previousDir)) { $previousDir = Get-RegString $uninstallKey 'InstallLocation' }
if ([string]::IsNullOrWhiteSpace($previousDir) -and (Test-Path -LiteralPath (Join-Path $defaultDir 'MiscCloud.exe'))) {
    $previousDir = $defaultDir
}

# Works both from the extracted release package (scripts + dist) and from the
# installed folder (where MiscCloud.exe sits next to this script).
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

$programs = [Environment]::GetFolderPath('Programs')
$shortcutPath = Join-Path $programs 'MiscCloud.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $dest
$shortcut.WorkingDirectory = $destDir
$shortcut.Description = 'MiscCloud - 网易云音乐任务栏播控'
$shortcut.IconLocation = ($dest + ',0')
$shortcut.Save()

$existing = Get-ItemProperty -Path $runKey -Name MiscCloud -ErrorAction SilentlyContinue
if ($AutoStart -or $null -ne $existing) {
    Set-ItemProperty -Path $runKey -Name MiscCloud -Value ('"' + $dest + '" --autostart')
}

# Remember this location for future installs and Windows "Installed apps".
New-Item -Path $settingsKey -Force | Out-Null
Set-ItemProperty -Path $settingsKey -Name InstallDir -Value $destDir

$psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$uninstallScript = Join-Path $destDir 'uninstall.ps1'
$uninstallCommand = '"' + $psExe + '" -NoProfile -ExecutionPolicy Bypass -File "' + $uninstallScript + '"'
$version = '1.0.0'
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
