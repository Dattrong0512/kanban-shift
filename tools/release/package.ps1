# Builds the release artifacts exactly as the release workflow does (D31):
#   dist/kanban-shift-<v>-win-x64.exe   portable single-file exe (the npm launcher downloads this)
#   dist/kanban-shift-<v>-win-x64.zip   exe + LICENSE + THIRD_PARTY_NOTICES.md + INSTALL.md
#   dist/SHA256SUMS.txt                 checksums of both
# Usage: pwsh tools/release/package.ps1 -Version 0.1.0 [-OutDir dist] [-SkipPublish]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$OutDir = 'dist',
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')
{
    throw "Bad version '$Version' (expected 1.2.3 or 1.2.3-rc.1)"
}

if ([string]::IsNullOrWhiteSpace($OutDir) -or $OutDir -match '[*?]')
{
    throw "Invalid OutDir '$OutDir'"
}

$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$rootPath = [IO.Path]::GetFullPath($root.Path).TrimEnd('\', '/')
$rootPrefix = $rootPath + [IO.Path]::DirectorySeparatorChar

$candidateOutDir = if ([IO.Path]::IsPathRooted($OutDir))
{
    $OutDir
}
else
{
    Join-Path $rootPath $OutDir
}

$resolvedOutDir = [IO.Path]::GetFullPath($candidateOutDir).TrimEnd('\', '/')
if (-not $resolvedOutDir.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase))
{
    throw "Refusing to use OutDir '$OutDir' (resolved to '$resolvedOutDir'): must be strictly inside repository root '$rootPath'."
}

$relativeOutDir = $resolvedOutDir.Substring($rootPrefix.Length)
$topSegment = ($relativeOutDir -split '[\\/]', 2)[0]
$protectedSegments = @('.git', '.github', 'src', 'web', 'tests', 'docs', 'tools', 'packaging')
if ($protectedSegments -contains $topSegment.ToLowerInvariant())
{
    throw "Refusing to use OutDir '$OutDir': '$topSegment' is a protected repository directory."
}

$publishFullPath = [IO.Path]::GetFullPath((Join-Path $rootPath 'out/publish')).TrimEnd('\', '/')
if ($resolvedOutDir.Equals($publishFullPath, [StringComparison]::OrdinalIgnoreCase) -or
    $publishFullPath.StartsWith($resolvedOutDir + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase))
{
    throw "Refusing to use OutDir '$OutDir': overlaps with publish directory '$publishFullPath'."
}

if ((Test-Path -LiteralPath $resolvedOutDir) -and
    ((Get-Item -LiteralPath $resolvedOutDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint))
{
    throw "Refusing to use OutDir '$OutDir': reparse points are not allowed."
}

Push-Location $root
try
{
    $publish = 'out/publish'
    if (-not $SkipPublish)
    {
        if (Test-Path -LiteralPath $publish)
        {
            Remove-Item -LiteralPath $publish -Recurse -Force
        }

        dotnet publish src/KanbanShift/KanbanShift.csproj -c Release -o $publish -p:Version=$Version
        if ($LASTEXITCODE -ne 0)
        {
            throw 'dotnet publish failed'
        }
    }

    # D31: the publish folder holds exactly one file.
    $files = @(Get-ChildItem -LiteralPath $publish -File)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'kanban-shift.exe')
    {
        throw "Expected only kanban-shift.exe in $publish, found: $($files.Name -join ', ')"
    }

    $reported = (& "$publish/kanban-shift.exe" --version | Out-String).Trim()
    if ($reported -ne $Version)
    {
        throw "kanban-shift.exe --version printed '$reported', expected '$Version'"
    }

    if (Test-Path -LiteralPath $resolvedOutDir)
    {
        Remove-Item -LiteralPath $resolvedOutDir -Recurse -Force
    }

    New-Item -ItemType Directory -Path $resolvedOutDir | Out-Null
    $name = "kanban-shift-$Version-win-x64"
    Copy-Item -LiteralPath "$publish/kanban-shift.exe" -Destination (Join-Path $resolvedOutDir "$name.exe")

    $staging = Join-Path 'out' $name
    if (Test-Path -LiteralPath $staging)
    {
        Remove-Item -LiteralPath $staging -Recurse -Force
    }

    New-Item -ItemType Directory -Path $staging | Out-Null
    Copy-Item -LiteralPath "$publish/kanban-shift.exe" -Destination $staging
    Copy-Item -LiteralPath 'LICENSE', 'THIRD_PARTY_NOTICES.md' -Destination $staging
    Copy-Item -LiteralPath 'docs/release/INSTALL.md' -Destination $staging
    Compress-Archive -Path "$staging/*" -DestinationPath (Join-Path $resolvedOutDir "$name.zip") -CompressionLevel Optimal

    $sums = foreach ($file in @("$name.exe", "$name.zip"))
    {
        $hash = (Get-FileHash -LiteralPath (Join-Path $resolvedOutDir $file) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $file"
    }

    # LF line endings and plain ASCII, so `sha256sum -c` (Git Bash, Linux) and Get-FileHash both work.
    $sumsPath = Join-Path $resolvedOutDir 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($sumsPath, (($sums -join "`n") + "`n"), [Text.Encoding]::ASCII)
    $sums | ForEach-Object { Write-Host $_ }
    Get-ChildItem -LiteralPath $resolvedOutDir | ForEach-Object { Write-Host ("{0,-40} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
}
finally
{
    Pop-Location
}
