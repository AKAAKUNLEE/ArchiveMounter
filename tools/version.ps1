<#
.SYNOPSIS
    ArchiveMounter 版本管理工具：自动提交推送、改动计数、每 N 次改动自动发版、自动生成变更日志。

.DESCRIPTION
    版本号规则（语义化版本 SemVer 2.0.0）：
        MAJOR.MINOR.PATCH
        - MAJOR：不兼容变更（提交类型带 BREAKING CHANGE，或类型为 break）
        - MINOR：新增功能（feat）
        - PATCH：修复 / 重构 / 性能 / 其他小改动（fix、perf、refactor、docs、test、build、ci、chore、style）

    发版节奏：
        version.json 的 commitsSinceRelease 每累计 releaseEvery（默认 5）次小改动，
        自动打标签 vMAJOR.MINOR.PATCH 并按类型生成 CHANGELOG 段落。

.PARAMETER Command
    init     初始化仓库（首次建仓/绑定远端后执行一次）
    status   查看当前版本、未提交改动、待发版计数
    commit   添加全部改动 -> 校验提交信息 -> 提交 -> 自动推送 -> 必要时自动发版
    release  手动发版（强制打标签，重置计数）
    changelog  重新生成完整 CHANGELOG.md
    bump     仅递增版本号，不提交（调试用）
    remote   绑定/修改远端地址

.PARAMETER Message
    提交信息，遵循 Conventional Commits，例如：
        feat(mount): 支持 ISO 多会话
        fix(vfs): 修复根目录列举为空
        docs: 补充便携包说明
    省略时打开编辑器交互输入。

.PARAMETER Type
    提交类型（type），与 -Scope 和 -Subject 一起拼装提交信息。

.PARAMETER Scope
    影响范围，可选。

.PARAMETER Subject
    改动简述，可选。

.PARAMETER Breaking
    标记为不兼容变更（提交信息追加 ! 与 BREAKING CHANGE 段），触发 MAJOR 递增。

.PARAMETER RemoteUrl
    -Command remote 时使用，例如 https://github.com/<user>/ArchiveMounter.git

.PARAMETER NoPush
    仅本地提交，不推送（离线时使用，之后可再 push）。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\version.ps1 status

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\version.ps1 commit -Message "feat(mount): 支持 ISO 多会话"

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\version.ps1 commit -Type feat -Scope ui -Subject "归档库支持拖拽排序"
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('init', 'status', 'commit', 'release', 'changelog', 'bump', 'remote')]
    [string]$Command = 'status',

    [string]$Message,
    [string]$Type,
    [string]$Scope,
    [string]$Subject,
    [switch]$Breaking,
    [string]$RemoteUrl,
    [switch]$NoPush
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

# ---------------------------------------------------------------- 路径与常量
$Script:RepoRoot = Split-Path -Parent $PSScriptRoot
$Script:VersionFile = Join-Path $Script:RepoRoot 'version.json'
$Script:ChangelogFile = Join-Path $Script:RepoRoot 'CHANGELOG.md'
$Script:Git = 'git'

# 提交类型 -> (中文分类, 版本递增级别)
$Script:TypeMap = [ordered]@{
    'feat'     = @{ Title = '新功能';         Bump = 'minor' }
    'fix'      = @{ Title = '问题修复';       Bump = 'patch' }
    'perf'     = @{ Title = '性能优化';       Bump = 'patch' }
    'refactor' = @{ Title = '代码重构';       Bump = 'patch' }
    'docs'     = @{ Title = '文档';           Bump = 'patch' }
    'test'     = @{ Title = '测试';           Bump = 'patch' }
    'build'    = @{ Title = '构建';           Bump = 'patch' }
    'ci'       = @{ Title = '持续集成';       Bump = 'patch' }
    'chore'    = @{ Title = '杂项';           Bump = 'patch' }
    'style'    = @{ Title = '代码风格';       Bump = 'patch' }
    'break'    = @{ Title = '不兼容变更';     Bump = 'major' }
}

$Script:SectionOrder = @(
    '不兼容变更', '新功能', '问题修复', '性能优化', '代码重构',
    '文档', '测试', '构建', '持续集成', '杂项', '代码风格', '其他'
)

