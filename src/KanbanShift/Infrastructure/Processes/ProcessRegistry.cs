using System.ComponentModel;
using Dapper;
using KanbanShift.Infrastructure.Sqlite;
using Microsoft.Extensions.Logging;

namespace KanbanShift.Infrastructure.Processes;

public sealed record OrphanDecision(string Id, int Pid, string Kind, string Decision);

/// <summary>
/// D9 Process Registry keyed by (pid, creation time). On startup, entries still marked running are resolved:
/// same pid + same creation time → orphan → kill tree; different creation time → PID reused → never kill; gone → mark gone.
/// </summary>
public sealed class ProcessRegistry(SqliteDatabase db, TimeProvider time, ILogger<ProcessRegistry> logger)
{
    public async Task<string> RegisterAsync(string kind, int pid, long startTicks, string commandLineRedacted, string? sessionId,
        string? workspaceId, CancellationToken ct = default)
    {
        var id = Ulid.NewUlid(time.GetUtcNow());
        await db.WriteAsync((c, tx) => c.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO processes(id, kind, pid, process_start_time, session_id, workspace_id, command_line_redacted, status, started_at)
            VALUES (@id, @kind, @pid, @startTicks, @sessionId, @workspaceId, @commandLineRedacted, 'running', @now)
            """,
            new
            {
                id,
                kind,
                pid,
                startTicks,
                sessionId,
                workspaceId,
                commandLineRedacted,
                now = time.GetUtcNow().ToUnixTimeMilliseconds()
            },
            tx, cancellationToken: ct)), ct).ConfigureAwait(false);
        return id;
    }

    public Task MarkEndedAsync(string id, string status, int? exitCode) =>
        db.WriteAsync((c, tx) => c.ExecuteAsync(
            "UPDATE processes SET status = @status, exit_code = @exitCode, ended_at = @now WHERE id = @id AND status = 'running'",
            new
            {
                id,
                status,
                exitCode,
                now = time.GetUtcNow().ToUnixTimeMilliseconds()
            }, tx));

    internal Func<System.Diagnostics.Process, CancellationToken, Task>? TerminateOrphanAsync { get; set; }

    public async Task<IReadOnlyList<OrphanDecision>> RecoverAsync(CancellationToken ct = default)
    {
        List<(string Id, long Pid, long StartTicks, string Kind)> rows;
        await using (var c = await db.OpenReadAsync(ct).ConfigureAwait(false))
        {
            rows = (await c.QueryAsync<(string, long, long, string)>(
                "SELECT id, pid, process_start_time, kind FROM processes WHERE status = 'running'").ConfigureAwait(false)).ToList();
        }

        var decisions = new List<OrphanDecision>();
        foreach (var (id, pid64, startTicks, kind) in rows)
        {
            var pid = (int)pid64;
            string? status = null;
            string decision;
            try
            {
                // Pin the kernel process handle BEFORE validating creation time so Windows cannot reuse the PID in between (D9).
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                var now = ProcessInfo.CreationTimeUtcTicks(p.SafeHandle);
                if (now is null)
                {
                    status = "gone";
                    decision = "gone";
                }
                else if (now.Value != startTicks)
                {
                    status = "gone";
                    decision = "pid-reused-not-killed";
                }
                else
                {
                    if (TerminateOrphanAsync is { } terminate)
                    {
                        await terminate(p, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        p.Kill(entireProcessTree: true);
                        await p.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    }

                    status = "orphan_killed";
                    decision = "killed";
                }
            }
            catch (Win32Exception ex)
            {
                // Access denied: probe read-only to distinguish PID reuse / gone from an unkillable still-matching orphan.
                var probed = ProcessInfo.CreationTimeUtcTicks(pid);
                if (probed is null)
                {
                    status = "gone";
                    decision = "gone";
                }
                else if (probed.Value != startTicks)
                {
                    status = "gone";
                    decision = "pid-reused-not-killed";
                }
                else
                {
                    decision = "kill-failed";
                    logger.LogWarning(ex, "Could not terminate orphan {Kind} process {Pid}; keeping registry row active for retry.", kind, pid);
                }
            }
            catch (TimeoutException)
            {
                decision = "kill-timeout";
                logger.LogWarning("Timed out waiting for orphan {Kind} process {Pid} to exit; keeping registry row active for retry.", kind, pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                status = "gone";
                decision = "gone";
            }

            if (status is not null)
            {
                await MarkEndedAsync(id, status, null).ConfigureAwait(false);
            }

            decisions.Add(new OrphanDecision(id, pid, kind, decision));
            if (decision == "killed")
            {
                logger.LogWarning("Killed orphan {Kind} process {Pid} left by a previous run.", kind, pid);
            }
        }

        return decisions;
    }
}
