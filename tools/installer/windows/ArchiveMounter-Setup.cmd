@echo off
rem ArchiveMounter 安装程序入口（自解压包运行此脚本，无控制台窗口）
setlocal
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-ArchiveMounter.ps1" %*
if errorlevel 1 (
  powershell -NoProfile -Command "Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.MessageBox]::Show('安装未完成，请查看命令行输出或日志。','ArchiveMounter')" >nul 2>&1
)
exit /b %ERRORLEVEL%
