@echo off
rem 带控制台窗口启动，便于观察启动异常（日志见 data\logs\mounter.log）
setlocal
set "ROOT=%~dp0"
set "AM_DATA_DIR=%ROOT%data"
if exist "%ROOT%app\ArchiveMounter.exe" (
  echo [ArchiveMounter] 数据目录：%AM_DATA_DIR%
  "%ROOT%app\ArchiveMounter.exe" %*
  echo [ArchiveMounter] 退出码：%ERRORLEVEL%
  pause
  exit /b 0
)
echo [ArchiveMounter] 未找到 app\ArchiveMounter.exe
pause
exit /b 1
