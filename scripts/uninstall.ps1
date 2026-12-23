<#
.SYNOPSIS
  卸载 MiscCloud 并清理当前用户的安装文件、快捷方式、开机启动和本地数据。
.DESCRIPTION
  首次运行只负责确认并把自身复制到临时目录，再启动带 -Worker 的隐藏子进程，
  原进程立刻退出，避免脚本所在目录被自己占用无法删除。Worker 等待旧 MiscCloud 退出后
  删除设置、Run 值、开始菜单快捷方式、本地数据目录和安装目录。
.PARAMETER Silent
  不显示确认/完成对话框（静默卸载）。
.PARAMETER Worker
  内部使用：表示当前进程是已复制到临时目录的后台清理阶段。
.PARAMETER InstallDir
  指定要清理的安装目录；不传时从注册表或当前脚本位置推断。
#>
[CmdletBinding()]
param(
    [switch]$Silent,
    [switch]$Worker,
    [string]$InstallDir
)

$ErrorActionPreference = 'Stop'

# ---- 公共的注册表路径和系统工具路径 ----
$settingsKey = 'HKCU:\Software\MiscCloud'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MiscCloud'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$defaultDir = Join-Path $env:LOCALAPPDATA 'Programs\MiscCloud'
$powershellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

# 读取注册表字符串；读不到/出错返回空。
function Get-RegString([string]$path, [string]$name) {
    try {
        $p = Get-ItemProperty -Path $path -Name $name -ErrorAction Stop
        return [string]$p.$name
    } catch { return $null }
}

# 按 InstallDir 参数 → 脚本所在目录（仍有 MiscCloud.exe）→ 设置 → 卸载登记 → 默认目录 解析安装位置。
function Resolve-InstallDirectory {
    if (-not [string]::IsNullOrWhiteSpace($InstallDir)) { return $InstallDir }
    $here = $PSScriptRoot
    if ($here -and (Test-Path -LiteralPath (Join-Path $here 'MiscCloud.exe'))) { return $here }
    $saved = Get-RegString $settingsKey 'InstallDir'
    if ([string]::IsNullOrWhiteSpace($saved)) { $saved = Get-RegString $uninstallKey 'InstallLocation' }
    if (-not [string]::IsNullOrWhiteSpace($saved)) { return $saved }
    return $defaultDir
}

