using KanbanShift.Infrastructure.Windows;

namespace KanbanShift.Infrastructure.Terminals;

/// <summary>Opens terminals in the daemon when it is installed, otherwise in this process.</summary>
public sealed class TerminalHost(ConPtyLauncher local, TerminalDaemon daemon)
{
    /// <param name="meta">What a later run of this app needs to go on with the terminal. It stays in the memory of the daemon.</param>
    public async Task<ITerminalProcess> StartAsync(ConPtySpec spec, string? meta, Action<ReadOnlyMemory<byte>> onOutput, Action<int?>? onExited = null,
        CancellationToken ct = default) =>
        daemon.IsInstalled
            ? await daemon.StartAsync(spec, owner: null, meta, plain: false, onOutput, onExited, ct).ConfigureAwait(false)
            : await local.StartAsync(spec, onOutput, onExited, ct).ConfigureAwait(false);
}
