# QuartzBox 质量门禁
#
# 用法：
#   pwsh ./scripts/verify.ps1            # 全量（dotnet + 前端）
#   pwsh ./scripts/verify.ps1 -SkipWeb   # 只跑 dotnet（前端产物已存在时够用）
#
# 说明：Release 打包前应当跑全量，因为内嵌页面资源来自 npm run build。

[CmdletBinding()]
param(
    [switch] $SkipWeb,
    [switch] $Pack
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$failed = @()

function Invoke-Step {
    param(
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [scriptblock] $Action
    )

    Write-Host ""
    Write-Host "==> $Name" -ForegroundColor Cyan

    & $Action

    if ($LASTEXITCODE -ne 0) {
        Write-Host "    FAILED ($LASTEXITCODE)" -ForegroundColor Red
        $script:failed += $Name
    }
    else {
        Write-Host "    OK" -ForegroundColor Green
    }
}

Push-Location $root

try {
    # 1. .NET：构建（TreatWarningsAsErrors 已开）+ 测试
    Invoke-Step 'dotnet build' { dotnet build QuartzBox.sln -v q --nologo }
    Invoke-Step 'dotnet test' { dotnet test tests/QuartzBox.Tests/QuartzBox.Tests.csproj --nologo -v q }

    # 2. 前端：类型检查 + 单文件构建（构建会把 index.html.gz 写回 src/QuartzBox/WebUI/）
    if (-not $SkipWeb) {
        Push-Location 'web'

        try {
            Invoke-Step 'npm run typecheck' { npm run typecheck }
            Invoke-Step 'npm run build' { npm run build }
        }
        finally {
            Pop-Location
        }
    }

    # 3. 内嵌资源守卫：缺了它发布出去的包打开页面就是 404
    $asset = Join-Path $root 'src/QuartzBox/WebUI/index.html.gz'

    if (-not (Test-Path $asset)) {
        Write-Host ""
        Write-Host "==> dashboard asset" -ForegroundColor Cyan
        Write-Host "    FAILED: 缺少 $asset（请运行 npm run build 或去掉 -SkipWeb）" -ForegroundColor Red
        $failed += 'dashboard asset'
    }

    # 4. 打包（可选，用 -Pack 触发）
    if ($Pack) {
        Invoke-Step 'dotnet pack' {
            dotnet pack 'src/QuartzBox/QuartzBox.csproj' -c Release -o 'artifacts/packages' --nologo -v q
        }
    }
}
finally {
    Pop-Location
}

Write-Host ""

if ($failed.Count -gt 0) {
    Write-Host "失败：$($failed -join ', ')" -ForegroundColor Red
    exit 1
}

Write-Host "全部通过" -ForegroundColor Green
exit 0
