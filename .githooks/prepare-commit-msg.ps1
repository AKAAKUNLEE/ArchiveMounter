# ---------------------------------------------------------------------------
# ArchiveMounter / prepare-commit-msg
# 在提交信息模板末尾追加改动概要，方便撰写清晰的提交说明。
# ---------------------------------------------------------------------------
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

$msgFile = $args[0]
$source = $args[1]

# 只处理普通提交（不动 merge / squash / 已有 -m 的内容）
if ($source) { exit 0 }
if (-not $msgFile -or -not (Test-Path $msgFile)) { exit 0 }

$root = (& git rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or -not $root) { exit 0 }
Set-Location $root

$files = @(& git diff --cached --name-only --diff-filter=ACMRD 2>$null | Where-Object { $_ })
if ($files.Count -eq 0) { exit 0 }

$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine('')
[void]$sb.AppendLine('# ---------------------------------------------------------------------------')
[void]$sb.AppendLine("# 改动文件（共 $($files.Count) 项）：")
foreach ($f in ($files | Select-Object -First 20)) { [void]$sb.AppendLine("#   $f") }
if ($files.Count -gt 20) { [void]$sb.AppendLine("#   ... 其余 $($files.Count - 20) 项") }
[void]$sb.AppendLine('# ---------------------------------------------------------------------------')
[void]$sb.AppendLine('# 提交格式：type(scope): subject')
[void]$sb.AppendLine('# 类型：feat fix perf refactor docs test build ci chore style')
[void]$sb.AppendLine('# 示例：feat(mount): 支持 ISO 多会话')

[System.IO.File]::AppendAllText($msgFile, $sb.ToString(), [System.Text.UTF8Encoding]::new($false))
exit 0
