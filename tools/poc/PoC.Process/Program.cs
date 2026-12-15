// PoC-Process (D9): Job Objects, race-free assignment, nested jobs, KillOnParentExit, detached children,
// graceful signals, persistent Process Registry with PID-reuse protection, and async stdio throughput.
//
// usage: poc-process <scenario|all> [--out <dir>]
//   scenarios: env | app-job | app-nested | kope | control | detach | race | nested-cancel | signal | registry | stdio
// Internal child modes (spawned by the scenarios): tree, sleep, escape, ctrlc, spew, app.
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PoC.Process;
using Proc = System.Diagnostics.Process;

var self = Environment.ProcessPath!;
if (args.Length == 0) { Console.Error.WriteLine("usage: poc-process <scenario|all> [--out dir]"); return 2; }

switch (args[0])
{
    // ----------------------------------------------------------------- child modes
    case "sleep":
        if (args.Length > 1) MarkPid(args[1]);
        Thread.Sleep(Timeout.Infinite); return 0;
    case "tree":
    {
        int depth = int.Parse(args[1]), width = int.Parse(args[2]); var dir = args[3];
        MarkPid(dir);
        if (depth > 0)
            for (var i = 0; i < width; i++)
                Proc.Start(new ProcessStartInfo(self, ["tree", (depth - 1).ToString(), width.ToString(), dir]) { UseShellExecute = false });
        Thread.Sleep(Timeout.Infinite); return 0;
    }
    case "escape": // spawn a grandchild immediately, then exit: the classic start-then-assign race
        Proc.Start(new ProcessStartInfo(self, ["sleep", args[1]]) { UseShellExecute = false });
        return 0;
    case "ctrlc":
    {
        using var reg = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; Console.WriteLine("GOT SIGINT"); Console.Out.Flush(); Environment.Exit(130); });
        using var regq = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, ctx => { ctx.Cancel = true; Console.WriteLine("GOT SIGQUIT (CTRL_BREAK)"); Console.Out.Flush(); Environment.Exit(131); });
        Console.WriteLine("READY"); Console.Out.Flush();
        Thread.Sleep(20_000); Console.WriteLine("TIMEOUT"); return 1;
    }
    case "spew":
    {
        var n = int.Parse(args[1]);
        var first = Console.In.ReadLine();
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false), 1 << 16);
        stdout.WriteLine($"{{\"type\":\"pong\",\"got\":\"{first}\"}}");
        var pad = new string('x', 160);
        for (var i = 0; i < n; i++)
        {
            stdout.Write("{\"type\":\"delta\",\"seq\":"); stdout.Write(i); stdout.Write(",\"text\":\"đăng nhập "); stdout.Write(pad); stdout.WriteLine("\"}");
            if (i % 10 == 0) Console.Error.WriteLine($"log {i}");
        }
        stdout.WriteLine("{\"type\":\"done\"}"); stdout.Flush();
        return 0;
    }
    case "app":
        return RunApp(args[1], args[2]);
}

// ----------------------------------------------------------------- orchestrator
var outDir = ArgValue(args, "--out") ?? Path.Combine(AppContext.BaseDirectory, "results");
Directory.CreateDirectory(outDir);
var resultsPath = Path.Combine(outDir, "results.json");
var results = File.Exists(resultsPath) ? JsonNode.Parse(File.ReadAllText(resultsPath))!.AsObject() : new JsonObject();

