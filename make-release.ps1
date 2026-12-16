# Builds the plugin and the game DLL and assembles the release in dist\:
#   dist\GTAVHaptics-<version>\  (Install.bat, Uninstall.bat, installer\, files\, README.md)
#   dist\GTAVHaptics-<version>.zip
#   dist\GTAVHaptics.dll
param([Parameter(Mandatory = $true)][string]$Version)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

dotnet build (Join-Path $root 'plugin') -c Release | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed' }
& cmd /c (Join-Path $root 'game\build.bat') | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Game DLL build failed (needs the Visual Studio C++ build tools)' }

$dist = Join-Path $root 'dist'
$name = "GTAVHaptics-$Version"
$pkg = Join-Path $dist $name
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory "$pkg\installer", "$pkg\files\SimHub", "$pkg\files\Game" -Force | Out-Null

$dll = Join-Path $root 'plugin\bin\Release\net48\GTAVHaptics.dll'
Copy-Item (Join-Path $root 'installer\Install.bat') $pkg
Copy-Item (Join-Path $root 'installer\Uninstall.bat') $pkg
Copy-Item (Join-Path $root 'installer\Install.ps1') "$pkg\installer"
Copy-Item $dll "$pkg\files\SimHub"
Copy-Item (Join-Path $root 'game\bin\XInput1_4.dll') "$pkg\files\Game"
Copy-Item (Join-Path $root 'game\GTAVHaptics.ini') "$pkg\files\Game"
Copy-Item (Join-Path $root 'README.md') $pkg

# Windows' tar writes standard zips (Compress-Archive in PowerShell 5 uses backslashes in paths)
& (Join-Path $env:SystemRoot 'System32\tar.exe') -a -c -f (Join-Path $dist "$name.zip") -C $dist $name
if ($LASTEXITCODE -ne 0) { throw 'zip failed' }
Copy-Item $dll $dist
Get-ChildItem $dist -File | Format-Table Name, Length
