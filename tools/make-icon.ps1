# 生成 exe 图标 icon.ico（多尺寸 PNG 封装），与运行时托盘图标风格一致。
# 用法：powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1 [-Out ..\Resources\icon.ico]
param([string]$Out)
if (-not $Out) {
    $scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
    $Out = Join-Path $scriptRoot '..\Resources\icon.ico'
}

Add-Type -AssemblyName System.Drawing

$sizes = 16, 24, 32, 48, 64, 256
$images = foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear([System.Drawing.Color]::Transparent)

    $r = New-Object System.Drawing.RectangleF 0.5, 0.5, ($s - 1), ($s - 1)
    $d = $s / 2
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($r.Left, $r.Top, $d, $d, 180, 90)
    $path.AddArc($r.Right - $d, $r.Top, $d, $d, 270, 90)
    $path.AddArc($r.Right - $d, $r.Bottom - $d, $d, $d, 0, 90)
    $path.AddArc($r.Left, $r.Bottom - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x2E, 0x9E, 0x44))
    $g.FillPath($brush, $path)

    $font = New-Object System.Drawing.Font 'Segoe UI', ($s * 0.66), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = 'Center'
    $fmt.LineAlignment = 'Center'
    $g.DrawString('U', $font, [System.Drawing.Brushes]::White, $r, $fmt)
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , @{ Size = $s; Bytes = $ms.ToArray() }
}

$fs = [System.IO.File]::Create([System.IO.Path]::GetFullPath($Out))
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $dim = if ($img.Size -ge 256) { 0 } else { $img.Size }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$img.Bytes.Length); $w.Write([UInt32]$offset)
    $offset += $img.Bytes.Length
}
foreach ($img in $images) { $w.Write($img.Bytes) }
$w.Dispose()
Write-Host "已生成 $Out"
