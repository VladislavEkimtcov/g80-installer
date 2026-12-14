$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = (Resolve-Path (Join-Path $ScriptDir "..")).Path
Set-Location $RepoRoot

$TmpBase = if ($env:TEMP) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }
$VenvDir = if ($env:G80_VENV_DIR) { $env:G80_VENV_DIR } else { Join-Path $TmpBase "g80venv" }

$PyCmd = $null
if ($env:PYTHON_BIN) {
    $PyCmd = $env:PYTHON_BIN
} elseif (Get-Command python -ErrorAction SilentlyContinue) {
    $PyCmd = (Get-Command python).Source
} elseif (Get-Command py -ErrorAction SilentlyContinue) {
    $PyCmd = "py"
} else {
    throw "Python 3.12 was not found on PATH."
}

$VenvPy = Join-Path $VenvDir "Scripts\python.exe"
if (-not (Test-Path $VenvPy)) {
    Write-Host "Creating virtualenv in $VenvDir"
    if ($PyCmd -eq "py") {
        & py -3.12 -m venv $VenvDir
    } else {
        & $PyCmd -m venv $VenvDir
    }
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

& $VenvPy -c "import PyInstaller" 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Installing PyInstaller into $VenvDir"
    & $VenvPy -m pip install --upgrade pip pyinstaller
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$Version = & $VenvPy -c "import re; from pathlib import Path; m = re.search(r'^__version__\s*=\s*\""([^\""]+)\""', Path('g80installer/__init__.py').read_text(), re.M); assert m; print(m.group(1))"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$Version = $Version.Trim()

Write-Host "Building G80 Apps Installer v$Version (Windows onedir)..."
if (Test-Path "dist") { Remove-Item -Recurse -Force "dist" }
if (Test-Path "build\g80installer") { Remove-Item -Recurse -Force "build\g80installer" }

& $VenvPy tools\make_app_icon.py --out-dir build\icons --no-icns
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $VenvPy -m PyInstaller --clean --noconfirm packaging\g80installer.spec
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$AppDir = "dist\G80 Apps"
$ExePath = Join-Path $AppDir "G80 Apps.exe"
if (-not (Test-Path $ExePath)) {
    throw "Expected executable was not created: $ExePath"
}

$ZipName = "G80-Apps-Installer-$Version-windows.zip"
$ZipPath = Join-Path "dist" $ZipName
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
Compress-Archive -Path $AppDir -DestinationPath $ZipPath -CompressionLevel Optimal

Write-Host "Build complete:"
Write-Host ("  App dir: {0}" -f (Resolve-Path $AppDir))
Write-Host ("  Zip:     {0} ({1:N0} bytes)" -f (Resolve-Path $ZipPath), (Get-Item $ZipPath).Length)
