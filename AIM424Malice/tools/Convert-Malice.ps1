# Build-time conversion of the single, untransformed Blender mesh in the fleet GLB.
param([Parameter(Mandatory)][string] $OutputPath)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$reader = [IO.BinaryReader]::new([IO.File]::OpenRead("$PSScriptRoot/../Art/AIM424.glb"))
try {
    if ($reader.ReadUInt32() -ne 0x46546c67 -or $reader.ReadInt32() -ne 2 -or
        $reader.ReadUInt32() -ne $reader.BaseStream.Length) { throw 'Expected a GLB 2.0 file' }
    $length = $reader.ReadInt32()
    if ($reader.ReadUInt32() -ne 0x4e4f534a) { throw 'Missing GLB JSON chunk' }
    $glb = [Text.Encoding]::UTF8.GetString($reader.ReadBytes($length)) | ConvertFrom-Json
    $length = $reader.ReadInt32()
    if ($reader.ReadUInt32() -ne 0x004e4942) { throw 'Missing GLB binary chunk' }
    $data = $reader.ReadBytes($length)
} finally { $reader.Dispose() }

$node = $glb.nodes[0]
$mesh = $glb.meshes[$node.mesh]
$primitive = $mesh.primitives[0]
if ($glb.nodes.Count -ne 1 -or $node.matrix -or $node.translation -or $node.rotation -or $node.scale -or
    $mesh.primitives.Count -ne 1 -or ($null -ne $primitive.mode -and $primitive.mode -ne 4)) {
    throw 'Expected one triangle mesh in local coordinates'
}

function Get-DataOffset($index, $type, $component, $count, $stride) {
    $accessor = $glb.accessors[$index]
    $view = $glb.bufferViews[$accessor.bufferView]
    $offset = [int]$accessor.byteOffset
    if ($accessor.type -ne $type -or $accessor.componentType -ne $component -or
        $accessor.count -ne $count -or $accessor.sparse -or
        ($view.byteStride -and $view.byteStride -ne $stride) -or
        $offset + $stride * $count -gt $view.byteLength) { throw "Unsupported accessor $index" }
    return [int]$view.byteOffset + $offset
}

$attributes = $primitive.attributes
$vertices = $glb.accessors[$attributes.POSITION].count
$indices = $glb.accessors[$primitive.indices].count
$pos = Get-DataOffset $attributes.POSITION VEC3 5126 $vertices 12
$normal = Get-DataOffset $attributes.NORMAL VEC3 5126 $vertices 12
$uv = Get-DataOffset $attributes.TEXCOORD_0 VEC2 5126 $vertices 8
$tri = Get-DataOffset $primitive.indices SCALAR 5123 $indices 2

function Write-Texture($texture, $width, $height, [bool] $metallic) {
    $image = $glb.images[$glb.textures[$texture.index].source]
    $view = $glb.bufferViews[$image.bufferView]
    $inputStream = [IO.MemoryStream]::new($data, $view.byteOffset, $view.byteLength, $false)
    $outputStream = [IO.MemoryStream]::new()
    $source = [Drawing.Bitmap]::new($inputStream)
    $bitmap = [Drawing.Bitmap]::new($width, $height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $options = [Drawing.Imaging.ImageAttributes]::new()
    try {
        $graphics.CompositingMode = 'SourceCopy'
        $graphics.InterpolationMode = 'HighQualityBicubic'
        $graphics.PixelOffsetMode = 'Half'
        $options.SetWrapMode('TileFlipXY')
        if ($metallic) {
            # glTF metallic (B), roughness (G) -> Unity Standard metallic (R), smoothness (A).
            $matrix = [Drawing.Imaging.ColorMatrix]::new()
            $matrix.Matrix00 = $matrix.Matrix11 = $matrix.Matrix22 = 0
            $matrix.Matrix20 = 1
            $matrix.Matrix13 = -1
            $options.SetColorMatrix($matrix)
        }
        $rect = [Drawing.Rectangle]::new(0, 0, $width, $height)
        $graphics.DrawImage($source, $rect, 0, 0, $source.Width, $source.Height, 'Pixel', $options)
        if ($metallic) {
            $bitmap.Save($outputStream, [Drawing.Imaging.ImageFormat]::Png)
        } else {
            $codec = [Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -eq 'image/jpeg'
            $settings = [Drawing.Imaging.EncoderParameters]::new(1)
            try {
                $settings.Param[0] = [Drawing.Imaging.EncoderParameter]::new([Drawing.Imaging.Encoder]::Quality, [long]95)
                $bitmap.Save($outputStream, $codec, $settings)
            } finally { $settings.Dispose() }
        }
        $writer.Write([int]$outputStream.Length)
        $outputStream.WriteTo($writer.BaseStream)
    } finally {
        $options.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
        $source.Dispose()
        $inputStream.Dispose()
        $outputStream.Dispose()
    }
}

$path = [IO.Path]::GetFullPath($OutputPath)
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
$writer = [IO.BinaryWriter]::new([IO.File]::Create("$path.tmp"))
try {
    $writer.Write([int]$vertices)
    $writer.Write([int]$indices)
    # The nose is already +Z and up is +Y. Reflect X and reverse winding for Unity.
    for ($i = 0; $i -lt $vertices; $i++) {
        $writer.Write([single](-[BitConverter]::ToSingle($data, $pos)))
        $writer.Write($data, $pos + 4, 8)
        $writer.Write([single](-[BitConverter]::ToSingle($data, $normal)))
        $writer.Write($data, $normal + 4, 8)
        $writer.Write($data, $uv, 4)
        $writer.Write([single](1 - [BitConverter]::ToSingle($data, $uv + 4)))
        $pos += 12
        $normal += 12
        $uv += 8
    }
    for ($i = 0; $i -lt $indices; $i += 3) {
        $writer.Write($data, $tri, 2)
        $writer.Write($data, $tri + 4, 2)
        $writer.Write($data, $tri + 2, 2)
        $tri += 6
    }
    $pbr = $glb.materials[$primitive.material].pbrMetallicRoughness
    Write-Texture $pbr.baseColorTexture 2048 1024 $false
    Write-Texture $pbr.metallicRoughnessTexture 1024 512 $true
} finally { $writer.Dispose() }
[IO.File]::Move("$path.tmp", $path, $true)
