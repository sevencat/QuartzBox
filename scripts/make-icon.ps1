# QuartzBox 包图标生成器
#
# 用法：pwsh ./scripts/make-icon.ps1
# 输出：assets/icon.png（128×128 RGBA，NuGet 的 PackageIcon 用它）
#
# 为什么手写 PNG 编码而不是用 System.Drawing：脚本要在没有桌面组件、
# 也不能 Add-Type 加载程序集的环境里跑（CI 与受限终端）。
# 图形本身很简单（圆角方块 + 白色 Q），逐像素算覆盖率再压缩即可。

[CmdletBinding()]
param(
    [string] $OutputPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'assets/icon.png'),
    [int] $Size = 128,
    [int] $Samples = 3
)

$ErrorActionPreference = 'Stop'

# ---- 配色 ----
$topColor = @(30, 136, 229)      # #1E88E5
$bottomColor = @(13, 71, 161)    # #0D47A1
$markColor = @(255, 255, 255)

# ---- 几何（按 128 画布设计，其他尺寸等比缩放）----
$scale = $Size / 128.0
$radius = 26 * $scale
$ringX = 62 * $scale
$ringY = 58 * $scale
$ringOuter = 34 * $scale
$ringInner = 23 * $scale
$tailFromX = 82 * $scale
$tailFromY = 78 * $scale
$tailToX = 104 * $scale
$tailToY = 100 * $scale
$tailWidth = 11 * $scale

$step = 1.0 / $Samples
$stepHalf = $step / 2
$sampleCount = $Samples * $Samples

# 像素缓冲：RGBA
$pixels = [byte[]]::new($Size * $Size * 4)

# 让背景的圆角裁切有一像素余量，避免右侧出现硬边
$edge = $Size - 0.0001
$cornerMaxX = $edge - $radius
$cornerMaxY = $edge - $radius

for ($y = 0; $y -lt $Size; $y++) {
    for ($x = 0; $x -lt $Size; $x++) {
        $bgSum = 0
        $markSum = 0

        for ($sy = 0; $sy -lt $Samples; $sy++) {
            $py = $y + $sy * $step + $stepHalf

            for ($sx = 0; $sx -lt $Samples; $sx++) {
                $px = $x + $sx * $step + $stepHalf

                # 圆角方块：把点夹到「内缩 radius 的矩形」后比较距离
                $cx = [Math]::Min([Math]::Max($px, $radius), $cornerMaxX)
                $cy = [Math]::Min([Math]::Max($py, $radius), $cornerMaxY)
                $dx = $px - $cx
                $dy = $py - $cy

                if (($dx * $dx) + ($dy * $dy) -gt ($radius * $radius)) {
                    continue
                }

                $bgSum++

                # Q 的圆环
                $rx = $px - $ringX
                $ry = $py - $ringY
                $dist = [Math]::Sqrt(($rx * $rx) + ($ry * $ry))

                if ($dist -le $ringOuter -and $dist -ge $ringInner) {
                    $markSum++
                    continue
                }

                # Q 的尾巴：点到线段的距离
                $vx = $tailToX - $tailFromX
                $vy = $tailToY - $tailFromY
                $wx = $px - $tailFromX
                $wy = $py - $tailFromY
                $len2 = ($vx * $vx) + ($vy * $vy)
                $t = if ($len2 -eq 0) { 0 } else { [Math]::Min([Math]::Max((($wx * $vx) + ($wy * $vy)) / $len2, 0), 1) }
                $ex = $wx - ($vx * $t)
                $ey = $wy - ($vy * $t)

                if (($ex * $ex) + ($ey * $ey) -le ($tailWidth * $tailWidth / 4)) {
                    $markSum++
                }
            }
        }

        if ($bgSum -eq 0) {
            continue
        }

        # 垂直渐变
        $mix = $y / [Math]::Max(1, $Size - 1)
        $bgR = $topColor[0] + ($bottomColor[0] - $topColor[0]) * $mix
        $bgG = $topColor[1] + ($bottomColor[1] - $topColor[1]) * $mix
        $bgB = $topColor[2] + ($bottomColor[2] - $topColor[2]) * $mix

        # 白色标记覆盖背景
        $markRatio = $markSum / [double] $sampleCount
        $r = $bgR * (1 - $markRatio) + $markColor[0] * $markRatio
        $g = $bgG * (1 - $markRatio) + $markColor[1] * $markRatio
        $b = $bgB * (1 - $markRatio) + $markColor[2] * $markRatio

        $offset = (($y * $Size) + $x) * 4
        $pixels[$offset] = [byte] [Math]::Round($r)
        $pixels[$offset + 1] = [byte] [Math]::Round($g)
        $pixels[$offset + 2] = [byte] [Math]::Round($b)
        $pixels[$offset + 3] = [byte] [Math]::Round(255 * $bgSum / $sampleCount)
    }
}

# ---- PNG 编码 ----

