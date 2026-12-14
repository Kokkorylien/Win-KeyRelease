@echo off
cd /d "%~dp0"
set "CSC=%windir%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
"%CSC%" /nologo /platform:x64 /optimize+ /target:winexe /win32manifest:KeyRelease.manifest /out:KeyRelease.exe KeyRelease.cs || exit /b 1
"%CSC%" /nologo /platform:x64 /main:KeyReleaseTests /out:KeyReleaseTests.exe KeyRelease.cs KeyReleaseTests.cs || exit /b 1
KeyReleaseTests.exe