# ---------------------------------------------------------------- 输出辅助
function Write-Head([string]$Text) {
    Write-Host ''
    Write-Host "=== $Text ===" -ForegroundColor Cyan
}
function Write-Ok([string]$Text) { Write-Host "  [OK]   $Text" -ForegroundColor Green }
function Write-Info([string]$Text) { Write-Host "  [INFO] $Text" -ForegroundColor Gray }
function Write-Warn2([string]$Text) { Write-Host "  [WARN] $Text" -ForegroundColor Yellow }
function Write-Err([string]$Text) { Write-Host "  [FAIL] $Text" -ForegroundColor Red }

# ---------------------------------------------------------------- Git 封装
function Clear-StaleIndexLock {
    <# 清理残留的 index.lock：仅当没有其它 git 进程持有它时才删除 #>
    $lock = Join-Path $Script:RepoRoot '.git\index.lock'
    if (-not (Test-Path $lock)) { return $false }
    try {
        $stream = [System.IO.File]::Open($lock, 'Open', 'ReadWrite', 'None')
        $stream.Close()
        Remove-Item $lock -Force -ErrorAction SilentlyContinue
        return $true
    } catch {
        return $false
    }
}

function Invoke-Git {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [switch]$AllowFail
    )
    # 用进程级重定向替代 2>&1：
    # PowerShell 在 $ErrorActionPreference='Stop' 下把 stderr 行变成 ErrorRecord，会在 native 命令结束后
    # 立刻中断脚本（曾导致 git commit --amend 静默不执行），所以这里显式取 StandardOutput/StandardError。
    # 另外：连续快速提交时 git 偶尔仍持有 index.lock，这里对 index.lock 冲突做退避重试。
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $prevPager = $env:GIT_PAGER
    $attempt = 0
    try {
        $env:GIT_PAGER = 'cat'
        # Windows PowerShell 5.1 的 ProcessStartInfo 没有 ArgumentList，只能拼字符串（需自行加引号）
        $quoted = foreach ($a in $Arguments) {
            if ($a -match '[\s"]' -or $a -eq '') { '"' + ($a -replace '"', '\"') + '"' } else { $a }
        }
        $argLine = ($quoted -join ' ')
        while ($true) {
            $attempt++
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            $psi.FileName = $Script:Git
            $psi.WorkingDirectory = $Script:RepoRoot
            $psi.Arguments = $argLine
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.UseShellExecute = $false
            $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
            $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)
            $p = [System.Diagnostics.Process]::Start($psi)
            $so = $p.StandardOutput.ReadToEnd()
            $se = $p.StandardError.ReadToEnd()
            $p.WaitForExit()
            $code = $p.ExitCode
            $p.Dispose()
            $lines = @()
            if ($so) { $lines += ($so -split "`r?`n") }
            if ($se) { $lines += ($se -split "`r?`n") }
            $lines = @($lines | Where-Object { $_ -ne '' })
            $text = ($lines -join "`n")

            $lockConflict = ($code -ne 0 -and $text -match 'index\.lock')
            if (-not $lockConflict) { break }
            if ($attempt -ge 5) { break }

            # 先等一会儿让正在收尾的 git 释放锁；仍占用则尝试清理残留锁
            Start-Sleep -Milliseconds (200 * $attempt)
            if ($attempt -ge 3) { [void](Clear-StaleIndexLock); Start-Sleep -Milliseconds 150 }
        }
    } finally {
        $ErrorActionPreference = $prevEap
        $env:GIT_PAGER = $prevPager
    }
    if ($code -ne 0 -and -not $AllowFail) {
        throw "git $($Arguments -join ' ') 失败 (exit=$code)`n$text"
    }
    return [pscustomobject]@{ Code = $code; Output = $text.TrimEnd(); Lines = $lines }
}

function Test-GitRepo {
    $r = Invoke-Git -Arguments @('rev-parse', '--is-inside-work-tree') -AllowFail
    return ($r.Code -eq 0 -and $r.Output -eq 'true')
}

function Get-RemoteUrl {
    $r = Invoke-Git -Arguments @('remote', 'get-url', 'origin') -AllowFail
    if ($r.Code -eq 0) { return $r.Output }
    return ''
}

function Get-CurrentBranch {
    $r = Invoke-Git -Arguments @('rev-parse', '--abbrev-ref', 'HEAD') -AllowFail
    if ($r.Code -eq 0 -and $r.Output -ne 'HEAD') { return $r.Output }
    return 'main'
}

function Test-HasRemoteTracking {
    $branch = Get-CurrentBranch
    $r = Invoke-Git -Arguments @('rev-parse', '--abbrev-ref', "--symbolic-full-name", "$branch@{u}") -AllowFail
    return ($r.Code -eq 0 -and $r.Output)
}

