# QuartzBox 发布辅助脚本
#
# 用法：
#   pwsh ./scripts/release.ps1                 # 只检查 + 打包（dry run，不上传）
#   pwsh ./scripts/release.ps1 -Push           # 检查通过后推送到 nuget.org
#   pwsh ./scripts/release.ps1 -Push -ClearCache
#   pwsh ./scripts/release.ps1 -Version 0.1.0-preview.2 -Push   # 临时覆盖版本（不推荐，改 props 更好）
#
# 为什么要有这个脚本（不是直接 dotnet nuget push）：
#
#   1. nuget.org 的版本是不可变的。同一个版本号推第二次会被拒，加上 --skip-duplicate
#      虽然「成功」返回 0，但包里其实是旧内容——这正是踩过的坑：本地缓存里留着用
#      artifacts/packages 冒烟时还原的同名同版本包，后来从 nuget.org 还原时命中旧缓存，
#      新加的 API 编译不过，很容易误判成「包发错了」。所以这里**不用** --skip-duplicate，
#      而是推送前先查 nuget.org 上该版本是否存在，存在就直接报错要求 bump 版本。
#   2. 打包前必须确认前端产物是最新的（内嵌页面来自 npm run build），否则发出去的包打开是旧页面。
#   3. 推送后清掉本地缓存里同版本的目录，避免下一次消费者侧验证又拿到本地旧包。

