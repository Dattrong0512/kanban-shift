namespace FakeAgents;

/// <summary>
/// Stands in for Playwright Test: <c>--test-runner folder words</c>. With <c>--config</c> it writes the report and the evidence next to that config, like
/// the real reporter, and returns the exit code from exit.txt. Without it, it only returns the one from plain-exit.txt, or 0.
/// </summary>
internal static class FakeTestRunner
{
    public static int Run(string control, string[] words)
    {
        File.AppendAllText(Path.Combine(control, "calls.txt"), string.Join(' ', words) + Environment.NewLine);
        var at = Array.IndexOf(words, "--config");
        if (at < 0)
        {
            var plain = Path.Combine(control, "plain-exit.txt");
            return File.Exists(plain) ? ExitCode(plain) : 0;
        }

        var directory = Path.GetDirectoryName(words[at + 1])!;
        var output = Directory.CreateDirectory(Path.Combine(directory, "output", "a")).FullName;
        File.WriteAllText(Path.Combine(output, "shot.png"), "png-bytes");
        File.WriteAllText(Path.Combine(output, "video.webm"), "0123456789");
        File.WriteAllText(Path.Combine(output, "trace.zip"), "zip");
        File.WriteAllText(Path.Combine(output, "page.html"), "<script>alert(1)</script>");
        var report = Path.Combine(control, "report.json");
        if (File.Exists(report))
        {
            File.WriteAllText(Path.Combine(directory, "report.json"), File.ReadAllText(report)
                .Replace("EVIDENCE", Json(directory), StringComparison.Ordinal)
                .Replace("WORKSPACE", Json(Directory.GetCurrentDirectory()), StringComparison.Ordinal));
        }

        return ExitCode(Path.Combine(control, "exit.txt"));
    }

    private static int ExitCode(string file) => int.Parse(File.ReadAllText(file), System.Globalization.CultureInfo.InvariantCulture);

    private static string Json(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);
}
