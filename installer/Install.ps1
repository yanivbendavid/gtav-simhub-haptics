<#
  GTA V Haptics installer.
  Finds GTA V Enhanced and SimHub, puts the GTAVHaptics XInput DLL in the game folder
  (as XInput1_4.dll: GTA5_Enhanced.exe loads it for
  controller rumble) and the plugin in SimHub. Nothing is downloaded.

  Install.bat runs this. Options:
    -Uninstall          remove the game DLLs and the plugin (settings are kept)
    -GameDir <path>     game folder (the one containing GTA5_Enhanced.exe), if not found automatically
    -SimHubDir <path>   SimHub folder, if not found automatically
    -NoPause            don't wait for a key at the end
#>
param(
    [switch]$Uninstall,
    [string]$GameDir,
    [string]$SimHubDir,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

$SteamAppId    = '3240220'
$GameExe       = 'GTA5_Enhanced.exe'
$GameProcs     = @('GTA5_Enhanced', 'GTA5_Enhanced_BE', 'PlayGTAV')
$KnownGameDirs = @('D:\SteamLibrary\steamapps\common\Grand Theft Auto V Enhanced', "${env:ProgramFiles(x86)}\Steam\steamapps\common\Grand Theft Auto V Enhanced", "$env:ProgramFiles\Rockstar Games\Grand Theft Auto V Enhanced", "$env:ProgramFiles\Epic Games\GTAVEnhanced")
$GameDllNames  = @('XInput1_4.dll')
$Marker        = 'GTAVHaptics'          # text inside our DLL, to tell it from someone else's

$Root = Split-Path -Parent $PSScriptRoot      # release folder (has files\ and installer\)
$Files = Join-Path $Root 'files'

function Say([string]$msg, [string]$color = 'Gray') { Write-Host $msg -ForegroundColor $color }
function Ok([string]$msg)   { Say "  OK  $msg" 'Green' }
function Warn([string]$msg) { Say "  !   $msg" 'Yellow' }
function Fail([string]$msg) { Say "  X   $msg" 'Red'; Finish 1 }
function Finish([int]$code) {
    if (-not $NoPause) { Write-Host ''; Read-Host 'Press Enter to close' | Out-Null }
    exit $code
}

function Test-Writable([string]$dir) {
    try {
        $probe = Join-Path $dir ('.sfh_write_test_' + [guid]::NewGuid().ToString('N'))
        [IO.File]::WriteAllText($probe, 'x'); Remove-Item $probe -Force
        return $true
    } catch { return $false }
}

function Restart-Elevated {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($isAdmin) { Fail 'Cannot write to the SimHub or game folder even as administrator.' }
    Say 'Administrator rights are needed to write to the SimHub or game folder. Asking Windows...' 'Yellow'
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"")
    if ($Uninstall) { $argList += '-Uninstall' }
    if ($GameDir)   { $argList += @('-GameDir', "`"$GameDir`"") }
    if ($SimHubDir) { $argList += @('-SimHubDir', "`"$SimHubDir`"") }
    if ($NoPause)   { $argList += '-NoPause' }
    try { Start-Process powershell -Verb RunAs -ArgumentList $argList | Out-Null } catch { Fail 'Administrator rights were refused.' }
    exit 0
}

function Get-SteamLibraries {
    $steam = $null
    foreach ($k in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam') {
        $p = Get-ItemProperty $k -ErrorAction SilentlyContinue
        if ($p.SteamPath)   { $steam = $p.SteamPath;   break }
        if ($p.InstallPath) { $steam = $p.InstallPath; break }
    }
    $libs = New-Object System.Collections.Generic.List[string]
    if ($steam) {
        $steam = $steam -replace '/', '\'
        $libs.Add($steam)
        $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                $libs.Add(($m.Groups[1].Value -replace '\\\\', '\'))
            }
        }
    }
    return $libs | Select-Object -Unique
}

function Find-Game {
    foreach ($d in $KnownGameDirs) { if (Test-Path (Join-Path $d $GameExe)) { return $d } }
    foreach ($lib in Get-SteamLibraries) {
        $acf = Join-Path $lib "steamapps\appmanifest_$SteamAppId.acf"
        if (Test-Path $acf) {
            $m = [regex]::Match((Get-Content $acf -Raw), '"installdir"\s+"([^"]+)"')
            if ($m.Success) {
                $dir = Join-Path $lib ("steamapps\common\" + $m.Groups[1].Value)
                if (Test-Path (Join-Path $dir $GameExe)) { return $dir }
            }
        }
    }
    return $null
}

function Find-SimHub {
    $cands = New-Object System.Collections.Generic.List[string]
    $p = Get-ItemProperty 'HKCU:\Software\SimHub' -ErrorAction SilentlyContinue
    if ($p.InstallDirectory) { $cands.Add($p.InstallDirectory) }
    foreach ($k in 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*') {
        Get-ItemProperty $k -ErrorAction SilentlyContinue |
            Where-Object { $_.DisplayName -like 'SimHub version*' -and $_.InstallLocation } |
            ForEach-Object { $cands.Add($_.InstallLocation) }
    }
    $cands.Add("${env:ProgramFiles(x86)}\SimHub")
    foreach ($c in $cands) { if ($c -and (Test-Path (Join-Path $c 'SimHubWPF.exe'))) { return $c.TrimEnd('\') } }
    return $null
}

function Test-OurDll([string]$path) {
    if (-not (Test-Path $path)) { return $false }
    $bytes = [IO.File]::ReadAllBytes($path)
    $text = [Text.Encoding]::Unicode.GetString($bytes) + [Text.Encoding]::ASCII.GetString($bytes)
    return $text.Contains($Marker)
}

# ---------------------------------------------------------------- start
Get-ChildItem -Path $Root -Recurse -File -ErrorAction SilentlyContinue | Unblock-File -ErrorAction SilentlyContinue

Say ''
Say ('GTA V Haptics ' + $(if ($Uninstall) { 'uninstaller' } else { 'installer' })) 'Cyan'
Say ''

if (-not $GameDir) { $GameDir = Find-Game }
if (-not $GameDir) {
    Warn 'Could not find GTA V Enhanced.'
    $GameDir = (Read-Host 'Paste the game folder (the one that contains GTA5_Enhanced.exe)').Trim('"', ' ')
}
if (-not (Test-Path (Join-Path $GameDir $GameExe))) { Fail "Not a GTA V Enhanced folder (no GTA5_Enhanced.exe): $GameDir" }
if ($GameDir -like '*\WindowsApps\*') { Fail 'This is the Xbox / Game Pass version: its folder is locked, so the DLL cannot be added.' }
Ok "Game: $GameDir"

if (-not $SimHubDir) { $SimHubDir = Find-SimHub }
if (-not $SimHubDir) {
    Warn 'Could not find SimHub.'
    $SimHubDir = (Read-Host 'Paste the SimHub folder (the one that contains SimHubWPF.exe)').Trim('"', ' ')
}
if (-not (Test-Path (Join-Path $SimHubDir 'SimHubWPF.exe'))) { Fail "Not a SimHub folder: $SimHubDir" }
Ok "SimHub: $SimHubDir"

$PluginDll = Join-Path $SimHubDir 'GTAVHaptics.dll'

# the game must be closed (it locks the DLLs); SimHub only when its plugin is being replaced
while (Get-Process -Name $GameProcs -ErrorAction SilentlyContinue) {
    Warn 'GTA V is running. Close it, then press Enter (or type Q to quit).'
    if ((Read-Host) -match '^[qQ]') { Finish 1 }
}
$simhubRunning = [bool](Get-Process -Name 'SimHubWPF' -ErrorAction SilentlyContinue)
while ((Test-Path $PluginDll) -and (Get-Process -Name 'SimHubWPF' -ErrorAction SilentlyContinue)) {
    Warn 'SimHub is running and has the plugin loaded. Close SimHub, then press Enter (or type Q to quit).'
    if ((Read-Host) -match '^[qQ]') { Finish 1 }
    $simhubRunning = $false
}

if (-not (Test-Writable $SimHubDir) -or -not (Test-Writable $GameDir)) { Restart-Elevated }

# ================================================================ uninstall
if ($Uninstall) {
    foreach ($n in $GameDllNames) {
        $p = Join-Path $GameDir $n
        if (Test-OurDll $p) {
            Remove-Item $p -Force
            $bak = "$p.before-gtavhaptics"
            if (Test-Path $bak) { Move-Item $bak $p -Force; Ok "Removed $n (put back the one that was there before)" }
            else { Ok "Removed $n" }
        }
    }
    Remove-Item (Join-Path $GameDir 'GTAVHaptics.log') -Force -ErrorAction SilentlyContinue
    if (Test-Path $PluginDll) { Remove-Item $PluginDll -Force; Ok 'Removed the SimHub plugin' }
    Say ''
    Say 'Done. Kept: GTAVHaptics.ini in the game folder and PluginsData\GTAVHaptics.json in SimHub.' 'Cyan'
    Finish 0
}

# ================================================================ install
$srcDll = Join-Path $Files 'Game\XInput1_4.dll'
foreach ($f in @($srcDll, (Join-Path $Files 'SimHub\GTAVHaptics.dll'))) {
    if (-not (Test-Path $f)) { Fail "Missing file in the download: $f  (extract the whole zip first)" }
}

foreach ($n in $GameDllNames) {
    $dst = Join-Path $GameDir $n
    if ((Test-Path $dst) -and -not (Test-OurDll $dst)) {
        Copy-Item $dst "$dst.before-gtavhaptics" -Force
        Warn "Another $n was in the game folder: saved as $n.before-gtavhaptics"
    }
    Copy-Item $srcDll $dst -Force
}
Ok ('Game DLL installed as ' + ($GameDllNames -join ', '))

$ini = Join-Path $GameDir 'GTAVHaptics.ini'
if (Test-Path $ini) { Ok 'GTAVHaptics.ini already there: kept your settings' }
else { Copy-Item (Join-Path $Files 'Game\GTAVHaptics.ini') $ini; Ok 'GTAVHaptics.ini added' }

Copy-Item (Join-Path $Files 'SimHub\GTAVHaptics.dll') $PluginDll -Force
Ok 'Installed the SimHub plugin'

Say ''
Say 'Done. Next:' 'Cyan'
if ($simhubRunning) { Say '  1. Restart SimHub (it was running). If it asks, enable "GTA V Haptics" (left menu); press the Test buttons.' }
else { Say '  1. Start SimHub. If it asks, enable "GTA V Haptics" (left menu); press the Test buttons.' }
Say '  2. Story mode only: turn BattlEye off (Rockstar Games Launcher > Settings > Grand Theft Auto V Enhanced >'
Say '     uncheck "Enable BattlEye"). GTA Online needs BattlEye and doesn''t allow extra DLLs: run Uninstall.bat first.'
Say '  3. Start the game. In game, F8 sends one of each effect to your shakers.'
Say "     $GameDir\GTAVHaptics.log shows whether the game sends rumble."
Say '     Leave Vibration on in Settings > Controls.'
Finish 0