string[] all = ["env", "app-job", "app-nested", "kope", "control", "detach", "race", "nested-cancel", "signal", "registry", "stdio"];
foreach (var scenario in args[0] == "all" ? all : [args[0]])
{
    Console.WriteLine($"== {scenario}");
    var sw = Stopwatch.StartNew();
    JsonObject r;
    try
    {
        r = scenario switch
        {
            "env" => Env(),
            "app-job" => KillApp("appjob"),
            "app-nested" => KillApp("appjob-nested"),
            "kope" => KillApp("kope"),
            "control" => KillApp("none"),
            "detach" => KillApp("appjob-detach"),
            "race" => Race(30),
            "nested-cancel" => NestedCancel(),
            "signal" => Signal(),
            "registry" => Registry(),
            "stdio" => await Stdio(100_000),
            _ => throw new ArgumentException(scenario),
        };
    }
    catch (Exception e) { r = new JsonObject { ["error"] = e.GetType().Name + ": " + e.Message }; }
    r["scenarioMs"] = sw.Elapsed.TotalMilliseconds;
    results[scenario] = r;
    Console.WriteLine(r.ToJsonString());
}
File.WriteAllText(resultsPath, results.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
Console.WriteLine($"saved {resultsPath}");
return 0;

// ================================================================= scenarios

JsonObject Env() => new()
{
    ["os"] = RuntimeInformation.OSDescription,
    ["runtime"] = RuntimeInformation.FrameworkDescription,
    ["orchestratorInAnyJob"] = JobObject.InAnyJob(Environment.ProcessId),
    ["note"] = "Nested jobs (Win8+) let the app create its own job even when the launcher already put it in one.",
};

// Launch an "app" process (stand-in for kanban-shift.exe) that spawns a process tree, then kill the app
// the way Task Manager / a crash would (TerminateProcess) and check which descendants survive.
JsonObject KillApp(string variant)
{
    var dir = NewDir();
    var app = Proc.Start(new ProcessStartInfo(self, ["app", variant, dir]) { UseShellExecute = false, RedirectStandardOutput = true })!;
    var ready = app.StandardOutput.ReadLine();
    var pids = WaitPids(dir, variant == "appjob-detach" ? 2 : 7, TimeSpan.FromSeconds(15));
    var inJob = pids.ToDictionary(p => p.ToString(), p => JobObject.InAnyJob(p));
    var t = Stopwatch.StartNew();
    app.Kill(entireProcessTree: false); // TerminateProcess on the app only
    app.WaitForExit();
    var survivors = WaitAllDead(pids, TimeSpan.FromSeconds(3));
    var killMs = t.Elapsed.TotalMilliseconds;
    foreach (var p in survivors) TryKill(p); // cleanup
    return new JsonObject
    {
        ["variant"] = variant, ["appReady"] = ready, ["descendants"] = pids.Length,
        ["descendantsInAnyJob"] = inJob.Values.Count(v => v),
        ["survivorsAfterAppKill"] = survivors.Length, ["allDeadWithinMs"] = survivors.Length == 0 ? killMs : null,
    };
}

int RunApp(string variant, string dir)
{
    JobObject? appJob = null, sessionJob = null;
    if (variant.StartsWith("appjob"))
    {
        appJob = new JobObject("app");
        appJob.AssignCurrentProcess(); // first thing at startup: every later child/grandchild inherits the job
    }
    switch (variant)
    {
        case "appjob" or "none":
            Proc.Start(new ProcessStartInfo(self, ["tree", "2", "2", dir]) { UseShellExecute = false });
            break;
        case "appjob-nested":
            sessionJob = new JobObject("session"); // nested inside the app job
            StartInJob(sessionJob, new ProcessStartInfo(self, ["tree", "2", "2", dir]) { UseShellExecute = false });
            break;
        case "kope":
            Proc.Start(new ProcessStartInfo(self, ["tree", "2", "2", dir]) { UseShellExecute = false, KillOnParentExit = true });
            break;
        case "appjob-detach":
            Proc.Start(new ProcessStartInfo(self, ["sleep", dir]) { UseShellExecute = false });
            Proc.Start(new ProcessStartInfo(self, ["sleep", dir]) { UseShellExecute = false, StartDetached = true });
            break;
    }
    Console.WriteLine("READY"); Console.Out.Flush();
    Thread.Sleep(Timeout.Infinite);
    GC.KeepAlive(appJob); GC.KeepAlive(sessionJob);
    return 0;
}

// Start-then-assign vs StartSuspended+assign+Resume, with a child that spawns a grandchild immediately.
JsonObject Race(int iterations)
{
    var outcome = new JsonObject();
    foreach (var mode in new[] { "start-then-assign-immediate", "start-then-assign-150ms", "suspended-assign-resume" })
    {
        int escaped = 0, assignFailed = 0, captured = 0; var startMs = new List<double>();
        for (var i = 0; i < iterations; i++)
        {
            var dir = NewDir();
            using var job = new JobObject("race");
            var psi = new ProcessStartInfo(self, ["escape", dir]) { UseShellExecute = false };
            var t = Stopwatch.StartNew();
            try
            {
                if (mode.StartsWith("start-then-assign"))
                {
                    var p = Proc.Start(psi)!;
                    if (mode.EndsWith("150ms")) Thread.Sleep(150); // models a slow path between Start and Assign (GC pause, logging, thread switch)
                    try { job.Assign(p.SafeHandle); } catch { assignFailed++; }
                }
                else StartInJob(job, psi);
            }
            finally { startMs.Add(t.Elapsed.TotalMilliseconds); }
            var g = WaitPids(dir, 1, TimeSpan.FromSeconds(10)).FirstOrDefault();
            if (g != 0 && job.Contains(g)) captured++; else escaped++;
            job.Terminate();
            if (g != 0) TryKill(g);
        }
        outcome[mode] = new JsonObject { ["iterations"] = iterations, ["grandchildCaptured"] = captured, ["grandchildEscaped"] = escaped, ["assignFailed"] = assignFailed, ["medianStartMs"] = Median(startMs) };
    }
    return outcome;
}

// Two sibling session jobs: cancelling one kills its whole tree and leaves the other untouched.
JsonObject NestedCancel()
{
    var dirA = NewDir(); var dirB = NewDir();
    using var a = new JobObject("A"); using var b = new JobObject("B");
    StartInJob(a, new ProcessStartInfo(self, ["tree", "2", "2", dirA]) { UseShellExecute = false });
    StartInJob(b, new ProcessStartInfo(self, ["tree", "2", "2", dirB]) { UseShellExecute = false });
    var pa = WaitPids(dirA, 7, TimeSpan.FromSeconds(15)); var pb = WaitPids(dirB, 7, TimeSpan.FromSeconds(15));
    var listedA = a.ProcessIds();
    var t = Stopwatch.StartNew();
    a.Terminate();
    var survA = WaitAllDead(pa, TimeSpan.FromSeconds(3)); var ms = t.Elapsed.TotalMilliseconds;
    var aliveB = pb.Count(JobObject.IsAlive);
    b.Terminate(); WaitAllDead(pb, TimeSpan.FromSeconds(3));
    return new JsonObject
    {
        ["treeSize"] = pa.Length, ["jobListedA"] = listedA.Length, ["listedMatchesTree"] = listedA.OrderBy(x => x).SequenceEqual(pa.OrderBy(x => x)),
        ["survivorsA"] = survA.Length, ["killTreeMs"] = ms, ["siblingBAliveAfterCancelA"] = aliveB,
    };
}

// Graceful interrupt for children that only understand Ctrl+C (test runners): Process.Signal(SIGINT).
JsonObject Signal()
{
    var r = new JsonObject();
    foreach (var how in new[] { "Process.Signal(SIGINT)", "Process.Signal(SIGQUIT)", "Process.Signal(SIGTERM)", "Process.Signal(SIGKILL)", "GenerateConsoleCtrlEvent(CTRL_BREAK)" })
    {
        var psi = new ProcessStartInfo(self, ["ctrlc"]) { UseShellExecute = false, RedirectStandardOutput = true, CreateNewProcessGroup = true };
        using var p = Proc.Start(psi)!;
        var ready = p.StandardOutput.ReadLine();
        try
        {
            var t = Stopwatch.StartNew();
            object sent = how switch
            {
                "Process.Signal(SIGINT)" => p.Signal(PosixSignal.SIGINT),
                "Process.Signal(SIGQUIT)" => p.Signal(PosixSignal.SIGQUIT),
                "Process.Signal(SIGTERM)" => p.Signal(PosixSignal.SIGTERM),
                "Process.Signal(SIGKILL)" => p.Signal(PosixSignal.SIGKILL),
                _ => Native.GenerateConsoleCtrlEvent(1 /* CTRL_BREAK_EVENT */, (uint)p.Id),
            };
            var exited = p.WaitForExit(5000);
            r[how] = new JsonObject { ["ready"] = ready, ["returned"] = sent.ToString(), ["exited"] = exited, ["exitCode"] = exited ? p.ExitCode : null, ["output"] = exited ? p.StandardOutput.ReadToEnd().Trim() : null, ["ms"] = t.Elapsed.TotalMilliseconds };
        }
        catch (Exception e) { r[how] = e.GetType().Name + ": " + e.Message; }
        finally { if (!p.HasExited) p.Kill(); }
    }
    return r;
}

// Persistent registry: PID + exact creation time. On restart kill only entries whose creation time still matches.
JsonObject Registry()
{
    var dir = NewDir();
    var orphan = Proc.Start(new ProcessStartInfo(self, ["sleep", dir]) { UseShellExecute = false })!; // not in any job of ours: simulates a leak
    var exited = Proc.Start(new ProcessStartInfo("cmd.exe", ["/c", "exit", "0"]) { UseShellExecute = false })!; exited.WaitForExit();
    var orphanTicks = JobObject.CreationTimeUtcTicks(orphan.Id)!.Value;
    var managedTicks = orphan.StartTime.ToUniversalTime().Ticks;
    var entries = new[]
    {
        new RegistryEntry("orphan-agent", orphan.Id, orphanTicks),
        new RegistryEntry("pid-reused (same pid, different start time)", Environment.ProcessId, JobObject.CreationTimeUtcTicks(Environment.ProcessId)!.Value - 1),
        new RegistryEntry("already-exited", exited.Id, DateTime.UtcNow.Ticks),
    };
    var registryFile = Path.Combine(dir, "registry.json");
    File.WriteAllText(registryFile, JsonSerializer.Serialize(entries));

    // ---- "next startup": recovery pass
    var decisions = new JsonObject();
    var t = Stopwatch.StartNew();
    foreach (var e in JsonSerializer.Deserialize<RegistryEntry[]>(File.ReadAllText(registryFile))!)
    {
        var now = JobObject.CreationTimeUtcTicks(e.Pid);
        string decision;
        if (now is null) decision = "gone → drop entry";
        else if (now != e.StartTicks) decision = "start time mismatch → PID reused, DO NOT kill";
        else { using var p = Proc.GetProcessById(e.Pid); p.Kill(entireProcessTree: true); p.WaitForExit(3000); decision = "match → killed tree"; }
        decisions[e.Kind] = decision;
    }
    return new JsonObject
    {
        ["decisions"] = decisions, ["recoveryMs"] = t.Elapsed.TotalMilliseconds,
        ["orphanDeadAfterRecovery"] = !JobObject.IsAlive(orphan.Id),
        ["orchestratorStillAlive"] = JobObject.IsAlive(Environment.ProcessId),
        ["processStartTimeEqualsFiletime"] = managedTicks == orphanTicks,
        ["startTimeResolutionTicks"] = orphanTicks % 10_000_000,
    };
}

// NDJSON over redirected stdio with PipeReader; child started suspended inside a session job.
async Task<JsonObject> Stdio(int lines)
{
    using var job = new JobObject("stdio");
    var psi = new ProcessStartInfo(self, ["spew", lines.ToString()])
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, InheritedHandles = [],
    };
    var t = Stopwatch.StartNew();
    var p = StartInJob(job, psi);
    var startMs = t.Elapsed.TotalMilliseconds;
    var errLines = 0;
    var errTask = Task.Run(async () => { while (await p.StandardError.ReadLineAsync() is not null) errLines++; });
    await p.StandardInput.WriteLineAsync("ping"); await p.StandardInput.FlushAsync(); p.StandardInput.Close();

    var reader = PipeReader.Create(p.StandardOutput.BaseStream, new StreamPipeReaderOptions(bufferSize: 64 * 1024));
    long bytes = 0; int count = 0, deltas = 0; var pong = false; var done = false; var orderOk = true; var lastSeq = -1;
    var firstLineMs = 0.0;
    while (true)
    {
        var res = await reader.ReadAsync();
        var buf = res.Buffer;
        while (TryReadLine(ref buf, out var line))
        {
            if (count++ == 0) firstLineMs = t.Elapsed.TotalMilliseconds;
            bytes += line.Length + 1;
            var doc = JsonDocument.Parse(line.ToArray()).RootElement;
            switch (doc.GetProperty("type").GetString())
            {
                case "pong": pong = doc.GetProperty("got").GetString() == "ping"; break;
                case "delta": var s = doc.GetProperty("seq").GetInt32(); orderOk &= s == lastSeq + 1; lastSeq = s; deltas++; break;
                case "done": done = true; break;
            }
        }
        reader.AdvanceTo(buf.Start, buf.End);
        if (res.IsCompleted) break;
    }
    await errTask; await p.WaitForExitAsync();
    var total = t.Elapsed.TotalSeconds;
    return new JsonObject
    {
        ["startSuspendedMs"] = startMs, ["firstLineMs"] = firstLineMs, ["lines"] = count, ["deltas"] = deltas, ["orderOk"] = orderOk,
        ["pongFromStdin"] = pong, ["done"] = done, ["stderrLines"] = errLines, ["mb"] = bytes / 1048576.0,
        ["mbPerSec"] = bytes / 1048576.0 / total, ["exitCode"] = p.ExitCode, ["inheritedHandlesEmptyWorks"] = true,
    };
}

