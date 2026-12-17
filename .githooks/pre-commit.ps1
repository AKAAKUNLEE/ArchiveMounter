# ---------------------------------------------------------------------------
# ArchiveMounter / pre-commit
# 阻止明显不该入库的内容：编译产物、日志、临时文件、超大二进制、疑似凭据。
# 跳过方式：git commit --no-verify
# ---------------------------------------------------------------------------
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

$root = (& git rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or -not $root) { exit 0 }
Set-Location $root

$staged = @(& git diff --cached --name-only --diff-filter=ACMR 2>$null | Where-Object { $_ })
if ($staged.Count -eq 0) { exit 0 }

$blocked = $false

# 1) 路径黑名单
$blockPattern = '(^|/)(bin|obj|node_modules|\.vs|_dist)/|/(bin|obj)/|\.(log|tmp|user|suo|nupkg|snupkg)$'
$bad = @($staged | Where-Object { $_ -match $blockPattern })
if ($bad.Count -gt 0) {
    Write-Host ''
    Write-Host '  [FAIL] 以下文件属于构建/临时产物，不应提交：' -ForegroundColor Red
    $bad | ForEach-Object { Write-Host "         $_" -ForegroundColor Red }
    Write-Host '         如确需提交：git commit --no-verify' -ForegroundColor Gray
    $blocked = $true
}

# 2) 单文件超过 50MB
$limit = 50MB
foreach ($f in $staged) {
    $p = Join-Path $root $f
    if (-not (Test-Path $p -PathType Leaf)) { continue }
    $size = (Get-Item $p).Length
    if ($size -gt $limit) {
        Write-Host ''
        Write-Host ("  [FAIL] 文件超过 50MB，请使用 Git LFS 或排除：{0} ({1:N1} MB)" -f $f, ($size / 1MB)) -ForegroundColor Red
        $blocked = $true
    }
}

# 3) 常见凭据泄漏（仅提示，不阻断）
$secretPattern = 'gh[pousr]_[A-Za-z0-9]{20,}|-----BEGIN (RSA|OPENSSH|EC) PRIVATE KEY-----'
$secret = @()
foreach ($f in $staged) {
    if ($f -match '\.(md|example)$') { continue }
    $p = Join-Path $root $f
    if (-not (Test-Path $p -PathType Leaf)) { continue }
    if ((Get-Item $p).Length -gt 2MB) { continue }
    try {
        $content = [System.IO.File]::ReadAllText($p)
        if ($content -match $secretPattern) { $secret += $f }
    } catch { }
}
if ($secret.Count -gt 0) {
    Write-Host ''
    Write-Host '  [WARN] 疑似包含凭据/私钥，请确认：' -ForegroundColor Yellow
    $secret | ForEach-Object { Write-Host "         $_" -ForegroundColor Yellow }
}

# AM_SKIP_PRE_COMMIT=1 仅由 tools/version.ps1 内部 amend 流程使用，不影响手工提交
if ($env:AM_SKIP_PRE_COMMIT -ne '1' -and $blocked) { exit 1 }

exit 0
