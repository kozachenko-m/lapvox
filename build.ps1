# Builds the LapVox app into dist\LapVox: one folder with everything inside.
# The user of that folder needs no .NET, only Claude Code and an ElevenLabs key.
#
#   .\build.ps1            build
#   .\build.ps1 -Msi       build and make the installer, dist\LapVox-Setup.msi
#
# Needs on the build machine: the .NET 11 SDK.
param([switch]$Msi, [string]$Version)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$out = Join-Path $root "dist\LapVox"

# The window is a self-contained WinUI 3 app; the coach engine (engine\) is a library inside it.
# Claude Code itself is not packed in (it is 380 MB and the user installs it once from the app).
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
#    (`dotnet build`, not `publish`: publish leaves out the compiled XAML of an unpackaged WinUI app)
$ver = @()
if ($Version) { $ver += "-p:Version=$Version" }
dotnet build (Join-Path $root "app\RaceEngineer.csproj") -c Release -o $out -nologo -v q @ver
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
Get-ChildItem $out -Filter *.pdb | Remove-Item

if ($Msi) {
    # the installer needs a version; without -Version it takes the one in the project file
    if (-not $Version) {
        $Version = ([xml](Get-Content (Join-Path $root "app\RaceEngineer.csproj"))).Project.PropertyGroup.Version | Select-Object -First 1
    }
    dotnet build (Join-Path $root "installer\LapVox.wixproj") -c Release -o (Join-Path $root "dist") -nologo -v q "-p:Version=$Version" "-p:AppDir=$out"
    if ($LASTEXITCODE -ne 0) { throw "the installer does not build" }
    Write-Host "Installer: $(Join-Path $root 'dist\LapVox-Setup.msi')"
}
$size = "{0:N0} MB" -f ((Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "Built $out ($size). Run LapVox.exe."
