using System.Globalization;
using System.Text;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>One failing command as the next Implement run reads it.</summary>
internal sealed record FailedCommand(string Name, string Command, int? ExitCode, string Output);

/// <summary>What the agent must do about failing tests. The instruction comes first, because a long note is cut at the end.</summary>
internal static class TestNotes
{
    private const int CasesBudget = 1_800;
    private const int OutputBudget = 2_800;

    public const string FixCode =
        "Fix the code so that these tests pass. Do not change, skip or delete existing tests.";

    public const string UserFixCode =
        "The user decided that the tests are right. " + FixCode;

    public static string UpdateTests(IReadOnlyList<TestCaseDto> outdated)
    {
        var note = new StringBuilder("The user decided that the expected behaviour changed and allows you to update ");
        if (outdated.Count == 0)
        {
            return note.Append("the outdated test. Change only the expectation that is outdated. Do not skip or delete any test. "
                               + "Fix the code for every other failure.").ToString();
        }

        note.AppendLine("these tests:");
        foreach (var test in outdated.Take(20))
        {
            note.Append("- ").AppendLine(Name(test));
        }

        return note.Append("Change only these tests, and only the expectation that is outdated. Do not skip or delete any test. "
                           + "Fix the code for every other failure.").ToString();
    }

    public static string Build(string instruction, IReadOnlyList<FailedCommand> commands, IReadOnlyList<TestCaseDto> cases)
    {
        var note = new StringBuilder(instruction).AppendLine().AppendLine();
        var failed = cases.Where(c => c.Status == "failed").ToList();
        if (failed.Count > 0)
        {
            var list = new StringBuilder("Failing tests:\n");
            foreach (var test in failed)
            {
                list.Append("- ").Append(Name(test));
                if (test.CauseDetail is { Length: > 0 } reason)
                {
                    list.Append(" — ").Append(reason);
                }

                list.AppendLine();
                if (test.Expected is not null || test.Actual is not null)
                {
                    list.Append("  Expected: ").Append(Cut(test.Expected ?? "", 200)).Append(" Actual: ").AppendLine(Cut(test.Actual ?? "", 200));
                }
                else if (test.Error is { Length: > 0 } error)
                {
                    list.Append("  ").AppendLine(Cut(error, 300));
                }
            }

            note.AppendLine(Cut(list.ToString(), CasesBudget));
        }

        note.AppendLine("These verification commands failed:");
        var budget = (failed.Count > 0 ? OutputBudget / 2 : OutputBudget) / Math.Max(1, commands.Count);
        foreach (var command in commands)
        {
            note.Append("- ").Append(command.Name).Append(" (`").Append(command.Command).Append("`) exited with ")
                .AppendLine(command.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "no code");
            note.AppendLine("```").AppendLine(command.Output.Length > budget ? command.Output[^budget..] : command.Output).AppendLine("```");
        }

        return note.ToString();
    }

    public static string Name(TestCaseDto test)
    {
        var place = test.File is null ? "" : $" ({test.File}{(test.Line is { } line ? ":" + line.ToString(CultureInfo.InvariantCulture) : "")})";
        return Cut(test.Title, 200) + place;
    }

    public static string Cut(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}
