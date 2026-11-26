param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\ImageToolkit.App\Assets\ImageToolkit.ico')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase, PresentationCore, PresentationFramework

# A native vector master: crop corners frame a purple lens and a cyan orbit.
# Render each frame directly at its target size, without an intermediate bitmap.
$drawing = [System.Windows.Markup.XamlReader]::Parse(@'
<DrawingGroup xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
    <GeometryDrawing>
        <GeometryDrawing.Brush>
            <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
                <GradientStop Color="#171B2D" Offset="0" />
                <GradientStop Color="#252B3D" Offset="1" />
            </LinearGradientBrush>
        </GeometryDrawing.Brush>
        <GeometryDrawing.Geometry>
            <RectangleGeometry Rect="8,8,240,240" RadiusX="48" RadiusY="48" />
        </GeometryDrawing.Geometry>
    </GeometryDrawing>
    <DrawingGroup>
        <DrawingGroup.Transform>
            <RotateTransform Angle="-28" CenterX="128" CenterY="128" />
        </DrawingGroup.Transform>
        <GeometryDrawing>
            <GeometryDrawing.Pen>
                <Pen Brush="#51D5DC" Thickness="10" />
            </GeometryDrawing.Pen>
            <GeometryDrawing.Geometry>
                <EllipseGeometry Center="128,128" RadiusX="94" RadiusY="65" />
            </GeometryDrawing.Geometry>
        </GeometryDrawing>
    </DrawingGroup>
    <GeometryDrawing Brush="#7054DE">
        <GeometryDrawing.Geometry>
            <EllipseGeometry Center="128,128" RadiusX="59" RadiusY="59" />
        </GeometryDrawing.Geometry>
    </GeometryDrawing>
    <GeometryDrawing Brush="#B5A4F6" Geometry="M 128,78 A 50,50 0 0 1 178,128 L 151,128 A 23,23 0 0 0 128,105 Z" />
    <GeometryDrawing Brush="#171B2D">
        <GeometryDrawing.Geometry>
            <EllipseGeometry Center="128,128" RadiusX="22" RadiusY="22" />
        </GeometryDrawing.Geometry>
    </GeometryDrawing>
    <GeometryDrawing Brush="#51D5DC">
        <GeometryDrawing.Geometry>
            <EllipseGeometry Center="140,113" RadiusX="7" RadiusY="7" />
        </GeometryDrawing.Geometry>
    </GeometryDrawing>
    <GeometryDrawing Geometry="M 52,92 L 52,52 92,52 M 204,164 L 204,204 164,204">
        <GeometryDrawing.Pen>
            <Pen Brush="#F5F6FA" Thickness="12" StartLineCap="Round" EndLineCap="Round" LineJoin="Round" />
        </GeometryDrawing.Pen>
    </GeometryDrawing>
</DrawingGroup>
'@)
$drawing.Freeze()

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = [System.Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $visual = [System.Windows.Media.DrawingVisual]::new()
    $context = $visual.RenderOpen()
    try {
        $scale = $size / 256.0
        $context.PushTransform([System.Windows.Media.ScaleTransform]::new($scale, $scale))
        $context.DrawDrawing($drawing)
        $context.Pop()
    }
    finally { $context.Close() }

    $bitmap = [System.Windows.Media.Imaging.RenderTargetBitmap]::new(
        $size, $size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $memory = [System.IO.MemoryStream]::new()
    try {
        $encoder.Save($memory)
        $images.Add($memory.ToArray())
    }
    finally { $memory.Dispose() }
}

$OutputPath = [System.IO.Path]::GetFullPath($OutputPath)
[System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($OutputPath)) | Out-Null
$stream = [System.IO.FileStream]::new($OutputPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
$writer = [System.IO.BinaryWriter]::new($stream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($index = 0; $index -lt $sizes.Count; $index++) {
        $size = $sizes[$index]
        $bytes = $images[$index]
        $dimension = [byte]$(if ($size -eq 256) { 0 } else { $size })
        $writer.Write($dimension)
        $writer.Write($dimension)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($bytes in $images) { $writer.Write($bytes) }
}
finally {
    $writer.Dispose()
    $stream.Dispose()
}
Write-Host "Generated $OutputPath (16, 24, 32, 48, 64, 128, 256 px)"
