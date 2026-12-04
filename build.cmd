@echo off
rem Builds byeotzip.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No external packages, no downloads.
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /platform:anycpu /warn:3 /out:"%~dp0byeotzip.exe" /win32icon:"%~dp0assets\byeotzip.ico" /resource:"%~dp0assets\byeotzip.ico",app.ico /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "%~dp0src\*.cs"
if errorlevel 1 exit /b 1
echo Build OK: %~dp0byeotzip.exe
