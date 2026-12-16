@echo off
rem Builds the SimHub plugin and the game DLL on this PC (needs the .NET SDK, the Visual Studio
rem C++ build tools and SimHub installed), then runs the installer.
cd /d "%~dp0"
where dotnet >nul 2>nul || (echo The .NET SDK is needed to build the plugin: https://dotnet.microsoft.com/download & pause & exit /b 1)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0make-release.ps1" -Version local || (echo Build failed. & pause & exit /b 1)
call "%~dp0dist\GTAVHaptics-local\Install.bat" %*
