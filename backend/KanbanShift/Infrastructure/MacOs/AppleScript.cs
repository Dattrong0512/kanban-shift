using System.Diagnostics;

namespace KanbanShift.Infrastructure.MacOs;

/// <summary>The dialogs of macOS. Texts are arguments of a fixed script, never a part of it.</summary>
internal static class AppleScript
{
    private const string ChooseFolder =
        """
        on run arguments
            tell current application to activate
            return POSIX path of (choose folder with prompt (item 1 of arguments))
        end run
        """;

    private const string ChooseApplication =
        """
        on run arguments
            tell current application to activate
            return POSIX path of (choose application with prompt (item 1 of arguments) as alias)
        end run
        """;

    private const string ShowError =
        """
        on run arguments
            tell current application to activate
            display dialog (item 1 of arguments) with title "KanbanShift" buttons {"OK"} default button 1 with icon stop
        end run
        """;

    private const string ChooseButton =
        """
        on run arguments
            tell current application to activate
            set answer to display dialog (item 1 of arguments) with title "KanbanShift" buttons {"Cancel", item 3 of arguments, item 2 of arguments} default button 3 cancel button 1
            return button returned of answer
        end run
        """;

    /// <returns>Null when the user cancelled.</returns>
    public static Task<string?> ChooseFolderAsync(string prompt, CancellationToken ct) => RunAsync(ChooseFolder, prompt, ct);

    /// <returns>Null when the user cancelled.</returns>
    public static Task<string?> ChooseApplicationAsync(string prompt, CancellationToken ct) => RunAsync(ChooseApplication, prompt, ct);

    public static void Error(string text) => RunAsync(ShowError, text, CancellationToken.None).GetAwaiter().GetResult();

    /// <returns>The text of the button, or null when the user cancelled. The first button is the default.</returns>
    public static string? Choose(string text, string first, string second) => RunAsync(ChooseButton, [text, first, second], CancellationToken.None).GetAwaiter().GetResult();

    private static Task<string?> RunAsync(string script, string text, CancellationToken ct) => RunAsync(script, [text], ct);

    private static async Task<string?> RunAsync(string script, string[] texts, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/usr/bin/osascript")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        foreach (var text in texts)
        {
            start.ArgumentList.Add(text);
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        using var stop = ct.Register(static p => ((Process)p!).Kill(), process);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var output = await process.StandardOutput.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        await error.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        return process.ExitCode == 0 && output.Trim() is { Length: > 0 } answer ? answer : null;
    }
}
