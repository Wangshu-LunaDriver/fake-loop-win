@echo off
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
set "FX=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "WM=%WINDIR%\System32\WinMetadata"
if not exist "%CSC%" (
  echo ERROR: csc.exe not found at "%CSC%"
  exit /b 1
)
"%CSC%" /nologo /codepage:65001 /target:exe /optimize+ /out:"%~dp0FakeLoopWin.exe" ^
  /r:"%WM%\Windows.Foundation.winmd" ^
  /r:"%WM%\Windows.Devices.winmd" ^
  /r:"%WM%\Windows.Storage.winmd" ^
  /r:"%FX%\System.Runtime.dll" ^
  /r:"%FX%\System.Runtime.InteropServices.WindowsRuntime.dll" ^
  "%~dp0FakeLoopWin.cs"
if errorlevel 1 (
  echo BUILD FAILED
  exit /b 1
)
echo BUILD OK: %~dp0FakeLoopWin.exe
exit /b 0
