# Prepare only the Python environment needed by the standalone tracker bench.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
. (Join-Path $PSScriptRoot 'setup-tools.ps1')

$repo = $script:EltsRepositoryRoot
$toolRoot = Join-Path $env:LOCALAPPDATA 'ELTS/Tools'
$environment = Join-Path $repo 'turret/tracker_bench/.venv'
$benchPython = Join-Path $environment 'Scripts/python.exe'
$manifest = Get-Content -LiteralPath (Join-Path $repo 'config/toolchain.json') -Raw | ConvertFrom-Json

try {
    if (-not (Test-EltsPython $benchPython $manifest)) {
        $python = Get-EltsSetupPythonPath $manifest $toolRoot
        if (-not $python) {
            Assert-EltsSetupManifest $manifest
            New-Item -ItemType Directory -Force $toolRoot | Out-Null
            try { $installationLock = [IO.File]::Open((Join-Path $toolRoot 'setup.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
            catch { throw 'Another ELTS setup is using the tools folder. Let it finish, then rerun the Tracker Bench.' }
            try {
                # Another launcher could have finished installing before the lock opened.
                $python = Get-EltsSetupPythonPath $manifest $toolRoot
                if (-not $python) {
                    Install-EltsSetupPython $manifest $toolRoot -RetryCommand 'START-ELTS-TRACKER-BENCH.cmd'
                    $python = Get-EltsSetupPythonPath $manifest $toolRoot
                }
            } finally { $installationLock.Dispose() }
            if (-not $python) { throw 'Python is unavailable after setup.' }
        }
        Write-Host 'Preparing the Tracker Bench Python environment...'
        & $python -m venv $environment
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the Tracker Bench Python environment.' }
    }

    & $benchPython -c "import importlib.metadata as m, sys; sys.exit(0 if any(d.version == '3.5' for d in m.distributions(name='pyserial')) else 1)"
    if ($LASTEXITCODE -ne 0) {
        & $benchPython -m pip install --disable-pip-version-check --only-binary=:all: pyserial==3.5
        if ($LASTEXITCODE -ne 0) { throw 'Could not install pySerial. Check internet access and rerun the Tracker Bench.' }
    }

    Push-Location -LiteralPath $repo
    try { & $benchPython -B -m turret.tracker_bench.bench @args; $benchExit = $LASTEXITCODE }
    finally { Pop-Location }
    exit $benchExit
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
