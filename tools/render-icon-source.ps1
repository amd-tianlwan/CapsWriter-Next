# Renders the filled rounded rectangles in the editable SVG without external tools.
param(
    [string]$SourceSvg = "",
    [string]$OutputPng = ""
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$repo = Split-Path -Parent $PSScriptRoot
if (-not $SourceSvg) { $SourceSvg = Join-Path $repo "src\CapsWriter.App\Assets\icon-source.svg" }
if (-not $OutputPng) { $OutputPng = Join-Path $repo "src\CapsWriter.App\Assets\icon-source.png" }
[xml]$source = Get-Content -LiteralPath $SourceSvg -Raw
$viewBox = $source.DocumentElement.GetAttribute('viewBox').Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
if ($viewBox.Count -ne 4 -or $viewBox[0] -ne '0' -or $viewBox[1] -ne '0' -or $viewBox[2] -ne $viewBox[3]) {
    throw 'The icon SVG must have a square viewBox starting at zero.'
}
$scale = 1024.0 / [double]::Parse($viewBox[2], [Globalization.CultureInfo]::InvariantCulture)
$bitmap = [Drawing.Bitmap]::new(1024, 1024, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
$graphics = [Drawing.Graphics]::FromImage($bitmap)
try {
    $graphics.Clear([Drawing.Color]::Transparent)
    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    foreach ($node in $source.DocumentElement.ChildNodes) {
        if ($node -isnot [Xml.XmlElement]) { continue }
        if ($node.LocalName -ne 'rect') { throw "Unsupported icon SVG element: $($node.LocalName)" }
        $values = @{}
        foreach ($name in @('x', 'y', 'width', 'height', 'rx')) {
            $values[$name] = [single]([double]::Parse($node.GetAttribute($name), [Globalization.CultureInfo]::InvariantCulture) * $scale)
        }
        $x = $values['x']; $y = $values['y']; $w = $values['width']; $h = $values['height']
        $diameter = [single][Math]::Min($values['rx'] * 2, [Math]::Min($w, $h))
        $path = [Drawing.Drawing2D.GraphicsPath]::new()
        $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($node.GetAttribute('fill')))
        try {
            if ($diameter -gt 0) {
                $path.AddArc($x, $y, $diameter, $diameter, 180, 90)
                $path.AddArc(($x + $w - $diameter), $y, $diameter, $diameter, 270, 90)
                $path.AddArc(($x + $w - $diameter), ($y + $h - $diameter), $diameter, $diameter, 0, 90)
                $path.AddArc($x, ($y + $h - $diameter), $diameter, $diameter, 90, 90)
                $path.CloseFigure()
            } else {
                $path.AddRectangle([Drawing.RectangleF]::new($x, $y, $w, $h))
            }
            $graphics.FillPath($brush, $path)
        } finally {
            $brush.Dispose()
            $path.Dispose()
        }
    }
    $bitmap.Save([IO.Path]::GetFullPath($OutputPng), [Drawing.Imaging.ImageFormat]::Png)
} finally {
    $graphics.Dispose()
    $bitmap.Dispose()
}
