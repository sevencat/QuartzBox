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
    #    逐个工程打包而不是 pack sln：sln 里非打包工程会刷一堆「已禁用打包」的警告噪音。
    if ($Pack) {
        foreach ($project in @('src/QuartzBox/QuartzBox.csproj', 'src/QuartzBox.Freesql/QuartzBox.Freesql.csproj')) {
            $name = Split-Path -Leaf (Split-Path -Parent $project)

            Invoke-Step "dotnet pack ($name)" {
                dotnet pack $project -c Release -o 'artifacts/packages' --nologo -v q
            }
        }

        # 包内容守卫：图标与 README 必须真的进包（否则 nuget.org 的包页面是空白的），
        # 页面资源是编译进程序集的嵌入资源，所以检查 DLL 里有没有那个逻辑名。
        $packages = Get-ChildItem 'artifacts/packages' -Filter '*.nupkg' -ErrorAction SilentlyContinue

        if (-not $packages -or $packages.Count -eq 0) {
            Write-Host ""
            Write-Host "==> package contents" -ForegroundColor Cyan
            Write-Host "    FAILED: artifacts/packages 下没有生成 nupkg" -ForegroundColor Red
            $failed += 'package contents'
        }
        else {
            Invoke-Step 'package contents' {
                $missing = @()

                foreach ($package in $packages) {
                    # tar 在 Win10+ 与 CI 上都可用，不需要额外的 zip 工具
                    $entries = & tar -tf $package.FullName 2>$null

                    foreach ($required in @('icon.png', 'README.md')) {
                        if (-not ($entries -match [regex]::Escape($required))) {
                            $missing += "$($package.Name): $required"
                        }
                    }

                    Write-Host "    $($package.Name) ($([Math]::Round($package.Length / 1KB)) KB)"
                }

                # 嵌入资源：逻辑名以 UTF-8 存在程序集的 #Strings 堆里，直接按字节找。
                # Latin1 是一字节对一字符的映射，用它把字节转成字符串再做 IndexOf 就是精确的字节搜索，
                # 比在 PowerShell 里手写字节循环快得多（DLL 有 1MB 级）。
                $assemblies = @(
                    'src/QuartzBox/bin/Release/net8.0/QuartzBox.dll',
                    'src/QuartzBox.Freesql/bin/Release/net8.0/QuartzBox.Freesql.dll'
                )

                foreach ($assembly in $assemblies) {
                    if (-not (Test-Path $assembly)) {
                        $missing += "$assembly (未构建)"
                        continue
                    }

                    $text = [System.Text.Encoding]::Latin1.GetString(
                        [System.IO.File]::ReadAllBytes((Resolve-Path $assembly)))

                    if (-not $text.Contains('QuartzBox.WebUI.index.html.gz', [System.StringComparison]::Ordinal)) {
                        $missing += "$assembly 未嵌入 index.html.gz"
                    }
                }

                if ($missing.Count -gt 0) {
                    Write-Host "    缺少：$($missing -join '; ')" -ForegroundColor Red
                    exit 1
                }
            }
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