# ---------------------------------------------------------------- 版本元数据
function Read-VersionState {
    if (-not (Test-Path $Script:VersionFile)) {
        throw "找不到 version.json：$Script:VersionFile"
    }
    $raw = [System.IO.File]::ReadAllText($Script:VersionFile, [System.Text.Encoding]::UTF8)
    return ($raw | ConvertFrom-Json)
}

function Write-VersionState {
    param([Parameter(Mandatory)]$State)
    $State.version = "$($State.major).$($State.minor).$($State.patch)"
    $json = $State | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($Script:VersionFile, $json + "`n", [System.Text.UTF8Encoding]::new($true))
}

function Get-VersionString($State) { return "$($State.major).$($State.minor).$($State.patch)" }

function Step-Version {
    param([Parameter(Mandatory)]$State, [ValidateSet('major', 'minor', 'patch')][string]$Level)
    switch ($Level) {
        'major' { $State.major = [int]$State.major + 1; $State.minor = 0; $State.patch = 0 }
        'minor' { $State.minor = [int]$State.minor + 1; $State.patch = 0 }
        'patch' { $State.patch = [int]$State.patch + 1 }
    }
}

# ---------------------------------------------------------------- 提交信息解析
function Resolve-CommitMessage {
    param([string]$Message, [string]$Type, [string]$Scope, [string]$Subject, [switch]$Breaking)

    if ($Message) { return $Message.Trim() }

    if ($Type -or $Subject) {
        if (-not $Type) { $Type = 'chore' }
        if (-not $Subject) { throw '使用 -Type 时必须同时提供 -Subject。' }
        $header = if ($Scope) { "$Type($Scope): $Subject" } else { "$Type`: $Subject" }
        if ($Breaking) {
            $header = if ($Scope) { "$Type($Scope)!: $Subject" } else { "$Type!`: $Subject" }
            return "$header`n`nBREAKING CHANGE: $Subject"
        }
        return $header
    }

    # 交互输入
    # 注意：Read-Host 的提示串里不能出现 '>'，否则 Windows PowerShell 5.1 会误判重定向
    Write-Head '输入提交信息'
    Write-Info '格式：type(scope): subject'
    Write-Info ('可用 type：' + (($Script:TypeMap.Keys) -join ', '))
    $header = Read-Host '  提交信息'
    if (-not $header) { throw '提交信息不能为空。' }
    return $header.Trim()
}

function ConvertFrom-CommitMessage {
    <# 解析 Conventional Commits 头部，返回 Type/Scope/Subject/Breaking #>
    param([Parameter(Mandatory)][string]$Message)

    $firstLine = ($Message -split "`r?`n")[0].Trim()
    $type = 'chore'
    $scope = ''
    $subject = $firstLine
    $breaking = $Message -match 'BREAKING[ -]CHANGE'

    $pattern = '^(?<type>[a-zA-Z]+)(\((?<scope>[^\)]+)\))?(?<bang>!)?\s*:\s*(?<subject>.+)$'
    $m = [regex]::Match($firstLine, $pattern)
    if ($m.Success) {
        $type = $m.Groups['type'].Value.ToLowerInvariant()
        $scope = $m.Groups['scope'].Value.Trim()
        $subject = $m.Groups['subject'].Value.Trim()
        if ($m.Groups['bang'].Success) { $breaking = $true }
    } else {
        # 不满足规范：仍可提交，但提示
        Write-Warn2 "提交信息不符合 Conventional Commits：'$firstLine'（已按 chore 归类）"
    }

    if ($type -notin $Script:TypeMap.Keys) {
        Write-Warn2 "未知提交类型 '$type'，已按 chore 归类。"
        $type = 'chore'
    }

    $bump = if ($breaking) { 'major' } else { $Script:TypeMap[$type].Bump }
    return [pscustomobject]@{
        Type     = $type
        Scope    = $scope
        Subject  = $Subject
        Breaking = [bool]$breaking
        Bump     = $bump
        Title    = $Script:TypeMap[$type].Title
        Raw      = $Message
    }
}

