namespace FakeAgents;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--sleep-child")
        {
            await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            return 0;
        }

        if (args.Length == 2 && args[0] == "--serve")
        {
            return await FakePlaywright.ServeAsync(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        if (args is ["--test-runner", var control, .. var words])
        {
            return FakeTestRunner.Run(control, words);
        }

        if (FakeZ3.IsCall(args))
        {
            return FakeZ3.Run(args);
        }

        FakeIo.LogInvocation(args);
        if (FakePlaywright.IsActive)
        {
            return await FakePlaywright.RunAsync(args).ConfigureAwait(false);
        }

        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "gh")
        {
            // GitHub CLI double: KanbanShift asks it for one thing, the address of the new pull request.
            Console.WriteLine("https://github.com/team/app/pull/7");
            return 0;
        }

        var name = typeof(Program).Assembly.GetName().Name;
        return name switch
        {
            "codex" => await FakeCodex.RunAsync(args).ConfigureAwait(false),
            "gemini" => await FakeGemini.RunAsync(args).ConfigureAwait(false),
            _ => await FakeClaude.RunAsync(args).ConfigureAwait(false),
        };
    }
}
