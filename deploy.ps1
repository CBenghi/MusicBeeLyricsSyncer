$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "Building mb_LyricsSyncer (Release)..."
dotnet build "$root\mb_LyricsSyncer.csproj" -c Release

Write-Host "Running unit tests..."
dotnet run --project "$root\tests\LrcSyncTests.csproj" -c Release

$storePlugins = "$env:LOCALAPPDATA\Packages\50072StevenMayall.MusicBee_kcr266et74avj\LocalCache\Roaming\MusicBee\Plugins"
$roamingPlugins = "$env:APPDATA\MusicBee\Plugins"
$destDir = if (Test-Path (Split-Path $storePlugins)) { $storePlugins } else { $roamingPlugins }

New-Item -ItemType Directory -Force -Path $destDir | Out-Null
$dest = Join-Path $destDir "mb_LyricsSyncer.dll"

try {
    Copy-Item "$root\bin\Release\net48\mb_LyricsSyncer.dll" $dest -Force
    Write-Host "Deployed to $dest"
} catch {
    Write-Warning "Could not overwrite $dest (is MusicBee running?). Close MusicBee and re-run deploy.ps1."
    exit 1
}
