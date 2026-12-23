# Removes ignored/untracked build, test, and release artifacts inside this repository.
# Never deletes any git-tracked file (`git ls-files -- <path>` must be empty before removal).
# Leaves other checkouts inside this repository (git worktrees) alone.
# Usage:
#   .\tools\clean.ps1                 # removes .artifacts/, bin/, obj/, legacy output dirs, stale FakeAgents dirs
#   .\tools\clean.ps1 -NodeModules    # also removes node_modules/ directories
#   .\tools\clean.ps1 -WhatIf         # shows what would be removed without deleting anything
param(
    [switch]$NodeModules,
    [switch]$WhatIf
)

$ErrorActionPreference = 'Stop'

$scriptRepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\', '/')
$gitTopLevelRaw = (& git -C $scriptRepoRoot rev-parse --show-toplevel 2>$null | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($gitTopLevelRaw))
{
    throw "Unable to resolve git repository root from '$scriptRepoRoot'."
}

$rootPath = [IO.Path]::GetFullPath($gitTopLevelRaw).TrimEnd('\', '/')
if (-not $rootPath.Equals($scriptRepoRoot, [StringComparison]::OrdinalIgnoreCase))
{
    throw "Refusing to clean: script parent '$scriptRepoRoot' does not match git root '$rootPath'."
}

$rootPrefix = $rootPath + [IO.Path]::DirectorySeparatorChar

function Get-RepoRelativePath
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$FullPath
    )

    $normalized = [IO.Path]::GetFullPath($FullPath).TrimEnd('\', '/')
    if (-not $normalized.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase))
    {
        throw "Refusing to touch path outside repository root: '$normalized'."
    }

    $rel = $normalized.Substring($rootPrefix.Length).Replace('\', '/')
    if ([string]::IsNullOrWhiteSpace($rel) -or $rel -eq '.git' -or $rel.StartsWith('.git/', [StringComparison]::OrdinalIgnoreCase))
    {
        throw "Refusing to touch protected path: '$rel'."
    }

    return $rel
}

function Test-HasReparsePointInPath
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$FullPath
    )

    $rel = Get-RepoRelativePath -FullPath $FullPath
    $segments = @($rel -split '/' | Where-Object { $_ -ne '' })
    $current = $rootPath
    foreach ($segment in $segments)
    {
        $current = Join-Path $current $segment
        if (-not (Test-Path -LiteralPath $current))
        {
            return $false
        }

        $item = Get-Item -LiteralPath $current -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
        {
            return $true
        }
    }

    return $false
}

function Test-ContainsReparsePoint
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$FullPath
    )

    $item = Get-Item -LiteralPath $FullPath -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
    {
        return $true
    }

    if (-not $item.PSIsContainer)
    {
        return $false
    }

    $queue = [System.Collections.Generic.Queue[string]]::new()
    $queue.Enqueue($FullPath)
    while ($queue.Count -gt 0)
    {
        $dir = $queue.Dequeue()
        foreach ($child in @(Get-ChildItem -LiteralPath $dir -Force -ErrorAction Stop))
        {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint)
            {
                return $true
            }

            if ($child.PSIsContainer)
            {
                $queue.Enqueue($child.FullName)
            }
        }
    }

    return $false
}

function Test-HasTrackedGitFiles
{
    param(
        [Parameter(Mandatory = $true)]
        [string]$RelativePath
    )

    $tracked = @(& git -C $rootPath ls-files -- $RelativePath)
    if ($LASTEXITCODE -ne 0)
    {
        throw "git ls-files failed for '$RelativePath' (exit code $LASTEXITCODE). Refusing to delete."
    }

    return $tracked.Count -gt 0
}

$candidates = [System.Collections.Generic.List[string]]::new()

# 1. Unified artifacts folder and legacy root/web output folders.
$fixedRelativePaths = @(
    '.artifacts',
    'dist',
    'out',
    'publish',
    'TestResults',
    'frontend/test-results',
    'frontend/playwright-report'
)

