@echo off
chcp 65001 >nul
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Invoke-CoherenceSchemaPipeline.ps1"
set "RESULT=%ERRORLEVEL%"
echo.
if not "%RESULT%"=="0" echo coherence schema 配置失败。请查看上方错误信息。
pause
exit /b %RESULT%
