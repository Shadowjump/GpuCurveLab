# Writes src\app.ico (the exe file's icon) from the app's own drawing, AppIcon.Draw in src\Tray.cs. Needs a built GpuCurveLab.exe; build again after it.
$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Add-Type -AssemblyName System.Drawing
$draw = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $dir "GpuCurveLab.exe"))).GetType("GpuLab.AppIcon").GetMethod("Draw", [Reflection.BindingFlags]"NonPublic,Static")
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($n in $sizes) {
    $bmp = $draw.Invoke($null, @([int]$n)); $ms = New-Object IO.MemoryStream
    if ($n -ge 256) { $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png) }   # Windows wants the big one as PNG, the small ones as bitmaps
    else {
        $w = New-Object IO.BinaryWriter $ms; $mask = [int]([math]::Ceiling($n / 32) * 4) * $n
        foreach ($v in 40, $n, ($n * 2)) { $w.Write([int]$v) }; $w.Write([int16]1); $w.Write([int16]32); foreach ($v in 0, ($n * $n * 4 + $mask), 0, 0, 0, 0) { $w.Write([int]$v) }
        for ($y = $n - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $n; $x++) { $w.Write([int]$bmp.GetPixel($x, $y).ToArgb()) } }
        $w.Write((New-Object byte[] $mask)); $w.Flush()
    }
    $bmp.Dispose(); , $ms.ToArray()
}
$out = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $out
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count); $at = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $b = [byte]($sizes[$i] % 256); $w.Write($b); $w.Write($b); $w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$images[$i].Length); $w.Write([int]$at); $at += $images[$i].Length
}
foreach ($d in $images) { $w.Write([byte[]]$d) }
$w.Flush(); [IO.File]::WriteAllBytes((Join-Path $dir "src\app.ico"), $out.ToArray())
"Wrote src\app.ico, $($out.Length) bytes"