# ---- 入口阶段：确认、自复制到临时目录、以隐藏的 -Worker 子进程继续 ----
if (-not $Worker) {
    if (-not $Silent) {
        $confirmed = $false
        try {
            Add-Type -AssemblyName System.Windows.Forms
            $answer = [System.Windows.Forms.MessageBox]::Show(
                '确定要卸载 MiscCloud 吗？将删除程序及安装文件夹、开始菜单快捷方式、开机启动项、托盘设置和本地日志等全部使用数据。',
                'MiscCloud 卸载程序',
                [System.Windows.Forms.MessageBoxButtons]::YesNo,
                [System.Windows.Forms.MessageBoxIcon]::Warning,
                [System.Windows.Forms.MessageBoxDefaultButton]::Button2)
            $confirmed = ($answer -eq [System.Windows.Forms.DialogResult]::Yes)
        } catch {
            $reply = Read-Host '确定要卸载 MiscCloud 并删除安装文件与全部使用数据吗？(y/N)'
            $confirmed = ($reply -match '^(y|yes|是)$')
        }
        if (-not $confirmed) { exit 0 }
    }

    $resolved = Resolve-InstallDirectory
    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('MiscCloud-uninstall-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
    $tempScript = Join-Path $tempDir 'uninstall.ps1'
    Copy-Item -LiteralPath $PSCommandPath -Destination $tempScript -Force

    $argLine = '-NoProfile -ExecutionPolicy Bypass -File "' + $tempScript + '" -Worker -InstallDir "' + $resolved + '"'
    if ($Silent) { $argLine += ' -Silent' }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $powershellExe
    $psi.Arguments = $argLine
    $psi.UseShellExecute = $true
    $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    $psi.WorkingDirectory = $env:TEMP
    [System.Diagnostics.Process]::Start($psi) | Out-Null
    exit 0
}

# Worker: runs from a temporary copy so the installed folder is not locked.
Start-Sleep -Milliseconds 900
Set-Location -LiteralPath $env:TEMP

# ---- Worker 阶段：等旧进程退出后，逐项清理注册表和快捷方式 ----
$appProcs = @(Get-Process -Name MiscCloud -ErrorAction SilentlyContinue)
foreach ($p in $appProcs) { try { $p.Kill() } catch { } }
if ($appProcs.Count -gt 0) { Start-Sleep -Milliseconds 800 }

# Run 值、卸载登记、安装位置设置都属于本次卸载，找不到也继续。
Remove-ItemProperty -Path $runKey -Name MiscCloud -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $uninstallKey -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $settingsKey -Recurse -Force -ErrorAction SilentlyContinue

# 删除开始菜单中名字包含 MiscCloud 的所有快捷方式。
$programs = [Environment]::GetFolderPath('Programs')
if ($programs -and (Test-Path -LiteralPath $programs)) {
    Get-ChildItem -LiteralPath $programs -Filter '*MiscCloud*' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
}

# 清理 %LOCALAPPDATA%\MiscCloud（日志/设置）与 %APPDATA%\MiscCloud；两个根目录绝不删除。
foreach ($dataDir in @((Join-Path $env:LOCALAPPDATA 'MiscCloud'), (Join-Path $env:APPDATA 'MiscCloud'))) {
    if ((Test-Path -LiteralPath $dataDir) -and ($dataDir -ine $env:LOCALAPPDATA) -and ($dataDir -ine $env:APPDATA)) {
        Remove-Item -LiteralPath $dataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 删除用户选择的安装目录和默认目录；再次校验，避免误删用户主目录/盘符根/系统目录。
$dirsToRemove = @()
if (-not [string]::IsNullOrWhiteSpace($InstallDir)) { $dirsToRemove += $InstallDir.TrimEnd('\') }
$dirsToRemove += $defaultDir
foreach ($dir in ($dirsToRemove | Select-Object -Unique)) {
    if ([string]::IsNullOrWhiteSpace($dir)) { continue }
    $trim = $dir.TrimEnd('\')
    $root = [System.IO.Path]::GetPathRoot($trim).TrimEnd('\')
    if (($trim -ieq $root) -or ($trim -ieq $env:USERPROFILE) -or ($trim -ieq $env:LOCALAPPDATA) -or ($trim -ieq $env:APPDATA) -or ($trim -ieq $env:WINDIR) -or ($trim -ieq $env:ProgramFiles)) { continue }
    if (Test-Path -LiteralPath $trim) {
        Remove-Item -LiteralPath $trim -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 非静默时给出完成提示（静默模式由调用者处理返回码）。
if (-not $Silent) {
    try {
        Add-Type -AssemblyName System.Windows.Forms
        [System.Windows.Forms.MessageBox]::Show(
            'MiscCloud 已卸载。安装文件、快捷方式、托盘设置、开机启动项和本地日志等使用数据已全部删除。',
            'MiscCloud', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Information) | Out-Null
    } catch { }
}

# Delete the temporary worker copy shortly after this process exits.
$selfDir = Split-Path -Parent $PSCommandPath
$selfDirQ = $selfDir.Replace("'", "''")
$cleanup = "Start-Sleep -Milliseconds 500; Remove-Item -LiteralPath '$selfDirQ' -Recurse -Force -ErrorAction SilentlyContinue"
try {
    $ci = New-Object System.Diagnostics.ProcessStartInfo
    $ci.FileName = $powershellExe
    $ci.Arguments = '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -Command "' + $cleanup.Replace('"', '\"') + '"'
    $ci.CreateNoWindow = $true
    $ci.UseShellExecute = $false
    $ci.WorkingDirectory = $env:TEMP
    [System.Diagnostics.Process]::Start($ci) | Out-Null
} catch { }
