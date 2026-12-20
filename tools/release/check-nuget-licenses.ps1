# License check for every NuGet package shipped in kanban-shift.exe (direct + transitive), D19/D31.
# Reads the SPDX license expression from each package's .nuspec in the global packages folder (restore first).
# Fails on any package whose license is not on the allow list, or that declares no SPDX expression.
param(
    [string]$Project = "backend/KanbanShift/KanbanShift.csproj"
)

$ErrorActionPreference = 'Stop'

$allowed = @('MIT', 'Apache-2.0', 'BSD-2-Clause', 'BSD-3-Clause', 'ISC', '0BSD', 'Unlicense', 'MIT OR Apache-2.0', 'Apache-2.0 OR MIT')

# Packages that ship a license file instead of an SPDX expression: reviewed by hand, pinned by the file's SHA-256
# so any change to the license text fails the check until someone reviews it again.
$reviewed = @{
    'SQLite' = @{ License = 'Public Domain'; Sha256 = '99464c3a88df7b708ce59e462cdcb85f72dfc9b1335b4fcc68be56131b634b95' }
}

# Build-time only packages that never end up in the published exe.
$buildOnly = @('Microsoft.NET.ILLink.Tasks')

$json = dotnet list $Project package --include-transitive --format json | Out-String | ConvertFrom-Json
$packagesRoot = ((dotnet nuget locals global-packages -l) -replace '^global-packages:\s*', '').Trim()

$packages = foreach ($framework in $json.projects[0].frameworks)
{
    @($framework.topLevelPackages) + @($framework.transitivePackages) | Where-Object { $_ }
}

$failures = @()
$rows = foreach ($p in ($packages | Sort-Object id -Unique))
{
    if ($buildOnly -contains $p.id)
    {
        continue
    }

    $nuspec = Join-Path $packagesRoot "$($p.id.ToLowerInvariant())/$($p.resolvedVersion)/$($p.id.ToLowerInvariant()).nuspec"
    if (-not (Test-Path $nuspec))
    {
        $failures += "$($p.id) $($p.resolvedVersion): .nuspec not found (run dotnet restore)"
        continue
    }

    [xml]$xml = Get-Content -Raw $nuspec
    $license = $xml.package.metadata.license
    $expression = if ($license -and $license.type -eq 'expression') { $license.'#text'.Trim() } else { $null }
    if (-not $expression -and $reviewed.ContainsKey($p.id) -and $license -and $license.type -eq 'file')
    {
        $file = Join-Path (Split-Path $nuspec) $license.'#text'.Trim()
        $hash = if (Test-Path $file) { (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null }
        if ($hash -eq $reviewed[$p.id].Sha256)
        {
            $expression = $reviewed[$p.id].License
            $allowedHere = $true
        }
        else
        {
            $failures += "$($p.id) $($p.resolvedVersion): license file changed since review (sha256 $hash)"
            continue
        }
    }
    else
    {
        $allowedHere = $false
    }

    if (-not $expression)
    {
        $failures += "$($p.id) $($p.resolvedVersion): no SPDX license expression"
    }
    elseif (-not $allowedHere -and $allowed -notcontains $expression)
    {
        $failures += "$($p.id) $($p.resolvedVersion): $expression is not allowed"
    }

    [pscustomobject]@{ Package = $p.id; Version = $p.resolvedVersion; License = $expression }
}

$rows | Format-Table -AutoSize | Out-String | Write-Host
if ($failures.Count -gt 0)
{
    $failures | ForEach-Object { Write-Host "License check failed: $_" }
    exit 1
}

Write-Host "NuGet license check passed ($($rows.Count) packages)."
