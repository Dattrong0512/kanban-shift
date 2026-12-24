using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace KanbanShift.Infrastructure.Text;

/// <summary>
/// Turns the HTML that some Jira servers send for a description into Markdown, so people, agents and the search for acceptance criteria read
/// text and not tags. Text that is not HTML stays as it is.
/// </summary>
internal static partial class HtmlToMarkdown
{
    public static string Convert(string text)
    {
        if (!StartsWithTag().IsMatch(text) || !text.Contains("</", StringComparison.Ordinal))
        {
            return text;
        }

        var output = new StringBuilder(text.Length);
        var lists = new Stack<(bool Ordered, int Count)>();
        var links = new Stack<string?>();
        var preformatted = false;
        var cells = 0;
        var rows = 0;
        string? skipUntil = null;

        foreach (Match token in Token().Matches(text))
        {
            var name = token.Groups["name"].Value.ToLowerInvariant();
            var closing = token.Groups["close"].Success;

            if (skipUntil is not null)
            {
                if (closing && name == skipUntil)
                {
                    skipUntil = null;
                }

                continue;
            }

            if (token.Groups["text"].Success)
            {
                var value = WebUtility.HtmlDecode(token.Value).Replace('\u00A0', ' ');
                AppendText(output, preformatted ? value : Spaces().Replace(value, " "), preformatted);
                continue;
            }

            switch (name)
            {
                case "script" or "style":
                    skipUntil = closing ? null : name;
                    break;
                case "br":
                    output.Append(lists.Count > 0 || cells > 0 ? " " : "\n");
                    break;
                case "p" or "div" or "blockquote" or "section" or "table":
                    if (cells == 0 && (lists.Count == 0 || closing))
                    {
                        EnsureBreak(output, lists.Count > 0 ? 1 : 2);
                    }

                    rows = name == "table" ? 0 : rows;
                    break;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    EnsureBreak(output, 2);
                    output.Append(closing ? "" : new string('#', name[1] - '0') + " ");
                    break;
                case "ul" or "ol":
                    if (closing)
                    {
                        lists.TryPop(out _);
                    }
                    else
                    {
                        lists.Push((name == "ol", 0));
                    }

                    EnsureBreak(output, lists.Count == 0 || (!closing && lists.Count == 1) ? 2 : 1);
                    break;
                case "li" when !closing:
                    var list = lists.TryPop(out var open) ? open with { Count = open.Count + 1 } : (Ordered: false, Count: 1);
                    lists.Push(list);
                    EnsureBreak(output, 1);
                    output.Append(' ', (lists.Count - 1) * 3).Append(list.Ordered ? $"{list.Count}. " : "- ");
                    break;
                case "pre":
                    if (!closing)
                    {
                        EnsureBreak(output, 2);
                    }

                    preformatted = !closing;
                    output.Append(closing && output is [.., not '\n'] ? "\n```" : "```").Append(closing ? "\n\n" : "\n");
                    break;
                case "code" or "tt" when !preformatted:
                    output.Append('`');
                    break;
                case "strong" or "b":
                    Mark(output, "**", closing);
                    break;
                case "em" or "i":
                    Mark(output, "*", closing);
                    break;
                case "a":
                    if (!closing)
                    {
                        var target = Attribute(token.Value, "href");
                        links.Push(target is not null && target.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? target : null);
                        output.Append(links.Peek() is null ? "" : "[");
                    }
                    else if (links.TryPop(out var link) && link is not null)
                    {
                        output.Append("](").Append(link).Append(')');
                    }

                    break;
                case "img" when Attribute(token.Value, "alt") is { Length: > 0 } alt:
                    output.Append('[').Append("Image: ").Append(alt).Append(']');
                    break;
                case "hr":
                    EnsureBreak(output, 2);
                    output.Append("---\n\n");
                    break;
                case "tr":
                    if (!closing)
                    {
                        EnsureBreak(output, 1);
                        cells = 0;
                    }
                    else if (cells > 0)
                    {
                        output.Append(" |\n");
                        rows++;
                        if (rows == 1)
                        {
                            output.Append('|').Insert(output.Length, " --- |", cells).Append('\n');
                        }

                        cells = 0;
                    }

                    break;
                case "td" or "th" when !closing:
                    output.Append(cells == 0 ? "| " : " | ");
                    cells++;
                    break;
            }
        }

        return ManyBreaks().Replace(output.ToString(), "\n\n").Trim();
    }

    private static void AppendText(StringBuilder output, string value, bool preformatted)
    {
        // Space between two blocks means nothing in HTML, and would indent the next line in Markdown.
        output.Append(!preformatted && (output.Length == 0 || output[^1] is '\n' or ' ') ? value.TrimStart() : value);
    }

    /// <summary>Emphasis marks must touch the text, and a mark that holds nothing would show as stars.</summary>
    private static void Mark(StringBuilder output, string mark, bool closing)
    {
        if (!closing)
        {
            output.Append(mark);
            return;
        }

        var end = output.Length;
        while (end > 0 && output[end - 1] == ' ')
        {
            end--;
        }

        var spaces = output.Length - end;
        output.Length = end;
        if (end >= mark.Length && output.ToString(end - mark.Length, mark.Length) == mark)
        {
            output.Length = end - mark.Length;
        }
        else
        {
            output.Append(mark);
        }

        output.Append(' ', spaces);
    }

    private static void EnsureBreak(StringBuilder output, int lines)
    {
        while (output.Length > 0 && output[^1] == ' ')
        {
            output.Length--;
        }

        if (output.Length == 0)
        {
            return;
        }

        var present = 0;
        while (present < output.Length && output[output.Length - 1 - present] == '\n')
        {
            present++;
        }

        output.Append('\n', Math.Max(0, lines - present));
    }

    private static string? Attribute(string tag, string name)
    {
        var match = Regex.Match(tag, $@"\s{name}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? WebUtility.HtmlDecode(match.Groups["v"].Value).Trim() : null;
    }

    [GeneratedRegex(@"^\s*<(?:p|div|span|h[1-6]|ul|ol|table|strong|b|em|i|a|blockquote|section|pre|br|img|hr)(?:\s[^<>]*)?/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StartsWithTag();

    [GeneratedRegex(@"<!--.*?-->|<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9:-]*)(?:\s(?:[^<>""']|""[^""]*""|'[^']*')*)?/?>|(?<text>[^<]+|<)", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ManyBreaks();
}
