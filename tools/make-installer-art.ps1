# Draws the installer's wizard images (Inno Setup sizes, at 100% and 200%) from the app icon. Run from the repository
# root:
#   pwsh tools/make-installer-art.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path $PSScriptRoot
$icon = Join-Path $root 'src/AcerToolkit.WPF/Assets/icon.ico'
$out = Join-Path $root 'installer'
$red = [System.Drawing.Color]::FromArgb(0xE8, 0x1F, 0x3A)
$dark = [System.Drawing.Color]::FromArgb(0x1C, 0x1D, 0x21)
$grey = [System.Drawing.Color]::FromArgb(0xB0, 0xB0, 0xB8)

function New-Canvas($width, $height, $background) {
    $bitmap = [System.Drawing.Bitmap]::new($width, $height, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear($background)
    return $bitmap, $g
}

function Get-IconImage($size) {
    $ico = [System.Drawing.Icon]::new($icon, 256, 256)
    try {
        $large = $ico.ToBitmap()
        $bitmap = [System.Drawing.Bitmap]::new($size, $size)
        $g = [System.Drawing.Graphics]::FromImage($bitmap)
        $g.InterpolationMode = 'HighQualityBicubic'
        $g.DrawImage($large, 0, 0, $size, $size)
        $g.Dispose()
        $large.Dispose()
        return $bitmap
    } finally { $ico.Dispose() }
}

function Save($bitmap, $g, $name) {
    $g.Dispose()
    $bitmap.Save((Join-Path $out $name), [System.Drawing.Imaging.ImageFormat]::Bmp)
    $bitmap.Dispose()
}

foreach ($scale in 1, 2) {
    $suffix = if ($scale -eq 2) { '@2x' } else { '' }

    # The panel on the left of the first and last pages: the icon and name on dark, with a red edge.
    $bitmap, $g = New-Canvas (164 * $scale) (314 * $scale) $dark
    $g.FillRectangle([System.Drawing.SolidBrush]::new($red), (160 * $scale), 0, (4 * $scale), (314 * $scale))
    $g.DrawImage((Get-IconImage (112 * $scale)), (24 * $scale), (70 * $scale))
    $format = [System.Drawing.StringFormat]::new()
    $format.Alignment = 'Center'
    $g.DrawString('Acer Toolkit', [System.Drawing.Font]::new('Segoe UI Semibold', 15 * $scale, [System.Drawing.GraphicsUnit]::Point),
        [System.Drawing.Brushes]::White, [System.Drawing.RectangleF]::new(0, 200 * $scale, 160 * $scale, 32 * $scale), $format)
    $g.DrawString('Nitro 5 AN515-57', [System.Drawing.Font]::new('Segoe UI', 8.5 * $scale, [System.Drawing.GraphicsUnit]::Point),
        [System.Drawing.SolidBrush]::new($grey), [System.Drawing.RectangleF]::new(0, 232 * $scale, 160 * $scale, 20 * $scale), $format)
    Save $bitmap $g "WizardImage$suffix.bmp"

    # The icon at the top right of the other pages, on the page's background: white, or Inno Setup's dark grey.
    foreach ($theme in @(@('', [System.Drawing.Color]::White), @('Dark', [System.Drawing.Color]::FromArgb(0x2B, 0x2B, 0x2B)))) {
        $bitmap, $g = New-Canvas (55 * $scale) (55 * $scale) $theme[1]
        $g.DrawImage((Get-IconImage (48 * $scale)), (4 * $scale), (4 * $scale))
        Save $bitmap $g "WizardSmall$($theme[0])$suffix.bmp"
    }
}

Write-Host "Wrote WizardImage.bmp, WizardSmall.bmp, WizardSmallDark.bmp and their @2x versions under $out"
