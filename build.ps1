param([string]$GameDir = 'D:\Programs\Steam\steamapps\common\Slay the Spire 2')
$ErrorActionPreference = 'Stop'
$workspace = Split-Path $PSScriptRoot -Parent
$env:DOTNET_CLI_HOME = Join-Path $workspace 'tools/dotnet-home'
$dotnet = Join-Path $workspace 'tools/dotnet/dotnet.exe'
if (!(Test-Path $dotnet)) { $dotnet = 'dotnet' }
& $dotnet run --project "$PSScriptRoot/Tools/PublicReference" -c Release -- "$GameDir/data_sts2_windows_x86_64/sts2.dll" "$PSScriptRoot/Recorder/obj/ref-game/sts2.dll"
if ($LASTEXITCODE) { throw 'Build reference generation failed' }
& $dotnet run --project "$PSScriptRoot/Tests/PatchTest.csproj" -c Release "-p:GameDir=$GameDir" -- "$GameDir/data_sts2_windows_x86_64"
if ($LASTEXITCODE) { throw 'v114 hook validation failed' }
& python "$PSScriptRoot/Tests/test_timeline.py"
if ($LASTEXITCODE) { throw 'Timeline validation failed' }
$dist = Join-Path $PSScriptRoot 'dist/SpireReviewRecorder'
New-Item -ItemType Directory -Force $dist | Out-Null
@{ python = (Get-Command python).Source; resolver = (Join-Path $PSScriptRoot 'Analyzer/history_reports.py'); models = (Join-Path $workspace 'pts/v22') } | ConvertTo-Json | Set-Content -Encoding utf8 "$dist/history-local.json"
Copy-Item "$PSScriptRoot/Recorder/bin/Release/net9.0/SpireReviewRecorder.dll","$PSScriptRoot/Recorder/SpireReviewRecorder.json" -Destination $dist

New-Item -ItemType Directory -Force "$dist/vocab" | Out-Null
Copy-Item "$PSScriptRoot/vendor/spire-advisor/vocab/vocab.json","$PSScriptRoot/vendor/spire-advisor/vocab/catalog.json" -Force -Destination "$dist/vocab"
Copy-Item "$PSScriptRoot/vendor/spire-advisor/LICENSE" -Destination "$dist/LICENSE-SpireAdvisor.txt"
