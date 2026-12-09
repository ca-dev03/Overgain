@echo off
rem Builds OvergainDyn.dll (x64, static CRT so the audio service needs no extra runtime) and its test host.
setlocal
cd /d "%~dp0"
for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find VC\Auxiliary\Build\vcvars64.bat`) do set VCVARS=%%i
if not defined VCVARS (echo MSVC x64 tools not found & exit /b 1)
call "%VCVARS%" >nul
if not exist build mkdir build
cl /nologo /O2 /MT /EHsc /W3 /LD OvergainDyn.cpp /Fo:build\ /Fe:build\OvergainDyn.dll /link advapi32.lib || exit /b 1
cl /nologo /O2 /MT /EHsc /W3 test_host.cpp /Fo:build\ /Fe:build\test_host.exe || exit /b 1
