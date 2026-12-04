# Quadrillion Co-op installer (Windows).
#
#   Install / repair:  irm https://raw.githubusercontent.com/ZeldoKavira/QuadrillionCoop/main/install/install.ps1 | iex
#   Uninstall:         & ([scriptblock]::Create((irm https://raw.githubusercontent.com/ZeldoKavira/QuadrillionCoop/main/install/install.ps1))) -Uninstall
#
# Finds the game through Steam, downloads the latest release (BepInEx + the co-op mod + its auto-updater) and unpacks it
# into the game folder. After that the mod keeps itself up to date from inside the game.
param([switch]$Uninstall, [string]$GameDir)

$ErrorActionPreference = 'Stop'
$AppId = 5152560
$Repo = 'ZeldoKavira/QuadrillionCoop'
$ZipUrl = "https://github.com/$Repo/releases/latest/download/QCoop-full.zip"

function Find-Game {
    $steam = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { $steam = 'C:\Program Files (x86)\Steam' }
    $libraries = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libraries += $m.Groups[1].Value -replace '\\\\', '\' }
    }
    foreach ($lib in $libraries | Select-Object -Unique) {
        $acf = Join-Path $lib "steamapps\appmanifest_$AppId.acf"
        if (Test-Path $acf) {
            $dir = [regex]::Match((Get-Content $acf -Raw), '"installdir"\s+"([^"]+)"').Groups[1].Value
            $path = Join-Path $lib "steamapps\common\$dir"
            if (Test-Path (Join-Path $path 'Quadrillion_Carrots.exe')) { return $path }
        }
    }
    return $null
}

if (-not $GameDir) { $GameDir = Find-Game }
while (-not $GameDir -or -not (Test-Path (Join-Path $GameDir 'Quadrillion_Carrots.exe'))) {
    $GameDir = Read-Host 'Could not find Quadrillion Carrots. Paste the game folder (Steam > right-click the game > Manage > Browse local files)'
}
Write-Host "Game folder: $GameDir"

while (Get-Process -Name 'Quadrillion_Carrots' -ErrorAction SilentlyContinue) {
    Read-Host 'Please close Quadrillion Carrots, then press Enter'
}

if ($Uninstall) {
    foreach ($item in 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'dotnet', 'BepInEx') {
        $p = Join-Path $GameDir $item
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }
    Write-Host 'Quadrillion Co-op removed. Your saves were not touched.' -ForegroundColor Green
    return
}

$zip = Join-Path $env:TEMP 'QCoop-full.zip'
Write-Host 'Downloading the latest Quadrillion Co-op...'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Invoke-WebRequest -Uri $ZipUrl -OutFile $zip -UseBasicParsing
Write-Host 'Installing...'
Expand-Archive -Path $zip -DestinationPath $GameDir -Force
Remove-Item $zip -Force

Write-Host ''
Write-Host 'Quadrillion Co-op is installed.' -ForegroundColor Green
Write-Host ' - Start the game from Steam. The first start takes about a minute longer (one-time setup).'
Write-Host ' - In game, press F8 for the co-op window: one player loads their world and clicks Host,'
Write-Host '   the other picks that game from the list (same network) and clicks Join.'
Write-Host ' - Allow the game through Windows Firewall if asked.'
Write-Host ' - Updates install themselves while the game runs.'
