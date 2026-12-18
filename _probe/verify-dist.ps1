# 分发包冒烟验证：解包 → 结构检查 → 临时目录静默安装 → CLI 冒烟 → 卸载 → 校验和
# 用法：pwsh -NoProfile -File _probe/verify-dist.ps1
# 本机没有的分发包会自动跳过；Windows 段只在 Windows 上执行。
[CmdletBinding()]
param(
    [string]$DistDir,
    [switch]$KeepTemp
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue

$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not $DistDir) { $DistDir = Join-Path $RepoRoot '_dist' }

$IsWinHost = ($PSVersionTable.PSVersion.Major -lt 6) -or $IsWindows

$fail = 0
$skip = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail = '') {
    if ($Ok) { Write-Host "  [PASS] $Name" -ForegroundColor Green }
    else { Write-Host "  [FAIL] $Name $Detail" -ForegroundColor Red; $script:fail++ }
}
function Skip([string]$Name) {
    Write-Host "  [SKIP] $Name" -ForegroundColor DarkGray
    $script:skip++
}
function Get-Pack([string]$Pattern) {
    Get-ChildItem $DistDir -Filter $Pattern -ErrorAction SilentlyContinue | Select-Object -First 1
}

# tar.gz 统一用系统 tar（Windows 10+ / Linux / macOS 自带）：
# .NET 的 TarReader 不解 gzip，且解出的条目名可能不带尾斜杠，判定不稳。
function Get-TarList([string]$Archive) {
    $text = (& tar -tzf $Archive | Out-String)
    if ($LASTEXITCODE -ne 0) { throw "读取 tar.gz 失败：$Archive" }
    return $text
}

$quote = Join-Path ([System.IO.Path]::GetTempPath()) "am-dist-probe-$PID"
New-Item -ItemType Directory -Force -Path $quote | Out-Null
$sevenZip = Join-Path $RepoRoot 'tools\7zip\7z.exe'

