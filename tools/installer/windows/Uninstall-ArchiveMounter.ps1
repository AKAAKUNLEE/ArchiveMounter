#requires -Version 5.1
<#
.SYNOPSIS
    ArchiveMounter 卸载脚本（由安装程序生成，安装目录已写入脚本）。

.DESCRIPTION
    移除：程序文件、开始菜单快捷方式、开机自启项、本程序注册的文件关联。
    默认保留数据目录（%LOCALAPPDATA%\ArchiveMounter）中的归档库、设置与备份；
    加 -PurgeData 一并删除。

.PARAMETER Silent
    无交互。

.PARAMETER PurgeData
    连同数据目录一起删除（会丢失归档库登记、备份与会话记录）。
#>
[CmdletBinding()]
param(
    [switch]$Silent,
    [switch]$PurgeData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$InstallDir = '__AM_INSTALL_DIR__'
if ($InstallDir -like '__AM*') {
    # 模板被直接执行（未经过安装程序替换占位符）：以脚本自身所在目录为准，
    # 否则会误判安装位置并把真正的安装目录留在磁盘上。
    $InstallDir = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$DataDir = Join-Path $env:LOCALAPPDATA 'ArchiveMounter'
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

Write-Host ''
Write-Host 'ArchiveMounter 卸载程序' -ForegroundColor White
if (-not (Confirm-Action '确认卸载 ArchiveMounter？（按回车默认卸载）' 'y')) { Write-Host '已取消。'; exit 0 }

# 结束实例
foreach ($p in @(Get-Process -Name 'ArchiveMounter' -ErrorAction SilentlyContinue)) {
    try { $p.CloseMainWindow() | Out-Null } catch { }
}
Start-Sleep -Milliseconds 700
foreach ($p in @(Get-Process -Name 'ArchiveMounter' -ErrorAction SilentlyContinue)) {
    try { $p.Kill(); $p.WaitForExit(5000) | Out-Null } catch { }
}

# 开机自启
try {
    $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
    if ($run) { $run.DeleteValue('ArchiveMounter', $false); $run.Dispose(); Write-Ok '已移除开机自启' }
} catch { Write-Warn2 "移除开机自启失败：$($_.Exception.Message)" }

# 文件关联（只回滚本程序写入的部分）
try {
    $base = 'Software\Classes'
    foreach ($ext in $Exts) {
        $k = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("$base\$ext", $true)
        if (-not $k) { continue }
        if ($k.GetValue('') -eq $ProgId) { $k.DeleteValue('', $false) }
        $ow = $k.OpenSubKey('OpenWithProgids', $true)
        if ($ow) { $ow.DeleteValue($ProgId, $false); $ow.Dispose() }
        $k.Dispose()
    }
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree("$base\$ProgId", $false)
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree("$base\Applications\ArchiveMounter.exe", $false)
    [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('Software\ArchiveMounter', $false)
    Write-Ok '已移除文件关联'
} catch { Write-Warn2 "移除文件关联失败：$($_.Exception.Message)" }

# 开始菜单快捷方式
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'ArchiveMounter.lnk'
if (Test-Path $lnk) { Remove-Item $lnk -Force; Write-Ok '已删除开始菜单快捷方式' }

# 数据目录
if ($PurgeData -or (Confirm-Action "同时删除数据目录（归档库 / 备份）？`n    $DataDir" 'n')) {
    if (Test-Path $DataDir) { Remove-Item $DataDir -Recurse -Force -ErrorAction SilentlyContinue; Write-Ok '数据目录已删除' }
}

# 程序目录：脚本自身所在目录最后删
Write-Step "删除程序文件：$InstallDir"
$self = $MyInvocation.MyCommand.Path
Get-ChildItem $InstallDir -Force | Where-Object { $_.FullName -ne $self } | ForEach-Object {
    Remove-Item $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item $self -Force -ErrorAction SilentlyContinue
if (-not (Test-Path $InstallDir)) { Write-Ok '程序目录已清理' } else { Write-Warn2 "程序目录未完全清空（可能仍被占用）：$InstallDir" }

Write-Host ''
Write-Ok '卸载完成'
Write-Host ''
exit 0
