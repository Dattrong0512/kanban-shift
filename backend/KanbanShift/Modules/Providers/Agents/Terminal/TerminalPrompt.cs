using System.Text;
using System.Text.RegularExpressions;
using KanbanShift.Modules.Terminals.Contracts;

namespace KanbanShift.Modules.Providers.Agents.Terminal;

/// <summary>
/// Types a message into the input box of a CLI. The text is pasted first, and Enter follows only when the CLI shows it. A dialog, for example an
/// update offer or the question whether a folder is trusted, does not show pasted text, so the app never answers one by accident.
/// </summary>
internal sealed partial class TerminalPrompt(TimeProvider time)
{
    private const int KeptCharacters = 64 * 1024;
    private const int ComparedCharacters = 12;
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PollTime = TimeSpan.FromMilliseconds(50);

    private readonly Lock _lock = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _screen = new();

    [GeneratedRegex(@"\e\][^\a\e]*(?:\a|\e\\)|\e\[[0-?]*[ -/]*[@-~]|\e[()][0-9A-B]|\e.")]
    private static partial Regex Sequences();

    [GeneratedRegex(@"\[Pasted[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex PastedMark();

    public void Receive(ReadOnlyMemory<byte> bytes)
    {
        lock (_lock)
        {
            var characters = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            var count = _decoder.GetChars(bytes.Span, characters, flush: false);
            _screen.Append(characters, 0, count);
            if (_screen.Length > KeptCharacters)
            {
                _screen.Remove(0, _screen.Length - KeptCharacters);
            }
        }
    }

    /// <returns>False when the CLI did not show the text within <paramref name="patience"/>. Then nothing was sent.</returns>
    public async Task<bool> SubmitAsync(ITerminalProgram program, string text, TimeSpan patience, CancellationToken ct)
    {
        var clean = Clean(text);
        var deadline = time.GetTimestamp();
        while (!program.AcceptsPaste)
        {
            if (time.GetElapsedTime(deadline) > patience || program.Exited.IsCompleted)
            {
                return false;
            }

            await Task.Delay(PollTime, time, ct).ConfigureAwait(false);
        }

        lock (_lock)
        {
            _screen.Clear();
        }

        await program.WriteAsync("\e[200~" + clean + "\e[201~", ct).ConfigureAwait(false);
        var pasted = time.GetTimestamp();
        while (!Shows(clean))
        {
            if (time.GetElapsedTime(pasted) > patience || program.Exited.IsCompleted)
            {
                return false;
            }

            await Task.Delay(PollTime, time, ct).ConfigureAwait(false);
        }

        // Some CLIs treat an Enter that comes right after pasted text as a new line.
        await Task.Delay(SettleTime, time, ct).ConfigureAwait(false);
        await program.WriteAsync("\r", ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>No escape sequences and no control characters, so a message can neither leave the paste nor press a key.</summary>
    internal static string Clean(string text) =>
        string.Concat(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Where(c => c is '\n' or '\t' || !char.IsControl(c)));

    /// <summary>The CLI draws spaces as cursor moves, so only visible characters are compared.</summary>
    internal bool Shows(string text)
    {
        string screen;
        lock (_lock)
        {
            screen = _screen.ToString();
        }

        var plain = Sequences().Replace(screen, "");
        if (PastedMark().IsMatch(plain))
        {
            return true;
        }

        var wanted = Visible(text);
        return wanted.Length > 0 && Visible(plain).Contains(wanted[..Math.Min(wanted.Length, ComparedCharacters)], StringComparison.Ordinal);
    }

    private static string Visible(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)));
}
