# Renders RaGUI's app icon (blue rounded square with a white "R") at every size Windows asks for
# and packs the PNGs into one .ico. Run with Windows PowerShell:
#   powershell -STA -NoProfile -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Out = "$PSScriptRoot\..\src\RaGUI\Assets\RaGUI.ico")

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

function Render-Png([int]$size) {
    $dv = New-Object System.Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    $pad = [Math]::Max(0.5, $size * 0.03)
    $rect = New-Object System.Windows.Rect $pad, $pad, ($size - 2 * $pad), ($size - 2 * $pad)
    $grad = New-Object System.Windows.Media.LinearGradientBrush
    $grad.StartPoint = '0,0'; $grad.EndPoint = '1,1'
    $grad.GradientStops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.Color]::FromRgb(0x4C, 0xC2, 0xFF)), 0))
    $grad.GradientStops.Add((New-Object System.Windows.Media.GradientStop ([System.Windows.Media.Color]::FromRgb(0x00, 0x67, 0xC0)), 1))
    $r = $size * 0.22
    $dc.DrawRoundedRectangle($grad, $null, $rect, $r, $r)

    $family = New-Object System.Windows.Media.FontFamily 'Segoe UI Variable Display, Segoe UI'
    $tf = New-Object System.Windows.Media.Typeface $family, ([System.Windows.FontStyles]::Normal), ([System.Windows.FontWeights]::Bold), ([System.Windows.FontStretches]::Normal)
    $em = $size * 0.68
    $ft = New-Object System.Windows.Media.FormattedText 'R', ([Globalization.CultureInfo]::InvariantCulture), ([System.Windows.FlowDirection]::LeftToRight), $tf, $em, ([System.Windows.Media.Brushes]::White), 1.0
    # Centre the glyph's ink box, not its line box.
    $geo = $ft.BuildGeometry((New-Object System.Windows.Point 0, 0))
    $b = $geo.Bounds
    $dx = ($size - $b.Width) / 2 - $b.X
    $dy = ($size - $b.Height) / 2 - $b.Y
    $geo.Transform = New-Object System.Windows.Media.TranslateTransform $dx, $dy
    $dc.DrawGeometry([System.Windows.Media.Brushes]::White, $null, $geo)
    $dc.Close()

    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($dv)
    if ($size -lt 256) {
        # Classic 32-bit DIB entry (BITMAPINFOHEADER + bottom-up BGRA + AND mask): readable by every Windows API.
        $stride = $size * 4
        $px = New-Object byte[] ($stride * $size)
        $conv = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap $bmp, ([System.Windows.Media.PixelFormats]::Bgra32), $null, 0
        $conv.CopyPixels($px, $stride, 0)
        $ms = New-Object IO.MemoryStream
        $bw = New-Object IO.BinaryWriter $ms
        $bw.Write([UInt32]40); $bw.Write([Int32]$size); $bw.Write([Int32]($size * 2)); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
        $bw.Write([UInt32]0); $bw.Write([UInt32]($stride * $size)); $bw.Write([Int32]0); $bw.Write([Int32]0); $bw.Write([UInt32]0); $bw.Write([UInt32]0)
        for ($y = $size - 1; $y -ge 0; $y--) { $bw.Write($px, $y * $stride, $stride) }
        $maskStride = [int]([Math]::Ceiling($size / 32.0) * 4)
        $bw.Write((New-Object byte[] ($maskStride * $size)))
        $bw.Flush()
        return ,$ms.ToArray()
    }
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object IO.MemoryStream
    $enc.Save($ms)
    return ,$ms.ToArray()
}

$pngs = foreach ($s in $sizes) { ,(Render-Png $s) }
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [IO.File]::Create($Out)
$w = New-Object IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $data = $pngs[$i]
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$data.Length); $w.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($d in $pngs) { $w.Write($d) }
$w.Close()
"Wrote $Out ($((Get-Item $Out).Length) bytes, sizes $($sizes -join ', '))"
