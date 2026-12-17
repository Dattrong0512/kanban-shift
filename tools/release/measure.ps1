# Performance budget for a built kanban-shift.exe (M7). Each run uses an isolated data folder and instance name,
# so it never touches a KanbanShift you have running.
#   cold start  first start with a fresh native-extraction folder (DOTNET_BUNDLE_EXTRACT_BASE_DIR) and empty data
#   warm start  later starts, extraction cached, database already migrated
#   idle        working set and private bytes after the server sat idle for -IdleSeconds
#   stop        `kanban-shift stop` until the process has exited
# Usage: pwsh tools/release/measure.ps1 [-Exe .artifacts/dist/kanban-shift-0.1.0-win-x64.exe] [-WarmRuns 3] [-IdleSeconds 15] [-Report .artifacts/perf.json]
# Exit code 1 when any measurement is over budget (budgets: docs/release/performance.md).
param(
    [string]$Exe,
    [int]$WarmRuns = 3,
    [int]$IdleSeconds = 15,
    [string]$Report = '.artifacts/perf.json'
)

$ErrorActionPreference = 'Stop'

$budget = [ordered]@{
    ExeMB = 130
    ColdStartMs = 5000
    WarmStartMs = 2000
    IdleWorkingSetMB = 150
    IdlePrivateMB = 100
    StopMs = 5000
}

if ([string]::IsNullOrWhiteSpace($Exe))
{
    $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
    $distDir = Join-Path $repoRoot '.artifacts\dist'
    $distExe = if (Test-Path -LiteralPath $distDir -PathType Container)
    {
        Get-ChildItem -LiteralPath $distDir -Filter 'kanban-shift-*-win-x64.exe' -File |
            Sort-Object LastWriteTimeUtc -Descending |
            Select-Object -First 1
    }

    if ($distExe)
    {
        $Exe = $distExe.FullName
    }
    else
    {
        $publishExe = Join-Path $repoRoot '.artifacts\publish\kanban-shift.exe'
        if (Test-Path -LiteralPath $publishExe -PathType Leaf)
        {
            $Exe = $publishExe
        }
        else
        {
            throw "No built executable found under '.artifacts/dist' or '.artifacts/publish'. Run tools/release/package.ps1 or pass -Exe <path>."
        }
    }
}

$Exe = (Resolve-Path -LiteralPath $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("ks-perf-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$data = Join-Path $work 'home'
$extract = Join-Path $work 'extract'
$instance = 'perf-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
New-Item -ItemType Directory $data, $extract | Out-Null

function Stop-ProcessTree($Process)
{
    if ($null -eq $Process -or $Process.HasExited)
    {
        return
    }

    if ($PSVersionTable.PSVersion.Major -ge 7)
    {
        $Process.Kill($true)
    }
    else
    {
        & taskkill /PID $Process.Id /T /F 2>$null | Out-Null
        if (-not $Process.HasExited)
        {
            try
            {
                $Process.Kill()
            }
            catch
            {
            }
        }
    }
}

function Start-Server
{
    $psi = [Diagnostics.ProcessStartInfo]::new($Exe, '--no-browser')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.Environment['KANBANSHIFT_HOME'] = $data
    $psi.Environment['KANBANSHIFT_INSTANCE'] = $instance
    $psi.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $extract
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $p = [Diagnostics.Process]::Start($psi)
    while ($true)
    {
        $remainingMs = [int](60000 - $clock.ElapsedMilliseconds)
        if ($remainingMs -le 0)
        {
            Stop-ProcessTree $p
            throw 'kanban-shift did not start within 60 s'
        }

        $lineTask = $p.StandardOutput.ReadLineAsync()
        if (-not $lineTask.Wait($remainingMs))
        {
            Stop-ProcessTree $p
            throw 'kanban-shift did not start within 60 s'
        }

        $line = $lineTask.Result
        if ($null -eq $line)
        {
            throw "kanban-shift exited before listening: $($p.StandardError.ReadToEnd())"
        }

        if ($line -match 'listening on (http://127\.0\.0\.1:\d+)')
        {
            $clock.Stop()
            # Keep draining stdout so the server never blocks on a full pipe.
            $null = $p.StandardOutput.ReadToEndAsync()
            $null = $p.StandardError.ReadToEndAsync()
            return [pscustomobject]@{ Process = $p; StartMs = $clock.ElapsedMilliseconds; Url = $Matches[1] }
        }
    }
}

function Stop-Server($server)
{
    $env:KANBANSHIFT_HOME = $data
    $env:KANBANSHIFT_INSTANCE = $instance
    $clock = [Diagnostics.Stopwatch]::StartNew()
    & $Exe stop | Out-Null
    if (-not $server.Process.WaitForExit(30000))
    {
        Stop-ProcessTree $server.Process
        throw 'kanban-shift did not exit within 30 s of stop'
    }

    $clock.Stop()
    return $clock.ElapsedMilliseconds
}

try
{
    $result = [ordered]@{}
    $result.ExeMB = [math]::Round((Get-Item $Exe).Length / 1MB, 1)

    $cold = Start-Server
    $result.ColdStartMs = $cold.StartMs
    $null = Invoke-WebRequest "$($cold.Url)/" -UseBasicParsing
    Stop-Server $cold | Out-Null

    $warm = @()
    $stops = @()
    for ($i = 0; $i -lt $WarmRuns; $i++)
    {
        $s = Start-Server
        $warm += $s.StartMs
        if ($i -eq $WarmRuns - 1)
        {
            Start-Sleep -Seconds $IdleSeconds
            $s.Process.Refresh()
            $result.IdleWorkingSetMB = [math]::Round($s.Process.WorkingSet64 / 1MB, 1)
            $result.IdlePrivateMB = [math]::Round($s.Process.PrivateMemorySize64 / 1MB, 1)
        }

        $stops += Stop-Server $s
    }

    # Median of the warm runs.
    $result.WarmStartMs = ($warm | Sort-Object)[[math]::Floor($warm.Count / 2)]
    $result.StopMs = ($stops | Sort-Object)[[math]::Floor($stops.Count / 2)]

    $rows = foreach ($key in $budget.Keys)
    {
        [pscustomobject]@{
            Measure = $key
            Value = $result[$key]
            Budget = $budget[$key]
            Ok = $result[$key] -le $budget[$key]
        }
    }

    $rows | Format-Table -AutoSize | Out-String | Write-Host
    $reportPath = if ([IO.Path]::IsPathRooted($Report)) { $Report } else { Join-Path (Get-Location).Path $Report }
    $reportDir = Split-Path -Parent $reportPath
    if ($reportDir -and -not (Test-Path -LiteralPath $reportDir))
    {
        New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
    }

    $json = [ordered]@{
        exe = Split-Path $Exe -Leaf
        measuredAt = (Get-Date).ToString('o')
        machine = "$([Environment]::OSVersion.VersionString), $([Environment]::ProcessorCount) CPUs"
        results = $result
        budget = $budget
    } | ConvertTo-Json
    [IO.File]::WriteAllText($reportPath, ($json + "`n"), [Text.UTF8Encoding]::new($false))

    $over = @($rows | Where-Object { -not $_.Ok })
    if ($over.Count -gt 0)
    {
        $over | ForEach-Object { Write-Host "Over budget: $($_.Measure) = $($_.Value) (budget $($_.Budget))" }
        exit 1
    }

    Write-Host 'Performance budget: all measurements within budget.'
}
finally
{
    Remove-Item Env:KANBANSHIFT_HOME, Env:KANBANSHIFT_INSTANCE -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
