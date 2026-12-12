# Generates src/LanChat.App/Assets/lanchat.ico (multi-resolution, PNG-compressed entries).
# Run with Windows PowerShell 5.1:  powershell -ExecutionPolicy Bypass -File build\make-icon.ps1
param([string]$Out = (Join-Path $PSScriptRoot '..\src\LanChat.App\Assets\lanchat.ico'))

Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()

foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $green = [System.Drawing.Color]::FromArgb(255, 0, 168, 132)
    $dark = [System.Drawing.Color]::FromArgb(255, 0, 128, 105)
    $rect = New-Object System.Drawing.RectangleF 0, 0, ($s - 1), ($s - 1)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, $green, $dark, 45
    $g.FillEllipse($brush, $rect)

    # White chat bubble with a tail
    $white = [System.Drawing.Brushes]::White
    $bx = $s * 0.20; $by = $s * 0.22; $bw = $s * 0.60; $bh = $s * 0.46
    $g.FillEllipse($white, $bx, $by, $bw, $bh)
    $tail = @(
        (New-Object System.Drawing.PointF ($s * 0.30), ($s * 0.58)),
        (New-Object System.Drawing.PointF ($s * 0.24), ($s * 0.80)),
        (New-Object System.Drawing.PointF ($s * 0.47), ($s * 0.64))
    )
    $g.FillPolygon($white, $tail)

    # Three "network node" dots
    $d = [Math]::Max(2, $s * 0.09)
    $cy = $by + $bh / 2 - $d / 2
    foreach ($i in 0..2) {
        $cx = $s * (0.335 + 0.15 * $i) - $d / 2
        $g.FillEllipse((New-Object System.Drawing.SolidBrush $green), $cx, $cy, $d, $d)
    }
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    $bmp.Dispose()
}

$dir = Split-Path $Out -Parent
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$fs = [System.IO.File]::Create($Out)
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
Write-Host "Wrote $Out"