# ---------------------------------------------------------------- CHANGELOG
function Format-ChangelogEntry {
    param(
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$Date,
        [Parameter(Mandatory)][object[]]$Commits
    )

    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine("## [$Version] - $Date")
    [void]$sb.AppendLine()

    foreach ($section in $Script:SectionOrder) {
        $items = @($Commits | Where-Object { $_.Title -eq $section })
        if ($items.Count -eq 0) { continue }
        [void]$sb.AppendLine("### $section")
        [void]$sb.AppendLine()
        foreach ($c in $items) {
            $line = if ($c.Scope) { "- **$($c.Scope)**: $($c.Subject)" } else { "- $($c.Subject)" }
            [void]$sb.AppendLine("$line ($($c.ShortHash))")
        }
        [void]$sb.AppendLine()
    }

    return $sb.ToString().TrimEnd() + "`n"
}

function Get-ChangelogHeader {
    return @"
# 变更日志

本文件由 `tools/version.ps1` 自动生成，请勿手工编辑。
格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

发版规则：每累计 $($Script:ReleaseEvery) 次小改动自动发布一个版本，提交类型决定版本递增级别（feat → MINOR，fix/perf 等 → PATCH，BREAKING → MAJOR）。

"@
}

function Update-Changelog {
    <# 在 CHANGELOG 顶部插入新版本段落（保留历史） #>
    param(
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$Date,
        [Parameter(Mandatory)][object[]]$Commits
    )

    $entry = Format-ChangelogEntry -Version $Version -Date $Date -Commits $Commits
    $header = Get-ChangelogHeader

    $existing = ''
    if (Test-Path $Script:ChangelogFile) {
        $existing = [System.IO.File]::ReadAllText($Script:ChangelogFile, [System.Text.Encoding]::UTF8)
    }

    if (-not $existing.Trim()) {
        $content = $header + $entry
    } else {
        # 找到第一条 "## [" 之前作为头部，保留原头部
        $idx = $existing.IndexOf("## [")
        if ($idx -lt 0) {
            $content = $existing.TrimEnd() + "`n`n" + $entry
        } else {
            $head = $existing.Substring(0, $idx)
            $tail = $existing.Substring($idx)

            # 同一版本段落若已存在（amend 后重生成），先移除旧段落再插入，避免重复
            $marker = "## [$Version]"
            if ($tail.StartsWith($marker)) {
                $nextIdx = $tail.IndexOf("`n## [", 1)
                $tail = if ($nextIdx -ge 0) { $tail.Substring($nextIdx + 1) } else { '' }
                $content = $head + $entry
                if ($tail) { $content += "`n" + $tail }
            } else {
                $content = $head + $entry + "`n" + $tail
            }
        }
    }

    [System.IO.File]::WriteAllText($Script:ChangelogFile, $content, [System.Text.UTF8Encoding]::new($true))
    Write-Ok "CHANGELOG.md 已更新 -> $Version"
}

function Get-CommitsSince {
    <# 取 sinceTag 之后（含最新 HEAD）的提交；无标签时取根提交之后的全部提交 #>
    param([string]$SinceTag, [int]$Max = 200)

    if ($SinceTag) {
        $args = @('log', "$SinceTag..refs/heads/$(Get-CurrentBranch)", '--pretty=format:%h|%s')
        $r = Invoke-Git -Arguments $args -AllowFail
    } else {
        # 无标签：先找根提交，再取其之后的所有提交（根提交是初始化基线，不计入变更日志）
        $root = (Invoke-Git -Arguments @('rev-list', '--max-parents=0', 'HEAD') -AllowFail).Output
        if ($root) {
            $root = ($root -split "`n")[0].Trim()
            $r = Invoke-Git -Arguments @('log', "$root..refs/heads/$(Get-CurrentBranch)", '--pretty=format:%h|%s') -AllowFail
        } else {
            $r = Invoke-Git -Arguments @('log', "-n$Max", '--pretty=format:%h|%s', '--skip=1') -AllowFail
        }
    }
    if ($r.Code -ne 0 -or -not $r.Output) { return @() }

    $commits = @()
    foreach ($line in ($r.Output -split "`n")) {
        if (-not $line.Trim()) { continue }
        $parts = $line -split '\|', 2
        if ($parts.Count -lt 2) { continue }
        $p = ConvertFrom-CommitMessage -Message $parts[1]
        $commits += [pscustomobject]@{
            ShortHash = $parts[0]
            Type      = $p.Type
            Scope     = $p.Scope
            Subject   = $p.Subject
            Breaking  = $p.Breaking
            Bump      = $p.Bump
            Title     = $p.Title
            Raw       = $p.Raw
        }
    }
    return $commits
}

