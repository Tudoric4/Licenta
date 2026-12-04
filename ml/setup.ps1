<#
.SYNOPSIS
    Creates or updates the Python environment of the ML server (ml\.venv).

.DESCRIPTION
    The desktop application starts the server with ml\.venv\Scripts\python.exe, so this script
    must run once before the first training, inspection or "Check ML environment".

    Steps:
      1. Creates ml\.venv with the newest supported Python found by the "py" launcher
         (3.13, then 3.12, then 3.11; never 3.14 or newer).
      2. Installs the pinned pip from requirements-pip.lock with --require-hashes.
      3. Installs requirements.lock (server and test dependencies) with --require-hashes.
      4. Installs the licenta_ml package itself, editable, without dependencies.
      5. Installs PyTorch with CUDA from requirements-torch.lock with --require-hashes
         (about 3 GB; skipped with -SkipTorch).
      6. Downloads the pretrained weights into ml\weights: the WideResNet50-2 backbone of the
         dataset evaluation and PatchCore (about 276 MB), the ResNet-34 encoder of U-Net++
         (about 87 MB) and the MiT-B0 encoder of SegFormer (about 14 MB), each from a pinned
         address, checking its SHA-256 (skipped with -SkipTorch or -SkipWeights; a file
         already there with the right hash is not downloaded again).
      7. Prints a short verification.

    Running it again updates the existing environment. Packages are downloaded only through pip
    and checked against the hashes in the lock files; the weights are checked against the hashes
    fixed in licenta_ml/models/pretrained.py.

.PARAMETER SkipTorch
    Does not install PyTorch. The server starts and answers; environment_check then reports
    torch_installed = false.

.PARAMETER SkipWeights
    Does not download any pretrained weights. The dataset evaluation then skips its diversity
    and estimate checks and says so, and training fails with weights_unavailable.

.PARAMETER Recreate
    Deletes ml\.venv first and builds it from scratch.

.EXAMPLE
    .\ml\setup.ps1                  # full installation, with PyTorch and CUDA

.EXAMPLE
    .\ml\setup.ps1 -SkipTorch       # server and tests only (fast)

.EXAMPLE
    .\ml\setup.ps1 -Recreate        # delete the environment and install everything again
#>
[CmdletBinding()]
param(
    [switch] $SkipTorch,
    [switch] $SkipWeights,
    [switch] $Recreate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$supportedVersions = @('3.13', '3.12', '3.11')
$torchIndex = 'https://download.pytorch.org/whl/cu132'

$mlDir = $PSScriptRoot
$venvDir = Join-Path $mlDir '.venv'
$venvPython = Join-Path $venvDir 'Scripts\python.exe'
$pipLockFile = Join-Path $mlDir 'requirements-pip.lock'
$lockFile = Join-Path $mlDir 'requirements.lock'
$torchLockFile = Join-Path $mlDir 'requirements-torch.lock'

# Runs a native command and stops on a non-zero exit code. A simple function (no param block),
# so that arguments such as -m or -I reach the command instead of being parsed by PowerShell.
# Python code passed with -c must not contain double quotes: Windows PowerShell 5.1 drops them.
function Invoke-Native {
    $filePath = $args[0]
    $arguments = @($args | Select-Object -Skip 1)
    & $filePath @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $filePath $($arguments -join ' ')"
    }
}

function Find-SupportedPython {
    $launcher = Get-Command py -ErrorAction SilentlyContinue
    if (-not $launcher) {
        throw 'The Python launcher (py.exe) was not found. Install Python 3.13, 3.12 or 3.11 from python.org.'
    }
    foreach ($version in $supportedVersions) {
        # The launcher writes to stderr and returns non-zero when the version is not installed;
        # in Windows PowerShell 5.1 that stderr output would otherwise become a terminating error.
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = & $launcher.Source "-$version" -c 'import sys; print(sys.executable)' 2>$null
            $code = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previous
        }
        if ($code -eq 0 -and $output) {
            return [pscustomobject]@{ Version = $version; Launcher = $launcher.Source }
        }
    }
    throw 'No supported Python found (3.13, 3.12 or 3.11). Python 3.14 and newer are not supported yet.'
}

if (-not (Test-Path -LiteralPath $pipLockFile)) { throw "Missing $pipLockFile" }
if (-not (Test-Path -LiteralPath $lockFile)) { throw "Missing $lockFile" }
if (-not $SkipTorch -and -not (Test-Path -LiteralPath $torchLockFile)) { throw "Missing $torchLockFile" }

if ($Recreate -and (Test-Path -LiteralPath $venvDir)) {
    Write-Host "Deleting $venvDir"
    Remove-Item -LiteralPath $venvDir -Recurse -Force
}

if (Test-Path -LiteralPath $venvPython) {
    $existing = & $venvPython -I -c 'import sys; print(''%d.%d'' % sys.version_info[:2])'
    if ($LASTEXITCODE -ne 0) { throw "The existing environment is broken; run again with -Recreate." }
    if ($supportedVersions -notcontains "$existing") {
        throw "The existing environment uses Python $existing, which is not supported; run again with -Recreate."
    }
    Write-Host "Updating the existing environment (Python $existing)."
}
else {
    $python = Find-SupportedPython
    Write-Host "Creating $venvDir with Python $($python.Version)."
    Invoke-Native $python.Launcher "-$($python.Version)" -m venv $venvDir
}

# -I: the current folder and PYTHON* variables must not influence pip.
Invoke-Native $venvPython -I -m pip install --disable-pip-version-check --require-hashes -r $pipLockFile
Invoke-Native $venvPython -I -m pip install --disable-pip-version-check --require-hashes -r $lockFile
# setuptools comes from the lock file, so the build needs no unverified download.
Invoke-Native $venvPython -I -m pip install --disable-pip-version-check --no-deps --no-build-isolation -e $mlDir

if ($SkipTorch) {
    Write-Host 'PyTorch skipped (-SkipTorch).'
}
else {
    Write-Host 'Installing PyTorch with CUDA (large download, may take several minutes).'
    Invoke-Native $venvPython -I -m pip install --disable-pip-version-check --require-hashes `
        --index-url https://pypi.org/simple --extra-index-url $torchIndex -r $torchLockFile
}

if ($SkipTorch -or $SkipWeights) {
    Write-Host 'Pretrained weights skipped.'
}
else {
    # The module downloads only from the addresses fixed in the code and refuses a file whose
    # size or SHA-256 differs; an existing, correct file is left alone.
    Invoke-Native $venvPython -I -m licenta_ml.tools.fetch_weights
}

Write-Host ''
Write-Host 'Verification:'
Invoke-Native $venvPython -I -c 'import sys; print(''python'', sys.version.split()[0])'
Invoke-Native $venvPython -I -c 'import licenta_ml; print(''licenta_ml'', licenta_ml.__version__)'
if (-not $SkipTorch) {
    Invoke-Native $venvPython -I -c 'import torch; print(''torch'', torch.__version__, ''cuda available:'', torch.cuda.is_available())'
}
Write-Host 'Done.'
