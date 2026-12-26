# Runs the local verification gate that AI agents and humans use before handing work back.
# Mirrors the CI checks that run on a developer machine. Exits non-zero on the first failure.
# Usage:
#   .\tools\verify.ps1              # frontend, desktop and backend (format, build, tests)
#   .\tools\verify.ps1 -Scope web   # frontend only (lint, typecheck, unit tests, build)
#   .\tools\verify.ps1 -Scope desktop   # terminal daemon and desktop window
#   .\tools\verify.ps1 -Scope dotnet
#   .\tools\verify.ps1 -E2E         # also run the tests in a browser and in the desktop window (KANBANSHIFT_E2E=1)
# Logs are written to .artifacts/verify/<step>.log.
param(
    [ValidateSet('all', 'web', 'desktop', 'dotnet')]
    [string]$Scope = 'all',
    [switch]$E2E
)

$ErrorActionPreference = 'Stop'

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$logDir = Join-Path $root '.artifacts\verify'
New-Item -ItemType Directory -Force $logDir | Out-Null

function Invoke-Step
{
    param(
        [string]$Name,
        [string]$Directory,
        [string]$Command
    )

    $log = Join-Path $logDir "$Name.log"
    $started = Get-Date
    Push-Location $Directory
    try
    {
        cmd /d /c "$Command > `"$log`" 2>&1"
        $code = $LASTEXITCODE
    }
    finally
    {
        Pop-Location
    }

    $seconds = [int]((Get-Date) - $started).TotalSeconds
    if ($code -ne 0)
    {
        Write-Host "FAIL $Name (exit $code, ${seconds}s) -> $log"
        Get-Content $log -Tail 40
        exit $code
    }

    Write-Host "ok   $Name (${seconds}s)"
}

# The tests in a browser or in a window only run with this variable.
function Invoke-TestStep([string]$Name, [string]$Directory, [string]$Command)
{
    if ($E2E)
    {
        $env:KANBANSHIFT_E2E = '1'
    }

    try
    {
        Invoke-Step $Name $Directory $Command
    }
    finally
    {
        Remove-Item Env:KANBANSHIFT_E2E -ErrorAction SilentlyContinue
    }
}

$web = Join-Path $root 'frontend'
$daemon = Join-Path $root 'terminal-daemon'
$desktop = Join-Path $root 'desktop'
$env:CI = 'true'

if ($Scope -in 'all', 'web')
{
    if (-not (Test-Path (Join-Path $web 'node_modules')))
    {
        Invoke-Step 'npm-ci' $web 'npm ci --no-audit --no-fund'
    }

    Invoke-Step 'lint' $web 'npm run lint'
    Invoke-Step 'typecheck' $web 'npm run typecheck'
    Invoke-Step 'web-test' $web 'npm test -- --run --maxWorkers=4'
    Invoke-Step 'web-build' $web 'npm run build'
}

# The backend tests need the daemon too.
if ($Scope -in 'all', 'desktop', 'dotnet')
{
    if (-not (Test-Path (Join-Path $daemon 'node_modules')))
    {
        Invoke-Step 'daemon-npm-ci' $daemon 'npm ci --no-audit --no-fund'
    }

    Invoke-Step 'daemon-build' $daemon 'npm run build'
}

if ($Scope -in 'all', 'desktop')
{
    if (-not (Test-Path (Join-Path $desktop 'node_modules')))
    {
        Invoke-Step 'desktop-npm-ci' $desktop 'npm ci --no-audit --no-fund'
    }

    Invoke-Step 'daemon-typecheck' $daemon 'npm run typecheck'
    Invoke-Step 'daemon-test' $daemon 'npm test'
    Invoke-Step 'desktop-typecheck' $desktop 'npm run typecheck'
    Invoke-Step 'desktop-test' $desktop 'npm test'
    if ($E2E)
    {
        Invoke-TestStep 'desktop-window' $desktop 'npm run test:e2e'
    }
}

if ($Scope -in 'all', 'dotnet')
{
    Invoke-Step 'format' $root 'dotnet format whitespace kanban-shift.slnx --verify-no-changes'
    Invoke-Step 'build' $root 'dotnet build kanban-shift.slnx -c Release'
    $env:KANBANSHIFT_TEST_DAEMON = Join-Path $daemon 'dist'
    Invoke-TestStep 'test' $root 'dotnet test --solution kanban-shift.slnx -c Release --no-build'
}

Remove-Item Env:CI, Env:KANBANSHIFT_TEST_DAEMON -ErrorAction SilentlyContinue
Write-Host 'verify: all steps passed'
