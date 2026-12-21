using KanbanShift.Modules.Sessions.Contracts;
using KanbanShift.Modules.Terminals.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace KanbanShift.Modules.Terminals;

/// <summary>
/// Lazy DI bridge exposing Terminal -&gt; Chat handoff to the Sessions module without introducing a circular
/// constructor dependency between <see cref="TerminalManager"/> and <c>SessionManager</c> (D21, D33).
/// </summary>
internal sealed class TerminalHandoffAdapter(IServiceProvider services) : ITerminalHandoff
{
    public async Task<TerminalHandoffResult> StopForChatHandoffAsync(string terminalId, string expectedTicketId, CancellationToken ct = default)
    {
        var manager = services.GetRequiredService<TerminalManager>();
        try
        {
            return await manager.StopForChatHandoffAsync(terminalId, expectedTicketId, ct).ConfigureAwait(false);
        }
        catch (TerminalException ex)
        {
            throw new SessionException(ex.Code, ex.Message);
        }
    }
}
