@echo off
chcp 65001 >nul
cd /d "%~dp0"
"%~dp0snv.exe" shell on
echo.
pause