foreach ($rel in $fixedRelativePaths)
{
    $full = [IO.Path]::GetFullPath((Join-Path $rootPath $rel)).TrimEnd('\', '/')
    if (Test-Path -LiteralPath $full)
    {
        $candidates.Add($full)
    }
}

# 2. Stale untracked/ignored fake-agent folders under tests/FakeAgents/ (for example OpenCode).
$fakeAgentsDir = Join-Path $rootPath 'tests\FakeAgents'
if (Test-Path -LiteralPath $fakeAgentsDir -PathType Container)
{
    foreach ($child in @(Get-ChildItem -LiteralPath $fakeAgentsDir -Directory -Force))
    {
        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint)
        {
            continue
        }

        $rel = Get-RepoRelativePath -FullPath $child.FullName
        if (-not (Test-HasTrackedGitFiles -RelativePath $rel))
        {
            $candidates.Add($child.FullName)
        }
    }
}

# 3. Walk repository tree for bin/, obj/, and (optionally) node_modules/ without descending into .git or node_modules.
$queue = [System.Collections.Generic.Queue[string]]::new()
$queue.Enqueue($rootPath)
while ($queue.Count -gt 0)
{
    $dir = $queue.Dequeue()
    foreach ($child in @(Get-ChildItem -LiteralPath $dir -Directory -Force -ErrorAction SilentlyContinue))
    {
        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint)
        {
            continue
        }

        $name = $child.Name
        if ($name -eq '.git' -or $name -eq '.artifacts')
        {
            continue
        }

        # Another checkout, such as a worktree under .claude/worktrees: its tracked files are unknown to this one.
        if (Test-Path -LiteralPath (Join-Path $child.FullName '.git'))
        {
            continue
        }

        if ($name -eq 'node_modules')
        {
            if ($NodeModules)
            {
                $candidates.Add($child.FullName)
            }

            continue
        }

        if ($name -eq 'bin' -or $name -eq 'obj')
        {
            $candidates.Add($child.FullName)
            continue
        }

        $queue.Enqueue($child.FullName)
    }
}

# Deduplicate case-insensitively and drop paths whose parent directory is already scheduled for removal.
$seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$unique = [System.Collections.Generic.List[string]]::new()
foreach ($candidate in $candidates)
{
    $normalized = [IO.Path]::GetFullPath($candidate).TrimEnd('\', '/')
    if ($seen.Add($normalized))
    {
        $unique.Add($normalized)
    }
}

$uniqueSorted = @($unique | Sort-Object { $_.Length }, { $_ })
$targets = [System.Collections.Generic.List[object]]::new()

foreach ($fullPath in $uniqueSorted)
{
    if (-not (Test-Path -LiteralPath $fullPath))
    {
        continue
    }

    $coveredByParent = $false
    foreach ($existing in $targets)
    {
        $existingPrefix = $existing.FullPath + [IO.Path]::DirectorySeparatorChar
        if ($fullPath.StartsWith($existingPrefix, [StringComparison]::OrdinalIgnoreCase))
        {
            $coveredByParent = $true
            break
        }
    }

    if ($coveredByParent)
    {
        continue
    }

    $relPath = Get-RepoRelativePath -FullPath $fullPath
    if (Test-HasReparsePointInPath -FullPath $fullPath)
    {
        Write-Warning "Skipping reparse point path: $relPath"
        continue
    }

    if (Test-HasTrackedGitFiles -RelativePath $relPath)
    {
        # Tracked directories (for example packaging/npm/bin) are never removed.
        continue
    }

    if (Test-ContainsReparsePoint -FullPath $fullPath)
    {
        Write-Warning "Skipping path containing reparse points: $relPath"
        continue
    }

    $targets.Add([pscustomobject]@{ FullPath = $fullPath; RelativePath = $relPath })
}

if ($targets.Count -eq 0)
{
    Write-Host 'Nothing to clean.'
    exit 0
}

foreach ($target in ($targets | Sort-Object RelativePath))
{
    if ($WhatIf)
    {
        Write-Host "Would remove: $($target.RelativePath)"
        continue
    }

    # Final safety verification immediately before deletion.
    $verifiedRel = Get-RepoRelativePath -FullPath $target.FullPath
    if (Test-HasTrackedGitFiles -RelativePath $verifiedRel)
    {
        throw "Refusing to remove '$verifiedRel': contains git-tracked files."
    }

    Remove-Item -LiteralPath $target.FullPath -Recurse -Force
    Write-Host "Removed: $verifiedRel"
}
