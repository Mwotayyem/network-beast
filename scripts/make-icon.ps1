# Generates src/NetworkBeast.App/Assets/networkbeast.ico (PNG-compressed ICO, sizes 16-256).
# Original artwork drawn with System.Drawing: three linked nodes on a dark rounded tile. No third-party assets.
param([string]$Out = (Join-Path $PSScriptRoot "..\src\NetworkBeast.App\Assets\networkbeast.ico"))
Add-Type -AssemblyName System.Drawing
function New-IconPng([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $r = [int]($s * 0.22)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $r, $r, 180, 90); $path.AddArc($s - $r - 1, 0, $r, $r, 270, 90)
    $path.AddArc($s - $r - 1, $s - $r - 1, $r, $r, 0, 90); $path.AddArc(0, $s - $r - 1, $r, $r, 90, 90); $path.CloseFigure()
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.Point 0, 0), (New-Object System.Drawing.Point $s, $s), ([System.Drawing.Color]::FromArgb(255, 15, 23, 42)), ([System.Drawing.Color]::FromArgb(255, 30, 41, 82))
    $g.FillPath($bg, $path)
    $w = [single][Math]::Max(1.5, $s * 0.06)
    $cyan = [System.Drawing.Color]::FromArgb(255, 34, 211, 238); $amber = [System.Drawing.Color]::FromArgb(255, 245, 158, 11)
    $pen = New-Object System.Drawing.Pen $cyan, $w
    $pts = @(@(0.22, 0.70), @(0.50, 0.30), @(0.78, 0.70))
    $g.DrawLine($pen, [single]($pts[0][0]*$s), [single]($pts[0][1]*$s), [single]($pts[1][0]*$s), [single]($pts[1][1]*$s))
    $pen2 = New-Object System.Drawing.Pen $amber, $w
    $g.DrawLine($pen2, [single]($pts[1][0]*$s), [single]($pts[1][1]*$s), [single]($pts[2][0]*$s), [single]($pts[2][1]*$s))
    $g.DrawLine($pen, [single]($pts[0][0]*$s), [single]($pts[0][1]*$s), [single]($pts[2][0]*$s), [single]($pts[2][1]*$s))
    $nr = $s * 0.11
    foreach ($p in $pts) {
        $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 230, 237, 247))), [single]($p[0]*$s - $nr), [single]($p[1]*$s - $nr), [single](2*$nr), [single](2*$nr))
    }
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return ,$ms.ToArray()
}
$sizes = 256, 48, 32, 16
$images = $sizes | ForEach-Object { ,(New-IconPng $_) }
$fs = [System.IO.File]::Create($Out); $bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$d); $bw.Write([byte]$d); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$images[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $bw.Write($img) }
$bw.Close(); $fs.Close()
Write-Output "Icon written: $Out"