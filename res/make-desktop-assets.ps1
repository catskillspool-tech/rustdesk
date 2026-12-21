# Windows build assets derived from the supplied original; stock art is retained.
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
function New-DesktopBitmap([int]$Size) {
    $bitmap = New-Object Drawing.Bitmap($Size, $Size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $source = [Drawing.Image]::FromFile((Join-Path $PSScriptRoot 'desktop-logo-original.png'))
    try {
        $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.DrawImage($source, 0, 0, $Size, $Size)
    } finally { $graphics.Dispose(); $source.Dispose() }
    return ,$bitmap
}
$icon = New-DesktopBitmap 512
try {
    $icon.Save((Join-Path $root 'flutter\assets\desktop_icon.png'),[Drawing.Imaging.ImageFormat]::Png)
    foreach($theme in @('light','dark')) {
        $logo = New-Object Drawing.Bitmap(900,180)
        $g = [Drawing.Graphics]::FromImage($logo)
        $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $g.DrawImage($icon,0,0,180,180)
        $font = New-Object Drawing.Font('Segoe UI',65,[Drawing.FontStyle]::Bold,[Drawing.GraphicsUnit]::Pixel)
        $textBrush = New-Object Drawing.SolidBrush($(if($theme -eq 'dark'){[Drawing.Color]::White}else{[Drawing.ColorTranslator]::FromHtml('#173063')}))
        $g.DrawString('Desktop',$font,$textBrush,210,41)
        $logo.Save((Join-Path $root "flutter\assets\desktop_logo_$theme.png"),[Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $logo.Dispose(); $font.Dispose(); $textBrush.Dispose()
    }
} finally { $icon.Dispose() }
$source = [Drawing.Image]::FromFile((Join-Path $root 'flutter\assets\desktop_logo_light.png'))
$label = New-Object Drawing.Bitmap(96,32)
$graphics = [Drawing.Graphics]::FromImage($label)
try {
    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.DrawImage($source,0,6,96,20)
    $label.Save((Join-Path $root 'libs\portable\src\res\desktop-label.png'),[Drawing.Imaging.ImageFormat]::Png)
} finally { $graphics.Dispose(); $label.Dispose(); $source.Dispose() }
$images = @()
foreach($size in @(16,24,32,48,64,128,256)) {
    $bitmap = New-DesktopBitmap $size
    $stream = New-Object IO.MemoryStream
    try {
        $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
        $images += [pscustomobject]@{ Size=$size; Bytes=$stream.ToArray() }
    } finally { $bitmap.Dispose(); $stream.Dispose() }
}
$iconPath = Join-Path $root 'flutter\windows\runner\resources\desktop_icon.ico'
$output = [IO.File]::Create($iconPath)
$writer = New-Object IO.BinaryWriter($output)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach($image in $images) {
        $dimension = if($image.Size -eq 256){0}else{$image.Size}
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$image.Bytes.Length); $writer.Write([uint32]$offset)
        $offset += $image.Bytes.Length
    }
    foreach($image in $images) { $writer.Write([byte[]]$image.Bytes) }
} finally { $writer.Dispose(); $output.Dispose() }
