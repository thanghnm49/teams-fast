# Generates assets/app.ico (16-256 px) and assets/app.png (256 px) for TeamsFast.
# Usage: powershell -ExecutionPolicy Bypass -File tools/make-icon.ps1
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $root 'assets'
New-Item -ItemType Directory -Force $assets | Out-Null

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [Math]::Max(2, [int]($size * 0.22))
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $w = $size - 1
    $path.AddArc(0, 0, $d, $d, 180, 90)
    $path.AddArc($w - $d, 0, $d, $d, 270, 90)
    $path.AddArc($w - $d, $w - $d, $d, $d, 0, 90)
    $path.AddArc(0, $w - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $rect = New-Object System.Drawing.Rectangle 0, 0, $size, $size
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 0x3B, 0x82, 0xF6)), ([System.Drawing.Color]::FromArgb(255, 0x7C, 0x3A, 0xED)), 45.0
    $g.FillPath($brush, $path)
    # Speech bubble
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $bx = $size * 0.22; $by = $size * 0.24; $bw = $size * 0.56; $bh = $size * 0.40
    $bubble = New-Object System.Drawing.Drawing2D.GraphicsPath
    $br = [Math]::Max(1, $bh * 0.35)
    $bubble.AddArc($bx, $by, $br * 2, $br * 2, 180, 90)
    $bubble.AddArc($bx + $bw - $br * 2, $by, $br * 2, $br * 2, 270, 90)
    $bubble.AddArc($bx + $bw - $br * 2, $by + $bh - $br * 2, $br * 2, $br * 2, 0, 90)
    $bubble.AddLine([single]($bx + $bw * 0.40), [single]($by + $bh), [single]($bx + $bw * 0.22), [single]($by + $bh + $size * 0.14))
    $bubble.AddLine([single]($bx + $bw * 0.22), [single]($by + $bh + $size * 0.14), [single]($bx + $bw * 0.24), [single]($by + $bh))
    $bubble.AddArc($bx, $by + $bh - $br * 2, $br * 2, $br * 2, 90, 90)
    $bubble.CloseFigure()
    $g.FillPath($white, $bubble)
    # Lightning stroke ("fast") inside bubble
    $accent = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0x5B, 0x5F, 0xEF))
    $pts = @(
        (New-Object System.Drawing.PointF ([single]($size * 0.53)), ([single]($size * 0.28))),
        (New-Object System.Drawing.PointF ([single]($size * 0.40)), ([single]($size * 0.46))),
        (New-Object System.Drawing.PointF ([single]($size * 0.50)), ([single]($size * 0.46))),
        (New-Object System.Drawing.PointF ([single]($size * 0.45)), ([single]($size * 0.60))),
        (New-Object System.Drawing.PointF ([single]($size * 0.60)), ([single]($size * 0.40))),
        (New-Object System.Drawing.PointF ([single]($size * 0.50)), ([single]($size * 0.40)))
    )
    $g.FillPolygon($accent, $pts)
    $g.Dispose()
    return $bmp
}

$sizes = 16, 24, 32, 48, 64, 256
$pngs = @()
foreach ($s in $sizes) {
    $bmp = New-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    if ($s -eq 256) { $bmp.Save((Join-Path $assets 'app.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

# ICO container with PNG-compressed entries.
$fs = [System.IO.File]::Create((Join-Path $assets 'app.ico'))
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
Write-Output "Wrote $assets\app.ico and app.png"