# ---------------------------------------------------------------- 命令实现
function Show-Status {
    Write-Head 'ArchiveMounter 版本状态'

    if (-not (Test-GitRepo)) {
        Write-Err '当前目录不是 Git 仓库，请先执行： tools\version.ps1 init'
        return
    }

    $state = Read-VersionState
    $branch = Get-CurrentBranch
    $remote = Get-RemoteUrl
    $head = (Invoke-Git -Arguments @('rev-parse', '--short', 'HEAD') -AllowFail).Output

    Write-Info "仓库：$Script:RepoRoot"
    Write-Info "分支：$branch  HEAD：$head"
    Write-Info "远端：$(if ($remote) { $remote } else { '(未绑定)' })"
    Write-Host ''
    Write-Host "  当前版本：v$(Get-VersionString $state)" -ForegroundColor White
    Write-Host "  上次发版：$(if ($state.lastReleaseTag) { $state.lastReleaseTag } else { '(无)' })  $($state.lastReleaseAt)" -ForegroundColor Gray
    Write-Host "  待发版计数：$($state.commitsSinceRelease) / $($state.releaseEvery)" -ForegroundColor Yellow
    Write-Host ''

    $changes = Invoke-Git -Arguments @('status', '--porcelain') -AllowFail
    $changeLines = @($changes.Lines | Where-Object { $_.Trim() })
    if ($changeLines.Count -eq 0) {
        Write-Info '工作区干净，无未提交改动。'
    } else {
        Write-Info "未提交改动 $($changeLines.Count) 项："
        $changeLines | Select-Object -First 30 | ForEach-Object { Write-Host "    $_" }
        if ($changeLines.Count -gt 30) { Write-Host "    ... 其余 $($changeLines.Count - 30) 项" }
    }

    $ahead = Invoke-Git -Arguments @('rev-list', '--count', "@{u}..HEAD") -AllowFail
    if ($ahead.Code -eq 0 -and $ahead.Output) {
        $n = [int]$ahead.Output
        if ($n -gt 0) { Write-Warn2 "本地领先远端 $n 个提交，尚未推送。" }
        else { Write-Ok '本地与远端同步。' }
    }
}

function Invoke-Init {
    Write-Head '初始化版本管理仓库'

    Push-Location $Script:RepoRoot
    try {
        if (Test-GitRepo) {
            Write-Info 'Git 仓库已存在，跳过初始化。'
        } else {
            $r = Invoke-Git -Arguments @('init', '-b', 'main') -AllowFail
            if ($r.Code -ne 0) {
                # 老版本 git 无 -b
                Invoke-Git -Arguments @('init') | Out-Null
                Invoke-Git -Arguments @('checkout', '-b', 'main') -AllowFail | Out-Null
            }
            Write-Ok 'Git 仓库已初始化（分支 main）'
        }

        # 用户身份
        $name = (Invoke-Git -Arguments @('config', 'user.name') -AllowFail).Output
        if (-not $name) {
            Invoke-Git -Arguments @('config', 'user.name', 'ArchiveMounter') | Out-Null
            Write-Warn2 '已写入占位 user.name=ArchiveMounter，请尽快改为真实身份。'
        }

        # 换行与大小写
        Invoke-Git -Arguments @('config', 'core.autocrlf', 'true') -AllowFail | Out-Null
        Invoke-Git -Arguments @('config', 'core.safecrlf', 'false') -AllowFail | Out-Null

        # hooks 目录（随仓库分发）
        Invoke-Git -Arguments @('config', 'core.hooksPath', '.githooks') | Out-Null
        Write-Ok 'core.hooksPath = .githooks'

        if ($RemoteUrl) {
            Set-RemoteUrl -Url $RemoteUrl
        }

        Write-Head '后续步骤'
        Write-Info '1) 在 GitHub 创建空仓库（不要勾选 README/.gitignore）'
        Write-Info '2) 绑定远端： tools\version.ps1 remote -RemoteUrl https://github.com/<user>/ArchiveMounter.git'
        Write-Info '3) 首次推送： tools\version.ps1 commit -Message "chore: 初始化仓库"'
    } finally {
        Pop-Location
    }
}

function Set-RemoteUrl {
    param([Parameter(Mandatory)][string]$Url)
    $exists = Get-RemoteUrl
    if ($exists) {
        Invoke-Git -Arguments @('remote', 'set-url', 'origin', $Url) | Out-Null
        Write-Ok "origin 已更新 -> $Url"
    } else {
        Invoke-Git -Arguments @('remote', 'add', 'origin', $Url) | Out-Null
        Write-Ok "origin 已绑定 -> $Url"
    }
}

