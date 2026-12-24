using System.Text;

namespace KanbanShift.Modules.FormalVerification;

/// <summary>
/// Reads SMT-LIB text of the agent. Z3 scripts can write files and change the solver through commands and options, so only declarations,
/// definitions and assertions pass. KanbanShift adds every other command itself.
/// </summary>
internal static class SmtScript
{
    public const int MaxLength = 40_000;

    private static readonly HashSet<string> Declarations = new(StringComparer.Ordinal)
    {
        "declare-const", "declare-fun", "declare-sort", "declare-datatype", "declare-datatypes", "define-fun", "define-fun-rec", "define-sort", "define-const",
    };

    /// <summary>The problem of the model in words for the agent, or null.</summary>
    public static string? Problem(string declarations, string assumptions, string claim)
    {
        if (declarations.Length + assumptions.Length + claim.Length > MaxLength)
        {
            return "The model is too long.";
        }

        if (!TryForms(declarations, out var declared) || !TryForms(assumptions, out var assumed) || !TryForms(claim, out var claimed))
        {
            return "The parentheses, strings or quoted names do not match.";
        }

        if (declared.FirstOrDefault(f => !Declarations.Contains(Head(f))) is { } wrong)
        {
            return $"declarations may only hold {string.Join(", ", Declarations)}. Not allowed: {Short(wrong)}";
        }

        if (assumed.FirstOrDefault(f => Head(f) != "assert") is { } other)
        {
            return $"assumptions may only hold (assert ...). Not allowed: {Short(other)}";
        }

        return claimed.Count == 1 && !Declarations.Contains(Head(claimed[0])) && Head(claimed[0]) != "assert"
            ? null
            : "claim must be exactly one Boolean expression without assert.";
    }

    /// <summary>The forms at the top level without comments. False when they do not close.</summary>
    public static bool TryForms(string text, out List<string> forms)
    {
        forms = [];
        var form = new StringBuilder();
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == ';')
            {
                while (i < text.Length && text[i] is not ('\n' or '\r'))
                {
                    i++;
                }

                c = '\n';
            }

            if (c is '"' or '|')
            {
                var end = text.IndexOf(c, i + 1);
                if (end < 0)
                {
                    return false;
                }

                form.Append(text, i, end - i + 1);
                i = end;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (depth == 0)
                {
                    Close(forms, form);
                }
                else
                {
                    form.Append(' ');
                }

                continue;
            }

            if (c == '(')
            {
                if (depth == 0)
                {
                    Close(forms, form);
                }

                depth++;
            }

            form.Append(c);
            if (c == ')')
            {
                if (--depth < 0)
                {
                    return false;
                }

                if (depth == 0)
                {
                    Close(forms, form);
                }
            }
        }

        Close(forms, form);
        return depth == 0;
    }

    /// <summary>The parts of one list, or the text itself when it is not a list.</summary>
    public static List<string> Parts(string form) =>
        form.Length > 1 && form[0] == '(' && TryForms(form[1..^1], out var parts) ? parts : [form];

    private static string Head(string form) => Parts(form) is [var head, ..] ? head : "";

    private static void Close(List<string> forms, StringBuilder form)
    {
        if (form.Length > 0)
        {
            forms.Add(form.ToString());
            form.Clear();
        }
    }

    private static string Short(string text) => text.Length > 120 ? text[..120] + "…" : text;
}
