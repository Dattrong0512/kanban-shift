namespace FakeAgents;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        FakeIo.LogInvocation(args);
        var name = typeof(Program).Assembly.GetName().Name;
        return name == "codex"
            ? await FakeCodex.RunAsync(args).ConfigureAwait(false)
            : await FakeClaude.RunAsync(args).ConfigureAwait(false);
    }
}
