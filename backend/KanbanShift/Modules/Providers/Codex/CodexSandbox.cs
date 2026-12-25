using System.Text.Json.Nodes;

namespace KanbanShift.Modules.Providers.Codex;

internal static class CodexSandbox
{
    public const string Ready = "ready";

    /// <summary>On Windows the sandbox needs a setup and fails open without it. On macOS it is Seatbelt, a part of the system.</summary>
    public static async Task<string?> StatusAsync(CodexRpc rpc, TimeSpan timeout, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Ready;
        }

        var readiness = await rpc.RequestAsync("windowsSandbox/readiness", new JsonObject(), timeout, ct).ConfigureAwait(false);
        return readiness?["status"]?.GetValue<string>();
    }
}
