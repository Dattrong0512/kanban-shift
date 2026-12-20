using System.Text;
using KanbanShift.Infrastructure.Text;

namespace KanbanShift.Modules.Automation.Contracts;

/// <summary>Result of formatting the D24 skill catalog brief section within its character budget.</summary>
public sealed record SkillCatalogLayout(
    string Section,
    IReadOnlyList<string> IncludedLines,
    int IncludedCount,
    int OmittedCount,
    int UsedChars,
    int BudgetChars);

/// <summary>
/// Single shared formatter for the D24 skill catalog brief section, used by both workflow step briefs and the
/// agent-config preview so line formatting, budget enforcement, and omitted counts are always identical.
/// </summary>
public static class SkillCatalogFormatter
{
    /// <summary>D24: character budget for the skill catalog brief section; overflow is reported explicitly instead of truncating silently.</summary>
    public const int DefaultBudget = 1500;

    public static string FormatLine(SkillCatalogEntry skill) =>
        string.IsNullOrWhiteSpace(skill.Description)
            ? $"- {skill.Name} (v{skill.Version})"
            : $"- {skill.Name} (v{skill.Version}): {skill.Description}";

    public static SkillCatalogLayout Build(IReadOnlyList<SkillCatalogEntry> skills, int budget = DefaultBudget)
    {
        if (skills.Count == 0)
        {
            return new SkillCatalogLayout(string.Empty, [], 0, 0, 0, budget);
        }

        var lines = new List<string>(skills.Count);
        foreach (var skill in skills)
        {
            lines.Add(FormatLine(skill));
        }

        var full = FormatBlock(lines, lines.Count, 0);
        if (full.Length <= budget)
        {
            return new SkillCatalogLayout(full, lines, lines.Count, 0, full.Length, budget);
        }

        var included = 0;
        for (var count = 1; count < lines.Count; count++)
        {
            var candidate = FormatBlock(lines, count, lines.Count - count);
            if (candidate.Length <= budget)
            {
                included = count;
            }
            else
            {
                break;
            }
        }

        var omitted = lines.Count - included;
        var section = FormatBlock(lines, included, omitted);
        return new SkillCatalogLayout(section, [.. lines.Take(included)], included, omitted, section.Length, budget);
    }

    private static string FormatBlock(List<string> lines, int count, int omitted)
    {
        var body = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                body.AppendLine();
            }

            body.Append(lines[i]);
        }

        if (omitted > 0)
        {
            if (count > 0)
            {
                body.AppendLine();
            }

            body.Append(omitted == 1 ? "1 more skill omitted" : $"{omitted} more skills omitted");
        }

        var section = new StringBuilder();
        section.AppendLine();
        section.AppendLine("Available skills for this step. Call kanbanshift_get_skill with the skill name to read its full content:");
        UntrustedData.AppendBlock(section, "selected-skills", body.ToString());
        return section.ToString();
    }
}
