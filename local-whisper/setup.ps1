# Installs the optional local Whisper engine (about 2 GB) into %LOCALAPPDATA%\STTpro\whisper-venv.
# STTpro uses it only when "Local Whisper (this PC)" is the speech-to-text provider, or when the
# cloud API key is rejected. The large-v3 model (about 3 GB) downloads on first use.
$ErrorActionPreference = 'Stop'
$venv = Join-Path $env:LOCALAPPDATA 'STTpro\whisper-venv'
$python = Join-Path $venv 'Scripts\python.exe'
if (-not (Test-Path $python)) {
    py -3.12 -m venv $venv
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the Python environment. Install Python 3.12 first.' }
}
& $python -m pip install --disable-pip-version-check -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'pip install failed.' }
Write-Host "Local Whisper installed in $venv"
