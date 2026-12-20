# Builds the release artifacts exactly as the release workflow does (D31):
#   .artifacts/dist/kanban-shift-<v>-win-x64.exe   portable single-file exe (the npm launcher downloads this)
#   .artifacts/dist/kanban-shift-<v>-win-x64.zip   exe + LICENSE + THIRD_PARTY_NOTICES.md + INSTALL.md
#   .artifacts/dist/SHA256SUMS.txt                 checksums of both
# Usage: pwsh tools/release/package.ps1 -Version 0.1.0 [-OutDir .artifacts/dist] [-SkipPublish]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$OutDir = '.artifacts/dist',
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
$name = "kanban-shift-$Version-win-x64"

function Test-PathOverlaps
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$PathA,
        [Parameter(Mandatory = $true)]
        [string]$PathB
    )

    $sep = [IO.Path]::DirectorySeparatorChar
    return $PathA.Equals($PathB, [StringComparison]::OrdinalIgnoreCase) -or
        $PathA.StartsWith($PathB + $sep, [StringComparison]::OrdinalIgnoreCase) -or
        $PathB.StartsWith($PathA + $sep, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-SafeManagedDirectory
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$TargetPath,
        [Parameter(Mandatory = $true)]
        [string]$RootPath,
        [Parameter(Mandatory = $true)]
        [string]$Label
    )

    $prefix = $RootPath + [IO.Path]::DirectorySeparatorChar
    if (-not $TargetPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase))
    {
        throw "Refusing to use $Label (resolved to '$TargetPath'): must be strictly inside repository root '$RootPath'."
    }

    $relative = $TargetPath.Substring($prefix.Length)
    $segments = @($relative -split '[\\/]' | Where-Object { $_ -ne '' })
    $current = $RootPath
    foreach ($segment in $segments)
    {
        $current = Join-Path $current $segment
        if (-not (Test-Path -LiteralPath $current))
        {
            break
        }

        $item = Get-Item -LiteralPath $current -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
        {
            throw "Refusing to use ${Label}: reparse points are not allowed ('$current')."
        }

        if (-not $item.PSIsContainer)
        {
            throw "Refusing to use ${Label}: path '$current' exists as a file, not a directory."
        }
    }

    if (Test-Path -LiteralPath $TargetPath)
    {
        $queue = [System.Collections.Generic.Queue[string]]::new()
        $queue.Enqueue($TargetPath)
        while ($queue.Count -gt 0)
        {
            $dir = $queue.Dequeue()
            foreach ($child in @(Get-ChildItem -LiteralPath $dir -Force))
            {
                if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint)
                {
                    throw "Refusing to remove ${Label}: reparse points are not allowed ('$($child.FullName)')."
                }

                if ($child.PSIsContainer)
                {
                    $queue.Enqueue($child.FullName)
                }
            }
        }
    }
}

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

$artifactsFullPath = [IO.Path]::GetFullPath((Join-Path $rootPath '.artifacts')).TrimEnd('\', '/')
$publishFullPath = [IO.Path]::GetFullPath((Join-Path $artifactsFullPath 'publish')).TrimEnd('\', '/')
$stagingRootFullPath = [IO.Path]::GetFullPath((Join-Path $artifactsFullPath 'staging')).TrimEnd('\', '/')
$stagingFullPath = [IO.Path]::GetFullPath((Join-Path $stagingRootFullPath $name)).TrimEnd('\', '/')

if ($resolvedOutDir.Equals($artifactsFullPath, [StringComparison]::OrdinalIgnoreCase))
{
    throw "Refusing to use OutDir '$OutDir': '.artifacts' root is reserved for shared build, test, and staging outputs. Use a subdirectory such as '.artifacts/dist'."
}

if (Test-PathOverlaps -PathA $resolvedOutDir -PathB $publishFullPath)
{
    throw "Refusing to use OutDir '$OutDir': overlaps with publish directory '$publishFullPath'."
}

if (Test-PathOverlaps -PathA $resolvedOutDir -PathB $stagingRootFullPath)
{
    throw "Refusing to use OutDir '$OutDir': overlaps with staging directory '$stagingRootFullPath'."
}

Assert-SafeManagedDirectory -TargetPath $resolvedOutDir -RootPath $rootPath -Label "OutDir '$OutDir'"
Assert-SafeManagedDirectory -TargetPath $publishFullPath -RootPath $rootPath -Label "publish directory '.artifacts/publish'"
Assert-SafeManagedDirectory -TargetPath $stagingFullPath -RootPath $rootPath -Label "staging directory '.artifacts/staging/$name'"

Push-Location $root
try
{
    $publish = '.artifacts/publish'
    if (-not $SkipPublish)
    {
        if (Test-Path -LiteralPath $publishFullPath)
        {
            Assert-SafeManagedDirectory -TargetPath $publishFullPath -RootPath $rootPath -Label "publish directory '$publish'"
            Remove-Item -LiteralPath $publishFullPath -Recurse -Force
        }

        dotnet publish backend/KanbanShift/KanbanShift.csproj -c Release -o $publish -p:Version=$Version
        if ($LASTEXITCODE -ne 0)
        {
            throw 'dotnet publish failed'
        }
    }

    # D31: the publish folder holds exactly one file.
    $files = @(Get-ChildItem -LiteralPath $publishFullPath -File)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'kanban-shift.exe')
    {
        throw "Expected only kanban-shift.exe in $publish, found: $($files.Name -join ', ')"
    }

    $reported = (& "$publishFullPath/kanban-shift.exe" --version | Out-String).Trim()
    if ($reported -ne $Version)
    {
        throw "kanban-shift.exe --version printed '$reported', expected '$Version'"
    }

    if (Test-Path -LiteralPath $resolvedOutDir)
    {
        Assert-SafeManagedDirectory -TargetPath $resolvedOutDir -RootPath $rootPath -Label "OutDir '$OutDir'"
        Remove-Item -LiteralPath $resolvedOutDir -Recurse -Force
    }

    New-Item -ItemType Directory -Path $resolvedOutDir -Force | Out-Null
    Copy-Item -LiteralPath "$publishFullPath/kanban-shift.exe" -Destination (Join-Path $resolvedOutDir "$name.exe")

    if (Test-Path -LiteralPath $stagingFullPath)
    {
        Assert-SafeManagedDirectory -TargetPath $stagingFullPath -RootPath $rootPath -Label "staging directory '.artifacts/staging/$name'"
        Remove-Item -LiteralPath $stagingFullPath -Recurse -Force
    }

    New-Item -ItemType Directory -Path $stagingFullPath -Force | Out-Null
    Copy-Item -LiteralPath "$publishFullPath/kanban-shift.exe" -Destination $stagingFullPath
    Copy-Item -LiteralPath 'LICENSE', 'THIRD_PARTY_NOTICES.md' -Destination $stagingFullPath
    Copy-Item -LiteralPath 'docs/release/INSTALL.md' -Destination $stagingFullPath
    Compress-Archive -Path "$stagingFullPath/*" -DestinationPath (Join-Path $resolvedOutDir "$name.zip") -CompressionLevel Optimal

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
