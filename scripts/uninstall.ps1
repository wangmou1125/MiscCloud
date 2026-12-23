[CmdletBinding()]
param(
    [switch]$Silent,
    [switch]$Worker,
    [string]$InstallDir
)

$ErrorActionPreference = 'Stop'
$settingsKey = 'HKCU:\Software\MiscCloud'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MiscCloud'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$defaultDir = Join-Path $env:LOCALAPPDATA 'Programs\MiscCloud'
$powershellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'

function Get-RegString([string]$path, [string]$name) {
    try {
        $p = Get-ItemProperty -Path $path -Name $name -ErrorAction Stop
        return [string]$p.$name
    } catch { return $null }
}

function Resolve-InstallDirectory {
    if (-not [string]::IsNullOrWhiteSpace($InstallDir)) { return $InstallDir }
    $here = $PSScriptRoot
    if ($here -and (Test-Path -LiteralPath (Join-Path $here 'MiscCloud.exe'))) { return $here }
    $saved = Get-RegString $settingsKey 'InstallDir'
    if ([string]::IsNullOrWhiteSpace($saved)) { $saved = Get-RegString $uninstallKey 'InstallLocation' }
    if (-not [string]::IsNullOrWhiteSpace($saved)) { return $saved }
    return $defaultDir
}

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

$appProcs = @(Get-Process -Name MiscCloud -ErrorAction SilentlyContinue)
foreach ($p in $appProcs) { try { $p.Kill() } catch { } }
if ($appProcs.Count -gt 0) { Start-Sleep -Milliseconds 800 }

Remove-ItemProperty -Path $runKey -Name MiscCloud -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $uninstallKey -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath $settingsKey -Recurse -Force -ErrorAction SilentlyContinue

$programs = [Environment]::GetFolderPath('Programs')
if ($programs -and (Test-Path -LiteralPath $programs)) {
    Get-ChildItem -LiteralPath $programs -Filter '*MiscCloud*' -File -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
}

foreach ($dataDir in @((Join-Path $env:LOCALAPPDATA 'MiscCloud'), (Join-Path $env:APPDATA 'MiscCloud'))) {
    if ((Test-Path -LiteralPath $dataDir) -and ($dataDir -ine $env:LOCALAPPDATA) -and ($dataDir -ine $env:APPDATA)) {
        Remove-Item -LiteralPath $dataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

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
