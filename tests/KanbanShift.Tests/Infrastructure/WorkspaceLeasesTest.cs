using Dapper;
using KanbanShift.Modules.Sessions;

namespace KanbanShift.Tests;

/// <summary>D17: one writer per workspace, released by its holder, dropped when the owning process is gone.</summary>
public class WorkspaceLeasesTest
{
    private static async Task<(TestDb Db, WorkspaceLeases Leases)> CreateAsync()
    {
        var db = await TestDb.CreateAsync();
        return (db, new WorkspaceLeases(db.Db, TimeProvider.System));
    }

    [Fact]
    public async Task Second_writer_gets_the_holder_until_the_first_releases()
    {
        var (db, leases) = await CreateAsync();
        await using var _ = db;
        var released = 0;
        leases.Released += () => released++;

        Assert.Null(await leases.TryAcquireAsync(TestOs.Rooted(@"C:\Repo\wt\PROJ-1"), "session", "s1", "t1"));
        Assert.Null(await leases.TryAcquireAsync(TestOs.Rooted(@"C:\Repo\wt\PROJ-1"), "session", "s1", "t1"));
        var holder = await leases.TryAcquireAsync(TestOs.Rooted(@"c:\repo\WT\PROJ-1\"), "verification", "v1", "t1");
        Assert.Equal(("session", "s1"), (holder!.HolderKind, holder.HolderId));
        Assert.Null(await leases.TryAcquireAsync(TestOs.Rooted(@"C:\Repo\wt\PROJ-2"), "verification", "v2", "t2"));

        await leases.ReleaseAsync("s1");

        Assert.Equal(1, released);
        Assert.Null(await leases.TryAcquireAsync(TestOs.Rooted(@"C:\Repo\wt\PROJ-1"), "verification", "v1", "t1"));
        Assert.Equal("v1", (await leases.HolderAsync(TestOs.Rooted(@"C:\REPO\wt\PROJ-1")))!.HolderId);
    }

    [Fact]
    public async Task Leases_of_another_process_are_dropped_on_recovery()
    {
        var (db, leases) = await CreateAsync();
        await using var _ = db;
        await leases.TryAcquireAsync(TestOs.Rooted(@"C:\Repo\a"), "session", "mine", null);
        await db.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO workspace_leases(workspace, holder_kind, holder_id, ticket_id, process_id, process_started_at, acquired_at)
            VALUES (@workspace, 'session', 'dead', NULL, 999999, 1, 1)
            """, new
            {
                workspace = TestOs.Rooted(@"c:\repo\b"),
            }, tx));

        Assert.Equal(1, await leases.RecoverAsync());
        Assert.Null(await leases.HolderAsync(TestOs.Rooted(@"C:\Repo\b")));
        Assert.Equal("mine", (await leases.HolderAsync(TestOs.Rooted(@"C:\Repo\a")))!.HolderId);
    }

    [Fact]
    public async Task Leases_of_a_previous_host_instance_are_dropped_on_recovery()
    {
        await using var db = await TestDb.CreateAsync();
        var previous = new WorkspaceLeases(db.Db, TimeProvider.System);
        var current = new WorkspaceLeases(db.Db, TimeProvider.System);
        Assert.Null(await previous.TryAcquireAsync(TestOs.Rooted(@"C:\Repo\a"), "session", "terminal:t1", "t1"));

        Assert.Equal(1, await current.RecoverAsync());
        Assert.Null(await current.HolderAsync(TestOs.Rooted(@"C:\Repo\a")));
    }
}
