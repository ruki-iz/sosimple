# make-ico.ps1 - multi-size app.ico from icon-512.png (PNG-compressed entries, Windows Vista+)
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File make-ico.ps1 <source.png> <target.ico>
param([string]$Src, [string]$Out)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function Resize([System.Drawing.Image]$img, [int]$s) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.DrawImage($img, (New-Object System.Drawing.Rectangle(0, 0, $s, $s)))
    $g.Dispose()
    return $bmp
}

# halve step by step (512 -> 256 -> 128 -> 64 -> 32 -> 16); other sizes come from the nearest larger step
$stepSizes = 512, 256, 128, 64, 32, 16
$steps = @{ 512 = [System.Drawing.Image]::FromFile($Src) }
foreach ($s in 256, 128, 64, 32, 16) { $steps[$s] = Resize $steps[$s * 2] $s }

$sizes = 16, 24, 32, 48, 64, 128, 256
$blobs = @()
foreach ($s in $sizes) {
    $bmp = $steps[$s]
    if ($bmp -eq $null) {
        # smallest ready step that is not smaller than the target size
        $from = ($stepSizes | Where-Object { $_ -ge $s } | Select-Object -Last 1)
        $bmp = Resize $steps[$from] $s
    }
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $blobs += , $ms.ToArray()
    $ms.Dispose()
}

$fs = [System.IO.File]::Create($Out)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $len = $blobs[$i].Length
    $w = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$w)
    $bw.Write([byte]$w)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$len)
    $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($b in $blobs) { $bw.Write($b) }
$bw.Close()
$fs.Close()
