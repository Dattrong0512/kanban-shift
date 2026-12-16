namespace FakeAgents;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        FakeIo.LogInvocation(args);
        var name = typeof(Program).Assembly.GetName().Name;
        return name switch
        {
            "codex" => await FakeCodex.RunAsync(args).ConfigureAwait(false),
            "gemini" => await FakeGemini.RunAsync(args).ConfigureAwait(false),
            "opencode" => await FakeOpenCode.RunAsync(args).ConfigureAwait(false),
            _ => await FakeClaude.RunAsync(args).ConfigureAwait(false),
        };
    }
}
