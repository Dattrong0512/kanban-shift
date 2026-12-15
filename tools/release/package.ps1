# Builds the release artifacts exactly as the release workflow does (D31):
#   dist/kanban-shift-<v>-win-x64.exe   portable single-file exe (npm launcher and WinGet download this)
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

$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
Push-Location $root
try
{
    $publish = 'out/publish'
    if (-not $SkipPublish)
    {
        if (Test-Path $publish)
        {
            Remove-Item -Recurse -Force $publish
        }

        dotnet publish src/KanbanShift/KanbanShift.csproj -c Release -o $publish -p:Version=$Version
        if ($LASTEXITCODE -ne 0)
        {
            throw 'dotnet publish failed'
        }
    }

    # D31: the publish folder holds exactly one file.
    $files = @(Get-ChildItem $publish -File)
    if ($files.Count -ne 1 -or $files[0].Name -ne 'kanban-shift.exe')
    {
        throw "Expected only kanban-shift.exe in $publish, found: $($files.Name -join ', ')"
    }

    $reported = (& "$publish/kanban-shift.exe" --version | Out-String).Trim()
    if ($reported -ne $Version)
    {
        throw "kanban-shift.exe --version printed '$reported', expected '$Version'"
    }

    if (Test-Path $OutDir)
    {
        Remove-Item -Recurse -Force $OutDir
    }

    New-Item -ItemType Directory $OutDir | Out-Null
    $name = "kanban-shift-$Version-win-x64"
    Copy-Item "$publish/kanban-shift.exe" "$OutDir/$name.exe"

    $staging = Join-Path 'out' $name
    if (Test-Path $staging)
    {
        Remove-Item -Recurse -Force $staging
    }

    New-Item -ItemType Directory $staging | Out-Null
    Copy-Item "$publish/kanban-shift.exe" $staging
    Copy-Item LICENSE, THIRD_PARTY_NOTICES.md $staging
    Copy-Item docs/release/INSTALL.md $staging
    Compress-Archive -Path "$staging/*" -DestinationPath "$OutDir/$name.zip" -CompressionLevel Optimal

    $sums = foreach ($file in @("$name.exe", "$name.zip"))
    {
        $hash = (Get-FileHash (Join-Path $OutDir $file) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $file"
    }

    # LF line endings and plain ASCII, so `sha256sum -c` (Git Bash, Linux) and Get-FileHash both work.
    $sumsPath = Join-Path (Resolve-Path $OutDir) 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($sumsPath, (($sums -join "`n") + "`n"), [Text.Encoding]::ASCII)
    $sums | ForEach-Object { Write-Host $_ }
    Get-ChildItem $OutDir | ForEach-Object { Write-Host ("{0,-40} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB)) }
}
finally
{
    Pop-Location
}
