[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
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

    Write-Host 'Publishing self-contained win-x64 build...'
    & dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $scOut -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish failed.' }

    Write-Host 'Publishing framework-dependent win-x64 build...'
    & dotnet publish $project -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $fwOut -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Framework-dependent publish failed.' }

    Copy-Item -LiteralPath (Join-Path $scOut 'MiscCloud.exe') -Destination (Join-Path $dist 'MiscCloud-self-contained.exe') -Force
    Copy-Item -LiteralPath (Join-Path $fwOut 'MiscCloud.exe') -Destination (Join-Path $dist 'MiscCloud.exe') -Force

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
