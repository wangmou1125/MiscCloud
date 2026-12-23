<#
.SYNOPSIS
  从代码生成 MiscCloud 的应用图标资源。
.DESCRIPTION
  用 System.Drawing 画 256×256 的圆角红色渐变底、白色云朵与播放三角，
  缩放成 16~256 的多帧 PNG；app.png 用最大帧，app.ico 是 PNG 帧的 ICO 容器。
  仅在需要修改图标设计时运行，生成结果覆盖 src\MiscCloud\Assets。
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'src\MiscCloud\Assets'
New-Item -ItemType Directory -Force -Path $assets | Out-Null

# 在 256×256 的坐标空间绘制一次，再按 size/256 缩放输出为 PNG 字节数组。
function New-RoundedIconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $scale = $size / 256.0
    $g.ScaleTransform($scale, $scale)

    # 圆角方形：四段 90° 圆弧组成 256×256 的 tile。
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tile.AddArc(8, 8, 112, 112, 180, 90)
    $tile.AddArc(136, 8, 112, 112, 270, 90)
    $tile.AddArc(136, 136, 112, 112, 0, 90)
    $tile.AddArc(8, 136, 112, 112, 90, 90)
    $tile.CloseFigure()
    $rect = New-Object System.Drawing.RectangleF 0, 0, 256, 256
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 255, 78, 100)), ([System.Drawing.Color]::FromArgb(255, 208, 12, 43)), 42.0
    $g.FillPath($bg, $tile)

    $cloud = New-Object System.Drawing.Drawing2D.GraphicsPath
    $cloud.FillMode = [System.Drawing.Drawing2D.FillMode]::Winding
    $cloud.AddEllipse(48, 124, 164, 84)
    $cloud.AddEllipse(64, 84, 102, 104)
    $cloud.AddEllipse(112, 60, 114, 114)
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(248, 255, 255, 255))
    $g.FillPath($white, $cloud)

    $play = New-Object System.Drawing.Drawing2D.GraphicsPath
    $play.FillMode = [System.Drawing.Drawing2D.FillMode]::Winding
    $play.AddPolygon([System.Drawing.PointF[]]@([System.Drawing.PointF]::new(108, 92), [System.Drawing.PointF]::new(108, 184), [System.Drawing.PointF]::new(184, 138)))
    $g.FillPath($bg, $play)

    $highlight = New-Object System.Drawing.Drawing2D.GraphicsPath
    $highlight.AddArc(26, 26, 204, 204, 212, 48)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(34, 255, 255, 255)), 5.0
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawPath($pen, $highlight)
    $pen.Dispose(); $highlight.Dispose(); $play.Dispose(); $white.Dispose(); $cloud.Dispose(); $bg.Dispose(); $tile.Dispose(); $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose(); $bmp.Dispose()
    return $bytes
}

$sizes = @(16,20,24,32,40,48,64,128,256)
$frames = @()
foreach ($s in $sizes) { $frames += ,(New-RoundedIconPng $s) }
$pngPath = Join-Path $assets 'app.png'
[System.IO.File]::WriteAllBytes($pngPath, $frames[$frames.Count - 1])

# Multi-resolution Windows icon: PNG-compressed images inside a classic ICO directory.
$out = Join-Path $assets 'app.ico'
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $b = if ($s -eq 256) { 0 } else { $s }
    $bw.Write([byte]$b); $bw.Write([byte]$b)
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$frames[$i].Length); $bw.Write([uint32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $bw.Write([byte[]]$f) }
$bw.Dispose(); $fs.Dispose()
Write-Output ('Wrote ' + $pngPath + ' and ' + $out)