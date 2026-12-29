# Pack the 1024 px master into native Windows icon sizes, including 125% and 150% scaling.
param(
    [string]$Master = "$PSScriptRoot\AppIcon.png",
    [string]$Out = "$PSScriptRoot\..\..\src\AirPodsUtility.Host\Assets\AirPodsUtility.ico",
    [string]$PngDir
)
$ErrorActionPreference = 'Stop'

# The files are written through .NET, which resolves relative paths against the process cwd, not the PowerShell
# location: resolve them here.
$Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
if ($PngDir) {
    $PngDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PngDir)
}

Add-Type -AssemblyName System.Drawing
$source = [Drawing.Image]::FromFile((Resolve-Path -LiteralPath $Master).Path)
try {
    $images = foreach ($size in 16,20,24,28,32,36,40,44,48,56,60,64,72,80,96,128,192,256) {
        $bitmap = [Drawing.Bitmap]::new($size, $size)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $data = [IO.MemoryStream]::new()
        try {
            $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $graphics.DrawImage($source, 0, 0, $size, $size)
            $bitmap.Save($data, [Drawing.Imaging.ImageFormat]::Png)
            [pscustomobject]@{ Size = $size; Png = $data.ToArray() }
        }
        finally {
            $data.Dispose()
            $graphics.Dispose()
            $bitmap.Dispose()
        }
    }
    if ($PngDir) {
        New-Item -ItemType Directory -Force $PngDir | Out-Null
        foreach ($img in $images) {
            [IO.File]::WriteAllBytes((Join-Path $PngDir "appicon-$($img.Size).png"), $img.Png)
        }
    }

    # ICONDIR (6 bytes), one ICONDIRENTRY (16 bytes) per image, then the PNG data. 256 is stored as 0.
    $ms = New-Object IO.MemoryStream
    $w = New-Object IO.BinaryWriter $ms
    $w.Write([uint16]0)
    $w.Write([uint16]1)
    $w.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($img in $images) {
        $dim = [byte]($img.Size % 256)
        $w.Write($dim)
        $w.Write($dim)
        $w.Write([byte]0)
        $w.Write([byte]0)
        $w.Write([uint16]1)
        $w.Write([uint16]32)
        $w.Write([uint32]$img.Png.Length)
        $w.Write([uint32]$offset)
        $offset += $img.Png.Length
    }
    foreach ($img in $images) {
        $w.Write($img.Png)
    }
    $w.Flush()
    [IO.File]::WriteAllBytes($Out, $ms.ToArray())
    Write-Host "Wrote $Out ($($ms.Length) bytes, sizes $(($images.Size) -join ', '))"
}
finally {
    $source.Dispose()
}