$crcTable = [uint32[]]::new(256)

# 0xFFFFFFFF 在 PowerShell 里会被当成 Int32 的 -1，转 uint32 会抛；直接用十进制字面量。
$allBits = [uint32] 4294967295
$polynomial = [uint32] 3988292384   # 0xEDB88320

for ($n = 0; $n -lt 256; $n++) {
    $c = [uint32] $n

    for ($k = 0; $k -lt 8; $k++) {
        if (($c -band 1) -ne 0) {
            $c = [uint32] ($polynomial -bxor ($c -shr 1))
        }
        else {
            $c = [uint32] ($c -shr 1)
        }
    }

    $crcTable[$n] = $c
}

function Get-Crc32 {
    param([byte[]] $Bytes)

    $crc = $allBits

    foreach ($value in $Bytes) {
        $crc = $crcTable[($crc -bxor $value) -band 0xFF] -bxor ($crc -shr 8)
    }

    return [uint32] ($crc -bxor $allBits)
}

function Get-BigEndianBytes {
    param([uint32] $Value)

    $bytes = [byte[]]::new(4)
    $bytes[0] = [byte] (($Value -shr 24) -band 0xFF)
    $bytes[1] = [byte] (($Value -shr 16) -band 0xFF)
    $bytes[2] = [byte] (($Value -shr 8) -band 0xFF)
    $bytes[3] = [byte] ($Value -band 0xFF)
    return $bytes
}

function Write-Chunk {
    param(
        [System.IO.Stream] $Stream,
        [string] $Type,
        [byte[]] $Data
    )

    $typeBytes = [System.Text.Encoding]::ASCII.GetBytes($Type)
    $Stream.Write((Get-BigEndianBytes $Data.Length), 0, 4)
    $Stream.Write($typeBytes, 0, $typeBytes.Length)
    $Stream.Write($Data, 0, $Data.Length)

    $crcInput = [byte[]]::new($typeBytes.Length + $Data.Length)
    [Array]::Copy($typeBytes, 0, $crcInput, 0, $typeBytes.Length)
    [Array]::Copy($Data, 0, $crcInput, $typeBytes.Length, $Data.Length)
    $Stream.Write((Get-BigEndianBytes (Get-Crc32 $crcInput)), 0, 4)
}

# 扫描线：每行前面加一个 filter 字节（0 = None）
$raw = [byte[]]::new($Size * (1 + $Size * 4))

for ($y = 0; $y -lt $Size; $y++) {
    $rowStart = $y * (1 + $Size * 4)
    $raw[$rowStart] = 0
    [Array]::Copy($pixels, $y * $Size * 4, $raw, $rowStart + 1, $Size * 4)
}

$deflated = [System.IO.MemoryStream]::new()

try {
    $deflate = [System.IO.Compression.DeflateStream]::new(
        $deflated,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true)

    try {
        $deflate.Write($raw, 0, $raw.Length)
    }
    finally {
        $deflate.Dispose()
    }

    # zlib 包装：0x78 0x01 + deflate 数据 + adler32
    $zlib = [System.IO.MemoryStream]::new()
    $zlib.WriteByte(0x78)
    $zlib.WriteByte(0x01)
    $deflated.Position = 0
    $deflated.CopyTo($zlib)

    [uint32] $a = 1
    [uint32] $b = 0

    foreach ($value in $raw) {
        $a = ($a + $value) % 65521
        $b = ($b + $a) % 65521
    }

    $adler = [uint32] (($b -shl 16) -bor $a)
    $zlib.Write((Get-BigEndianBytes $adler), 0, 4)

    $directory = Split-Path -Parent $OutputPath

    if ($directory -and -not (Test-Path $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }

    $file = [System.IO.File]::Create($OutputPath)

    try {
        $file.Write([byte[]] (137, 80, 78, 71, 13, 10, 26, 10), 0, 8)

        $ihdrBytes = [byte[]]::new(13)
        [Array]::Copy((Get-BigEndianBytes $Size), 0, $ihdrBytes, 0, 4)
        [Array]::Copy((Get-BigEndianBytes $Size), 0, $ihdrBytes, 4, 4)
        $ihdrBytes[8] = 8    # bit depth
        $ihdrBytes[9] = 6    # RGBA
        $ihdrBytes[10] = 0   # deflate
        $ihdrBytes[11] = 0   # adaptive filtering
        $ihdrBytes[12] = 0   # no interlace
        Write-Chunk -Stream $file -Type 'IHDR' -Data $ihdrBytes
        Write-Chunk -Stream $file -Type 'IDAT' -Data $zlib.ToArray()
        Write-Chunk -Stream $file -Type 'IEND' -Data ([byte[]] @())
    }
    finally {
        $file.Dispose()
        $zlib.Dispose()
    }
}
finally {
    $deflated.Dispose()
}

Write-Host "icon written: $OutputPath ($((Get-Item $OutputPath).Length) bytes)"
