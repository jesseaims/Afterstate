# Rigenera da logo.jpg le icone e il logo in src/JConfiguration.App/Assets. Serve solo se si cambia il logo.
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\src\JConfiguration.App\Assets'
$logo = [Drawing.Image]::FromFile((Resolve-Path (Join-Path $PSScriptRoot '..\logo.jpg')).Path)

function New-Png([int]$s, [bool]$paused) {
    # Nelle misure piccole l'immagine intera non si legge: resta solo il volto.
    $crop = if ($s -ge 64) { 0, 0, 736 } elseif ($s -ge 32) { 85, 45, 470 } else { 130, 110, 380 }
    $bmp = New-Object Drawing.Bitmap $s, $s, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    # Riduzione a passi dimezzati: tiene i tratti sottili senza sgranare.
    $n = [int]$crop[2]
    $src = New-Object Drawing.Bitmap $n, $n
    $g = [Drawing.Graphics]::FromImage($src)
    $g.DrawImage($logo, (New-Object Drawing.Rectangle 0, 0, $n, $n), (New-Object Drawing.Rectangle $crop[0], $crop[1], $n, $n), 'Pixel'); $g.Dispose()
    while ($n -ne $s) {
        $n = [Math]::Max($s, [int]($n / 2))
        $next = New-Object Drawing.Bitmap $n, $n
        $g = [Drawing.Graphics]::FromImage($next); $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
        $a = New-Object Drawing.Imaging.ImageAttributes; $a.SetWrapMode('TileFlipXY')
        $g.DrawImage($src, (New-Object Drawing.Rectangle 0, 0, $n, $n), 0, 0, $src.Width, $src.Height, 'Pixel', $a)
        $g.Dispose(); $src.Dispose(); $src = $next
    }
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $d = [single]($s * 0.36)
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc($s - $d, 0, $d, $d, 270, 90)
    $path.AddArc($s - $d, $s - $d, $d, $d, 0, 90); $path.AddArc(0, $s - $d, $d, $d, 90, 90); $path.CloseFigure()
    $g.FillPath((New-Object Drawing.TextureBrush $src), $path)
    if ($paused) {
        # Automazioni sospese: logo scurito con il segno di pausa ambra.
        $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(150, 9, 9, 11))), $path)
        $b = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 255, 190, 70))
        $g.FillRectangle($b, [single]($s * 0.25), [single]($s * 0.22), [single]($s * 0.18), [single]($s * 0.56))
        $g.FillRectangle($b, [single]($s * 0.57), [single]($s * 0.22), [single]($s * 0.18), [single]($s * 0.56))
    }
    $g.Dispose(); $src.Dispose()
    $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}

function Save-Ico([string]$name, [bool]$paused, [int[]]$sizes) {
    $pngs = @($sizes | ForEach-Object { , (New-Png $_ $paused) })
    $ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $ms
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $d = [byte]($sizes[$i] % 256)
        $w.Write($d); $w.Write($d); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset); $offset += $pngs[$i].Length
    }
    $pngs | ForEach-Object { $w.Write([byte[]]$_) }
    [IO.File]::WriteAllBytes((Join-Path $out $name), $ms.ToArray())
}
Save-Ico 'jconfiguration.ico' $false @(16, 20, 24, 32, 40, 48, 64, 128, 256)
Save-Ico 'paused.ico' $true @(16, 20, 24, 32, 48)
[IO.File]::WriteAllBytes((Join-Path $out 'logo.png'), (New-Png 256 $false))
$logo.Dispose()
