# ---------------------------------------------------------------------------
# ArchiveMounter / commit-msg
# 校验提交信息是否符合 Conventional Commits，保证 CHANGELOG 能自动分类。
# 跳过方式：git commit --no-verify
# ---------------------------------------------------------------------------
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

$msgFile = $args[0]
if (-not $msgFile -or -not (Test-Path $msgFile)) { exit 0 }

$text = [System.IO.File]::ReadAllText($msgFile, [System.Text.Encoding]::UTF8)
$firstLine = (($text -split "`r?`n")[0]).Trim()

# 合并 / 回滚 / 发版提交放行
if ($firstLine -match '^(Merge |Revert |chore\(release\))') { exit 0 }

$types = 'feat|fix|perf|refactor|docs|test|build|ci|chore|style|break'
$pattern = "^($types)(\([^\)]+\))?!?: .+"

if ($firstLine -match $pattern) {
    if ($firstLine.Length -gt 100) {
        Write-Host ''
        Write-Host "  [WARN] 提交标题超过 100 字符（当前 $($firstLine.Length)），建议精简。" -ForegroundColor Yellow
    }
    exit 0
}

$lines = @(
    ''
    '  [FAIL] 提交信息不符合 Conventional Commits 规范'
    ''
    "     当前：$firstLine"
    ''
    '     格式：type(scope): subject'
    '     类型：feat | fix | perf | refactor | docs | test | build | ci | chore | style'
    '     示例：feat(mount): 支持 ISO 多会话'
    '           fix(vfs): 修复根目录列举为空'
    '           docs: 补充便携包使用说明'
    '     不兼容：feat(vfs)!: 重命名 ArchiveSnapshot.Build 参数'
    ''
    '     临时跳过校验：git commit --no-verify'
    ''
)
Write-Host ($lines -join "`n") -ForegroundColor Red
exit 1
