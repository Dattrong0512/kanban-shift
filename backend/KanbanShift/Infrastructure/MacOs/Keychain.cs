using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>
/// The user's login keychain, through <c>/usr/bin/security</c>. An item that KanbanShift created itself would belong to one build of it, so macOS
/// would ask for the password again after every update. Values go through standard input, never through arguments that other programs can see.
/// </summary>
internal static partial class Keychain
{
    private const string Program = "/usr/bin/security";
    private const string Account = "KanbanShift";
    private const int NotFound = 44;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static void Write(string target, byte[] value)
    {
        // The interactive mode reads lines of at most 4096 bytes. CredentialStore splits longer secrets.
        var (exitCode, output) = Run(["-i"], $"add-generic-password -U -a {Account} -s \"{Name(target)}\" -w \"{Convert.ToBase64String(value)}\"\n");
        // This mode reports a failed command only as text.
        if (exitCode != 0 || output.Contains("SecKeychain", StringComparison.Ordinal))
        {
            throw new Win32Exception("The macOS Keychain did not store the secret.");
        }
    }

    public static byte[]? Read(string target)
    {
        var (exitCode, output) = Run(["find-generic-password", "-a", Account, "-s", Name(target), "-w"]);
        return exitCode switch
        {
            0 => Convert.FromBase64String(output.Trim()),
            NotFound => null,
            _ => throw new Win32Exception(exitCode, "The macOS Keychain did not return the secret."),
        };
    }

    /// <returns>False when there was no such item.</returns>
    public static bool Delete(string target) =>
        Run(["delete-generic-password", "-a", Account, "-s", Name(target)]).ExitCode switch
        {
            0 => true,
            NotFound => false,
            var exitCode => throw new Win32Exception(exitCode, "The macOS Keychain did not delete the secret."),
        };

    /// <summary>Names and times only. Without <c>-d</c> the command does not read any secret.</summary>
    public static IReadOnlyList<(string Name, DateTime WrittenUtc)> List(string prefix)
    {
        var (exitCode, output) = Run(["dump-keychain"]);
        if (exitCode != 0)
        {
            throw new Win32Exception(exitCode, "The macOS Keychain could not be listed.");
        }

        return Parse(output).Where(item => item.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }

    internal static IEnumerable<(string Name, DateTime WrittenUtc)> Parse(string dump)
    {
        foreach (var item in dump.Split("\nkeychain: "))
        {
            if (Service().Match(item) is { Success: true } service && Modified().Match(item) is { Success: true } modified)
            {
                yield return (service.Groups[1].Value, DateTime.ParseExact(modified.Groups[1].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
            }
        }
    }

    private static string Name(string target) =>
        target.AsSpan().IndexOfAny(['"', '\\', '\n', '\r']) < 0 ? target : throw new ArgumentException("The name has a character that is not allowed.", nameof(target));

    private static (int ExitCode, string Output) Run(string[] arguments, string? input = null)
    {
        var start = new ProcessStartInfo(Program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null)
        {
            process.StandardInput.Write(input);
        }

        process.StandardInput.Close();
        if (!process.WaitForExit(Limit))
        {
            // A locked keychain asks for its password in a window.
            process.Kill();
            throw new Win32Exception("The macOS Keychain did not answer. Unlock it and try again.");
        }

        return (process.ExitCode, input is null ? output.GetAwaiter().GetResult() : output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
    }

    [GeneratedRegex("\"svce\"<blob>=\"([^\"]*)\"")]
    private static partial Regex Service();

    [GeneratedRegex("\"mdat\"<timedate>=\\S+\\s+\"(\\d{14})Z")]
    private static partial Regex Modified();
}
