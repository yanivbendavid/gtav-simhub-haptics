@echo off
rem Builds GTAVHaptics XInput proxy (x64) with the Visual Studio C++ build tools.
setlocal
cd /d "%~dp0"
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "delims=" %%i in ('call "%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath') do set "VS=%%i"
if not defined VS (echo Visual Studio C++ build tools not found. & exit /b 1)
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul 2>nul || exit /b 1
if not exist bin mkdir bin
cl /nologo /O2 /W3 /MT /LD xinput_proxy.c /Fo:bin\ /Fe:bin\XInput1_4.dll /link /DEF:xinput.def user32.lib kernel32.lib || exit /b 1
del bin\XInput1_4.exp bin\XInput1_4.lib 2>nul
echo Built bin\XInput1_4.dll