// ================================================================= helpers

// Race-free: create suspended, put it in the job, then let it run. Every descendant inherits the job.
Proc StartInJob(JobObject job, ProcessStartInfo psi)
{
    psi.StartSuspended = true;
    var p = Proc.Start(psi)!;
    try { job.Assign(p.SafeHandle); }
    catch { p.Kill(); throw; }
    p.SafeHandle.Resume();
    return p;
}

static bool TryReadLine(ref ReadOnlySequence<byte> buf, out ReadOnlySequence<byte> line)
{
    var pos = buf.PositionOf((byte)'\n');
    if (pos is null) { line = default; return false; }
    line = buf.Slice(0, pos.Value);
    if (line.Length > 0 && line.Slice(line.Length - 1).FirstSpan[0] == (byte)'\r') line = line.Slice(0, line.Length - 1);
    buf = buf.Slice(buf.GetPosition(1, pos.Value));
    return true;
}

static void MarkPid(string dir) => File.WriteAllText(Path.Combine(dir, Environment.ProcessId.ToString()), "");

static string NewDir() { var d = Path.Combine(Path.GetTempPath(), "ks-proc", Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(d); return d; }

static int[] WaitPids(string dir, int expected, TimeSpan timeout)
{
    var sw = Stopwatch.StartNew(); int[] pids = [];
    while (sw.Elapsed < timeout)
    {
        pids = Directory.GetFiles(dir).Select(Path.GetFileName).Where(n => int.TryParse(n, out _)).Select(n => int.Parse(n!)).ToArray();
        if (pids.Length >= expected) break;
        Thread.Sleep(20);
    }
    return pids;
}

static int[] WaitAllDead(int[] pids, TimeSpan timeout)
{
    var sw = Stopwatch.StartNew(); int[] alive = pids;
    while (sw.Elapsed < timeout && (alive = pids.Where(JobObject.IsAlive).ToArray()).Length > 0) Thread.Sleep(10);
    return alive;
}

static void TryKill(int pid) { try { using var p = Proc.GetProcessById(pid); p.Kill(true); } catch { } }

static double Median(List<double> xs) { var s = xs.OrderBy(x => x).ToList(); return s.Count == 0 ? 0 : s[s.Count / 2]; }

static string? ArgValue(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

record RegistryEntry(string Kind, int Pid, long StartTicks);

static partial class Native
{
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
}
