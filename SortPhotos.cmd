@echo off
setlocal
title PhotoSort
chcp 65001 >nul
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0PhotoSort.ps1" -Wizard
set "EXITCODE=%ERRORLEVEL%"
echo.
if not "%EXITCODE%"=="0" echo PhotoSort finished with code %EXITCODE%.
echo Press any key to close this window . . .
pause >nul
exit /b %EXITCODE%