try {
    # ---------------------------------------------------------------- 1. Windows 便携包
    if (-not $IsWinHost) {
        Skip 'Windows 分发包（非 Windows 主机）'
    } else {
        $zip = Get-Pack '*portable-win-x64.zip'
        if ($zip) {
            $root = Join-Path $quote 'portable-win'
            [System.IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $root)
            foreach ($n in @('ArchiveMounter.cmd', 'ArchiveMounter.vbs', 'am.cmd', 'app\ArchiveMounter.exe', 'cli\am.exe', 'tools\7zip\7z.exe', 'package.json', 'README.txt', 'LICENSE.txt')) {
                Check "便携包含 $n" (Test-Path (Join-Path $root $n))
            }
            $out = & (Join-Path $root 'cli\am.exe') --version 2>&1 | Out-String
            Check '便携包 CLI 可执行' ($LASTEXITCODE -eq 0 -and $out -match '\d+\.\d+\.\d+') $out.Trim()
        } else { Check '存在 Windows 便携包' $false }

        # ------------------------------------------------------------ 2. Windows 安装包
        $exe = Get-Pack '*installer-win-x64.exe'
        if ($exe) {
            $stage = Join-Path $quote 'setup'
            & $sevenZip x $exe.FullName "-o$stage" -y | Out-Null
            Check '安装包可自解压' ($LASTEXITCODE -eq 0)
            $cfg = Join-Path $stage 'config.txt'
            $cfgText = if (Test-Path $cfg) { [System.IO.File]::ReadAllText($cfg, [System.Text.Encoding]::UTF8) } else { '' }
            Check 'config.txt 带 BOM（中文不乱码）' ((Test-Path $cfg) -and ([System.IO.File]::ReadAllBytes($cfg))[0] -eq 0xEF)
            Check 'config.txt 已注入版本号' ($cfgText -match 'ArchiveMounter \d+\.\d+\.\d+' -and $cfgText -notmatch '__AM_VERSION__')
            Check '安装包含 setup 脚本与载荷' ((Test-Path (Join-Path $stage 'ArchiveMounter-Setup.cmd')) -and (Test-Path (Join-Path $stage 'payload\ArchiveMounter.exe')))

            $target = Join-Path $quote 'installed'
            & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $stage 'Install-ArchiveMounter.ps1') -InstallDir $target -Silent | Out-Null
            Check '静默安装成功' (Test-Path (Join-Path $target 'ArchiveMounter.exe'))
            Check '安装后含内置 7-Zip' (Test-Path (Join-Path $target 'tools\7zip\7z.exe'))
            Check '安装后含卸载脚本' (Test-Path (Join-Path $target 'Uninstall-ArchiveMounter.ps1'))
            Check '安装后含 CLI' (Test-Path (Join-Path $target 'cli\am.exe'))

            & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $target 'Uninstall-ArchiveMounter.ps1') -Silent | Out-Null
            Check '卸载后主程序已移除' (-not (Test-Path (Join-Path $target 'ArchiveMounter.exe')))
        } else { Check '存在 Windows 安装包' $false }
    }

    # ---------------------------------------------------------------- 3. Unix 便携包结构
    $unixRids = @()
    if (Get-Pack '*portable-linux-x64.tar.gz') { $unixRids += 'linux-x64' }
    if (Get-Pack '*portable-macos-arm64.tar.gz') { $unixRids += 'macos-arm64' }
    if (Get-Pack '*portable-macos-x64.tar.gz') { $unixRids += 'macos-x64' }
    if ($unixRids.Count -eq 0) { Skip 'Unix 便携包（本机无产物）' }
    foreach ($u in $unixRids) {
        $tgz = Get-Pack "*portable-$u.tar.gz"
        $rootName = [System.IO.Path]::GetFileNameWithoutExtension([System.IO.Path]::GetFileNameWithoutExtension($tgz.Name))
        $list = Get-TarList $tgz.FullName
        Check "$u 包有顶层目录" ($list -match [regex]::Escape("$rootName/am"))
        Check "$u 包含 cli/am" ($list -match [regex]::Escape("$rootName/cli/am"))
        Check "$u 包含 install.sh" ($list -match [regex]::Escape("$rootName/install.sh"))
        Check "$u 包含 7zz" ($list -match [regex]::Escape("$rootName/tools/7zip/7zz"))
        # 顶层必须是唯一目录，不能有散落条目（Sort-Object -Unique 返回标量，统一用 @() 包住）
        $tops = @($list -split "`r?`n" | Where-Object { $_ } | ForEach-Object { ($_ -split '/')[0] } | Sort-Object -Unique)
        Check "$u 顶层唯一目录" ($tops.Count -eq 1 -and $tops[0] -eq $rootName) ($tops -join ',')
    }

    # ---------------------------------------------------------------- 4. Linux 安装包载荷
    $run = Get-Pack '*installer-linux-x64.run'
    if ($run) {
        # 载荷是 gzip 二进制，不能按行读，直接按字节找标记行（必须从行首开始匹配，
        # 否则会命中脚本里 MARK="__AM_PAYLOAD_BELOW__" 那行）
        $bytes = [System.IO.File]::ReadAllBytes($run.FullName)
        $marker = [System.Text.Encoding]::ASCII.GetBytes("`n__AM_PAYLOAD_BELOW__")
        $at = -1
        for ($i = 0; $i -le $bytes.Length - $marker.Length; $i++) {
            if ($bytes[$i] -ne $marker[0]) { continue }
            $hit = $true
            for ($j = 1; $j -lt $marker.Length; $j++) { if ($bytes[$i + $j] -ne $marker[$j]) { $hit = $false; break } }
            if ($hit) { $at = $i; break }
        }
        Check '.run 含载荷分隔标记' ($at -gt 0)

        Check '.run 以 shebang 开头' ([System.Text.Encoding]::ASCII.GetString($bytes, 0, 2) -eq '#!')
        if ($at -gt 0) {
            $head = [System.Text.Encoding]::UTF8.GetString($bytes, 0, $at)
            Check '.run 头部为 UTF-8 无乱码' ($head.IndexOf([char]0xFFFD) -lt 0)
            Check '.run 支持 --user 免 sudo' ($head -match '--user')

            # 载荷起点 = 标记行结束后的第一字节；标记本身就是从 \n 开始，$at 是那个换行
            $p = $at + $marker.Length
            if ($p -lt $bytes.Length -and $bytes[$p] -eq 13) { $p++ }
            if ($p -lt $bytes.Length -and $bytes[$p] -eq 10) { $p++ }
            Check '.run 载荷非空' ($bytes.Length - $p -gt 1024) ("剩余 $($bytes.Length - $p) 字节")
            Check '.run 载荷为 gzip' (($bytes[$p] -eq 0x1F) -and ($bytes[$p + 1] -eq 0x8B)) ("$($bytes[$p].ToString('x2')) $($bytes[$p + 1].ToString('x2'))")

            $payload = Join-Path $quote 'payload.tar.gz'
            $outFs = [System.IO.File]::Create($payload)
            try { $outFs.Write($bytes, $p, $bytes.Length - $p) } finally { $outFs.Dispose() }
            $list = Get-TarList $payload
            Check '.run 载荷含 payload/cli/am' ($list -match 'payload/cli/am')
            Check '.run 载荷含 payload/install.sh' ($list -match 'payload/install.sh')
            Check '.run 载荷含 payload/tools/7zip/7zz' ($list -match 'payload/tools/7zip/7zz')
        }
    } else { Skip 'Linux 安装包（本机无产物）' }

    # ---------------------------------------------------------------- 5. macOS 安装包
    $pkg = Get-Pack '*installer-macos-*.pkg'
    if ($pkg) {
        # pkg 是 xar 归档（magic "xar!"），非 macOS 上也能验证结构
        $head = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($pkg.FullName), 0, 4)
        Check 'macOS pkg 为 xar 归档' ($head -eq 'xar!')
    } else { Skip 'macOS 安装包（本机无产物）' }

    # ---------------------------------------------------------------- 6. 校验和
    $sumFiles = @(Get-ChildItem $DistDir -Filter 'SHA256SUMS-*.txt' -ErrorAction SilentlyContinue)
    if ($sumFiles.Count -eq 0) { Skip '校验和清单（尚无）' }
    foreach ($sum in $sumFiles) {
        $bad = 0
        foreach ($line in (Get-Content $sum.FullName)) {
            if (-not $line.Trim()) { continue }
            $parts = $line -split '\s+', 2
            $file = Join-Path $DistDir $parts[1]
            if (-not (Test-Path $file)) { $bad++; continue }
            if ((Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant() -ne $parts[0].ToLowerInvariant()) { $bad++ }
        }
        Check "校验和匹配（$($sum.Name)）" ($bad -eq 0) "不匹配 $bad 项"
    }
}
finally {
    if (-not $KeepTemp) { Remove-Item $quote -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
if ($fail -eq 0) { Write-Host "全部通过（跳过 $skip 段）" -ForegroundColor Green; exit 0 }
Write-Host "失败 $fail 项（跳过 $skip 段）" -ForegroundColor Red
exit 1