[CmdletBinding()]
param(
    # 推送用的 API key；默认读环境变量 NUGET_API_KEY。
    [string] $ApiKey = $env:NUGET_API_KEY,

    # 推送目标，默认 nuget.org。
    [string] $Source = 'https://api.nuget.org/v3/index.json',

    # 覆盖版本（默认取 Directory.Build.props 的 VersionPrefix / VersionSuffix）。
    [string] $Version,

    # 不加这个开关就是 dry run：只做检查与打包，不上传。
    [switch] $Push,

    # 跳过 verify.ps1（CI 里已经跑过测试时可省时间，但前端构建仍要保证）。
    [switch] $SkipVerify,

    # 跳过打包，直接用 artifacts/packages 里已有的包（配合 -SkipVerify 用于重试推送）。
    [switch] $SkipPack,

    # 推送成功后删除本地全局缓存里这几个包的同版本目录。
    [switch] $ClearCache,

    # 推送后等待 nuget.org 索引出现的最长秒数。
    [int] $IndexTimeoutSeconds = 300
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# 两个可打包工程，顺序固定便于阅读日志。
$projects = @(
    @{ Id = 'Sevencat.QuartzBox';         Project = 'src/QuartzBox/QuartzBox.csproj' }
    @{ Id = 'Sevencat.QuartzBox.Freesql'; Project = 'src/QuartzBox.Freesql/QuartzBox.Freesql.csproj' }
)

function Write-Step {
    param([string] $Text)

    Write-Host ""
    Write-Host "==> $Text" -ForegroundColor Cyan
}

function Write-Ok {
    param([string] $Text)

    Write-Host "    $Text" -ForegroundColor Green
}

function Stop-Release {
    param([string] $Message, [string[]] $Hints = @())

    Write-Host ""
    Write-Host "发布中止：$Message" -ForegroundColor Red

    foreach ($hint in $Hints) {
        Write-Host "  - $hint" -ForegroundColor Yellow
    }

    exit 1
}

# 从 Directory.Build.props 读版本。不用 `dotnet msbuild -getProperty`：
# 这样不依赖 MSBuild 参数语法，也不必解析它的输出。
function Get-VersionFromProps {
    param([string] $Path)

    [xml] $props = Get-Content -Path $Path -Raw
    $prefix = ($props.Project.PropertyGroup.VersionPrefix | Where-Object { $_ } | Select-Object -First 1)
    $suffix = ($props.Project.PropertyGroup.VersionSuffix | Where-Object { $_ } | Select-Object -First 1)

    if ([string]::IsNullOrWhiteSpace($prefix)) {
        Stop-Release "Directory.Build.props 里没有 VersionPrefix"
    }

    if ([string]::IsNullOrWhiteSpace($suffix)) {
        return $prefix.Trim()
    }

    return "$($prefix.Trim())-$($suffix.Trim())"
}

# 查询 nuget.org 是否已有该版本。网络异常直接中止——不能因为查不到就当作「没发过」。
function Test-Published {
    param([string] $PackageId, [string] $PackageVersion)

    $url = "https://api.nuget.org/v3-flatcontainer/$($PackageId.ToLowerInvariant())/index.json"

    try {
        $response = Invoke-WebRequest -Uri $url -SkipHttpErrorCheck -TimeoutSec 30
    }
    catch {
        Stop-Release "查询 nuget.org 失败（$PackageId）：$($_.Exception.Message)" @(
            '确认网络/代理可用后再发；不要跳过这一步，否则会覆盖判断失误。'
        )
    }

    if ($response.StatusCode -eq 404) {
        # 包从未发布过，当然也就没有这个版本。
        return $false
    }

    if ($response.StatusCode -ne 200) {
        Stop-Release "查询 nuget.org 返回 $($response.StatusCode)（$PackageId）"
    }

    $payload = $response.Content | ConvertFrom-Json

    return [bool] ($payload.versions | Where-Object { $_ -ieq $PackageVersion })
}

# 本地全局缓存根目录：NUGET_PACKAGES 优先，否则问 dotnet。
function Get-GlobalPackagesPath {
    if (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        return $env:NUGET_PACKAGES
    }

    $lines = & dotnet nuget locals global-packages --list 2>&1

    foreach ($line in $lines) {
        if ($line -match '^\s*global-packages:\s*(.+?)\s*$') {
            return $Matches[1]
        }
    }

    return $null
}

Push-Location $root

try {
    # ---------- 1. 版本 ----------

    Write-Step 'version'

    $resolved = if ([string]::IsNullOrWhiteSpace($Version)) { Get-VersionFromProps 'Directory.Build.props' } else { $Version.Trim() }

    Write-Host "    包版本：$resolved"

    if ([string]::IsNullOrWhiteSpace($resolved)) {
        Stop-Release '版本为空'
    }

    $nupkgs = foreach ($project in $projects) {
        Join-Path 'artifacts/packages' "$($project.Id).$resolved.nupkg"
    }

    # ---------- 2. 冲突检查（核心目的） ----------

    Write-Step 'nuget.org 版本占用检查'

    $occupied = @()

    foreach ($project in $projects) {
        if (Test-Published -PackageId $project.Id -PackageVersion $resolved) {
            Write-Host "    $($project.Id) $resolved 已发布" -ForegroundColor Yellow
            $occupied += "$($project.Id) $resolved"
        }
        else {
            Write-Host "    $($project.Id) $resolved 未占用" -ForegroundColor Green
        }
    }

    if ($occupied.Count -gt 0) {
        Stop-Release "版本已被占用，不能重复发布：$($occupied -join ', ')" @(
            '改 Directory.Build.props 的 VersionSuffix（已发过 preview 就发 preview.1、preview.2……）。',
            '注意 SemVer 顺序：preview < preview.1 < preview.2，所以递增后缀是「更高」的版本。',
            '不要靠 --skip-duplicate 绕过：它会静默跳过上传，最后线上还是旧包。'
        )
    }

    # ---------- 3. 本地缓存污染检查 ----------

    Write-Step '本地缓存检查'

    $cacheRoot = Get-GlobalPackagesPath

    if ([string]::IsNullOrWhiteSpace($cacheRoot)) {
        Write-Host "    拿不到全局缓存路径，跳过（不影响发布）" -ForegroundColor Yellow
    }
    else {
        Write-Host "    全局缓存：$cacheRoot"

        foreach ($project in $projects) {
            $cached = Join-Path $cacheRoot "$($project.Id.ToLowerInvariant())\$resolved"

            if (Test-Path $cached) {
                Write-Host "    发现同版本缓存：$cached" -ForegroundColor Yellow
                Write-Host "      （如果你要验证线上包，必须先用 -ClearCache 或手动删掉，否则会命中旧内容）" -ForegroundColor Yellow
            }
        }
    }

    # ---------- 4. 打包 ----------

    if ($SkipPack) {
        Write-Step '打包（已跳过）'
    }
    else {
        if (-not $SkipVerify) {
            Write-Step '质量门禁 + 打包（scripts/verify.ps1 -Pack）'

            & pwsh -NoProfile -File (Join-Path 'scripts' 'verify.ps1') -Pack

            if ($LASTEXITCODE -ne 0) {
                Stop-Release '质量门禁未通过' @('先修掉失败项；发布不做「先发再补」。')
            }
        }
        else {
            Write-Step '质量门禁（已跳过，只打包）'

            foreach ($project in $projects) {
                & dotnet pack $project.Project -c Release -o 'artifacts/packages' --nologo -v q

                if ($LASTEXITCODE -ne 0) {
                    Stop-Release "打包失败：$($project.Project)"
                }
            }
        }
    }

    # ---------- 5. 确认产物 ----------

    Write-Step '确认产物'

    $missing = @($nupkgs | Where-Object { -not (Test-Path $_) })

    if ($missing.Count -gt 0) {
        Stop-Release "找不到按版本号命名的包：$($missing -join ', ')" @(
            '多半是版本不一致：props 里是 A，包却是按 B 打的。检查是否有人传了 -p:Version。'
        )
    }

    foreach ($nupkg in $nupkgs) {
        $size = [Math]::Round((Get-Item $nupkg).Length / 1KB)
        Write-Host "    $([System.IO.Path]::GetFileName($nupkg)) ($size KB)" -ForegroundColor Green
    }

    if (-not $Push) {
        Write-Step 'dry run 结束'

        Write-Host "    没有上传任何包。确认无误后加 -Push 重跑。" -ForegroundColor Yellow
        exit 0
    }

    # ---------- 6. 推送 ----------

    if ([string]::IsNullOrWhiteSpace($ApiKey)) {
        Stop-Release '缺少 API key' @(
            '设置环境变量 NUGET_API_KEY，或传 -ApiKey。',
            'key 需要对该包的 owner 有 push 权限（scoped key 记得勾上 Push new packages）。'
        )
    }

    Write-Step "推送到 $Source"

    foreach ($nupkg in $nupkgs) {
        # 不加 --skip-duplicate：冲突必须失败，不能静默当成成功。
        & dotnet nuget push $nupkg --api-key $ApiKey --source $Source --timeout 300

        if ($LASTEXITCODE -ne 0) {
            Stop-Release "推送失败：$([System.IO.Path]::GetFileName($nupkg))（退出码 $LASTEXITCODE）" @(
                '409/403 通常是版本已存在或 key 权限不足；此时不要换版本号硬发，先查清楚。'
            )
        }

        Write-Ok "$([System.IO.Path]::GetFileName($nupkg)) 已推送"
    }

    # ---------- 7. 等待索引 ----------

    Write-Step "等待 nuget.org 索引（最长 $IndexTimeoutSeconds 秒）"

    $deadline = (Get-Date).AddSeconds($IndexTimeoutSeconds)
    $pending = [System.Collections.Generic.List[string]]::new()

    foreach ($project in $projects) {
        $pending.Add($project.Id)
    }

    while ($pending.Count -gt 0 -and (Get-Date) -lt $deadline) {
        foreach ($id in @($pending)) {
            if (Test-Published -PackageId $id -PackageVersion $resolved) {
                Write-Ok "$id $resolved 已可查询"
                $pending.Remove($id)
            }
        }

        if ($pending.Count -gt 0) {
            Start-Sleep -Seconds 10
        }
    }

    if ($pending.Count -gt 0) {
        # 索引慢不是发布失败，包已经收下了，只是还没进读取端。
        Write-Host "    仍未出现在索引里：$($pending -join ', ')" -ForegroundColor Yellow
        Write-Host "    （包已被接收，通常几分钟内可查；不要重推）" -ForegroundColor Yellow
    }

    # ---------- 8. 可选：清缓存 ----------

    if ($ClearCache -and -not [string]::IsNullOrWhiteSpace($cacheRoot)) {
        Write-Step '清理本地缓存'

        foreach ($project in $projects) {
            $cached = Join-Path $cacheRoot "$($project.Id.ToLowerInvariant())\$resolved"

            if (Test-Path $cached) {
                Remove-Item $cached -Recurse -Force -Confirm:$false
                Write-Ok "已删除 $cached"
            }
        }
    }
    elseif ($ClearCache) {
        Write-Step '清理本地缓存（拿不到缓存路径，跳过）'
    }

    # ---------- 9. 下一步提示 ----------

    Write-Step '完成'

    foreach ($project in $projects) {
        Write-Host "    https://www.nuget.org/packages/$($project.Id)/$resolved"
    }

    Write-Host ""
    Write-Host "    建议接着做：消费者侧验证（空工程引用线上包跑一次），步骤见 README 的「验证打出来的包」一节。" -ForegroundColor Yellow
}
finally {
    Pop-Location
}

exit 0
