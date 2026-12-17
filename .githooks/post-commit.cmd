@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0post-commit.ps1" %*
exit /b %ERRORLEVEL%
