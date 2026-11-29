# Draws the installer's dialog and banner bitmaps (WiX sizes) from the app icon. Run from the repository root:
#   pwsh tools/make-installer-art.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path $PSScriptRoot
$icon = Join-Path $root 'src/AcerToolkit.WPF/Assets/icon.ico'
$out = Join-Path $root 'installer'
$red = [System.Drawing.Color]::FromArgb(0xE8, 0x1F, 0x3A)
$dark = [System.Drawing.Color]::FromArgb(0x1C, 0x1D, 0x21)

function New-Canvas($width, $height) {
    $bitmap = [System.Drawing.Bitmap]::new($width, $height, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear([System.Drawing.Color]::White)
    return $bitmap, $g
}

function Get-IconImage($size) {
    $ico = [System.Drawing.Icon]::new($icon, $size, $size)
    try { return $ico.ToBitmap() } finally { $ico.Dispose() }
}

# Dialog (welcome and finish pages): a dark panel on the left, the text area on the right stays white.
$bitmap, $g = New-Canvas 493 312
$g.FillRectangle([System.Drawing.SolidBrush]::new($dark), 0, 0, 164, 312)
$g.FillRectangle([System.Drawing.SolidBrush]::new($red), 160, 0, 4, 312)
$g.DrawImage((Get-IconImage 128), 18, 60, 128, 128)
$font = [System.Drawing.Font]::new('Segoe UI Semibold', 15)
$format = [System.Drawing.StringFormat]::new()
$format.Alignment = 'Center'
$g.DrawString('Acer Toolkit', $font, [System.Drawing.Brushes]::White, [System.Drawing.RectangleF]::new(0, 205, 160, 30), $format)
$small = [System.Drawing.Font]::new('Segoe UI', 8.5)
$g.DrawString('Nitro 5 AN515-57', $small, [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(0xB0, 0xB0, 0xB8)),
    [System.Drawing.RectangleF]::new(0, 236, 160, 20), $format)
$g.Dispose()
$bitmap.Save((Join-Path $out 'Dialog.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
$bitmap.Dispose()

# Banner (top of the other pages): white with the icon on the right and a red rule at the bottom.
$bitmap, $g = New-Canvas 493 58
$g.DrawImage((Get-IconImage 48), 433, 5, 48, 48)
$g.FillRectangle([System.Drawing.SolidBrush]::new($red), 0, 56, 493, 2)
$g.Dispose()
$bitmap.Save((Join-Path $out 'Banner.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp)
$bitmap.Dispose()

# Logo for the Setup.exe window (top left).
$logo = Get-IconImage 64
$logo.Save((Join-Path $out 'bundle/Logo.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$logo.Dispose()

Write-Host "Wrote Dialog.bmp, Banner.bmp and bundle/Logo.png under $out"
