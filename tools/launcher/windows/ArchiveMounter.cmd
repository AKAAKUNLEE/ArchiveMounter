@echo off
rem ArchiveMounter 便携版启动器（无控制台窗口：优先走 vbs，回退到直接启动）
setlocal
set "ROOT=%~dp0"
if exist "%ROOT%app\ArchiveMounter.exe" (
  rem 使用 app\ 子目录布局：让 data 落在包根，方便整体搬走
  set "AM_DATA_DIR=%ROOT%data"
  set "GVFS_DISABLE_FUSE=1"
  if exist "%ROOT%ArchiveMounter.vbs" (
    start "" wscript.exe "%ROOT%ArchiveMounter.vbs" %*
    exit /b 0
  )
  start "" "%ROOT%app\ArchiveMounter.exe" %*
  exit /b 0
)
echo [ArchiveMounter] 未找到 app\ArchiveMounter.exe，包可能不完整。
pause
exit /b 1
