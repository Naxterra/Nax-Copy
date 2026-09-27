# Draws the Nax-Copy icon (two stacked sheets with a forward arrow) and writes Assets/AppIcon.ico + AppIcon-256.png,
# plus the WiX installer images InstallerBanner.png (493x58) and InstallerDialog.png (493x312).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assets = Join-Path (Split-Path $PSScriptRoot -Parent) 'src\NaxCopy\Assets'
New-Item -ItemType Directory -Force $assets | Out-Null

function New-RoundedRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddArc($x, $y, 2 * $r, 2 * $r, 180, 90); $p.AddArc($x + $w - 2 * $r, $y, 2 * $r, 2 * $r, 270, 90)
    $p.AddArc($x + $w - 2 * $r, $y + $h - 2 * $r, 2 * $r, 2 * $r, 0, 90); $p.AddArc($x, $y + $h - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $p.CloseFigure(); $p
}

function New-IconBitmap([int]$size) {
    $s = $size / 256.0
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $bg = New-RoundedRect (8 * $s) (8 * $s) (240 * $s) (240 * $s) (48 * $s)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $size, $size), ([System.Drawing.Color]::FromArgb(255, 36, 132, 255)), ([System.Drawing.Color]::FromArgb(255, 20, 70, 190))
    $g.FillPath($brush, $bg)

    $back = New-RoundedRect (52 * $s) (44 * $s) (104 * $s) (132 * $s) (14 * $s)
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(150, 255, 255, 255))), $back)
    $front = New-RoundedRect (92 * $s) (80 * $s) (104 * $s) (132 * $s) (14 * $s)
    $g.FillPath([System.Drawing.Brushes]::White, $front)

    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 28, 100, 230)), ([Math]::Max(2, 14 * $s))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $g.DrawLine($pen, 116 * $s, 146 * $s, 170 * $s, 146 * $s)
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((New-Object System.Drawing.PointF (148 * $s), (124 * $s)), (New-Object System.Drawing.PointF (172 * $s), (146 * $s)), (New-Object System.Drawing.PointF (148 * $s), (168 * $s))))
    $g.Dispose()
    $bmp
}

$sizes = 16, 24, 32, 48, 64, 256
$pngs = foreach ($size in $sizes) {
    $bmp = New-IconBitmap $size
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($size -eq 256) { $bmp.Save((Join-Path $assets 'AppIcon-256.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
    , $ms.ToArray()
}

# ICO container with PNG-compressed entries (supported since Windows Vista).
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($png in $pngs) { $w.Write($png) }
[IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.ico'), $out.ToArray())

# Installer images: the WiX UI draws its texts on the white part.
$banner = New-Object System.Drawing.Bitmap 493, 58
$g = [System.Drawing.Graphics]::FromImage($banner); $g.Clear([System.Drawing.Color]::White); $g.InterpolationMode = 'HighQualityBicubic'
$icon = New-IconBitmap 44; $g.DrawImage($icon, 438, 7, 44, 44); $icon.Dispose(); $g.Dispose()
$banner.Save((Join-Path $assets 'InstallerBanner.png'), [System.Drawing.Imaging.ImageFormat]::Png); $banner.Dispose()

$dialog = New-Object System.Drawing.Bitmap 493, 312
$g = [System.Drawing.Graphics]::FromImage($dialog); $g.Clear([System.Drawing.Color]::White); $g.InterpolationMode = 'HighQualityBicubic'; $g.SmoothingMode = 'AntiAlias'
$panel = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF 164, 312), ([System.Drawing.Color]::FromArgb(255, 36, 132, 255)), ([System.Drawing.Color]::FromArgb(255, 20, 70, 190))
$g.FillRectangle($panel, 0, 0, 164, 312)
$icon = New-IconBitmap 96; $g.DrawImage($icon, 34, 60, 96, 96); $icon.Dispose()
$font = New-Object System.Drawing.Font 'Segoe UI Semibold', 15
$format = New-Object System.Drawing.StringFormat; $format.Alignment = 'Center'
$g.DrawString('Nax-Copy', $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF 0, 170, 164, 40), $format)
$g.Dispose()
$dialog.Save((Join-Path $assets 'InstallerDialog.png'), [System.Drawing.Imaging.ImageFormat]::Png); $dialog.Dispose()

Get-ChildItem $assets | Select-Object Name, Length
