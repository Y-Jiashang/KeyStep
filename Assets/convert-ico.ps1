Add-Type -AssemblyName System.Drawing

$png = Join-Path $PSScriptRoot "app-source.png"
$ico = Join-Path $PSScriptRoot "app.ico"

$src = [System.Drawing.Image]::FromFile($png)
$sizes = @(256, 48, 32, 16)
$blobs = @()

foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.DrawImage($src, 0, 0, $s, $s)
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $blobs += ,$ms.ToArray()
    $g.Dispose()
    $bmp.Dispose()
    $ms.Dispose()
}
$src.Dispose()

$fs = [System.IO.File]::Create($ico)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $len = $blobs[$i].Length
    $dim = if ($s -eq 256) { [byte]0 } else { [byte]$s }
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$len)
    $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($data in $blobs) { $bw.Write($data) }
$bw.Flush()
$bw.Close()
$fs.Close()

Write-Host "ICO created: $ico ($((Get-Item $ico).Length) bytes)"
