using System.Net;
using System.Text;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>A plain document written as Markdown or HTML. All text is escaped here, so callers pass raw text only.</summary>
internal sealed class ReportDocument(bool html)
{
    // The file is opened outside KanbanShift: it runs nothing and loads nothing.
    private const string Head = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>TITLE</title>
        <style>
        body { font: 15px/1.5 system-ui, sans-serif; color: #0f0f0e; background: #fff; max-width: 960px; margin: 32px auto; padding: 0 16px; }
        h1 { font-size: 24px; } h2 { font-size: 18px; margin-top: 32px; } h3 { font-size: 15px; margin-top: 24px; }
        table { border-collapse: collapse; width: 100%; } th, td { border: 1px solid #dcdbd6; padding: 6px 8px; text-align: left; vertical-align: top; overflow-wrap: anywhere; }
        pre { background: #f3f3f1; padding: 12px; white-space: pre-wrap; overflow-wrap: anywhere; }
        </style>
        </head>
        <body>

        """;

    private readonly StringBuilder _text = new();

    public void Title(string text)
    {
        if (html)
        {
            _text.Append(Head.Replace("TITLE", Escape(text), StringComparison.Ordinal));
        }

        Heading(1, text);
    }

    public void Heading(int level, string text)
    {
        if (html)
        {
            _text.Append("<h").Append(level).Append('>').Append(Escape(text)).Append("</h").Append(level).Append(">\n");
        }
        else
        {
            _text.Append('#', level).Append(' ').Append(Escape(text)).Append("\n\n");
        }
    }

    public void Paragraph(string text)
    {
        var escaped = Escape(text);
        _text.Append(html ? $"<p>{escaped}</p>\n" : escaped + "\n\n");
    }

    public void List(IEnumerable<string> items)
    {
        if (html)
        {
            _text.Append("<ul>\n");
        }

        foreach (var item in items)
        {
            _text.Append(html ? $"<li>{Escape(item)}</li>\n" : $"- {Escape(item)}\n");
        }

        _text.Append(html ? "</ul>\n" : "\n");
    }

    public void Table(string[] headers, IEnumerable<string[]> rows)
    {
        if (html)
        {
            _text.Append("<table>\n<thead><tr>").AppendJoin("", headers.Select(h => $"<th>{Escape(h)}</th>")).Append("</tr></thead>\n<tbody>\n");
            foreach (var row in rows)
            {
                _text.Append("<tr>").AppendJoin("", row.Select(cell => $"<td>{Escape(cell)}</td>")).Append("</tr>\n");
            }

            _text.Append("</tbody>\n</table>\n");
            return;
        }

        _text.Append("| ").AppendJoin(" | ", headers.Select(Escape)).Append(" |\n|").Append(string.Concat(headers.Select(_ => " --- |"))).Append('\n');
        foreach (var row in rows)
        {
            _text.Append("| ").AppendJoin(" | ", row.Select(Escape)).Append(" |\n");
        }

        _text.Append('\n');
    }

    public void Code(string text)
    {
        if (html)
        {
            _text.Append("<pre>").Append(WebUtility.HtmlEncode(text)).Append("</pre>\n");
            return;
        }

        // A fence longer than any run of backticks inside cannot be closed by the text.
        var longest = 0;
        var run = 0;
        foreach (var ch in text)
        {
            run = ch == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        var fence = new string('`', Math.Max(3, longest + 1));
        _text.Append(fence).Append("text\n").Append(text.ReplaceLineEndings("\n").TrimEnd('\n')).Append('\n').Append(fence).Append("\n\n");
    }

    public override string ToString() => html ? _text + "</body>\n</html>\n" : _text.ToString().TrimEnd('\n') + "\n";

    private string Escape(string text)
    {
        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        if (html)
        {
            return WebUtility.HtmlEncode(line);
        }

        var b = new StringBuilder(line.Length + 16);
        foreach (var ch in line)
        {
            switch (ch)
            {
                case '<':
                    b.Append("&lt;");
                    break;
                case '>':
                    b.Append("&gt;");
                    break;
                case '&':
                    b.Append("&amp;");
                    break;
                case '\\' or '`' or '*' or '_' or '[' or ']' or '|' or '#' or '~' or '!':
                    b.Append('\\').Append(ch);
                    break;
                default:
                    b.Append(ch);
                    break;
            }
        }

        return b.ToString();
    }
}
