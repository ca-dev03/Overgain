@echo off
rem Builds eapo-devices.exe (x64, static CRT) from Equalizer APO's device registration sources in eapo\.
setlocal
cd /d "%~dp0"
for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find VC\Auxiliary\Build\vcvars64.bat`) do set VCVARS=%%i
if not defined VCVARS (echo MSVC x64 tools not found & exit /b 1)
call "%VCVARS%" >nul
if not exist build mkdir build
cl /nologo /O2 /MT /EHsc /W1 /std:c++17 /DUNICODE /D_UNICODE /DNOMINMAX /Ieapo ^
  eapo-devices.cpp eapo\stdafx.cpp eapo\AbstractAPOInfo.cpp eapo\DeviceAPOInfo.cpp eapo\VoicemeeterAPOInfo.cpp ^
  eapo\helpers\RegistryHelper.cpp eapo\helpers\StringHelper.cpp eapo\helpers\ServiceHelper.cpp eapo\helpers\LogHelper.cpp ^
  /Fo:build\ /Fe:build\eapo-devices.exe ^
  /link ole32.lib oleaut32.lib advapi32.lib shlwapi.lib shell32.lib authz.lib user32.lib version.lib || exit /b 1
