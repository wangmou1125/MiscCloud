<#
.SYNOPSIS
  构建并打包 MiscCloud 的三种发布产物。
.DESCRIPTION
  用 .NET 10 SDK 分别 dotnet publish 自包含/依赖框架的 x64 单文件，
  复制到 dist，并把二进制、README/许可/文档、安装卸载脚本压成
  dist\MiscCloud-win-x64.zip。产物目录会被 .gitignore 忽略。
  需要 dotnet 在 PATH 中；脚本可重复执行。
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

# 路径都相对于仓库根（scripts 的上一级），这样从任意工作目录调用结果一致。
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\MiscCloud\MiscCloud.csproj'
$dist = Join-Path $root 'dist'
$publishRoot = Join-Path $root 'publish'
$scOut = Join-Path $publishRoot 'self-contained'
$fwOut = Join-Path $publishRoot 'framework-dependent'

Push-Location $root
try {
    foreach ($dir in @($scOut, $fwOut)) {
        if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    }
    New-Item -ItemType Directory -Force -Path $dist | Out-Null

    # 自包含版带 .NET 运行时，体积较大但用户无需安装运行时。
    Write-Host 'Publishing self-contained win-x64 build...'
    & dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $scOut -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish failed.' }

    # 轻量版依赖系统的 .NET 10 Desktop Runtime（install.ps1 会据此决定用哪个）。
    Write-Host 'Publishing framework-dependent win-x64 build...'
    & dotnet publish $project -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $fwOut -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Framework-dependent publish failed.' }

    Copy-Item -LiteralPath (Join-Path $scOut 'MiscCloud.exe') -Destination (Join-Path $dist 'MiscCloud-self-contained.exe') -Force
    Copy-Item -LiteralPath (Join-Path $fwOut 'MiscCloud.exe') -Destination (Join-Path $dist 'MiscCloud.exe') -Force

    # 在临时目录构造干净的分发包：临时根下放 README/许可/docs 与 dist/ scripts/。
    $stage = Join-Path ([IO.Path]::GetTempPath()) ('MiscCloud-package-' + [Guid]::NewGuid().ToString('N'))
    $packageRoot = Join-Path $stage 'MiscCloud'
    $packageDist = Join-Path $packageRoot 'dist'
    $packageScripts = Join-Path $packageRoot 'scripts'
    New-Item -ItemType Directory -Force -Path $packageDist, $packageScripts | Out-Null
    Copy-Item -LiteralPath (Join-Path $dist 'MiscCloud.exe') -Destination $packageDist -Force
    Copy-Item -LiteralPath (Join-Path $dist 'MiscCloud-self-contained.exe') -Destination $packageDist -Force
    foreach ($name in @('README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md')) {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $packageRoot -Force
    }
    foreach ($name in @('install.ps1', 'uninstall.ps1', '安装程序.cmd', '卸载程序.cmd')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $packageScripts -Force
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs') -Destination (Join-Path $packageRoot 'docs') -Recurse -Force

    $zip = Join-Path $dist 'MiscCloud-win-x64.zip'
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    # 以 packageRoot 为压缩根，解压后得到单一的 MiscCloud/ 目录。
    Compress-Archive -LiteralPath $packageRoot -DestinationPath $zip -Force
    Remove-Item -LiteralPath $stage -Recurse -Force

    Write-Host ''
    Write-Host 'Done:'
    Get-ChildItem -LiteralPath $dist -File | Sort-Object Name | ForEach-Object {
        Write-Host ('  ' + $_.Name.PadRight(32) + ('{0:N1} MB' -f ($_.Length / 1MB)))
    }
}
finally {
    Pop-Location
}
