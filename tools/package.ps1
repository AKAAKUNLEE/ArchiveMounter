<#
.SYNOPSIS
    分发包打包主控：每次发版都为各操作系统同时产出「安装分发包」与「便携分发包」。

.DESCRIPTION
    产物命名：ArchiveMounter-<版本>-<kind>-<os>-<arch>.<ext>

      Windows x64   installer  ArchiveMounter-<v>-installer-win-x64.exe   单文件自解压安装程序（免管理员）
                    portable   ArchiveMounter-<v>-portable-win-x64.zip    解压即用（含内置 7-Zip 与 CLI）
      Linux x64     portable   ArchiveMounter-<v>-portable-linux-x64.tar.gz    CLI（内置 7zz）
                    installer  ArchiveMounter-<v>-installer-linux-x64.run    自解压 shell 安装程序
      macOS         portable   ArchiveMounter-<v>-portable-osx-<arch>.tar.gz  CLI（内置 7zz）
                    installer  ArchiveMounter-<v>-installer-osx-<arch>.pkg  pkg 安装包

.PARAMETER Version
    版本号（不带 v 前缀）。省略时读 version.json。

.PARAMETER Rid
    运行时标识：win-x64 / linux-x64 / osx-x64 / osx-arm64。

.PARAMETER Kind
    all（默认，安装包 + 便携包） | portable | installer。

.PARAMETER OutDir
    产物输出目录，默认 <仓库>\_dist。

.PARAMETER SkipBuild
    复用已有发布目录（调试打包流程用）。

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\package.ps1 -Rid win-x64 -Kind all
#>
[CmdletBinding()]
param(
    [string]$Version,
    [Parameter(Mandatory)][ValidateSet('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64')][string]$Rid,
    [ValidateSet('all', 'portable', 'installer')][string]$Kind = 'all',
    [string]$OutDir,
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }

# Windows PowerShell 5.1 不会自动加载 ZipFile 所在程序集
Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue

$RepoRoot = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $RepoRoot '_dist' }
$OutDir = [System.IO.Path]::GetFullPath($OutDir)

function Write-Head([string]$t) { Write-Log "=== $t ===" }
function Write-Ok([string]$t) { Write-Log "  [OK]   $t" }
function Write-Info([string]$t) { Write-Log "  [INFO] $t" }
function Write-Warn2([string]$t) { Write-Log "  [WARN] $t" }

function Write-Log([string]$t) {
    <# 统一出口：带时间戳（CI 上用来定位哪一步慢），同时写主机与日志文件 #>
    $line = '[{0}] {1}' -f (Get-Date).ToString('HH:mm:ss'), $t
    Write-Host $line
    if ($script:LogPath) { try { [System.IO.File]::AppendAllText($script:LogPath, $line + "`n", [System.Text.UTF8Encoding]::new($false)) } catch { } }
}

function Read-Utf8([string]$Path) {
    <# 读 UTF-8 文本并吞掉 BOM（Windows PowerShell 5.1 的 Get-Content 对无 BOM 中文会按 ANSI 解码） #>
    $text = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    return $text.TrimStart([char]0xFEFF)
}

# ---------------------------------------------------------------- 平台推导
$IsWinRid = $Rid -like 'win-*'
if ($Rid -like 'linux-*') { $OsName = 'linux'; $AmTargetOS = 'linux'; $OsArch = 'x64' }
elseif ($Rid -like 'osx-*') { $OsName = 'macos'; $AmTargetOS = 'macos'; $OsArch = ($Rid -replace '^osx-', '') }
else { $OsName = 'win'; $AmTargetOS = 'windows'; $OsArch = ($Rid -replace '^win-', '') }

if (-not $Version) {
    $Version = (Get-Content (Join-Path $RepoRoot 'version.json') -Raw | ConvertFrom-Json).version
}
$Version = $Version.TrimStart('v', 'V')
$ArtifactBase = "ArchiveMounter-$Version"