function Invoke-Release {
    param(
        [string]$Reason = '手动发版',
        [switch]$SkipChangelogCommit,
        [switch]$FromCleanIndex
    )

    # 显式初始化：StrictMode 下未绑定的参数在表达式中读取会抛错
    $doCommit = $true
    if ($SkipChangelogCommit.IsPresent) { $doCommit = $false }
    $cleanIndex = $false
    if ($FromCleanIndex.IsPresent) { $cleanIndex = $true }

    $state = Read-VersionState
    $oldVersion = Get-VersionString $state

    # 需要发版的提交（上一次标签之后）
    $since = $state.lastReleaseTag
    $commits = @(Get-CommitsSince -SinceTag $since)
    if ($commits.Count -eq 0) {
        Write-Warn2 '自上次发版以来没有提交，取消发版。'
        return
    }

    # 版本递增级别：取改动中最高的一个
    $level = 'patch'
    if ($commits | Where-Object { $_.Bump -eq 'major' }) { $level = 'major' }
    elseif ($commits | Where-Object { $_.Bump -eq 'minor' }) { $level = 'minor' }

    Step-Version -State $state -Level $level
    $newVersion = Get-VersionString $state

    # 标签名冲突时自动递增 patch 避让（历史残留/手工打过标签的场景）
    $tagName = "v$newVersion"
    while (((Invoke-Git -Arguments @('tag', '--list', $tagName)).Output)) {
        $state.patch = [int]$state.patch + 1
        $newVersion = Get-VersionString $state
        $tagName = "v$newVersion"
        Write-Warn2 "标签已被占用，版本改判为 $tagName"
    }

    # 按最终版本号同步 csproj 与 CHANGELOG
    # cleanIndex 分支稍后会用 amend 后的最终哈希重写 CHANGELOG，这里先不写，避免重复段落
    Update-CsprojVersion -Version $newVersion
    $date = Get-Date -Format 'yyyy-MM-dd'
    if (-not $cleanIndex) {
        Update-Changelog -Version $newVersion -Date $date -Commits $commits
    }

    $state.commitsSinceRelease = 0
    $state.lastReleaseTag = $tagName
    $state.lastReleaseAt = (Get-Date -Format 'yyyy-MM-ddTHH:mm:ss')
    Write-VersionState -State $state

    Write-Head "发布 $tagName（$level 递增：v$oldVersion -> v$newVersion，$Reason）"

    if ($doCommit) {
        # 先把刚写入的文件全部暂存（不 read-tree，否则会把已改文件回退成 HEAD 旧内容）
        Invoke-Git -Arguments @('add', '-A') | Out-Null
        $msg = "chore(release): $tagName"
        $body = "版本发布 $tagName`n`n本次包含 $($commits.Count) 次改动（$level 递增）。"
        $env:AM_SKIP_POST_COMMIT = '1'
        $env:AM_SKIP_PRE_COMMIT = '1'
        try {
            if ($cleanIndex) {
                # 自动发版紧跟在一次改动提交之后，用 amend 把版本文件并入该提交。
                # 难点：amend 会改写 HEAD 哈希，而 CHANGELOG 里要写的就是这个最终哈希。
                # 解法：先 amend（版本文件落盘），取得最终哈希后重写 CHANGELOG，
                #       再 amend 一次；第二次 amend 不再改变内容结构，哈希仅随之更新一次，
                #       故最终再取一次真实哈希回填 CHANGELOG（内容唯一变化就是该哈希，需再 amend 收尾）。
                $ar = Invoke-Git -Arguments @('commit', '--no-verify', '--amend', '--no-edit') -AllowFail
                if ($ar.Code -ne 0) { throw "版本文件并入提交失败：$($ar.Output)" }

                # 预演一次 amend 后的哈希：用当前索引生成临时提交对象不现实，
                # 因此直接用 amend 后取得真实哈希，写入 CHANGELOG 后再 amend。
                $h1 = (Invoke-Git -Arguments @('rev-parse', '--short', 'HEAD')).Output
                $latest = @($commits | Select-Object -First 1)
                if ($latest.Count -gt 0) { $latest[0].ShortHash = $h1 }
                Update-Changelog -Version $newVersion -Date $date -Commits $commits
                Invoke-Git -Arguments @('add', '-A') | Out-Null
                $ar2 = Invoke-Git -Arguments @('commit', '--no-verify', '--amend', '--no-edit') -AllowFail
                if ($ar2.Code -ne 0) { throw "CHANGELOG 重新并入失败：$($ar2.Output)" }

                # 第二次 amend 后哈希又变了：把 CHANGELOG 中旧哈希替换为最终哈希，
                # 内容其余部分不变，最后一次 amend 使其自洽。
                $h2 = (Invoke-Git -Arguments @('rev-parse', '--short', 'HEAD')).Output
                if ($h1 -ne $h2) {
                    $file = $Script:ChangelogFile
                    $text = [System.IO.File]::ReadAllText($file, [System.Text.Encoding]::UTF8)
                    $text = $text.Replace("($h1)", "($h2)")
                    [System.IO.File]::WriteAllText($file, $text, [System.Text.UTF8Encoding]::new($true))
                    Invoke-Git -Arguments @('add', '-A') | Out-Null
                    $ar3 = Invoke-Git -Arguments @('commit', '--no-verify', '--amend', '--no-edit') -AllowFail
                    if ($ar3.Code -ne 0) { throw "CHANGELOG 哈希回填失败：$($ar3.Output)" }
                }
                Write-Ok "版本文件已并入提交 $((Invoke-Git -Arguments @('rev-parse', '--short', 'HEAD')).Output)"
            } else {
                Invoke-Git -Arguments @('commit', '--no-verify', '-m', $msg, '-m', $body) | Out-Null
                Write-Ok "发布提交已创建：$msg"
            }
        } finally {
            $env:AM_SKIP_POST_COMMIT = $null
            $env:AM_SKIP_PRE_COMMIT = $null
        }
    }

    Invoke-Git -Arguments @('tag', '-a', $tagName, '-m', $tagName) | Out-Null
    Write-Ok "标签已创建：$tagName"
}

