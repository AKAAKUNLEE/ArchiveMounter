@echo off
rem ArchiveMounter 命令行入口（便携版内置）
setlocal
set "ROOT=%~dp0"
set "AM_DATA_DIR=%ROOT%data"
"%~dp0cli\am.exe" %*
exit /b %ERRORLEVEL%
