using System.Text;
using System.Text.Json.Nodes;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// Just enough shell parsing for the permission policy (D15): unwrap the shell a provider wraps commands in, split a
/// command line into simple commands on <c>&amp;&amp;</c>, <c>||</c>, <c>;</c>, <c>|</c> and newlines (outside quotes),
/// and tokenize each one. It never runs anything; when in doubt the policy asks the user.
/// </summary>
internal static class ShellCommand
{
    private static readonly string[] ShellWrappers = ["powershell", "pwsh", "bash", "sh", "cmd", "zsh"];

    /// <summary>The command text from a provider's tool input (Claude Bash/PowerShell: string; Codex: string or argv).</summary>
    public static string? FromInput(JsonNode? command)
    {
        if (command is JsonValue v && v.TryGetValue<string>(out var s))
        {
            return Unwrap(s);
        }

        if (command is JsonArray arr)
        {
            var argv = arr.Select(a => a is JsonValue av && av.TryGetValue<string>(out var t) ? t : "").ToList();
            if (TryUnwrapArgv(argv, out var inner))
            {
                return Unwrap(inner);
            }

            return string.Join(' ', argv.Select(Quote));
        }

        return null;
    }

    /// <summary>Strips one or more <c>powershell -Command "…"</c>, <c>bash -lc "…"</c>, <c>cmd /c …</c> layers without altering non-wrapper commands.</summary>
    public static string Unwrap(string commandLine)
    {
        var text = commandLine.Trim();
        for (var depth = 0; depth < 3; depth++)
        {
            if (!TryUnwrapSingle(text, out var inner) || inner == text || inner.Length == 0)
            {
                break;
            }

            text = inner;
        }

        return text;
    }

    private static bool TryUnwrapSingle(string commandLine, out string inner)
    {
        inner = string.Empty;
        if (HasUnclosedQuote(commandLine))
        {
            return false;
        }

        var top = SplitTopLevel(commandLine);
        if (top.Count != 1)
        {
            return false;
        }

        var tokens = Tokenize(top[0]);
        return TryUnwrapArgv(tokens, out inner);
    }

    private static bool TryUnwrapArgv(IReadOnlyList<string> argv, out string inner)
    {
        inner = string.Empty;
        if (argv.Count == 0)
        {
            return false;
        }

        var program = ProgramName(argv[0]);
        if (!ShellWrappers.Contains(program))
        {
            return false;
        }

        for (var i = 1; i < argv.Count; i++)
        {
            var flag = argv[i].ToLowerInvariant();
            if (program is "powershell" or "pwsh")
            {
                if (flag is "-encodedcommand" or "-enc" or "-ec" or "-e")
                {
                    // Base64 commands cannot be read reliably: keep them visible as-is so the policy asks or denies.
                    return false;
                }

                if (flag is "-command" or "-c")
                {
                    if (i + 1 >= argv.Count)
                    {
                        return false;
                    }

                    inner = string.Join(' ', argv.Skip(i + 1)).Trim();
                    return inner.Length > 0;
                }
            }
            else if (program == "cmd")
            {
                if (flag is "/c" or "/k")
                {
                    if (i + 1 >= argv.Count)
                    {
                        return false;
                    }

                    inner = string.Join(' ', argv.Skip(i + 1)).Trim();
                    return inner.Length > 0;
                }
            }
            else if (flag == "-c" || (flag.StartsWith('-') && !flag.StartsWith("--", StringComparison.Ordinal) && flag.Length > 1
                && flag[1..].All(char.IsLetter) && flag.Contains('c')))
            {
                if (i + 1 >= argv.Count)
                {
                    return false;
                }

                inner = argv[i + 1].Trim();
                return inner.Length > 0;
            }

            if (!flag.StartsWith('-') && !flag.StartsWith('/'))
            {
                break;
            }
        }

        return false;
    }

    /// <summary>True when single or double quotes are left unclosed.</summary>
    public static bool HasUnclosedQuote(string commandLine)
    {
        char? quote = null;
        foreach (var ch in commandLine)
        {
            if (quote is not null)
            {
                if (ch == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
            }
        }

        return quote is not null;
    }

    /// <summary>File name without directory and <c>.exe</c>, lower case: <c>C:\Git\bin\bash.exe</c> → <c>bash</c>.</summary>
    public static string ProgramName(string token)
    {
        var name = token.Trim('"', '\'');
        var slash = name.LastIndexOfAny(['\\', '/']);
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.ToLowerInvariant();
    }

    /// <summary>Splits on control operators outside quotes and expands nested shell wrappers. Pipes count as a split: every stage must be acceptable.</summary>
    public static IReadOnlyList<string> Segments(string commandLine) => ExpandSegments(commandLine, 0);

    private static List<string> ExpandSegments(string commandLine, int depth)
    {
        var top = SplitTopLevel(commandLine);
        if (depth >= 3)
        {
            return top;
        }

        var expanded = new List<string>(top.Count);
        foreach (var segment in top)
        {
            if (TryUnwrapSingle(segment, out var inner) && inner != segment)
            {
                expanded.AddRange(ExpandSegments(inner, depth + 1));
            }
            else
            {
                expanded.Add(segment);
            }
        }

        return expanded;
    }

    private static List<string> SplitTopLevel(string commandLine)
    {
        var segments = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (quote is not null)
            {
                current.Append(ch);
                if (ch == quote)
                {
                    quote = null;
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                current.Append(ch);
                continue;
            }

            // A single '&' (background in sh, sequence in cmd) separates commands too, except inside 2>&1 / >&2.
            var isRedirectAmpersand = ch == '&' && i > 0 && commandLine[i - 1] == '>';
            var isOperator = ch is ';' or '\n' or '\r' or '|' || (ch == '&' && !isRedirectAmpersand);
            if (isOperator)
            {
                Flush(segments, current);
                if (i + 1 < commandLine.Length && commandLine[i + 1] == ch && ch is '&' or '|')
                {
                    i++;
                }

                continue;
            }

            current.Append(ch);
        }

        Flush(segments, current);
        return segments;
    }

    private static void Flush(List<string> segments, StringBuilder current)
    {
        var s = current.ToString().Trim();
        if (s.Length > 0)
        {
            segments.Add(s);
        }

        current.Clear();
    }

    /// <summary>Whitespace tokenizer that honours single and double quotes (quotes removed).</summary>
    public static IReadOnlyList<string> Tokenize(string segment)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char? quote = null;
        foreach (var ch in segment)
        {
            if (quote is not null)
            {
                if (ch == quote)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                inToken = true;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }

                continue;
            }

            current.Append(ch);
            inToken = true;
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>Lower case, single spaces, leading <c>VAR=value</c> assignments dropped: the form rules are matched against.</summary>
    public static string Normalize(string segment)
    {
        var tokens = Tokenize(segment).ToList();
        while (tokens.Count > 1 && tokens[0].Contains('=', StringComparison.Ordinal) && !tokens[0].StartsWith('-'))
        {
            tokens.RemoveAt(0);
        }

        if (tokens.Count > 0)
        {
            tokens[0] = ProgramName(tokens[0]);
        }

        return string.Join(' ', tokens).ToLowerInvariant();
    }

    private static string Quote(string token) =>
        token.Any(ch => char.IsWhiteSpace(ch) || ch is ';' or '|' or '&' or '>' or '<')
            ? $"\"{token}\""
            : token;
}
