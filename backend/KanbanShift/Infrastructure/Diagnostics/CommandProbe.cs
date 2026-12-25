using System.Diagnostics;
using System.Text;
using KanbanShift.Infrastructure.Processes;

namespace KanbanShift.Infrastructure.Diagnostics;

public sealed record ProbeResult(bool Found, string? Path, string? Output, int? ExitCode);

/// <summary>
/// Locates an executable on PATH (honouring PATHEXT, so npm shims like <c>claude.cmd</c> are found) and runs it with
/// fixed arguments to read a version string. Short-lived, no shell, no user-controlled arguments, hard timeout.
/// </summary>
public static class CommandProbe
{
    internal static AsyncLocal<Action?> SpawnObserver { get; } = new();

    /// <summary>Where installers on macOS put commands. An app that did not start in a terminal does not have them on PATH.</summary>
    private static readonly string[] MacFolders =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
        "/opt/homebrew/bin",
        "/usr/local/bin",
    ];

    public static string? Find(string name, string? pathVariable = null)
    {
        var path = pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var folders = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).AsEnumerable();
        if (pathVariable is null && OperatingSystem.IsMacOS())
        {
            folders = folders.Concat(MacFolders);
        }

        foreach (var dir in folders)
        {
            string full;
            try
            {
                full = Path.GetFullPath(dir.Trim('"'));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                continue;
            }

            foreach (var ext in Extensions())
            {
                var candidate = Path.Combine(full, name + ext);
                if (OperatingSystem.IsWindows() ? File.Exists(candidate) : ExecutableFile.IsProgram(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string[] Extensions()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [""];
        }

        // Prefer real executables over shims when both exist.
        return (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.ToLowerInvariant())
            .OrderBy(e => e == ".exe" ? 0 : 1)
            .ToArray();
    }

    public static async Task<ProbeResult> RunAsync(string name, string[] args, TimeSpan timeout, string? workingDirectory = null,
        CancellationToken ct = default)
    {
        var exe = Path.IsPathRooted(name) ? name : Find(name);
        if (exe is null)
        {
            return new ProbeResult(false, null, null, null);
        }

        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["NO_COLOR"] = "1";
        try
        {
            SpawnObserver.Value?.Invoke();
            using var p = Process.Start(psi);
            if (p is null)
            {
                return new ProbeResult(true, exe, null, null);
            }

            p.StandardInput.Close();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = p.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                return new ProbeResult(true, exe, null, null);
            }
            var output = (await stdout.ConfigureAwait(false)).Trim();
            if (output.Length == 0)
            {
                output = (await stderr.ConfigureAwait(false)).Trim();
            }

            return new ProbeResult(true, exe, output, p.ExitCode);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new ProbeResult(true, exe, null, null);
        }
    }
}
