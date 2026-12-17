# 挂载后由外部进程探测：列出 L:\ 并尝试写入，观察真实 NtStatus 行为
$ErrorActionPreference = 'Continue'
Write-Output "=== Get-ChildItem L:\ ==="
Get-ChildItem L:\ -Force -ErrorAction Continue | Select-Object Mode, Length, Name | Format-Table -AutoSize | Out-String

Write-Output "=== System.IO 列举 ==="
try {
    [System.IO.Directory]::GetFileSystemEntries('L:\') | ForEach-Object { Write-Output $_ }
} catch { Write-Output ("ERR " + $_.Exception.GetType().Name + ": " + $_.Exception.Message) }

Write-Output "=== 写入测试 ==="
try {
    [System.IO.File]::WriteAllText('L:\probe-write.txt', 'x')
    Write-Output "写入成功: $([System.IO.File]::ReadAllText('L:\probe-write.txt'))"
} catch { Write-Output ("ERR " + $_.Exception.GetType().Name + ": " + $_.Exception.Message) }

Write-Output "=== 目录枚举（.NET API）==="
try {
    New-Object System.IO.DirectoryInfo 'L:\' | ForEach-Object { $_.GetFileSystemInfos() } | Select-Object Name, Attributes | Format-Table -AutoSize | Out-String
} catch { Write-Output ("ERR " + $_.Exception.GetType().Name + ": " + $_.Exception.Message) }
