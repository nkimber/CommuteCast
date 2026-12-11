param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$releaseRoot = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $projectRoot 'artifacts\release' }
$release = Join-Path $releaseRoot 'CommuteCast-win-x64'
$application = Join-Path $release 'app'
& dotnet publish (Join-Path $projectRoot 'src\CommuteCast.Desktop') -c Release -r win-x64 --self-contained true -o $application
if ($LASTEXITCODE -ne 0) { throw 'Portable publish failed.' }
& dotnet publish (Join-Path $projectRoot 'tools\CommuteCast.Maintenance') -c Release -r win-x64 --self-contained true -o $application
if ($LASTEXITCODE -ne 0) { throw 'Maintenance publish failed.' }
# The apphost embeds CommuteCast.Desktop.dll; a second inventoried entry-point name opens native setup.
Copy-Item -LiteralPath (Join-Path $application 'CommuteCast.Desktop.exe') -Destination (Join-Path $application 'CommuteCast.Setup.exe') -Force
$launcherOutput = if ($OutputDirectory) { Join-Path $releaseRoot 'launcher-build' } else { Join-Path $projectRoot 'artifacts\launcher-publish' }
& dotnet publish (Join-Path $projectRoot 'tools\CommuteCast.Launcher') -c Release -r win-x64 --self-contained true -o $launcherOutput
if ($LASTEXITCODE -ne 0) { throw 'Stable launcher publish failed.' }
Copy-Item -LiteralPath (Join-Path $launcherOutput 'CommuteCast.Launcher.exe') -Destination $application -Force
[System.IO.File]::WriteAllText((Join-Path $application 'windows-integration.json'), '{"formatVersion":1}')
New-Item -ItemType Directory -Force -Path (Join-Path $release 'scripts'), (Join-Path $release 'services'), (Join-Path $release 'documents') | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md'), (Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination $release
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Start-CommuteCast.ps1'), (Join-Path $projectRoot 'scripts\Provision-Speech.ps1') -Destination (Join-Path $release 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Register-CommuteCast-Worker.ps1') -Destination (Join-Path $release 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'services\compose.yaml') -Destination (Join-Path $release 'services')
$speechPackage = Join-Path $release 'services\speech'
New-Item -ItemType Directory -Force -Path $speechPackage | Out-Null
foreach ($speechFile in @('app.py', 'diagnostics.py', 'voice_library.py', 'Dockerfile', 'requirements.txt', 'requirements.lock.txt', 'model-sources.json', 'model-checksums.txt', 'test_voice_quality.py', 'test_voice_library.py', 'test_diagnostics.py', 'test_admission.py')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot "services\speech\$speechFile") -Destination $speechPackage -Force
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Provision-Dictation.ps1') -Destination (Join-Path $release 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Test-Dictation.ps1') -Destination (Join-Path $release 'scripts')
Copy-Item -LiteralPath (Join-Path $projectRoot 'documents\Local-Dictation.md'), (Join-Path $projectRoot 'documents\Remote-Queue.md') -Destination (Join-Path $release 'documents')
$dictationPackage = Join-Path $release 'services\whisper'
New-Item -ItemType Directory -Force -Path $dictationPackage | Out-Null
foreach ($dictationFile in @('app.py', 'Dockerfile', 'requirements.txt', 'requirements.lock.txt', 'test_app.py')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot "services\whisper\$dictationFile") -Destination $dictationPackage -Force
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'documents\Acceptance.md') -Destination (Join-Path $release 'documents')
Copy-Item -LiteralPath (Join-Path $projectRoot 'documents\Implementation-Decisions.md'), (Join-Path $projectRoot 'documents\Verification-Matrix.md') -Destination (Join-Path $release 'documents')
Copy-Item -LiteralPath (Join-Path $projectRoot 'documents/Automatic-Updates.md') -Destination (Join-Path $release 'documents')
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts/Enable-AutomaticUpdates.ps1') -Destination (Join-Path $release 'scripts')
& (Join-Path $application 'CommuteCast.Maintenance.exe') seal-package --package $release
if ($LASTEXITCODE -ne 0) { throw 'Release inventory or integrity verification failed.' }
Compress-Archive -Path (Join-Path $release '*') -DestinationPath (Join-Path $releaseRoot 'CommuteCast-win-x64.zip') -Force
Write-Host "Portable application: $application"
