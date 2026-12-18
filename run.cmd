@echo off
chcp 65001 >nul
"%~dp0FakeLoopWin.exe" %*
echo.
pause
