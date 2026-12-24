using System.Globalization;
using System.Text;

namespace KanbanShift.Modules.Usage;

/// <summary>
/// RFC 4180 text. Every text cell is quoted, and one that a spreadsheet would run as a formula gets a leading apostrophe:
/// ticket titles and model names come from outside.
/// </summary>
internal sealed class CsvWriter
{
    private readonly StringBuilder _text = new();

    public void WriteRow(params object?[] cells)
    {
        _text.AppendJoin(',', cells.Select(Format)).Append("\r\n");
    }

    private static string Format(object? cell) => cell switch
    {
        null => "",
        DateTime time => time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        string text => Quote(text),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => Quote(cell.ToString() ?? ""),
    };

    private static string Quote(string text)
    {
        var safe = IsFormula(text) ? "'" + text : text;
        return "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>Leading spaces and control characters are skipped, because some programs drop them before they read the cell.</summary>
    private static bool IsFormula(string text)
    {
        if (text.Length > 0 && text[0] is '\t' or '\r' or '\n')
        {
            return true;
        }

        var start = text.AsSpan().TrimStart();
        return start.Length > 0 && start[0] is '=' or '+' or '-' or '@' or '\uFF1D' or '\uFF0B' or '\uFF0D' or '\uFF20';
    }

    public override string ToString() => _text.ToString();
}
