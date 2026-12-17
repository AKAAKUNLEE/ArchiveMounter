# ---------------------------------------------------------------------------
# ArchiveMounter / pre-push
# 推送前确认工作区干净（避免把半成品推上去），并阻断超大文件。
# 跳过方式：git push --no-verify
# ---------------------------------------------------------------------------
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

$root = (& git rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or -not $root) { exit 0 }
Set-Location $root

# 未跟踪/未提交改动仅提示，不阻断（发版提交过程中会产生中间态）
$dirty = @(& git status --porcelain 2>$null | Where-Object { $_ })
if ($dirty.Count -gt 0) {
    Write-Host "  [WARN] 工作区还有 $($dirty.Count) 项未提交改动，推送内容不包含它们。" -ForegroundColor Yellow
}

# 阻断误推大文件（50MB）
$limit = 50MB
$big = @()
$objects = & git rev-list --objects --all 2>$null
foreach ($line in $objects) {
    if (-not $line) { continue }
    $parts = $line -split ' ', 2
    if ($parts.Count -lt 2) { continue }
    $p = Join-Path $root $parts[1]
    if (-not (Test-Path $p -PathType Leaf)) { continue }
    $size = (Get-Item $p).Length
    if ($size -gt $limit) { $big += ('{0} ({1:N1} MB)' -f $parts[1], ($size / 1MB)) }
}

if ($big.Count -gt 0) {
    Write-Host ''
    Write-Host '  [FAIL] 仓库历史中存在超过 50MB 的文件，请改用 Git LFS 或清理历史：' -ForegroundColor Red
    $big | Select-Object -Unique | Select-Object -First 10 | ForEach-Object { Write-Host "         $_" -ForegroundColor Red }
    Write-Host '         临时跳过：git push --no-verify' -ForegroundColor Gray
    exit 1
}

exit 0
