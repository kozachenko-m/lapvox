# Starts the race engineer. On a new PC it sets itself up first: Python packages, Claude login,
# ElevenLabs key. Extra arguments are passed through, e.g.:  .\start.ps1 --text
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$py = Join-Path $PSScriptRoot ".venv\Scripts\python.exe"
$data = if ($env:RACE_ENGINEER_HOME) { $env:RACE_ENGINEER_HOME } else { Join-Path ([Environment]::GetFolderPath("MyDocuments")) "RaceEngineer" }
New-Item -ItemType Directory -Force $data | Out-Null

# 1. Python environment and packages (first run, or after requirements.txt changed)
$stamp = Join-Path $PSScriptRoot ".venv\.requirements"
$want = (Get-FileHash (Join-Path $PSScriptRoot "requirements.txt")).Hash
if (-not (Test-Path $py)) {
    Write-Host "First run: creating the Python environment..."
    $base = $null
    foreach ($c in @(@("py", "-3"), @("python"), @("python3"))) {
        if (Get-Command $c[0] -ErrorAction SilentlyContinue) { $base = $c; break }
    }
    if (-not $base) {
        Write-Host "Python 3.12 or newer is needed. Install it with:  winget install Python.Python.3.12" -ForegroundColor Yellow
        exit 1
    }
    $rest = @($base | Select-Object -Skip 1) + @("-m", "venv", ".venv")
    & $base[0] @rest
}
if (-not (Test-Path $stamp) -or (Get-Content $stamp -ErrorAction SilentlyContinue) -ne $want) {
    Write-Host "Installing packages..."
    & $py -m pip install --quiet --disable-pip-version-check -r (Join-Path $PSScriptRoot "requirements.txt")
    if ($LASTEXITCODE -ne 0) { Write-Host "Package install failed." -ForegroundColor Red; exit 1 }
    Set-Content $stamp $want -Encoding ascii
}

# 2. Claude login (the CLI ships inside the SDK package)
$claude = Join-Path $PSScriptRoot ".venv\Lib\site-packages\claude_agent_sdk\_bundled\claude.exe"
if (Test-Path $claude) {
    $ErrorActionPreference = "Continue"
    $status = (& $claude auth status 2>$null) -join " "
    if ($LASTEXITCODE -ne 0 -or $status -match '"loggedIn"\s*:\s*false') {
        Write-Host "Log in to Claude (a browser window opens)..."
        & $claude auth login
    }
    $ErrorActionPreference = "Stop"
}

# 3. ElevenLabs key, kept outside the code folder
$envFile = Join-Path $data ".env"
$hasKey = $env:ELEVENLABS_API_KEY -or
    ((Test-Path $envFile) -and (Select-String -Path $envFile -Pattern '^ELEVENLABS_API_KEY=\S' -Quiet)) -or
    ((Test-Path ".env") -and (Select-String -Path ".env" -Pattern '^ELEVENLABS_API_KEY=\S' -Quiet))
if (-not $hasKey -and ($args -notcontains "--text") -and ($args -notcontains "--devices")) {
    Write-Host "An ElevenLabs API key is needed for the voice (Text to Speech + Speech to Text)."
    Write-Host "Create one at https://elevenlabs.io/app/settings/api-keys"
    $key = Read-Host "Paste the key"
    if (-not $key) { exit 1 }
    Set-Content $envFile "ELEVENLABS_API_KEY=$($key.Trim())" -Encoding ascii
    Write-Host "Saved to $envFile"
}

& $py -m bridge @args
