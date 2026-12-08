# Builds the Race Engineer app into dist\RaceEngineer: one folder with everything inside.
# The user of that folder needs no .NET, only Claude Code and an ElevenLabs key.
#
#   .\build.ps1            build
#   .\build.ps1 -Zip       build and make dist\RaceEngineer-win-x64.zip
#
# Needs on the build machine: the .NET 11 SDK.
param([switch]$Zip, [string]$Version)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$out = Join-Path $root "dist\RaceEngineer"

# The window is a self-contained WinUI 3 app; the coach engine (engine\) is a library inside it.
# Claude Code itself is not packed in (it is 380 MB and the user installs it once from the app).
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
#    (`dotnet build`, not `publish`: publish leaves out the compiled XAML of an unpackaged WinUI app)
$ver = @()
if ($Version) { $ver += "-p:Version=$Version" }
dotnet build (Join-Path $root "app\RaceEngineer.csproj") -c Release -o $out -nologo -v q @ver
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
Get-ChildItem $out -Filter *.pdb | Remove-Item

if ($Zip) {
    $zipPath = Join-Path $root "dist\RaceEngineer-win-x64.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath }
    Compress-Archive -Path $out -DestinationPath $zipPath
    Write-Host "Zip: $zipPath"
}
$size = "{0:N0} MB" -f ((Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "Built $out ($size). Run RaceEngineer.exe."
