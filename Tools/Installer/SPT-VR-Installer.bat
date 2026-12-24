<# :
@echo off
setlocal
title SPT-VR Installer
set "SPTVR_INSTALLER_FILE=%~f0"
set "SPTVR_INSTALLER_ROOT=%~dp0"
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "Invoke-Expression ([System.IO.File]::ReadAllText($env:SPTVR_INSTALLER_FILE))"
echo.
pause
exit /b
#>

# SPT-VR Installer. Put this file in your SPT folder (next to EscapeFromTarkov.exe) and run it.
# The part above is the batch launcher; everything below is PowerShell (Windows PowerShell 5.1, built into Windows 10 / 11).
#
# Network: it talks to sp-mod.com (The Forge) only. It reads mod versions from the Forge API (https://sp-mod.com/api/v0) and
# downloads each mod through its Forge download link (https://sp-mod.com/mod/download/...), which counts the download and
# redirects to the mod's file on GitHub. Nothing is sent beyond normal web requests. Files are only written inside the SPT folder.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # PowerShell 5.1's progress bar slows downloads to a crawl
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$InstallerVersion = '1.0.0'
$ForgeApi = 'https://sp-mod.com/api/v0'
$UserAgent = "SPT-VR-Installer/$InstallerVersion (+https://sp-mod.com/mod/1782/spt-vr)"
$SptRoot = $env:SPTVR_INSTALLER_ROOT.TrimEnd('\')
$TempFolder = Join-Path $SptRoot 'SPT-VR-Installer-temp'

# Folders of an archive that go into the SPT folder as they are; anything else in an archive is left out
$SptRootFolders = @('BepInEx', 'SPT_Runtime', 'EscapeFromTarkov_Data')

# Costs: frame time measured flat screen at 2560x1440 on an RX 9070 XT, each mod on vs off, standing still in a raid
$Mods = @(
    [pscustomobject]@{ Name = 'SPT-VR'; ForgeId = 1782; Folder = 'sptvr'; Dll = 'SPT-VR.dll'; Graphics = $false; Selected = $true
        About = 'Full VR conversion of SPT. Needed to play in VR.'
        Tier = ''; Cost = ''; Notes = @('Start SteamVR (or your headset''s OpenXR runtime) before launching SPT.') }
    [pscustomobject]@{ Name = 'AOSix'; ForgeId = 2569; Folder = 'AOSix'; Dll = 'AOSix.dll'; Graphics = $true; Selected = $false
        About = 'Better ambient occlusion (GTAO) in place of the game''s HBAO.'
        Tier = 'FREE'; Cost = 'about 0 ms - costs the same as the game''s own AO it replaces'; Notes = @() }
    [pscustomobject]@{ Name = 'FogSix'; ForgeId = 3110; Folder = 'FogSix'; Dll = 'FogSix.dll'; Graphics = $true; Selected = $false
        About = 'Volumetric fog that works in VR, plus a server-side dynamic fog mod.'
        Tier = 'LIGHT'; Cost = 'about 0.1 - 0.3 ms'; Notes = @('Many lights in fog cost more: lower "Max Lights" in F12 if you need frames.') }
    [pscustomobject]@{ Name = 'CloudSix'; ForgeId = 2567; Folder = 'CloudSix'; Dll = 'CloudSix.dll'; Graphics = $true; Selected = $false
        About = 'Volumetric clouds and a new sky, built to work in VR.'
        Tier = 'MEDIUM'; Cost = 'about 0.9 - 1.1 ms'; Notes = @() }
    [pscustomobject]@{ Name = 'FSR4 Bridge'; ForgeId = 2801; Folder = 'FSR4Bridge'; Dll = 'FSR4Bridge.dll'; Graphics = $true; Selected = $false
        About = 'Native FSR4 upscaling, in VR and flat screen.'
        Tier = 'MEDIUM'; Cost = 'about 0.75 ms more than the game''s FSR 3 at the same quality'
        Notes = @('FSR4 runs on AMD RX 9000 and RX 7000 cards (RX 7000 through the INT8 model); other GPUs get FSR 3.1.') }
    [pscustomobject]@{ Name = 'POMSix'; ForgeId = 3100; Folder = 'POMSix'; Dll = 'POMSix.dll'; Graphics = $true; Selected = $false
        About = 'Parallax occlusion mapping (3D depth) on terrain and roads.'
        Tier = 'MEDIUM-HEAVY'; Cost = 'about 1.1 ms (terrain ~0.6 + roads ~0.4)'; Notes = @() }
    [pscustomobject]@{ Name = 'ReflectSix'; ForgeId = 3099; Folder = 'ReflectSix'; Dll = 'ReflectSix.dll'; Graphics = $true; Selected = $false
        About = 'Screen-space reflections that work in VR (the game''s own don''t).'
        Tier = 'HEAVY'; Cost = 'about 1.3 - 1.8 ms, more with a low "Smoothness Cutoff"'; Notes = @() }
    [pscustomobject]@{ Name = 'TraceSix'; ForgeId = 3221; Folder = 'TraceSix'; Dll = 'TraceSix.dll'; Graphics = $true; Selected = $false
        About = 'Voxel global illumination, with an optional full ray tracing mode.'
        Tier = 'HEAVY'; Cost = 'about 1 - 1.4 ms with the default voxel GI, about 2 ms with ray tracing on'
        Notes = @('Ray tracing is off by default (F12); it needs an AMD RX 6000+ or NVIDIA RTX 20+ card.') }
)

#----------------------------------------------------------------------------------------------------------------------------------

function Write-Title([string]$text) {
    Write-Host ''
    Write-Host " $text" -ForegroundColor Cyan
    Write-Host (' ' + ('-' * $text.Length)) -ForegroundColor DarkCyan
}

function Read-YesNo([string]$question) {
    while ($true) {
        $answer = Read-Host " $question (Y/N)"
        if ($answer -match '^\s*y') { return $true }
        if ($answer -match '^\s*n') { return $false }
    }
}

function Get-TierColor([string]$tier) {
    switch ($tier) {
        'FREE' { 'Green' }
        'LIGHT' { 'Green' }
        'MEDIUM' { 'Yellow' }
        'MEDIUM-HEAVY' { 'DarkYellow' }
        default { 'Red' }
    }
}

function Get-InstalledVersion($mod) {
    $dllPath = Join-Path $SptRoot "BepInEx\plugins\$($mod.Folder)\$($mod.Dll)"
    if (-not (Test-Path $dllPath)) { return $null }
    $fileVersion = (Get-Item $dllPath).VersionInfo.FileVersion
    if ($fileVersion) { return $fileVersion } else { return 'unknown version' }
}

function Test-FikaInstalled {
    if (Test-Path (Join-Path $SptRoot 'BepInEx\plugins\Fika')) { return $true }
    return [bool](Get-ChildItem (Join-Path $SptRoot 'BepInEx\plugins') -Recurse -Filter 'Fika.Core.dll' -ErrorAction SilentlyContinue | Select-Object -First 1)
}

# Everything in the plugins / patchers / server mods folders that isn't SPT's own, FIKA, or one of the mods this installer installs
function Get-OtherMods {
    $ourFolders = @('spt') + ($Mods | ForEach-Object { $_.Folder })
    $knownPatchers = @('spt-prepatch.dll', 'FixPluginTypesSerialization.dll', 'SPT-VR-Preloader.dll', 'FSR4Bridge.Preloader.dll')
    $ourServerMods = @('DynamicFog')
    $found = New-Object System.Collections.Generic.List[string]

    $pluginsFolder = Join-Path $SptRoot 'BepInEx\plugins'
    if (Test-Path $pluginsFolder) {
        foreach ($item in Get-ChildItem $pluginsFolder -Force) {
            if ($ourFolders -contains $item.Name -or $item.Name -match '^fika') { continue }
            $found.Add("BepInEx\plugins\$($item.Name)")
        }
    }
    $patchersFolder = Join-Path $SptRoot 'BepInEx\patchers'
    if (Test-Path $patchersFolder) {
        foreach ($item in Get-ChildItem $patchersFolder -Force) {
            if ($knownPatchers -contains $item.Name) { continue }
            $found.Add("BepInEx\patchers\$($item.Name)")
        }
    }
    $serverModsFolder = Join-Path $SptRoot 'SPT_Runtime\user\mods'
    if (Test-Path $serverModsFolder) {
        foreach ($item in Get-ChildItem $serverModsFolder -Force) {
            if ($ourServerMods -contains $item.Name -or $item.Name -match '^fika') { continue }
            $found.Add("SPT_Runtime\user\mods\$($item.Name)")
        }
    }
    return $found
}

function Show-Menu {
    Clear-Host
    Write-Host ''
    Write-Host "  SPT-VR Installer $InstallerVersion" -ForegroundColor Cyan
    Write-Host "  SPT folder: $SptRoot"
    Write-Host "  SPT version: $(if ($SptVersion) { $SptVersion } else { 'unknown' })    FIKA: $(if ($FikaInstalled) { 'found (its sync parts are installed too)' } else { 'not found' })"
    Write-Host ''
    for ($index = 0; $index -lt $Mods.Count; $index++) {
        $mod = $Mods[$index]
        if ($index -eq 1) {
            Write-Host ''
            Write-Host '  Graphics mods (they also work without SPT-VR, flat screen). Costs measured flat screen at 1440p on an' -ForegroundColor Gray
            Write-Host '  RX 9070 XT; in VR each eye is drawn separately, so expect about double. 1 ms = about 9% of a 90 fps frame.' -ForegroundColor Gray
            Write-Host '  Every mod has performance settings in the F12 menu.' -ForegroundColor Gray
            Write-Host ''
        }
        $box = if ($mod.Selected) { '[x]' } else { '[ ]' }
        $installed = Get-InstalledVersion $mod
        $installedText = if ($installed) { "  (installed: $installed)" } else { '' }
        Write-Host ("  {0} {1}  " -f $box, ($index + 1)) -NoNewline -ForegroundColor $(if ($mod.Selected) { 'White' } else { 'Gray' })
        Write-Host ("{0,-13}" -f $mod.Name) -NoNewline -ForegroundColor White
        Write-Host $mod.About -NoNewline
        Write-Host $installedText -ForegroundColor DarkGray
        if ($mod.Graphics) {
            Write-Host '             Performance: ' -NoNewline -ForegroundColor Gray
            Write-Host ("{0,-13}" -f $mod.Tier) -NoNewline -ForegroundColor (Get-TierColor $mod.Tier)
            Write-Host $mod.Cost -ForegroundColor Gray
        }
        foreach ($note in $mod.Notes) { Write-Host "             $note" -ForegroundColor DarkGray }
    }
    Write-Host ''
    Write-Host '  Type numbers to tick / untick (e.g. "3 5"), A = tick all, N = untick all, I = install, Q = quit' -ForegroundColor Cyan
}

# The newest version of a mod for this SPT version, from the Forge API
function Get-ForgeVersion($mod) {
    $query = 'per_page=50&sort=-version'
    if ($SptVersion) { $query += '&filter%5Bspt_version%5D=' + [uri]::EscapeDataString($SptVersion) }
    $response = Invoke-RestMethod -Uri "$ForgeApi/mod/$($mod.ForgeId)/versions?$query" -Headers @{ Accept = 'application/json' } -UserAgent $UserAgent -UseBasicParsing
    $versions = @($response.data)
    if ($versions.Count -eq 0) { return $null }
    return $versions | Sort-Object -Descending -Property @{ Expression = { ConvertTo-VersionSortKey $_.version } } | Select-Object -First 1
}

# "2.10.0-beta" sorts above "2.9.1" and below "2.10.0"
function ConvertTo-VersionSortKey([string]$version) {
    $core = ($version -split '[-+]')[0]
    $numbers = @($core.Split('.') | ForEach-Object { $digits = $_ -replace '\D', ''; if ($digits) { [int64]$digits } else { 0 } })
    while ($numbers.Count -lt 3) { $numbers += 0 }
    $isRelease = if ($version -match '-') { 0 } else { 1 }
    return '{0:D9}.{1:D9}.{2:D9}.{3}' -f $numbers[0], $numbers[1], $numbers[2], $isRelease
}

# The folder inside an unpacked archive that holds BepInEx / SPT_Runtime (an archive may wrap them in one more folder)
function Get-PayloadRoot([string]$unpackedFolder) {
    $current = $unpackedFolder
    for ($depth = 0; $depth -lt 3; $depth++) {
        $hasRootFolder = @(Get-ChildItem $current -Directory | Where-Object { $SptRootFolders -contains $_.Name -or $_.Name -match 'fika' }).Count -gt 0
        if ($hasRootFolder) { return $current }
        $subFolders = @(Get-ChildItem $current -Directory)
        if ($subFolders.Count -ne 1) { break }
        $current = $subFolders[0].FullName
    }
    return $null
}

function Copy-FolderInto([string]$source, [string]$destination) {
    $null = robocopy $source $destination /E /IS /IT /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
    if ($LASTEXITCODE -ge 8) { throw "copying into $destination failed (robocopy code $LASTEXITCODE). Is the game or a file in that folder open?" }
}

function Install-Mod($mod) {
    Write-Host ''
    Write-Host " $($mod.Name)" -ForegroundColor White
    $version = Get-ForgeVersion $mod
    if (-not $version) {
        Write-Host "   No version of $($mod.Name) on the Forge supports SPT $SptVersion. Skipped." -ForegroundColor Yellow
        return 'skipped'
    }
    $sizeText = if (-not $version.content_length) { 'unknown size' }
                elseif ($version.content_length -lt 1MB) { '{0:N0} KB' -f ($version.content_length / 1KB) }
                else { '{0:N1} MB' -f ($version.content_length / 1MB) }
    Write-Host "   Downloading $($version.version) ($sizeText) from the Forge..."
    $archivePath = Join-Path $TempFolder "$($mod.Folder).zip"
    Invoke-WebRequest -Uri $version.link -OutFile $archivePath -UserAgent $UserAgent -UseBasicParsing
    $downloadedSize = (Get-Item $archivePath).Length
    if ($version.content_length -and $downloadedSize -ne [int64]$version.content_length) {
        throw "the download is $downloadedSize bytes, the Forge lists $($version.content_length). Try again later."
    }

    $unpackedFolder = Join-Path $TempFolder $mod.Folder
    Expand-Archive -Path $archivePath -DestinationPath $unpackedFolder -Force
    $payloadRoot = Get-PayloadRoot $unpackedFolder
    if (-not $payloadRoot) { throw 'the archive has no BepInEx folder in it. Install it by hand from its Forge page.' }

    foreach ($folder in Get-ChildItem $payloadRoot -Directory) {
        if ($folder.Name -match 'fika') {
            if ($FikaInstalled) {
                $fikaPayload = Get-PayloadRoot $folder.FullName
                if ($fikaPayload) {
                    foreach ($fikaFolder in Get-ChildItem $fikaPayload -Directory | Where-Object { $SptRootFolders -contains $_.Name }) {
                        Copy-FolderInto $fikaFolder.FullName (Join-Path $SptRoot $fikaFolder.Name)
                    }
                    Write-Host '   FIKA sync part installed.' -ForegroundColor DarkGray
                }
            }
            else {
                Write-Host '   FIKA isn''t installed: its FIKA sync part was left out (run this again after adding FIKA).' -ForegroundColor DarkGray
            }
        }
        elseif ($SptRootFolders -contains $folder.Name) {
            Copy-FolderInto $folder.FullName (Join-Path $SptRoot $folder.Name)
        }
    }
    Write-Host "   Installed $($mod.Name) $($version.version)." -ForegroundColor Green
    return $version.version
}

#----------------------------------------------------------------------------------------------------------------------------------

Write-Title "SPT-VR Installer $InstallerVersion"

if (-not (Test-Path (Join-Path $SptRoot 'EscapeFromTarkov.exe')) -or -not (Test-Path (Join-Path $SptRoot 'BepInEx\plugins\spt'))) {
    Write-Host ' This file has to be in your SPT folder, next to EscapeFromTarkov.exe (with SPT already installed there).' -ForegroundColor Red
    Write-Host " It's in: $SptRoot" -ForegroundColor Red
    return
}

$SptVersion = $null
try { $SptVersion = (Get-Item (Join-Path $SptRoot 'BepInEx\plugins\spt\spt-core.dll')).VersionInfo.FileVersion } catch { }
$FikaInstalled = Test-FikaInstalled

# (the game and the server hold mod files open; the launcher doesn't)
$runningGame = @(Get-Process -Name 'EscapeFromTarkov', 'SPT.Server' -ErrorAction SilentlyContinue)
while ($runningGame.Count -gt 0) {
    Write-Host ''
    Write-Host " Close the game and the SPT server first ($(($runningGame | ForEach-Object { $_.ProcessName } | Sort-Object -Unique) -join ', ') running)." -ForegroundColor Yellow
    $null = Read-Host ' Press Enter once they are closed'
    $runningGame = @(Get-Process -Name 'EscapeFromTarkov', 'SPT.Server' -ErrorAction SilentlyContinue)
}

$otherMods = Get-OtherMods
if ($otherMods.Count -gt 0) {
    Write-Host ''
    Write-Host ' WARNING: this SPT install already has other mods in it:' -ForegroundColor Yellow
    $otherMods | Select-Object -First 15 | ForEach-Object { Write-Host "   $_" -ForegroundColor Yellow }
    if ($otherMods.Count -gt 15) { Write-Host "   ...and $($otherMods.Count - 15) more" -ForegroundColor Yellow }
    Write-Host ''
    Write-Host ' SPT-VR changes a lot of the game, and other mods can conflict with it in ways that are hard to track down.' -ForegroundColor Yellow
    Write-Host ' Recommended: start with a clean SPT install, get SPT-VR working, then add other mods one at a time.' -ForegroundColor Yellow
    Write-Host ''
    if (-not (Read-YesNo 'Continue with this install anyway?')) { return }
}

while ($true) {
    Show-Menu
    $choice = (Read-Host ' Choice').Trim()
    if ($choice -match '^[qQ]') { return }
    if ($choice -match '^[aA]$') { $Mods | ForEach-Object { $_.Selected = $true }; continue }
    if ($choice -match '^[nN]$') { $Mods | ForEach-Object { $_.Selected = $false }; continue }
    if ($choice -match '^[iI]$') {
        $chosen = @($Mods | Where-Object { $_.Selected })
        if ($chosen.Count -eq 0) { continue }
        Write-Host ''
        Write-Host " To install: $(($chosen | ForEach-Object { $_.Name }) -join ', ')"
        Write-Host ' They are downloaded from sp-mod.com (The Forge), which sends you on to each file on GitHub. The newest version'
        Write-Host ' for your SPT version is used. Files you already have for these mods are replaced; your settings are kept.'
        if (Read-YesNo 'Download and install them now?') { break }
        continue
    }
    foreach ($token in ($choice -split '[\s,]+' | Where-Object { $_ -match '^\d+$' })) {
        $number = [int]$token
        if ($number -ge 1 -and $number -le $Mods.Count) { $Mods[$number - 1].Selected = -not $Mods[$number - 1].Selected }
    }
}

if (Test-Path $TempFolder) { Remove-Item $TempFolder -Recurse -Force }
$null = New-Item -ItemType Directory -Path $TempFolder

$results = @()
foreach ($mod in @($Mods | Where-Object { $_.Selected })) {
    try { $outcome = Install-Mod $mod }
    catch {
        Write-Host "   Failed: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "   You can install it by hand from https://sp-mod.com/mod/$($mod.ForgeId)" -ForegroundColor Red
        $outcome = 'failed'
    }
    $results += [pscustomobject]@{ Name = $mod.Name; Outcome = $outcome }
}

try { Remove-Item $TempFolder -Recurse -Force } catch { Write-Host " Couldn't remove $TempFolder - delete it by hand." -ForegroundColor Yellow }

Write-Title 'Done'
foreach ($result in $results) {
    $color = switch ($result.Outcome) { 'failed' { 'Red' } 'skipped' { 'Yellow' } default { 'Green' } }
    $text = if ($result.Outcome -in @('failed', 'skipped')) { $result.Outcome } else { "installed $($result.Outcome)" }
    Write-Host ("  {0,-12} {1}" -f $result.Name, $text) -ForegroundColor $color
}
if (@($results | Where-Object { $_.Name -eq 'SPT-VR' -and $_.Outcome -notin @('failed', 'skipped') }).Count -gt 0) {
    Write-Host ''
    Write-Host ' Next: start SteamVR (or your headset''s OpenXR runtime), then launch SPT through the SPT launcher.'
    Write-Host ' The controls are in BepInEx\plugins\sptvr\SPT-VR-Controls.html.'
}
Write-Host ' To remove a mod later, delete its folder in BepInEx\plugins (FogSix also has SPT_Runtime\user\mods\DynamicFog).'
