# ---------------------------------------------------------------------------
# ArchiveMounter / post-commit
# 提交后：自动推送远端 + 提示待发版进度（每 5 次改动触发发版由 tools/version.ps1 执行）。
# 关闭自动推送：git config --local am.autopush false
# ---------------------------------------------------------------------------
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

$root = (& git rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or -not $root) { exit 0 }
Set-Location $root

$autoPush = & git config --local --get am.autopush 2>$null
if (-not $autoPush) { $autoPush = 'true' }
# AM_SKIP_POST_COMMIT=1 由 tools/version.ps1 在“提交后还要 amend”时设置，避免先推送再改写
if ($env:AM_SKIP_POST_COMMIT -eq '1') { $autoPush = 'false' }

$branch = (& git rev-parse --abbrev-ref HEAD 2>$null)
$remote = (& git remote get-url origin 2>$null)

# ------------------------------------------------------------------ 发版进度
$versionFile = Join-Path $root 'version.json'
if (Test-Path $versionFile) {
    try {
        $state = [System.IO.File]::ReadAllText($versionFile, [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        $count = [int]$state.commitsSinceRelease
        $every = if ($state.releaseEvery) { [int]$state.releaseEvery } else { 5 }
        if ($count -ge $every) {
            Write-Host ''
            Write-Host "  [发版] 已累计 $count/$every 次改动，执行发版：" -ForegroundColor Yellow
            Write-Host '         powershell -NoProfile -ExecutionPolicy Bypass -File tools\version.ps1 release' -ForegroundColor Yellow
            Write-Host ''
        } else {
            Write-Host "  [版本] v$($state.version) · 待发版 $count/$every" -ForegroundColor DarkGray
        }
    } catch { }
}

# ------------------------------------------------------------------ 自动推送
if ($autoPush -ne 'true') { exit 0 }

if (-not $remote) {
    Write-Host '  [推送] 未绑定 origin，跳过自动推送。' -ForegroundColor DarkGray
    exit 0
}

Write-Host "  [推送] 正在推送到 origin/$branch ..." -ForegroundColor DarkGray
& git push --follow-tags origin $branch 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) {
    Write-Host '  [推送] 完成。' -ForegroundColor Green
} else {
    Write-Host '  [推送] 失败（可能离线或无权限），请稍后执行：git push --follow-tags' -ForegroundColor Yellow
}

exit 0
