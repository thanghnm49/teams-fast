# Dev utility: reports the brightest neutral (grey) pixel inside a rectangle of a PNG. Used to check text contrast in captures.
param([Parameter(Mandatory = $true)][string]$Png, [int]$X0 = 0, [int]$Y0 = 0, [int]$X1 = 100, [int]$Y1 = 100)
Add-Type -AssemblyName System.Drawing
$b = [System.Drawing.Bitmap]::FromFile((Resolve-Path $Png))
$best = 0
for ($y = $Y0; $y -lt [Math]::Min($Y1, $b.Height); $y++) {
    for ($x = $X0; $x -lt [Math]::Min($X1, $b.Width); $x += 2) {
        $c = $b.GetPixel($x, $y)
        if ([Math]::Abs($c.R - $c.G) -lt 6 -and [Math]::Abs($c.G - $c.B) -lt 10 -and $c.R -gt $best) { $best = $c.R }
    }
}
$b.Dispose()
"brightest neutral pixel: $best"
