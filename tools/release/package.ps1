# Builds the KanbanShift Desktop installers for the system it runs on, exactly as the release workflow does (D31, D41).
#   Windows: .artifacts/dist/kanban-shift-desktop-<v>-win-x64.exe, its .blockmap, latest.yml
#   macOS:   .artifacts/dist/kanban-shift-desktop-<v>-mac-<arch>.dmg and .zip, their .blockmap files, latest-mac.yml
# Usage: pwsh tools/release/package.ps1 -Version 0.13.0 [-Arch x64] [-Node @{ arm64 = '...'; x64 = '...' }]
# -Node gives the Node programs to ship, each from an official archive. Default: the one on PATH.
# Signing: electron-builder reads CSC_LINK, CSC_KEY_PASSWORD and, for the notarization, the APPLE_* variables.
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string[]]$Arch,
    [hashtable]$Node = @{}
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')
{
    throw "Bad version '$Version' (expected 1.2.3 or 1.2.3-rc.1)"
}

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$artifacts = Join-Path $root '.artifacts'
$dist = Join-Path $artifacts 'dist'
$windows = [IO.Path]::DirectorySeparatorChar -eq '\'
$exe = if ($windows) { '.exe' } else { '' }
if (-not $Arch)
{
    $Arch = if ($windows) { @('x64') } else { @('arm64', 'x64') }
}

function Invoke-In([string]$Directory, [string]$Program, [string[]]$Arguments)
{
    Push-Location (Join-Path $root $Directory)
    try
    {
        & $Program @Arguments
        if ($LASTEXITCODE -ne 0)
        {
            throw "$Program $($Arguments -join ' ') failed in $Directory (exit $LASTEXITCODE)"
        }
    }
    finally
    {
        Pop-Location
    }
}

# Only folders below .artifacts, and never through a link.
function Clear-Folder([string]$Path)
{
    foreach ($folder in $artifacts, $Path)
    {
        if ((Test-Path -LiteralPath $folder) -and ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))
        {
            throw "Refusing to clear '$Path': '$folder' is a link."
        }
    }

    if (Test-Path -LiteralPath $Path)
    {
        Remove-Item -LiteralPath $Path -Recurse -Force
    }
}

foreach ($folder in 'frontend', 'terminal-daemon', 'desktop')
{
    if (-not (Test-Path -LiteralPath (Join-Path $root "$folder/node_modules")))
    {
        Invoke-In $folder 'npm' @('ci', '--no-audit', '--no-fund')
    }
}

Invoke-In 'frontend' 'npm' @('run', 'build')

foreach ($target in $Arch)
{
    $rid = if ($windows) { "win-$target" } else { "osx-$target" }
    $publish = Join-Path $artifacts "publish/$rid"
    $daemon = Join-Path $artifacts "daemon/$rid"
    Clear-Folder $publish
    Invoke-In '.' 'dotnet' @('publish', 'backend/KanbanShift/KanbanShift.csproj', '-c', 'Release', '-o', $publish, "-p:KanbanShiftRid=$rid", "-p:Version=$Version", '-p:SkipWeb=true')

    # D31: the publish folder holds exactly one file.
    $files = @(Get-ChildItem -LiteralPath $publish -File)
    if ($files.Count -ne 1 -or $files[0].Name -ne "kanban-shift$exe")
    {
        throw "Expected only kanban-shift$exe in $publish, found: $($files.Name -join ', ')"
    }

    $reported = (& $files[0].FullName --version | Out-String).Trim()
    if ($reported -ne $Version)
    {
        throw "kanban-shift --version printed '$reported', expected '$Version'"
    }

    $program = if ($Node[$target]) { $Node[$target] } else { (Get-Command node -CommandType Application | Select-Object -First 1).Source }
    Invoke-In 'terminal-daemon' 'node' @('build.mjs', '--arch', $target, '--out', $daemon, '--version', $Version)
    $tools = Join-Path $artifacts "tools/$rid"
    Invoke-In 'desktop' 'node' @('scripts/prepare-tools.mjs', '--arch', $target, '--out', $tools)
    Invoke-In 'desktop' 'node' @('scripts/prepare-resources.mjs', '--arch', $target, '--backend', $publish, '--daemon', $daemon, '--tools', $tools, '--node', $program)
}

Clear-Folder $dist
Invoke-In 'desktop' 'npm' @('run', 'build')
$options = @('--no-install', 'electron-builder', '--publish', 'never', "-c.extraMetadata.version=$Version", "-c.directories.output=$dist")
$options += $Arch | ForEach-Object { "--$_" }
if (-not $windows -and -not $env:CSC_LINK)
{
    # Without a certificate a Mac on Apple silicon still needs a signature, or it calls the app damaged.
    $options += '-c.mac.identity=-'
}

Invoke-In 'desktop' 'npx' $options

$assets = @(Get-ChildItem -LiteralPath $dist -File | Where-Object { $_.Name -match '^kanban-shift-desktop-|^latest.*\.yml$' })
$latest = if ($windows) { 'latest.yml' } else { 'latest-mac.yml' }
if ($assets.Name -notcontains $latest)
{
    throw "electron-builder did not write $latest, so nothing could update to this version."
}

if ((Get-Content -Raw (Join-Path $dist $latest)) -notmatch '(?m)^\s+terminalProtocol: \d+')
{
    throw "$latest does not name the terminal protocol."
}

$assets | ForEach-Object { Write-Host ('{0,-60} {1,8:N1} MB' -f $_.Name, ($_.Length / 1MB)) }
