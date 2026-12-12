# Generate the executable icon from the same two display outlines as the title bar.
Add-Type -AssemblyName System.Drawing
$icons = foreach ($size in 16,24,32,48,64,128,256) {
    $image = [Drawing.Bitmap]::new($size,$size)
    $g = [Drawing.Graphics]::FromImage($image)
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.ScaleTransform(($size/32),($size/32))
    $tile = [Drawing.Drawing2D.GraphicsPath]::new()
    $tile.AddArc(0,0,14,14,180,90)
    $tile.AddArc(18,0,14,14,270,90)
    $tile.AddArc(18,18,14,14,0,90)
    $tile.AddArc(0,18,14,14,90,90)
    $tile.CloseFigure()
    $brush = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(0,119,114))
    $g.FillPath($brush,$tile)
    $p = [Drawing.Pen]::new([Drawing.Color]::White,2.3)
    $p.LineJoin = 'Round'
    $p.StartCap = 'Round'
    $p.EndCap = 'Round'
    $g.DrawLines($p,[Drawing.Point[]]@([Drawing.Point]::new(13,20),[Drawing.Point]::new(5,20),[Drawing.Point]::new(5,7),[Drawing.Point]::new(23,7),[Drawing.Point]::new(23,10)))
    $g.DrawLine($p,10,24,13,24)
    $g.DrawRectangle($p,17,13,10,13)
    $g.DrawLine($p,21,23,23,23)
    $stream = [IO.MemoryStream]::new()
    $image.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    [pscustomobject]@{Width=($size%256); Data=$stream.ToArray()}
    $stream.Dispose()
    $g.Dispose()
    $p.Dispose()
    $tile.Dispose()
    $brush.Dispose()
    $image.Dispose()
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot '../src/AndroidLink.WinUI/AndroidLink.ico')))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$icons.Count)
    $offset = 6+16*$icons.Count
    foreach ($item in $icons) {
        $writer.Write([byte]$item.Width)
        $writer.Write([byte]$item.Width)
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([int]$item.Data.Length)
        $writer.Write([int]$offset)
        $offset += $item.Data.Length
    }
    foreach ($item in $icons) { $writer.Write([byte[]]$item.Data) }
} finally { $writer.Dispose() }