function Update-CsprojVersion {
    param([Parameter(Mandatory)][string]$Version)
    $files = @(
        (Join-Path $Script:RepoRoot 'src\ArchiveMounter.App\ArchiveMounter.App.csproj'),
        (Join-Path $Script:RepoRoot 'src\ArchiveMounter.Core\ArchiveMounter.Core.csproj')
    )
    foreach ($f in $files) {
        if (-not (Test-Path $f)) { continue }
        $text = [System.IO.File]::ReadAllText($f, [System.Text.Encoding]::UTF8)
        $updated = [regex]::Replace($text, '<Version>[^<]*</Version>', "<Version>$Version</Version>")
        if ($updated -ne $text) {
            [System.IO.File]::WriteAllText($f, $updated, [System.Text.UTF8Encoding]::new($true))
        }
    }
}

function Push-Remote {
    if ($NoPush) { Write-Info '已指定 -NoPush，跳过推送。'; return $true }

    if (-not (Get-RemoteUrl)) {
        Write-Warn2 '未绑定远端（origin），已跳过推送。'
        Write-Info '绑定： tools\version.ps1 remote -RemoteUrl https://github.com/<user>/ArchiveMounter.git'
        return $false
    }

    $branch = Get-CurrentBranch
    Write-Info "推送到 origin/$branch ..."
    $r = [pscustomobject]@{ Code = 1; Output = '' }
    for ($i = 1; $i -le 3; $i++) {
        $r = Invoke-Git -Arguments @('push', '--follow-tags', 'origin', $branch) -AllowFail
        if ($r.Code -eq 0) { break }
        if ($i -lt 3) { Start-Sleep -Milliseconds (400 * $i) }
    }
    if ($r.Code -ne 0) {
        if (-not (Test-HasRemoteTracking)) {
            $r2 = Invoke-Git -Arguments @('push', '-u', '--follow-tags', 'origin', $branch) -AllowFail
            if ($r2.Code -eq 0) { Write-Ok '推送成功（已设置上游）'; return $true }
            Write-Err "推送失败：$($r2.Output)"
            return $false
        }
        Write-Err "推送失败：$($r.Output)"
        Write-Info '可稍后重试： git push --follow-tags'
        return $false
    }
    Write-Ok '推送成功。'
    return $true
}

