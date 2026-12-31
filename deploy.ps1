$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "Building mb_LyricsSyncer (Release)..."
dotnet build "$root\mb_LyricsSyncer.csproj" -c Release

Write-Host "Building LyricsSyncer.WhisperWorker (Release x64)..."
dotnet build "$root\worker\LyricsSyncer.WhisperWorker.csproj" -c Release

Write-Host "Running unit tests..."
dotnet run --project "$root\tests\LrcSyncTests.csproj" -c Release

$storePlugins = "$env:LOCALAPPDATA\Packages\50072StevenMayall.MusicBee_kcr266et74avj\LocalCache\Roaming\MusicBee\Plugins"
$roamingPlugins = "$env:APPDATA\MusicBee\Plugins"
$destDir = if (Test-Path (Split-Path $storePlugins)) { $storePlugins } else { $roamingPlugins }

New-Item -ItemType Directory -Force -Path $destDir | Out-Null
$dest = Join-Path $destDir "mb_LyricsSyncer.dll"

try {
    Copy-Item "$root\bin\Release\net48\mb_LyricsSyncer.dll" $dest -Force
    Write-Host "Deployed plugin to $dest"
} catch {
    Write-Warning "Could not overwrite $dest (is MusicBee running?). Close MusicBee and re-run deploy.ps1."
    exit 1
}

$workerSrc = "$root\worker\bin\Release\net10.0-windows"
# Deploy worker to a non-MSIX-virtualized physical path so Store MusicBee can launch the .NET apphost cleanly.
$workerDst = Join-Path $env:USERPROFILE "AppData\Local\MusicBeeLyricsSyncer\worker"
New-Item -ItemType Directory -Force -Path $workerDst | Out-Null
Copy-Item "$workerSrc\*" $workerDst -Recurse -Force
Write-Host "Deployed Whisper worker to $workerDst"
