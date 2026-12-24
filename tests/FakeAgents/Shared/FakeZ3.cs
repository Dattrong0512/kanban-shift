namespace FakeAgents;

/// <summary>
/// Stands in for z3.exe. A comment in the script says what it prints: <c>; z3: sat unsat</c>, and <c>; model: (...)</c> for <c>(get-model)</c>.
/// </summary>
internal static class FakeZ3
{
    public static bool IsCall(string[] args) => args is ["-smt2", ..];

    public static int Run(string[] args)
    {
        var lines = File.ReadAllLines(args[^1]);
        foreach (var answer in Marked(lines, "; z3: ").SelectMany(l => l.StartsWith('(') ? [l] : l.Split(' ')))
        {
            Console.WriteLine(answer);
        }

        if (lines.Contains("(get-model)"))
        {
            foreach (var model in Marked(lines, "; model: "))
            {
                Console.WriteLine(model);
            }
        }

        return 0;
    }

    private static IEnumerable<string> Marked(string[] lines, string mark) => lines.Where(l => l.StartsWith(mark, StringComparison.Ordinal)).Select(l => l[mark.Length..]);
}
