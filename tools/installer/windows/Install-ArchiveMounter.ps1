#requires -Version 5.1
<#
.SYNOPSIS
    ArchiveMounter 安装脚本（免管理员，全部写入当前用户目录）。

.DESCRIPTION
    默认安装位置：%LOCALAPPDATA%\ArchiveMounter\App
      · 复制程序文件（安装前自动结束正在运行的实例）
      · 可选写入 HKCU Run 开机自启
      · 可选注册 HKCU 文件关联（不抢第三方已占用的默认关联）
      · 生成卸载脚本 Uninstall-ArchiveMounter.ps1

    静默安装（CI / 脚本调用）：
      powershell -NoProfile -ExecutionPolicy Bypass -File Install-ArchiveMounter.ps1 -Silent

.PARAMETER InstallDir
    安装目录，默认 %LOCALAPPDATA%\ArchiveMounter\App。

.PARAMETER NoShortcut
    不创建开始菜单快捷方式。

.PARAMETER NoAutoStart
    不写入开机自启。

.PARAMETER NoAssociations
    不注册文件关联。

.PARAMETER Silent
    全程无交互，全部按默认值处理。
#>
[CmdletBinding()]
param(
    [string]$InstallDir,
    [switch]$NoShortcut,
    [switch]$NoAutoStart,
    [switch]$NoAssociations,
    [switch]$Silent
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $InstallDir) { $InstallDir = Join-Path $env:LOCALAPPDATA 'ArchiveMounter\App' }
$InstallDir = [System.IO.Path]::GetFullPath($InstallDir)

$SourceDir = $PSScriptRoot
$ExeName = 'ArchiveMounter.exe'
$ProgId = 'ArchiveMounter.Archive'
$Exts = @('.zip', '.7z', '.rar', '.tar', '.gz', '.tgz', '.bz2', '.tbz2', '.xz', '.txz', '.zst', '.lz', '.lzma', '.cab', '.iso', '.wim', '.001')

function Write-Step([string]$t) { Write-Host "  · $t" -ForegroundColor Cyan }
function Write-Ok([string]$t) { Write-Host "  [OK] $t" -ForegroundColor Green }
function Write-Warn2([string]$t) { Write-Host "  [WARN] $t" -ForegroundColor Yellow }

function Confirm-Action([string]$Question, [string]$Default = 'y') {
    if ($Silent) { return ($Default -eq 'y') }
    $prompt = if ($Default -eq 'y') { "$Question [Y/n]" } else { "$Question [y/N]" }
    $answer = Read-Host $prompt
    if ([string]::IsNullOrWhiteSpace($answer)) { $answer = $Default }
    return ($answer -match '^[yY]')
}

function Stop-RunningInstance {
    $procs = Get-Process -Name 'ArchiveMounter' -ErrorAction SilentlyContinue
    if (-not $procs) { return }
    Write-Step '结束正在运行的 ArchiveMounter 实例'
    foreach ($p in $procs) {
        try { $p.CloseMainWindow() | Out-Null } catch { }
    }
    Start-Sleep -Milliseconds 800
    foreach ($p in (Get-Process -Name 'ArchiveMounter' -ErrorAction SilentlyContinue)) {
        try { $p.Kill(); $p.WaitForExit(5000) | Out-Null } catch { }
    }
}

function Copy-Payload {
    Write-Step "复制程序文件 -> $InstallDir"
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    # payload\ 是自解压包内的内容目录；开发时直接对目录运行则复制自身
    $src = Join-Path $SourceDir 'payload'
    if (-not (Test-Path $src)) { $src = $SourceDir }
    if (-not (Test-Path (Join-Path $src $ExeName))) { throw "源目录缺少 $ExeName：$src" }

    $rc = Start-Process -FilePath "$env:SystemRoot\System32\robocopy.exe" -Wait -PassThru -ArgumentList @(
        '"' + $src + '"', '"' + $InstallDir + '"', '/E', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP'
    )
    if ($rc.ExitCode -ge 8) {
        # robocopy 在路径含空格时会因参数被拆散而失败（退出码 16），回退到 Copy-Item
        Write-Warn2 "robocopy 失败（退出码 $($rc.ExitCode)），改用 Copy-Item"
        Copy-Item (Join-Path $src '*') -Destination $InstallDir -Recurse -Force
    }
    Write-Ok '程序文件已就位'
}

function New-Shortcut {
    if ($NoShortcut) { return }
    try {
        $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'ArchiveMounter.lnk'
        $shell = New-Object -ComObject WScript.Shell
        $sc = $shell.CreateShortcut($lnk)
        $sc.TargetPath = Join-Path $InstallDir $ExeName
        $sc.WorkingDirectory = $InstallDir
        $sc.IconLocation = (Join-Path $InstallDir 'app.ico') + ',0'
        $sc.Description = 'ArchiveMounter — 把压缩包当成磁盘用'
        $sc.Save()
        Write-Ok "开始菜单快捷方式：$lnk"
    } catch {
        Write-Warn2 "创建快捷方式失败：$($_.Exception.Message)"
    }
}

