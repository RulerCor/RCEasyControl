param([Parameter(Mandatory)][string]$OutFile)

Add-Type -AssemblyName System.Drawing
$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
$pictures = [Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $bitmap = [Drawing.Bitmap]::new($size, $size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $page = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#FCFCF8'))
    $ink = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#171A1B'))
    $accent = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#FF6B39'))
    $memory = [IO.MemoryStream]::new()
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.ScaleTransform($size / 48.0, $size / 48.0)
        $graphics.FillPolygon($page, [Drawing.PointF[]]@(
            [Drawing.PointF]::new(1,1),[Drawing.PointF]::new(40,1),[Drawing.PointF]::new(47,8),
            [Drawing.PointF]::new(47,47),[Drawing.PointF]::new(1,47)))
        $graphics.FillRectangle($ink, 5, 7, 32, 6)
        $graphics.FillRectangle($ink, 5, 7, 6, 29)
        $graphics.FillRectangle($ink, 5, 30, 12, 6)
        $graphics.FillRectangle($accent, 16, 18, 27, 6)
        $graphics.FillRectangle($accent, 37, 18, 6, 23)
        $graphics.FillPolygon($ink, [Drawing.PointF[]]@(
            [Drawing.PointF]::new(21,26),[Drawing.PointF]::new(36,31),
            [Drawing.PointF]::new(30,33),[Drawing.PointF]::new(26,41)))
        $bitmap.Save($memory, [Drawing.Imaging.ImageFormat]::Png)
        $pictures.Add($memory.ToArray())
    } finally {
        $memory.Dispose()
        $accent.Dispose()
        $ink.Dispose()
        $page.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

$writer = [IO.BinaryWriter]::new([IO.File]::Open($OutFile, [IO.FileMode]::CreateNew))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + (16 * $sizes.Count)
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $size = [byte]($sizes[$index] % 256)
        $writer.Write($size)
        $writer.Write($size)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$pictures[$index].Length)
        $writer.Write([uint32]$offset)
        $offset += $pictures[$index].Length
    }
    foreach ($picture in $pictures) { $writer.Write($picture) }
} finally {
    $writer.Dispose()
}
