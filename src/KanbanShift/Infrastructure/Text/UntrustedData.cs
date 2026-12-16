using System.Text;

namespace KanbanShift.Infrastructure.Text;

/// <summary>D24: uniform untrusted-data framing and delimiter neutralization for external Jira/user/memory/skill content.</summary>
public static class UntrustedData
{
    public const string OpenDelimiter = "<<<UNTRUSTED";
    public const string CloseDelimiter = "UNTRUSTED>>>";

    /// <summary>Neutralizes delimiter tokens inside untrusted content so it cannot close or forge an untrusted block.</summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text
            .Replace(CloseDelimiter, "[delimiter]", StringComparison.Ordinal)
            .Replace(OpenDelimiter, "[delimiter]", StringComparison.Ordinal);
    }

    /// <summary>Appends a labelled untrusted block whose content has all framing delimiters neutralized.</summary>
    public static void AppendBlock(StringBuilder target, string label, string content)
    {
        target.Append(OpenDelimiter).Append(' ').AppendLine(label);
        target.AppendLine(Sanitize(content));
        target.AppendLine(CloseDelimiter);
    }

    /// <summary>Returns a labelled untrusted block with neutralized framing delimiters.</summary>
    public static string Wrap(string label, string content)
    {
        var b = new StringBuilder();
        AppendBlock(b, label, content);
        return b.ToString();
    }
}
