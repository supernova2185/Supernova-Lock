$ErrorActionPreference = 'Stop'

try {
    Add-Type -AssemblyName System.Drawing -ErrorAction Stop
}
catch {
    Add-Type -AssemblyName System.Drawing.Common -ErrorAction Stop
}

$root = Split-Path -Parent $PSScriptRoot
$outFile = Join-Path $root 'src\Supernova.App\Resources\Supernova.ico'
$outDir = Split-Path -Parent $outFile
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

$sizes = @(16, 32, 48, 64, 128, 256)
$base = New-Object System.Drawing.Bitmap 256, 256
$graphics = [System.Drawing.Graphics]::FromImage($base)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality

$background = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 18, 24, 48))
$graphics.FillRectangle($background, 0, 0, 256, 256)

$border = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 116, 170, 255)), 7
$graphics.DrawRectangle($border, 7, 7, 242, 242)

$points = @()
for ($i = 0; $i -lt 8; $i++) {
    $angle = [Math]::PI / 2 + $i * [Math]::PI / 4
    $radius = if ($i % 2 -eq 0) { 94 } else { 30 }
    $x = 128 + $radius * [Math]::Cos($angle)
    $y = 128 - $radius * [Math]::Sin($angle)
    $points += New-Object System.Drawing.PointF -ArgumentList ([single]$x), ([single]$y)
}
$star = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 211, 92))
$graphics.FillPolygon($star, $points)

$core = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 255, 255, 245))
$graphics.FillEllipse($core, 111, 111, 34, 34)

$graphics.Dispose()
$background.Dispose()
$border.Dispose()
$star.Dispose()
$core.Dispose()

$pngs = @()
foreach ($size in $sizes) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.DrawImage($base, (New-Object System.Drawing.Rectangle 0, 0, $size, $size))
    $g.Dispose()

    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , ([byte[]]$stream.ToArray())
    $bitmap.Dispose()
    $stream.Dispose()
}
$base.Dispose()

$icoStream = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $icoStream
$writer.Write([UInt16]0)
$writer.Write([UInt16]1)
$writer.Write([UInt16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $size = $sizes[$i]
    $bytes = $pngs[$i]
    $writer.Write([byte]$(if ($size -eq 256) { 0 } else { $size }))
    $writer.Write([byte]$(if ($size -eq 256) { 0 } else { $size }))
    $writer.Write([byte]0)
    $writer.Write([byte]0)
    $writer.Write([UInt16]1)
    $writer.Write([UInt16]32)
    $writer.Write([UInt32]$bytes.Length)
    $writer.Write([UInt32]$offset)
    $offset += $bytes.Length
}
foreach ($bytes in $pngs) {
    $writer.Write($bytes)
}
$writer.Flush()

[System.IO.File]::WriteAllBytes($outFile, $icoStream.ToArray())
$writer.Dispose()
$icoStream.Dispose()

Write-Host "产品图标已生成：$outFile"