$Work = Join-Path $OutDir "_work\$Rid"
$TempDir = [System.IO.Path]::GetTempPath()
New-Item -ItemType Directory -Force -Path $OutDir, $Work | Out-Null
$script:LogPath = Join-Path $Work 'package.log'
Remove-Item $script:LogPath -Force -ErrorAction SilentlyContinue

function New-PortableName([string]$kind) { "$ArtifactBase-$kind-$OsName-$OsArch" }

# ---------------------------------------------------------------- 发布缓存
# 便携包与安装包的载荷完全相同 → 同一项目只 publish 一次，之后复制目录。
# CI 冷缓存下每次 publish 都要还原依赖（实测每阶段十几分钟），少跑一遍就少等一遍。
$script:PublishCache = @{}

function ConvertTo-ArgLine([string[]]$Items) {
    <# Start-Process -ArgumentList 收单个字符串，含空格的参数必须整体加引号；
       末尾反斜杠（如 "D:\a b\bin\"）会把闭合引号转义掉，必须补一个反斜杠。 #>
    return (($Items | ForEach-Object {
        if ($_ -match '\s') {
            $v = $_
            if ($v.EndsWith('\') -and -not $v.EndsWith('\\')) { $v = $v + '\' }
            '"' + $v + '"'
        } else { $_ }
    }) -join ' ')
}

function Get-CachedPublish([string]$Project, [string]$AmOS) {
    <# 返回发布目录（缓存命中直接复用）；Out=该项目发布目录，App/Cli 供 Windows 双入口场景 #>
    $key = "$Project|$AmOS"
    if ($script:PublishCache.ContainsKey($key)) { return $script:PublishCache[$key] }

    $name = [System.IO.Path]::GetFileNameWithoutExtension($Project)
    $outDir = Join-Path $Work "publish\$name"
    Invoke-Publish -Project $Project -Target $Rid -AmOS $AmOS -OutPath $outDir

    $entry = [pscustomobject]@{ Out = $outDir; App = $null; Cli = $null }
    if ($name -eq 'ArchiveMounter.App') {
        $cliProject = 'src\ArchiveMounter.Cli\ArchiveMounter.Cli.csproj'
        $cliKey = "$cliProject|$AmOS"
        if (-not $script:PublishCache.ContainsKey($cliKey)) {
            $cliDir = Join-Path $Work 'publish\ArchiveMounter.Cli'
            Invoke-Publish -Project $cliProject -Target $Rid -AmOS $AmOS -OutPath $cliDir
            $script:PublishCache[$cliKey] = [pscustomobject]@{ Out = $cliDir; App = $null; Cli = $cliDir }
        }
        $entry.App = $outDir
        $entry.Cli = $script:PublishCache[$cliKey].Out
    }
    $script:PublishCache[$key] = $entry
    return $entry
}

# ---------------------------------------------------------------- 构建
function Invoke-Publish {
    param([string]$Project, [string]$Target, [string]$AmOS, [string]$OutPath, [switch]$NoRestore, [string[]]$ExtraProps = @())

    if ($SkipBuild -and (Test-Path $OutPath)) {
        Write-Info "复用已有发布目录：$OutPath"
        return
    }
    if (Test-Path $OutPath) { Remove-Item $OutPath -Recurse -Force }

    $args = @(
        'publish', (Join-Path $RepoRoot $Project),
        '-c', 'Release',
        '-r', $Rid,
        "-p:AMTargetOS=$AmOS",
        "-p:Version=$($Version -replace '^(\d+\.\d+\.\d+).*$', '$1')",
        '--self-contained', 'true',
        '-p:PublishSingleFile=false',
        '-p:DebugType=none',
        '-p:DebugSymbols=false'
    )
    if ($NoRestore) { $args += '--no-restore' }
    $args += $ExtraProps
    $args += @('-o', $OutPath)
    Write-Info "dotnet $($args -join ' ')"
    # Windows PowerShell 5.1 会把原生命令的 stdout 行当输出流返回，函数里必须吞掉，
    # 否则 $produced 数组会被这些行污染。stderr 也接住，只用于报错。
    # Linux/macOS 下 $env:TEMP 为空（只有 TMPDIR），直接 Join-Path 会得到 null 路径
    $stdout = Join-Path $TempDir ("am-publish-{0}-{1}.out" -f $PID, [guid]::NewGuid().ToString('N').Substring(0, 6))
    $stderr = Join-Path $TempDir ("am-publish-{0}-{1}.err" -f $PID, [guid]::NewGuid().ToString('N').Substring(0, 6))
    # Start-Process -ArgumentList 会把含空格的参数拆散（"D:\Portable Application\..."），
    # 必须传入手工加引号的单一命令行字符串。
    $argLine = ConvertTo-ArgLine $args
    $proc = Start-Process -FilePath 'dotnet' -ArgumentList $argLine -NoNewWindow -Wait -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    if ($proc.ExitCode -ne 0) {
        $tail = @()
        if (Test-Path $stderr) { $tail += Get-Content $stderr -Tail 20 }
        if (Test-Path $stdout) { $tail += Get-Content $stdout -Tail 20 }
        throw ("dotnet publish 失败（$Project / $Rid）`n" + ($tail -join "`n"))
    }
    Remove-Item $stdout, $stderr -Force -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------- 7-Zip 引擎
function Get-EngineDir {
    <# 返回可随包分发的 7-Zip 目录（含可执行 + 许可），找不到返回 $null #>
    # Windows 引擎在 tools\7zip\；Unix 引擎按 RID 放在 tools\7zip\<rid>\（CI 从 7-zip.org 下载 7zz）
    $exeName = if ($IsWinRid) { '7z.exe' } else { '7zz' }
    $candidates = if ($IsWinRid) {
        @((Join-Path $RepoRoot 'tools\7zip'), (Join-Path $RepoRoot "tools\7zip\$Rid"))
    } else {
        @((Join-Path $RepoRoot "tools\7zip\$Rid"), (Join-Path $RepoRoot 'tools\7zip'))
    }
    foreach ($dir in $candidates) {
        if (-not (Test-Path $dir)) { continue }
        if (Test-Path (Join-Path $dir $exeName)) { return (Resolve-Path $dir).Path }
    }
    return $null
}

function Copy-Engine([string]$Destination) {
    <# 把 7-Zip 可执行与许可复制到 $Destination（目录被创建） #>
    $src = Get-EngineDir
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    if (-not $src) {
        # Unix 分发包必须自带引擎：系统 7-Zip 的发行版差异太大（7z / 7za / 7zz），不能依赖
        if (-not $IsWinRid) {
            throw "缺少 $Rid 的 7-Zip 引擎（应位于 tools/7zip/$Rid/7zz）。`n请从 https://www.7-zip.org/download.html 下载对应平台的 7zz 放到该目录后重试。"
        }
        Write-Warn2 "未找到 $Rid 的 7-Zip 引擎（tools\7zip\$Rid），分发包将依赖系统安装的 7-Zip"
        return $false
    }
    foreach ($name in @('7z.exe', '7z.dll', '7z.sfx', '7zz', '7zzs', '7-Zip-License.txt', 'License.txt', 'README.txt', 'readme.txt')) {
        $p = Join-Path $src $name
        if (Test-Path $p) { Copy-Item $p -Destination (Join-Path $Destination $name) -Force }
    }
    Copy-Item $PSScriptRoot\..\LICENSE -Destination (Join-Path $Destination 'LICENSE.txt') -Force -ErrorAction SilentlyContinue
    Write-Ok "内置 7-Zip 引擎：$src"
    return $true
}

# ---------------------------------------------------------------- 通用文档
$ArchiveExts = '.zip .7z .rar .tar .gz .tgz .bz2 .tbz2 .xz .txz .zst .lz .lzma .cab .iso .wim .001'

function Write-Readme([string]$Path, [string]$Edition) {
    $text = @"
ArchiveMounter $Version（$Edition / $OsName-$OsArch）
====================================================

把压缩包当成磁盘用：浏览、展开、校验，全程不改动原归档。

Windows 图形版：ArchiveMounter.exe（Dokan 盘符挂载，需 Dokan 2.x 驱动）
命令行工具：    am（info / list / extract / verify / mirror，全平台可用）

快速开始（命令行）
------------------
  am info    <压缩包>             格式 / 条目数 / 体积 / 可写性
  am list    <压缩包> [-r]        条目清单
  am extract <压缩包> <目录>      整体展开
  am verify  <压缩包>             完整性校验
  am mirror  <压缩包> [-o 目录]   只读镜像另存为可写容器

  选项：-p/--password 密码；--engine <path> 指定 7z；-d/--data-dir 数据目录

关于数据
--------
数据目录默认 <程序目录>/data（不可写时回退用户目录），可用 AM_DATA_DIR 或 --data-dir= 覆盖。
删除安装时不会自动删除 data 目录中的归档库记录与会话数据。

第三方组件
----------
7-Zip（LGPL + unRAR restriction，见 tools/7zip 或 lib/7zip 内许可文本）
SharpCompress（MIT）· DokanNet（MIT）· CommunityToolkit.Mvvm（MIT）
本项目以 MIT 许可发布，详见 LICENSE.txt。
"@
    [System.IO.File]::WriteAllText($Path, $text.Replace("`r`n", "`n").TrimEnd() + "`n", [System.Text.UTF8Encoding]::new($false))
}

function Write-Manifest([string]$Path, [string]$Kind) {
    $manifest = [ordered]@{
        product     = 'ArchiveMounter'
        version     = $Version
        kind        = $Kind
        os          = $OsName
        arch        = $OsArch
        rid         = $Rid
        builtAt     = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        entryPoints = @()
        fileTypes   = $ArchiveExts.Split(' ')
    }
    if ($IsWinRid -and $Kind -eq 'portable') {
        $manifest.entryPoints = @('ArchiveMounter.cmd', 'ArchiveMounter.vbs', 'am.cmd', 'ArchiveMounter.exe')
    } elseif ($IsWinRid) {
        $manifest.entryPoints = @('ArchiveMounter.exe', 'Install-ArchiveMounter.ps1', 'Uninstall-ArchiveMounter.ps1')
    } else {
        $manifest.entryPoints = @('am', 'install.sh', 'uninstall.sh')
    }
    $json = $manifest | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText($Path, $json + "`n", [System.Text.UTF8Encoding]::new($false))
}

# ---------------------------------------------------------------- 便携包：Windows
function New-WindowsPortable {
    $stage = Join-Path $Work "$(New-PortableName 'portable').stage"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    $appDir = Join-Path $stage 'app'
    $pub = Get-CachedPublish 'src\ArchiveMounter.App\ArchiveMounter.App.csproj' 'windows'
    Copy-Item $pub.App $appDir -Recurse -Force
    Copy-Item $pub.Cli (Join-Path $stage 'cli') -Recurse -Force

    Copy-Engine (Join-Path $stage 'tools\7zip') | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'launcher\windows\*') -Destination $stage -Force
    Write-Readme (Join-Path $stage 'README.txt') '便携版'
    Write-Manifest (Join-Path $stage 'package.json') 'portable'
    Copy-Item (Join-Path $RepoRoot 'LICENSE') (Join-Path $stage 'LICENSE.txt') -Force

    $zip = Join-Path $OutDir "$(New-PortableName 'portable').zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Write-Ok "便携包：$zip"
    return $zip
}

# ---------------------------------------------------------------- 安装包：Windows（自解压安装程序）
function New-WindowsInstaller {
    $stage = Join-Path $Work "$(New-PortableName 'installer').stage"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null

    $payload = Join-Path $stage 'payload'
    $pub = Get-CachedPublish 'src\ArchiveMounter.App\ArchiveMounter.App.csproj' 'windows'
    Copy-Item $pub.App $payload -Recurse -Force
    Copy-Item $pub.Cli (Join-Path $payload 'cli') -Recurse -Force
    Copy-Engine (Join-Path $payload 'tools\7zip') | Out-Null
    Write-Readme (Join-Path $payload 'README.txt') '安装版'
    Copy-Item (Join-Path $RepoRoot 'LICENSE') (Join-Path $payload 'LICENSE.txt') -Force

    # 安装脚本放在 payload 之外：安装完成后 robocopy 只搬 payload，不会把脚本留在程序目录
    Copy-Item (Join-Path $PSScriptRoot 'installer\windows\*') -Destination $stage -Force
    # 自解压配置：换成本次构建的版本号提示。
    # 必须用 new UTF8Encoding($true) 写出 BOM：7zSFX 的 ;!@Install@!UTF-8! 头要求带 BOM，
    # 否则中文按 ANSI 解析成乱码（"瀹夎"）。
    $cfg = Join-Path $stage 'config.txt'
    if (Test-Path $cfg) {
        $text = Read-Utf8 (Join-Path $PSScriptRoot 'installer\windows\config.txt')
        $text = $text.Replace('__AM_VERSION__', $Version)
        [System.IO.File]::WriteAllText($cfg, $text, [System.Text.UTF8Encoding]::new($true))
    }

    $exe = Join-Path $OutDir "$(New-PortableName 'installer').exe"
    if (Test-Path $exe) { Remove-Item $exe -Force }
    # 7z SFX：用随包 7z.exe + 7z.sfx 生成自解压安装程序，解压后自动运行 ArchiveMounter-Setup.cmd
    $engine = Join-Path $RepoRoot 'tools\7zip\7z.exe'
    if (-not (Test-Path $engine)) { throw '缺少 7z.exe，无法生成 Windows 安装程序' }
    if (-not (Test-Path (Join-Path $RepoRoot 'tools\7zip\7z.sfx'))) {
        throw '缺少 7z.sfx 自解压模块（需与 7z.exe 同目录）'
    }

    # 坑：7z.exe 会把含空格的路径从空格处截断（曾生成 D:\Portable.7z），
    # 而本仓库路径本身就带 "Portable Application"。因此在 %TEMP%（无空格）内完成全部操作，
    # 且命令行里只用相对路径，完成后把 setup.exe 拷回输出目录。
    $tmpRoot = Join-Path ([System.IO.Path]::GetTempPath()) "am-sfx-$PID"
    if (Test-Path $tmpRoot) { Remove-Item $tmpRoot -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $tmpRoot | Out-Null
    $tmpStage = Join-Path $tmpRoot 'stage'
    Copy-Item $stage $tmpStage -Recurse -Force
    foreach ($n in @('7z.exe', '7z.dll', '7z.sfx')) {
        Copy-Item (Join-Path $RepoRoot "tools\7zip\$n") (Join-Path $tmpRoot $n) -Force
    }
    $tmpExe = Join-Path $tmpRoot 'setup.exe'

    # 先压缩成 7z，再由 7z.exe 把 SFX 模块与原压缩包合并（7z 的 -sfx 选项在 26.x 版本已不再暗中生效）。
    $inner = Join-Path $tmpRoot 'payload.7z'
    # 输出名走相对路径：7z 对含空格的绝对路径会截断参数
    $p1 = Start-Process -FilePath (Join-Path $tmpRoot '7z.exe') -ArgumentList 'a -mx=5 -y ..\payload.7z *' `
        -NoNewWindow -Wait -PassThru -WorkingDirectory $tmpStage `
        -RedirectStandardOutput (Join-Path $tmpRoot 'log1.txt')
    if ($p1.ExitCode -ne 0 -or -not (Test-Path $inner)) {
        $log = ''
        try { $log = Get-Content (Join-Path $tmpRoot 'log1.txt') -Tail 12 | Out-String } catch { }
        throw "压缩安装载荷失败（7z）`n$log"
    }

    # 7zSFX 安装程序 = 7z.sfx 模块 + 7z 压缩包字节流
    $sfxBytes = [System.IO.File]::ReadAllBytes((Join-Path $tmpRoot '7z.sfx'))
    $fs = [System.IO.File]::Create($tmpExe)
    try {
        $fs.Write($sfxBytes, 0, $sfxBytes.Length)
        $src = [System.IO.File]::OpenRead($inner)
        try { $src.CopyTo($fs) } finally { $src.Dispose() }
    } finally { $fs.Dispose() }
    if (-not (Test-Path $tmpExe)) { throw '生成 Windows 安装程序失败（SFX 拼接）' }
    Copy-Item $tmpExe $exe -Force
    Remove-Item $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
    Write-Ok "安装包：$exe"
    return $exe
}

# ---------------------------------------------------------------- CLI 便携包：Linux / macOS
function New-UnixPortable {
    $stage = Join-Path $Work "$(New-PortableName 'portable').stage"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    $cliDir = Join-Path $stage 'cli'
    $pub = Get-CachedPublish 'src\ArchiveMounter.Cli\ArchiveMounter.Cli.csproj' $AmTargetOS
    Copy-Item $pub.Out $cliDir -Recurse -Force

    $engineDir = Join-Path $stage 'tools\7zip'
    Copy-Engine $engineDir | Out-Null
    if (-not $IsWinRid -and (Test-Path $engineDir)) {
        # 7zz 必须保留可执行位，否则解压后无法运行
        Write-Info 'tar 打包时将保留可执行权限（7zz / am / 安装脚本）'
    }

    Copy-Item (Join-Path $PSScriptRoot 'launcher\unix\*') -Destination $stage -Force
    Write-Readme (Join-Path $stage 'README.txt') '便携版'
    Write-Manifest (Join-Path $stage 'package.json') 'portable'
    Copy-Item (Join-Path $RepoRoot 'LICENSE') (Join-Path $stage 'LICENSE.txt') -Force

    $tar = Join-Path $OutDir "$(New-PortableName 'portable').tar.gz"
    New-TarGz -SourceDir $stage -Destination $tar -RootName (New-PortableName 'portable')
    Write-Ok "便携包：$tar"
    return $tar
}

# ---------------------------------------------------------------- 安装包：Linux（.run 自解压） / macOS（.pkg）
function New-UnixInstaller {
    $name = New-PortableName 'installer'

    if ($OsName -eq 'linux') {
        $stage = Join-Path $Work "$name.stage"
        if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
        $pub = Get-CachedPublish 'src\ArchiveMounter.Cli\ArchiveMounter.Cli.csproj' $AmTargetOS
        Copy-Item $pub.Out (Join-Path $stage 'cli') -Recurse -Force
        Copy-Engine (Join-Path $stage 'tools\7zip') | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'launcher\unix\*') -Destination $stage -Force
        Copy-Item (Join-Path $PSScriptRoot 'installer\linux\*') -Destination $stage -Force
        Write-Readme (Join-Path $stage 'README.txt') '安装版'
        Write-Manifest (Join-Path $stage 'package.json') 'installer'
        Copy-Item (Join-Path $RepoRoot 'LICENSE') (Join-Path $stage 'LICENSE.txt') -Force

        $payloadTar = Join-Path $Work "$name.payload.tar.gz"
        New-TarGz -SourceDir $stage -Destination $payloadTar -RootName 'payload'

        $run = Join-Path $OutDir "$name.run"
        $header = Join-Path $PSScriptRoot 'installer\linux\header.sh'
        $out = [System.IO.File]::Create($run)
        try {
            $bytes = [System.IO.File]::ReadAllBytes($header)
            $out.Write($bytes, 0, $bytes.Length)
            $stream = [System.IO.File]::OpenRead($payloadTar)
            try { $stream.CopyTo($out) } finally { $stream.Dispose() }
            $out.Flush()
        } finally { $out.Dispose() }

        if (-not $IsWinHost) { & chmod 755 $run *> $null }
        Write-Ok "安装包：$run"
        return $run
    }

    # macOS：用官方 pkgbuild / productbuild（仅在 macOS 上可用）
    if (-not $IsMacHost) {
        Write-Warn2 "macOS 安装包（.pkg）需在 macOS 上用 pkgbuild 生成；当前主机非 macOS，跳过。"
        return $null
    }
    $stage = Join-Path $Work "$name.stage"
    $root = Join-Path $stage 'root\usr\local\lib\ArchiveMounter'
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    $pub = Get-CachedPublish 'src\ArchiveMounter.Cli\ArchiveMounter.Cli.csproj' $AmTargetOS
    Copy-Item $pub.Out (Join-Path $root 'cli') -Recurse -Force
    Copy-Engine (Join-Path $root 'tools\7zip') | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'launcher\unix\*') -Destination $root -Force
    Write-Readme (Join-Path $root 'README.txt') '安装版'
    Write-Manifest (Join-Path $root 'package.json') 'installer'
    Copy-Item (Join-Path $RepoRoot 'LICENSE') (Join-Path $root 'LICENSE.txt') -Force

    # /usr/local/bin/am 需要相对 /usr/local/lib 的符号链接；改成绝对链接由 postinstall 建立
    Remove-Item (Join-Path $root 'install.sh') -Force -ErrorAction SilentlyContinue

    $scripts = Join-Path $PSScriptRoot 'installer\macos\scripts'
    $component = Join-Path $stage 'component.pkg'
    # 原生命令的 stdout 会被当成函数返回值混进 $produced，必须丢弃（CI 上曾因此炸在校验和步骤）
    & pkgbuild --root (Join-Path $stage 'root') --identifier 'io.archivemounter.app' --version $Version `
        --scripts $scripts --install-location '/' $component *> $null
    if ($LASTEXITCODE -ne 0) { throw 'pkgbuild 失败' }

    $pkg = Join-Path $OutDir "$name.pkg"
    & productbuild --package $component $pkg *> $null
    if ($LASTEXITCODE -ne 0) { throw 'productbuild 失败' }
    Write-Ok "安装包：$pkg"
    return $pkg
}

$IsMacHost = ($PSVersionTable.PSVersion.Major -ge 6) -and $IsMacOS
$IsWinHost = ($PSVersionTable.PSVersion.Major -lt 6) -or $IsWindows

# ---------------------------------------------------------------- tar.gz（确定性：mtime=0，无 git 元数据）
function New-TarGz {
    param([string]$SourceDir, [string]$Destination, [string]$RootName)

    if (Test-Path $Destination) { Remove-Item $Destination -Force }

    # 顶层必须带包名目录，否则解压会把文件散到当前目录
    $parent = Split-Path -Parent $SourceDir
    if ((Split-Path -Leaf $SourceDir) -ne $RootName) {
        $target = Join-Path $parent $RootName
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        Move-Item $SourceDir $target
    }
    $tarPath = Join-Path $parent "$RootName.tar"
    if (Test-Path $tarPath) { Remove-Item $tarPath -Force }

    # tar 用系统命令（Linux/macOS 自带；Windows 自带 bsdtar），gzip 走 .NET：
    # Windows PowerShell 5.1 里没有 System.Formats.Tar，只能用 tar.exe；
    # 而 Linux 上未必有 gzip 命令行之外的压缩器，所以 gzip 用托管实现保证一致。
    $tarExe = (Get-Command tar -ErrorAction SilentlyContinue).Source
    if (-not $tarExe) { throw '未找到 tar 命令，无法生成 tar.gz' }
    & $tarExe -cf $tarPath -C $parent $RootName
    if ($LASTEXITCODE -ne 0) { throw 'tar 打包失败' }

    $fs = [System.IO.File]::Create($Destination)
    try {
        $gzip = [System.IO.Compression.GZipStream]::new($fs, [System.IO.Compression.CompressionLevel]::Optimal, $true)
        try {
            $src = [System.IO.File]::OpenRead($tarPath)
            try { $src.CopyTo($gzip) } finally { $src.Dispose() }
        } finally { $gzip.Dispose() }
    } finally { $fs.Dispose() }
    Remove-Item $tarPath -Force -ErrorAction SilentlyContinue

    if (-not $IsWinRid) { Fix-TarMode -Archive $Destination -RootName $RootName }
}

function Fix-TarMode {
    <#
        在 Linux/macOS 构建机上重新打包一次以修正可执行位（TarWriter 在 Linux 上本会保留权限，
        但 ci 用 ubuntu runner，POSIX 模式下 7zz / am 的权限来自发布产物本身，此处兜底）。
        Windows 主机上无法可靠设置 POSIX 权限，直接跳过。
    #>
    param([string]$Archive, [string]$RootName)
    if ($IsWinHost) { return }
    $tmp = Join-Path (Split-Path -Parent $Archive) '_mode'
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    try {
        & tar -xzf $Archive -C $tmp *> $null
        if ($LASTEXITCODE -ne 0) { return }
        foreach ($rel in @('cli/am', 'am', 'tools/7zip/7zz', 'install.sh', 'uninstall.sh')) {
            $p = Join-Path $tmp "$RootName/$rel"
            if (Test-Path $p) { & chmod 755 $p *> $null }
        }
        if (Test-Path $Archive) { Remove-Item $Archive -Force }
        & tar -czf $Archive -C $tmp $RootName *> $null
    } finally {
        Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---------------------------------------------------------------- 入口
Write-Head "打包 $ArtifactBase / $Rid（kind=$Kind）"
Write-Info "输出目录：$OutDir"

$produced = @()
if ($IsWinRid) {
    if ($Kind -in @('all', 'portable')) { $produced += New-WindowsPortable }
    if ($Kind -in @('all', 'installer')) { $produced += New-WindowsInstaller }
} else {
    if ($Kind -in @('all', 'portable')) { $produced += New-UnixPortable }
    if ($Kind -in @('all', 'installer')) { $produced += New-UnixInstaller }
}

# 校验和清单（每个 RID 一份，发布时合并）
# 只认真正落盘的产物路径：原生命令输出混进 $produced 时不能让它把整条链路带崩。
$produced = @($produced | Where-Object { $_ -is [string] -and $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) })
if ($produced.Count -gt 0) {
    $sumFile = Join-Path $OutDir "SHA256SUMS-$Rid.txt"
    $lines = foreach ($f in $produced) {
        $h = (Get-FileHash -Algorithm SHA256 -Path $f).Hash.ToLowerInvariant()
        "$h  $(Split-Path -Leaf $f)"
    }
    [System.IO.File]::WriteAllText($sumFile, (($lines -join "`n") + "`n"), [System.Text.UTF8Encoding]::new($false))
    Write-Ok "校验和：$sumFile"
}

Write-Head '产物清单'
Get-ChildItem $OutDir -File | Sort-Object Name | ForEach-Object {
    Write-Host ("  {0,-52} {1,10:N1} MB" -f $_.Name, ($_.Length / 1MB))
}
if ($produced.Count -eq 0) { throw '未产出任何分发包' }
exit 0
