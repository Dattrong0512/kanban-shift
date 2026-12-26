using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Hosting;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Modules.FormalVerification.Contracts;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Modules.FormalVerification;

/// <summary>Limits of formal verification. Tests replace the solver.</summary>
public sealed class FormalVerificationOptions
{
    /// <summary>A solver to use instead of the installed one.</summary>
    public string? SolverPath { get; init; }

    public TimeSpan AgentTimeout { get; init; } = TimeSpan.FromMinutes(12);

    public TimeSpan SolverTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Answers of the agent, with the first one.</summary>
    public int MaxRounds { get; init; } = 3;

    public int MaxChecks { get; init; } = 12;

    /// <summary>How often a run looks for a free place while all agents work.</summary>
    public TimeSpan SlotPollInterval { get; init; } = TimeSpan.FromSeconds(2);
}

internal sealed record SolverAnswer(string Result, IReadOnlyList<FormalValueDto> Values, string? Problem);

/// <summary>
/// The Z3 solver (MIT). The installer brings it. A development build downloads the official release once, pinned by version and SHA-256.
/// Every script runs in a Job Object (D9) with limits for time and memory.
/// </summary>
internal sealed class Z3(FormalVerificationOptions options, AppPaths paths, BundledTools bundled, ProcessLauncher launcher, ILogger<Z3> log) : ITool, IDisposable
{
    public const string Version = "5.5.0";
    private static readonly (string Asset, string Hash) Release = OperatingSystem.IsWindows()
        ? ("x64-win", "973A2821A7DF4E4F2DF78CA689F8380CAD98A7A119F4449F80AA141D6001EE5A")
        : RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ("arm64-osx-13.3", "EE0AFC8A316653CF3B81A6AEB715D69FE910B761465D2E9F0D8D42DE2E6BC44B")
            : ("x64-osx-13.3", "20039FC7C6D9298DA5DECA1BEE8D2F38A5AB820080FBAA9B3DF02875F2C286F1");
    private static readonly string Program = OperatingSystem.IsWindows() ? "z3.exe" : "z3";
    private const int MemoryMegabytes = 1024;
    private static readonly Uri Download = new($"https://github.com/Z3Prover/z3/releases/download/z3-{Version}/z3-{Version}-{Release.Asset}.zip");
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string Folder => Path.Combine(paths.Tools, "z3", Version);

    private string? Find()
    {
        var path = options.SolverPath ?? bundled.Tool("z3", Version, Program) ?? Path.Combine(Folder, Program);
        return File.Exists(path) ? path : null;
    }

    public string Name => "Z3 solver";

    public bool IsInstalled => Find() is not null;

    public async Task InstallAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsInstalled)
            {
                return;
            }

            var parent = Path.GetDirectoryName(Folder)!;
            var staging = Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(staging);
            try
            {
                log.LogInformation("Downloading Z3 {Version}.", Version);
                var archive = Path.Combine(staging, "z3.zip");
                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromMinutes(10);
                    await using var input = await http.GetStreamAsync(Download, ct).ConfigureAwait(false);
                    await using var output = File.Create(archive);
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                }

                Extract(archive, Path.Combine(staging, "z3"));
                if (Directory.Exists(Folder))
                {
                    Directory.Delete(Folder, recursive: true);
                }

                Directory.Move(Path.Combine(staging, "z3"), Folder);
            }
            finally
            {
                TryDelete(staging);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new FormalVerificationException("solver_missing", $"The Z3 solver could not be downloaded from github.com. {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Checks the hash first, then takes only the solver, its runtime libraries and the license.</summary>
    internal static void Extract(string archive, string folder, string? hash = null)
    {
        using (var stream = File.OpenRead(archive))
        {
            if (Convert.ToHexString(SHA256.HashData(stream)) != (hash ?? Release.Hash))
            {
                throw new InvalidDataException("The downloaded file is not the expected one.");
            }
        }

        Directory.CreateDirectory(folder);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries.Where(e => e.Name == Program || e.Name == "LICENSE.txt" || (e.Name.Contains("140", StringComparison.Ordinal) && e.Name.EndsWith(".dll", StringComparison.Ordinal))))
        {
            entry.ExtractToFile(Path.Combine(folder, entry.Name));
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(folder, Program), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// First: can the assumptions be true at all? A model that contradicts itself would prove anything. Then: is there a case where they are true
    /// and the claim is false?
    /// </summary>
    public async Task<SolverAnswer> CheckAsync(string declarations, string assumptions, string claim, CancellationToken ct)
    {
        var script = Script(declarations, assumptions, claim);
        var output = await RunAsync(script, ct).ConfigureAwait(false);
        if (output.FirstOrDefault(l => l.StartsWith("(error", StringComparison.Ordinal)) is { } error)
        {
            return new SolverAnswer("invalid", [], error);
        }

        var results = output.Where(l => l is "sat" or "unsat" or "unknown" or "timeout").ToList();
        switch (results)
        {
            case ["unsat", ..]:
                return new SolverAnswer("invalid", [], "The assumptions contradict each other, so they would prove anything.");
            case ["sat", "unsat"]:
                return new SolverAnswer("holds", [], null);
            case ["sat", "sat"]:
                var model = await RunAsync(script + "(get-model)\n", ct).ConfigureAwait(false);
                return new SolverAnswer("violated", Values(string.Join('\n', model.SkipWhile(l => l is "sat"))), null);
            default:
                return new SolverAnswer("unknown", [], "Z3 found no answer within the limits.");
        }
    }

    public static string Script(string declarations, string assumptions, string claim) =>
        $"; What exists\n{declarations.Trim()}\n; What the code does\n{assumptions.Trim()}\n; Possible at all?\n(check-sat)\n"
        + $"; Is there a case that breaks the rule?\n(assert (not\n{claim.Trim()}\n))\n(check-sat)\n";

    /// <summary>The constants of a model. Functions stay as they are printed.</summary>
    internal static IReadOnlyList<FormalValueDto> Values(string model)
    {
        if (!SmtScript.TryForms(model, out var forms) || forms.Count == 0)
        {
            return [];
        }

        var values = new List<FormalValueDto>();
        foreach (var definition in SmtScript.Parts(forms[0]))
        {
            // (define-fun name (arguments) type value)
            if (SmtScript.Parts(definition) is ["define-fun", var name, var arguments, _, var value])
            {
                var plain = SmtScript.Parts(value) is ["-", var number] ? "-" + number : value;
                values.Add(new FormalValueDto(name.Trim('|'), arguments == "()" ? plain : $"{arguments} → {plain}"));
            }
        }

        return values;
    }

    private async Task<IReadOnlyList<string>> RunAsync(string script, CancellationToken ct)
    {
        var solver = Find() ?? throw new FormalVerificationException("solver_missing", "The Z3 solver is not installed.");
        var folder = Path.Combine(paths.Runtime, "formal");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".smt2");
        try
        {
            await File.WriteAllTextAsync(file, script, ct).ConfigureAwait(false);
            var seconds = (int)options.SolverTimeout.TotalSeconds;
            var result = await launcher.RunToEndAsync(new ProcessSpec(solver, ["-smt2", $"-T:{seconds}", $"-memory:{MemoryMegabytes}", file], folder, "z3"),
                options.SolverTimeout + TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return result.TimedOut ? ["timeout"] : [.. result.Stdout.Split('\n').Select(l => l.TrimEnd('\r'))];
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new FormalVerificationException("solver_failed", "Z3 could not run.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    private void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("The files of the Z3 download could not be removed: {Error}", ex.GetType().Name);
        }
    }

    public void Dispose() => _gate.Dispose();
}
