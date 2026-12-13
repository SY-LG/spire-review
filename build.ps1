param(
    [string]$GameDir = 'D:\Programs\Steam\steamapps\common\Slay the Spire 2',
    [switch]$NoDeploy
)
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$env:DOTNET_CLI_HOME = Join-Path $workspace 'tools/dotnet-home'
$dotnet = Join-Path $workspace 'tools/dotnet/dotnet.exe'
if (!(Test-Path $dotnet)) { $dotnet = 'dotnet' }

& $dotnet run --project "$PSScriptRoot/Tools/PublicReference" -c Release -- "$GameDir/data_sts2_windows_x86_64/sts2.dll" "$PSScriptRoot/Mod/obj/ref-game/sts2.dll"
if ($LASTEXITCODE) { throw 'Build reference generation failed' }

& $dotnet run --project "$PSScriptRoot/Tests/PatchTest.csproj" -c Release "-p:GameDir=$GameDir" -- "$GameDir/data_sts2_windows_x86_64"
if ($LASTEXITCODE) { throw 'v0.115.0 hook validation failed' }

& python -m unittest discover -s "$PSScriptRoot/Tests" -p 'test_*.py'
if ($LASTEXITCODE) { throw 'Python unit tests failed' }

$oldDist = Join-Path $PSScriptRoot 'dist/SpireReviewRecorder'
if (Test-Path $oldDist) { Remove-Item -Recurse -Force $oldDist }

$dist = Join-Path $PSScriptRoot 'dist/SpireReview'
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force $dist | Out-Null

@{
    python       = (Get-Command python).Source
    resolver     = (Join-Path $PSScriptRoot 'Analyzer/history_reports.py')
    combatReplay = (Join-Path $PSScriptRoot 'Analyzer/combat_replay.py')
    models       = (Join-Path $workspace 'pts/v22')
    gameDir      = $GameDir
} | ConvertTo-Json | Set-Content -Encoding utf8 "$dist/history-local.json"

Copy-Item "$PSScriptRoot/Mod/bin/Release/net9.0/SpireReview.dll", "$PSScriptRoot/Mod/SpireReview.json" -Destination $dist
New-Item -ItemType Directory -Force "$dist/vocab" | Out-Null
Copy-Item "$PSScriptRoot/vendor/spire-advisor/vocab/vocab.json", "$PSScriptRoot/vendor/spire-advisor/vocab/catalog.json" -Force -Destination "$dist/vocab"
Copy-Item "$PSScriptRoot/vendor/spire-advisor/LICENSE" -Destination "$dist/LICENSE-SpireAdvisor.txt"

if (-not $NoDeploy) {
    $running = Get-Process -Name 'SlayTheSpire2' -ErrorAction SilentlyContinue
    if ($running) {
        Write-Warning "Slay the Spire 2 is currently running; skipped deploying to $GameDir\mods\SpireReview. Close the game and re-run .\build.ps1 to install."
    } else {
        try {
            $modsDir = Join-Path $GameDir 'mods'
            $oldInstall = Join-Path $modsDir 'SpireReviewRecorder'
            if (Test-Path $oldInstall) {
                Remove-Item -Recurse -Force $oldInstall
                Write-Host "Removed legacy mod directory: $oldInstall"
            }
            $target = Join-Path $modsDir 'SpireReview'
            if (Test-Path $target) { Remove-Item -Recurse -Force $target }
            Copy-Item -Recurse -Force $dist $target
            Write-Host "Deployed SpireReview to: $target"
        } catch {
            Write-Warning "Failed to deploy SpireReview to game mods directory (files may be locked): $($_.Exception.Message)"
        }
    }
}