function Set-AutoStart {
    if ($NoAutoStart -or -not (Confirm-Action '开机自动启动（驻留托盘）？' 'n')) { return }
    try {
        $run = 'Software\Microsoft\Windows\CurrentVersion\Run'
        $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($run, $true)
        $key.SetValue('ArchiveMounter', '"' + (Join-Path $InstallDir $ExeName) + '" --tray', 'String')
        $key.Dispose()
        Write-Ok '已写入开机自启（HKCU\...\Run）'
    } catch {
        Write-Warn2 "写入开机自启失败：$($_.Exception.Message)"
    }
}

function Set-Associations {
    if ($NoAssociations -or -not (Confirm-Action '把压缩包文件关联到 ArchiveMounter？' 'y')) { return }
    $exe = Join-Path $InstallDir $ExeName
    try {
        $base = 'Software\Classes'
        $pidKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$base\$ProgId", $true)
        $pidKey.SetValue('', '压缩包 (ArchiveMounter)')
        $pidKey.SetValue('FriendlyTypeName', '压缩包')
        $icon = $pidKey.CreateSubKey('DefaultIcon'); $icon.SetValue('', '"' + $exe + '",0'); $icon.Dispose()
        $cmd = $pidKey.CreateSubKey('shell\open\command'); $cmd.SetValue('', '"' + $exe + '" "%1"'); $cmd.Dispose()
        $mnt = $pidKey.CreateSubKey('shell\mount'); $mnt.SetValue('', '用 ArchiveMounter 挂载')
        $mcmd = $mnt.CreateSubKey('command'); $mcmd.SetValue('', '"' + $exe + '" --mount "%1"'); $mcmd.Dispose()
        $mnt.Dispose()
        $pidKey.Dispose()

        $appKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$base\Applications\$ExeName", $true)
        $appKey.SetValue('FriendlyAppName', 'ArchiveMounter')
        $acmd = $appKey.CreateSubKey('shell\open\command'); $acmd.SetValue('', '"' + $exe + '" "%1"'); $acmd.Dispose()
        $appKey.Dispose()

        foreach ($ext in $Exts) {
            $k = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey("$base\$ext", $true)
            $cur = $k.GetValue('')
            if ([string]::IsNullOrEmpty($cur) -or $cur -eq $ProgId) { $k.SetValue('', $ProgId) }
            $ow = $k.CreateSubKey('OpenWithProgids'); $ow.SetValue($ProgId, [byte[]]@(), 'None'); $ow.Dispose()
            $k.Dispose()
        }

        $record = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\ArchiveMounter', $true)
        $record.SetValue('AssociatedExtensions', ($Exts -join ';'), 'String')
        $record.SetValue('InstallDir', $InstallDir, 'String')
        $record.Dispose()

        try { Add-Type -Namespace Am -Name ShellNotify -MemberDefinition '[DllImport("shell32.dll")] public static extern void SHChangeNotify(int e, int f, System.IntPtr a, System.IntPtr b);' -ErrorAction SilentlyContinue; [Am.ShellNotify]::SHChangeNotify(0x08000000, 0x1000, [IntPtr]::Zero, [IntPtr]::Zero) } catch { }
        Write-Ok '已注册文件关联（HKCU，可随时在设置页移除）'
    } catch {
        Write-Warn2 "注册文件关联失败：$($_.Exception.Message)"
    }
}

function New-Uninstaller {
    $path = Join-Path $InstallDir 'Uninstall-ArchiveMounter.ps1'
    $template = Join-Path $SourceDir 'Uninstall-ArchiveMounter.ps1'
    if (Test-Path $template) {
        Copy-Item $template $path -Force
    } else {
        Copy-Item (Join-Path (Split-Path -Parent $SourceDir) 'Uninstall-ArchiveMounter.ps1') $path -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path $path) {
        $text = [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
        $text = $text.Replace('__AM_INSTALL_DIR__', $InstallDir)
        [System.IO.File]::WriteAllText($path, $text, [System.Text.UTF8Encoding]::new($true))
        Write-Ok "卸载脚本：$path"
    }
}

# ---------------------------------------------------------------- 主流程
Write-Host ''
Write-Host "ArchiveMounter 安装程序" -ForegroundColor White
Write-Host "  安装目录：$InstallDir" -ForegroundColor Gray
Write-Host ''

if (-not (Confirm-Action '开始安装？' 'y')) { Write-Host '已取消。'; exit 1 }

Stop-RunningInstance
Copy-Payload
New-Shortcut
Set-AutoStart
Set-Associations
New-Uninstaller

Write-Host ''
Write-Ok '安装完成'
Write-Host "  启动：$(Join-Path $InstallDir $ExeName)" -ForegroundColor Gray
Write-Host "  数据：$env:LOCALAPPDATA\ArchiveMounter" -ForegroundColor Gray
Write-Host "  卸载：$(Join-Path $InstallDir 'Uninstall-ArchiveMounter.ps1')" -ForegroundColor Gray

if (-not $Silent -and (Confirm-Action '立即启动 ArchiveMounter？' 'y')) {
    Start-Process -FilePath (Join-Path $InstallDir $ExeName) -WorkingDirectory $InstallDir
}
exit 0
