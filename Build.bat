@echo off
rem Rebuilds SampleMaker.exe from SampleMaker.cs using the C# compiler built into Windows.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /optimize+ /out:SampleMaker.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll SampleMaker.cs
if errorlevel 1 (echo Build failed. & pause & exit /b 1)
echo Built SampleMaker.exe
pause
