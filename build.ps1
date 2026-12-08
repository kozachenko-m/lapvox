# Builds the Race Engineer app into dist\RaceEngineer: one folder with everything inside.
# The user of that folder needs no Python and no .NET, only Claude Code and an ElevenLabs key.
#
#   .\build.ps1            build
#   .\build.ps1 -Zip       build and make dist\RaceEngineer-win-x64.zip
#
# Needs on the build machine: Python 3.15 and the .NET 11 SDK.
param([switch]$Zip, [string]$Version)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$out = Join-Path $root "dist\RaceEngineer"
$work = Join-Path $root "build"

# 1. Python environment with the coach's packages and PyInstaller
$py = Join-Path $root ".venv\Scripts\python.exe"
if (-not (Test-Path $py)) {
    if (Get-Command py -ErrorAction SilentlyContinue) { py -3 -m venv (Join-Path $root ".venv") }   # newest installed
    else { python -m venv (Join-Path $root ".venv") }
}
& $py -m pip install --quiet --disable-pip-version-check -r (Join-Path $root "requirements.txt") pyinstaller
if ($LASTEXITCODE -ne 0) { throw "pip install failed" }

# 2. The coach engine: the Python bridge frozen into engine\coach.exe.
#    Claude Code itself is not packed in (it is 380 MB and the user installs it once from the app).
& $py -m PyInstaller --noconfirm --clean --onedir --console --name coach `
    --distpath (Join-Path $work "engine-dist") --workpath (Join-Path $work "engine-work") --specpath $work `
    --add-data "$root\config.json;." --add-data "$root\engineer;engineer" `
    --exclude-module tkinter --log-level WARN (Join-Path $root "coach_main.py")
if ($LASTEXITCODE -ne 0) { throw "PyInstaller failed" }
# Extensions built for the stable ABI of Python 3.15 (cryptography is one) import python3t.dll. A normal
# Python resolves that name itself; PyInstaller does not ship it yet, so add the stable-ABI DLL by hand.
$base = & $py -c "import sys; print(sys.base_prefix)"
foreach ($name in "python3.dll", "python3t.dll") {
    Copy-Item (Join-Path $base "python3.dll") (Join-Path $work "engine-dist\coach\_internal\$name") -Force
}

# 3. The window: a self-contained WinUI 3 app
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
#    (`dotnet build`, not `publish`: publish leaves out the compiled XAML of an unpackaged WinUI app)
$ver = @()
if ($Version) { $ver += "-p:Version=$Version" }
dotnet build (Join-Path $root "app\RaceEngineer.csproj") -c Release -o $out -nologo -v q @ver
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }

# 4. Put the engine next to the window
Copy-Item (Join-Path $work "engine-dist\coach") (Join-Path $out "engine") -Recurse
Get-ChildItem $out -Filter *.pdb | Remove-Item

if ($Zip) {
    $zipPath = Join-Path $root "dist\RaceEngineer-win-x64.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath }
    Compress-Archive -Path $out -DestinationPath $zipPath
    Write-Host "Zip: $zipPath"
}
$size = "{0:N0} MB" -f ((Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB)
Write-Host "Built $out ($size). Run RaceEngineer.exe."
