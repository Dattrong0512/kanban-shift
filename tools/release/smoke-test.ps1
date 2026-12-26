# Optional clean-machine smoke test helper (D31, docs/release/smoke-test.md). Run it on a clean Windows x64 machine after the
# installation of KanbanShift Desktop, against the backend inside it. It automates what can be checked from a script and
# writes a Markdown table to -Report; SmartScreen and the browser sign-in are checked by hand (see the checklist).
# Every scenario uses its own data folder, instance name and extraction folder.
# Usage: pwsh -File smoke-test.ps1 [-Exe <kanban-shift.exe>] [-Installer <downloaded installer> -Sums .\SHA256SUMS.txt] [-Report smoke-results.md]
param(
    [string]$Exe = "$env:LOCALAPPDATA\Programs\kanban-shift-desktop\resources\backend\kanban-shift.exe",
    [string]$Installer,
    [string]$Sums,
    [string]$Report = 'smoke-results.md'
)

$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("ks-smoke-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $work | Out-Null
$results = [Collections.Generic.List[object]]::new()

function Add-Result([string]$Check, [string]$Outcome, [string]$Detail)
{
    $results.Add([pscustomobject]@{ Check = $Check; Outcome = $Outcome; Detail = ($Detail -replace '\r?\n', ' ').Trim() })
    Write-Host ("[{0}] {1}: {2}" -f $Outcome, $Check, $Detail)
}

function New-Scenario([string]$Name)
{
    $dir = Join-Path $work $Name
    $s = [pscustomobject]@{
        Home = Join-Path $dir 'home'
        Extract = Join-Path $dir 'extract'
        Instance = "smoke-$Name-" + [guid]::NewGuid().ToString('N').Substring(0, 6)
    }
    New-Item -ItemType Directory $s.Home, $s.Extract | Out-Null
    return $s
}

function Format-ProcessArguments([string[]]$Arguments)
{
    $quoted = foreach ($a in $Arguments)
    {
        if ($null -eq $a -or $a.Length -eq 0)
        {
            '""'
        }
        elseif ($a -match '[\s"]')
        {
            '"' + ($a -replace '"', '\"') + '"'
        }
        else
        {
            $a
        }
    }

    return $quoted -join ' '
}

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

# Runs the exe to completion (or until it is listening, for -UntilListening) and returns exit code, output, timing.
function Invoke-Exe($Scenario, [string[]]$Arguments, [switch]$UntilListening, [int]$TimeoutSeconds = 60)
{
    $psi = [Diagnostics.ProcessStartInfo]::new($Exe)
    $psi.Arguments = Format-ProcessArguments $Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.Environment['KANBANSHIFT_HOME'] = $Scenario.Home
    $psi.Environment['KANBANSHIFT_INSTANCE'] = $Scenario.Instance
    $psi.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $Scenario.Extract
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $p = [Diagnostics.Process]::Start($psi)
    $stderr = $p.StandardError.ReadToEndAsync()
    if ($UntilListening)
    {
        $out = [Text.StringBuilder]::new()
        while ($true)
        {
            $remainingMs = [int](($TimeoutSeconds * 1000) - $clock.ElapsedMilliseconds)
            if ($remainingMs -le 0)
            {
                Stop-ProcessTree $p
                return [pscustomobject]@{ Process = $null; ExitCode = 'timeout'; Out = $out.ToString(); Err = 'did not start listening before timeout'; Ms = $clock.ElapsedMilliseconds; Url = $null }
            }

            $lineTask = $p.StandardOutput.ReadLineAsync()
            if (-not $lineTask.Wait($remainingMs))
            {
                Stop-ProcessTree $p
                return [pscustomobject]@{ Process = $null; ExitCode = 'timeout'; Out = $out.ToString(); Err = 'did not start listening before timeout'; Ms = $clock.ElapsedMilliseconds; Url = $null }
            }

            $line = $lineTask.Result
            if ($null -eq $line)
            {
                $p.WaitForExit(5000) | Out-Null
                $errText = if ($stderr.Wait(5000)) { $stderr.Result } else { '' }
                return [pscustomobject]@{ Process = $null; ExitCode = $p.ExitCode; Out = $out.ToString(); Err = $errText; Ms = $clock.ElapsedMilliseconds; Url = $null }
            }

            [void]$out.AppendLine($line)
            if ($line -match 'listening on (http://127\.0\.0\.1:\d+)')
            {
                $null = $p.StandardOutput.ReadToEndAsync()
                return [pscustomobject]@{ Process = $p; ExitCode = $null; Out = $out.ToString(); Err = ''; Ms = $clock.ElapsedMilliseconds; Url = $Matches[1] }
            }
        }
    }

    $stdout = $p.StandardOutput.ReadToEndAsync()
    if (-not $p.WaitForExit($TimeoutSeconds * 1000))
    {
        Stop-ProcessTree $p
        return [pscustomobject]@{ Process = $null; ExitCode = 'timeout'; Out = ''; Err = 'did not exit'; Ms = $clock.ElapsedMilliseconds; Url = $null }
    }

    $outText = if ($stdout.Wait(5000)) { $stdout.Result } else { '' }
    $errText = if ($stderr.Wait(5000)) { $stderr.Result } else { '' }
    return [pscustomobject]@{ Process = $null; ExitCode = $p.ExitCode; Out = $outText; Err = $errText; Ms = $clock.ElapsedMilliseconds; Url = $null }
}

function Stop-Exe($Scenario, $Run)
{
    if ($Run.Process)
    {
        Invoke-Exe $Scenario @('stop') | Out-Null
        if (-not $Run.Process.WaitForExit(30000))
        {
            Stop-ProcessTree $Run.Process
        }
    }
}

function Find-NativeSqlite($Scenario)
{
    Get-ChildItem $Scenario.Extract -Recurse -Filter 'e_sqlite3.dll' -ErrorAction SilentlyContinue | Select-Object -First 1
}

# A start that fails must say why and exit non-zero within the timeout: never a hang, never a silent crash.
function Test-FailsClearly([string]$Check, $Run, [string]$Expected)
{
    $text = "$($Run.Out) $($Run.Err)"
    if ($Run.Process)
    {
        Add-Result $Check 'INFO' "started anyway in $($Run.Ms) ms (recovered)"
        return
    }

    if ($Run.ExitCode -ne 0 -and $Run.ExitCode -ne 'timeout' -and $text -match $Expected -and $text -notmatch 'Unhandled exception')
    {
        Add-Result $Check 'PASS' "exit $($Run.ExitCode): $(($Run.Err.Trim() -split '\r?\n')[0])"
    }
    else
    {
        Add-Result $Check 'FAIL' "exit $($Run.ExitCode): $($text.Trim())"
    }
}

try
{
    # --- Machine ---
    $os = Get-CimInstance Win32_OperatingSystem
    Add-Result 'Machine' 'INFO' "$($os.Caption) $($os.Version) $($os.OSArchitecture)"
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    $node = Get-Command node -ErrorAction SilentlyContinue
    Add-Result 'No .NET on PATH' ($(if ($dotnet) { 'FAIL' } else { 'PASS' })) ($(if ($dotnet) { $dotnet.Source } else { 'dotnet not found' }))
    Add-Result 'No Node.js on PATH' ($(if ($node) { 'FAIL' } else { 'PASS' })) ($(if ($node) { $node.Source } else { 'node not found' }))

    # --- Download integrity and Mark-of-the-Web ---
    $download = if ($Installer) { (Resolve-Path $Installer).Path } else { $Exe }
    if ($Sums)
    {
        $name = Split-Path $download -Leaf
        $line = Get-Content $Sums | Where-Object { $_ -match "\s\*?$([regex]::Escape($name))$" } | Select-Object -First 1
        $hash = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
        $ok = $line -and $line.StartsWith($hash)
        Add-Result 'SHA-256 matches SHA256SUMS.txt' ($(if ($ok) { 'PASS' } else { 'FAIL' })) $hash
    }

    $zone = Get-Content -Path $download -Stream Zone.Identifier -ErrorAction SilentlyContinue
    $zoneId = ($zone | Where-Object { $_ -match '^ZoneId=' }) -replace 'ZoneId=', ''
    Add-Result 'Mark-of-the-Web' 'INFO' ($(if ($zoneId) { "ZoneId=$zoneId (3 = Internet: SmartScreen applies)" } else { 'none (not downloaded through a browser, or unblocked)' }))
    $signature = Get-AuthenticodeSignature $download
    Add-Result 'Authenticode signature' 'INFO' "$($signature.Status) (NotSigned until there is a certificate)"

    # --- Normal start ---
    $s = New-Scenario 'normal'
    $v = Invoke-Exe $s @('--version')
    Add-Result '--version' ($(if ($v.ExitCode -eq 0) { 'PASS' } else { 'FAIL' })) "$($v.Out.Trim()) in $($v.Ms) ms"
    $d = Invoke-Exe $s @('doctor')
    $sqliteLine = ($d.Out -split '\r?\n' | Where-Object { $_ -match 'SQLite' } | Select-Object -First 1)
    Add-Result 'doctor: SQLite + FTS5' ($(if ($sqliteLine -match '\[ok\]') { 'PASS' } else { 'FAIL' })) "$sqliteLine".Trim()
    $native = Find-NativeSqlite $s
    Add-Result 'e_sqlite3.dll unpacked' ($(if ($native) { 'PASS' } else { 'FAIL' })) ($(if ($native) { $native.FullName } else { "nothing under $($s.Extract)" }))

    $run = Invoke-Exe $s @('--no-browser') -UntilListening
    if ($run.Process)
    {
        Add-Result 'Start (first, cold)' 'PASS' "listening on $($run.Url) after $($run.Ms) ms"
        $page = Invoke-WebRequest "$($run.Url)/" -UseBasicParsing
        Add-Result 'Dashboard served' ($(if ($page.StatusCode -eq 200 -and $page.Content -match '<div id="root">') { 'PASS' } else { 'FAIL' })) "HTTP $($page.StatusCode), CSP header: $([bool]$page.Headers['Content-Security-Policy'])"
        try
        {
            Invoke-WebRequest "$($run.Url)/api/projects" -UseBasicParsing | Out-Null
            Add-Result 'API refuses unauthenticated calls' 'FAIL' 'HTTP 200 without a session'
        }
        catch
        {
            $code = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
            Add-Result 'API refuses unauthenticated calls' ($(if ($code -eq 401) { 'PASS' } else { 'FAIL' })) "HTTP $code"
        }

        $run.Process.Refresh()
        Add-Result 'Memory after start' 'INFO' ("{0:N0} MB working set" -f ($run.Process.WorkingSet64 / 1MB))
        Stop-Exe $s $run
        Add-Result 'Stop' ($(if ($run.Process.HasExited) { 'PASS' } else { 'FAIL' })) "exit $($run.Process.ExitCode)"
    }
    else
    {
        Add-Result 'Start (first, cold)' 'FAIL' "exit $($run.ExitCode): $($run.Err)"
    }

    # --- Native extraction failures (D31) ---
    # 1. Extraction folder not writable (stands in for an unwritable TEMP).
    $t = New-Scenario 'readonly-extract'
    icacls $t.Extract /deny "$($env:USERNAME):(OI)(CI)(W,AD,WD)" | Out-Null
    try
    {
        Test-FailsClearly 'Extraction folder not writable' (Invoke-Exe $t @('--no-browser') -UntilListening) '(?i)bundle|extract|directory|e_sqlite3'
    }
    finally
    {
        icacls $t.Extract /remove:d $env:USERNAME | Out-Null
    }

    # 2. Unpacked DLL deleted after a first start.
    $t = New-Scenario 'deleted-dll'
    Invoke-Exe $t @('doctor') | Out-Null
    $dll = Find-NativeSqlite $t
    if (-not $dll)
    {
        Add-Result 'Unpacked e_sqlite3.dll deleted' 'FAIL' "e_sqlite3.dll not found under $($t.Extract)"
    }
    else
    {
        Remove-Item $dll.FullName -Force
        $r = Invoke-Exe $t @('--no-browser') -UntilListening
        Test-FailsClearly 'Unpacked e_sqlite3.dll deleted' $r '(?i)e_sqlite3'
        Stop-Exe $t $r
    }

    # 3. Unpacked DLL locked exclusively (scanner or cleanup tool holding it).
    $t = New-Scenario 'locked-dll'
    Invoke-Exe $t @('doctor') | Out-Null
    $dll = Find-NativeSqlite $t
    if (-not $dll)
    {
        Add-Result 'Unpacked e_sqlite3.dll locked' 'FAIL' "e_sqlite3.dll not found under $($t.Extract)"
    }
    else
    {
        $lock = [IO.File]::Open($dll.FullName, 'Open', 'Read', 'None')
        try
        {
            $r = Invoke-Exe $t @('--no-browser') -UntilListening
            Test-FailsClearly 'Unpacked e_sqlite3.dll locked' $r '(?i)e_sqlite3'
            Stop-Exe $t $r
        }
        finally
        {
            $lock.Dispose()
        }
    }

    # 4. Unpacked DLL corrupted (wrong bytes, as a broken download or tampering would leave it).
    $t = New-Scenario 'corrupt-dll'
    Invoke-Exe $t @('doctor') | Out-Null
    $dll = Find-NativeSqlite $t
    if (-not $dll)
    {
        Add-Result 'Unpacked e_sqlite3.dll corrupted' 'FAIL' "e_sqlite3.dll not found under $($t.Extract)"
    }
    else
    {
        [IO.File]::WriteAllBytes($dll.FullName, [byte[]](1..4096 | ForEach-Object { 0x41 }))
        $r = Invoke-Exe $t @('--no-browser') -UntilListening
        Test-FailsClearly 'Unpacked e_sqlite3.dll corrupted' $r '(?i)e_sqlite3'
        Stop-Exe $t $r
    }

    # 5. Data folder not writable.
    $t = New-Scenario 'readonly-home'
    icacls $t.Home /deny "$($env:USERNAME):(OI)(CI)(W,AD,WD)" | Out-Null
    try
    {
        Test-FailsClearly 'Data folder not writable' (Invoke-Exe $t @('--no-browser') -UntilListening) '(?i)data folder|database'
    }
    finally
    {
        icacls $t.Home /remove:d $env:USERNAME | Out-Null
    }

    $vector = Join-Path $s.Home 'extensions\sqlite-vec-0.1.9\vec0.dll'
    $loaded = ($d.Out -match '\[ok\]\s+sqlite-vec') -and (Test-Path -LiteralPath $vector -PathType Leaf)
    Add-Result 'doctor loads sqlite-vec' ($(if ($loaded) { 'PASS' } else { 'FAIL' })) 'Extract and query vec_version()'
    if ($loaded)
    {
        [IO.File]::WriteAllText($vector, 'intentional corruption in smoke test directory')
        $bad = Invoke-Exe $s @('doctor')
        $rejected = $bad.ExitCode -ne 0 -and $bad.Out -match '\[FAIL\]\s+sqlite-vec'
        Add-Result 'sqlite-vec (vec0.dll) hash mismatch' ($(if ($rejected) { 'PASS' } else { 'FAIL' })) 'doctor must reject a modified DLL'
    }

    # --- Defender ---
    if (Get-Command Get-MpThreatDetection -ErrorAction SilentlyContinue)
    {
        $detections = Get-MpThreatDetection -ErrorAction SilentlyContinue | Where-Object { $_.Resources -match 'kanban-shift|ks-smoke|e_sqlite3|vec0' }
        Add-Result 'Defender detections' ($(if ($detections) { 'FAIL' } else { 'PASS' })) ($(if ($detections) { ($detections.Resources -join '; ') } else { 'none for the exe or unpacked DLLs' }))
    }
    else
    {
        Add-Result 'Defender detections' 'INFO' 'Get-MpThreatDetection cmdlet unavailable; check Windows Security manually'
    }
}
finally
{
    $lines = @('| Check | Outcome | Detail |', '|---|---|---|')
    $lines += $results | ForEach-Object { "| $($_.Check) | $($_.Outcome) | $($_.Detail -replace '\|', '/') |" }
    $reportPath = if ([IO.Path]::IsPathRooted($Report)) { $Report } else { Join-Path (Get-Location).Path $Report }
    $reportDir = Split-Path -Parent $reportPath
    if ($reportDir -and -not (Test-Path -LiteralPath $reportDir))
    {
        New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
    }

    [IO.File]::WriteAllText($reportPath, (($lines -join "`n") + "`n"), [Text.UTF8Encoding]::new($false))
    Write-Host "Results written to $Report"
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ((Split-Path -Parent $resolved) -eq $tempRoot -and (Split-Path -Leaf $resolved) -match '^ks-smoke-[a-f0-9]{8}$')
    {
        Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($results | Where-Object { $_.Outcome -eq 'FAIL' })
{
    exit 1
}
