# Dessine les deux icones (entonnoir vert : actif, gris : en pause) aux tailles usuelles.
param([string]$OutDir)
Add-Type -AssemblyName System.Drawing
function New-Ico([string]$Path, [System.Drawing.Color]$Color) {
  $sizes = 16,20,24,32,48,256; $pngs = @()
  foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode = 'AntiAlias'
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $Color), 0, 0, ($s - 1), ($s - 1))
    $pts = @((0.24,0.29),(0.76,0.29),(0.57,0.54),(0.57,0.78),(0.43,0.70),(0.43,0.54)) | ForEach-Object { New-Object System.Drawing.PointF ($_[0]*$s), ($_[1]*$s) }
    $g.FillPolygon([System.Drawing.Brushes]::White, [System.Drawing.PointF[]]$pts); $g.Dispose()
    $m = New-Object IO.MemoryStream; $bmp.Save($m, [System.Drawing.Imaging.ImageFormat]::Png); $pngs += ,$m.ToArray(); $bmp.Dispose()
  }
  $w = New-Object IO.BinaryWriter ([IO.File]::Create($Path))
  $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count); $off = 6 + 16 * $sizes.Count
  for ($i = 0; $i -lt $sizes.Count; $i++) {
    $b = [byte]($sizes[$i] % 256); $w.Write($b); $w.Write($b); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$off); $off += $pngs[$i].Length
  }
  foreach ($p in $pngs) { $w.Write([byte[]]$p) }; $w.Close()
}
New-Ico (Join-Path $OutDir 'on.ico') ([System.Drawing.Color]::FromArgb(43,138,87))
New-Ico (Join-Path $OutDir 'off.ico') ([System.Drawing.Color]::FromArgb(125,135,135))