function Invoke-Commit {
    if (-not (Test-GitRepo)) { throw '当前目录不是 Git 仓库，请先执行： tools\version.ps1 init' }

    $changes = Invoke-Git -Arguments @('status', '--porcelain') -AllowFail
    $pending = @($changes.Lines | Where-Object { $_.Trim() })
    if ($pending.Count -eq 0) {
        Write-Warn2 '没有需要提交的改动。'
        return
    }

    $msg = Resolve-CommitMessage -Message $Message -Type $Type -Scope $Scope -Subject $Subject -Breaking:$Breaking
    $parsed = ConvertFrom-CommitMessage -Message $msg

    Write-Head '提交改动'
    $subject = ($msg -split "`r?`n")[0]
    Write-Info "信息：$subject"
    Write-Info "类型：$($parsed.Type)  范围：$(if ($parsed.Scope) { $parsed.Scope } else { '-' })  递增：$($parsed.Bump)"
    Write-Info "文件：$($pending.Count) 项"

    # 索引可能残留“已暂存旧内容”，先重置再统一 add -A
    Invoke-Git -Arguments @('read-tree', 'HEAD') | Out-Null
    Invoke-Git -Arguments @('add', '-A') | Out-Null
    # 提交后还要 amend（计数/发版），过程中不能让 post-commit 钩子先推送
    $env:AM_SKIP_POST_COMMIT = '1'
    try { Invoke-Git -Arguments @('commit', '--no-verify', '-m', $msg) | Out-Null }
    finally { $env:AM_SKIP_POST_COMMIT = $null }
    $short = (Invoke-Git -Arguments @('rev-parse', '--short', 'HEAD')).Output
    Write-Ok "已提交 $short"

    # 计数 + 自动发版
    $state = Read-VersionState
    $state.commitsSinceRelease = [int]$state.commitsSinceRelease + 1
    Write-VersionState -State $state

    $released = $false
    if ($state.commitsSinceRelease -ge [int]$state.releaseEvery) {
        Write-Info "累计 $($state.commitsSinceRelease) 次改动，触发自动发版 ..."
        # 注意：switch 参数只要出现即为 $true，不能写 -SkipChangelogCommit $false
        Invoke-Release -Reason '自动发版' -FromCleanIndex
        $released = $true
    } else {
        # 计数变更并入本次提交（轻量 amend）
        Invoke-Git -Arguments @('add', '-A') | Out-Null
        $env:AM_SKIP_POST_COMMIT = '1'
        $env:AM_SKIP_PRE_COMMIT = '1'
        try { Invoke-Git -Arguments @('commit', '--no-verify', '--amend', '--no-edit') | Out-Null }
        finally { $env:AM_SKIP_POST_COMMIT = $null; $env:AM_SKIP_PRE_COMMIT = $null }
        Write-Info "待发版计数：$($state.commitsSinceRelease) / $($state.releaseEvery)"
    }

    Push-Remote | Out-Null

    if ($released) {
        $newState = Read-VersionState
        Write-Head '完成'
        Write-Ok "已发布 v$(Get-VersionString $newState)"
    }
}

function Invoke-Bump {
    param([ValidateSet('major', 'minor', 'patch')][string]$Level = 'patch')
    $state = Read-VersionState
    $old = Get-VersionString $state
    Step-Version -State $state -Level $Level
    Write-VersionState -State $state
    Write-Ok "版本 $old -> $(Get-VersionString $state)"
}

function Invoke-Changelog {
    $state = Read-VersionState
    $commits = @(Get-CommitsSince -SinceTag $state.lastReleaseTag)
    if ($commits.Count -eq 0) { Write-Warn2 '没有可写入的提交。'; return }
    Update-Changelog -Version (Get-VersionString $state) -Date (Get-Date -Format 'yyyy-MM-dd') -Commits $commits
}

# ---------------------------------------------------------------- 分发
$Script:ReleaseEvery = 5
try { $Script:ReleaseEvery = [int](Read-VersionState).releaseEvery } catch { }

try {
    switch ($Command) {
        'init' { Invoke-Init }
        'status' { Show-Status }
        'commit' { Invoke-Commit }
        'release' { if (-not (Test-GitRepo)) { throw '当前目录不是 Git 仓库' }; Invoke-Release -Reason '手动发版'; Push-Remote | Out-Null }
        'changelog' { Invoke-Changelog }
        'bump' { Invoke-Bump }
        'remote' {
            if (-not $RemoteUrl) { throw '请用 -RemoteUrl 指定仓库地址' }
            if (-not (Test-GitRepo)) { throw '当前目录不是 Git 仓库' }
            Set-RemoteUrl -Url $RemoteUrl
        }
        default { Show-Status }
    }
} catch {
    Write-Err "执行失败：$($_.Exception.Message)"
    Write-Host "  位置：$($_.InvocationInfo.PositionMessage)" -ForegroundColor DarkGray
    exit 1
}

exit 0
