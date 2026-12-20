using System.Diagnostics;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public class CredentialStoreTests
{
    [Fact]
    public void Stale_credential_cleanup_preserves_real_accounts_and_tests_with_recent_writes()
    {
        var cutoff = DateTime.UtcNow;
        var old = cutoff.AddDays(-1);
        var stale = TestCredentialCleanup.StalePrefixes([
            ("KanbanShift/jira-api-token/1", old),
            ("KanbanShift-Test-unrelated/token/1", old),
            ("KanbanShift-Test-aaaaaaaa/token/1", old),
            ("KanbanShift-Test-aaaaaaaa/token/2", cutoff),
            ("KanbanShift-Test-bbbbbbbb/token/1", old),
            ("KanbanShift-Test-F29-1234abcd/token/1", old),
        ], cutoff);
        Assert.Equal(["KanbanShift-Test-bbbbbbbb", "KanbanShift-Test-F29-1234abcd"], stale);
    }

    [Fact]
    public void Write_read_delete_roundtrip_with_unicode()
    {
        var store = new CredentialStore("KanbanShift-Test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            store.Write("api-key", "p1", "sk-test-unicode-key-🔑");
            Assert.Equal("sk-test-unicode-key-🔑", store.Read("api-key", "p1"));
            store.Write("api-key", "p1", "rotated");
            Assert.Equal("rotated", store.Read("api-key", "p1"));
        }
        finally
        {
            Assert.True(store.Delete("api-key", "p1"));
        }
        Assert.Null(store.Read("api-key", "p1"));
        Assert.False(store.Delete("api-key", "p1"));
    }

    [Fact]
    public void Large_secrets_are_split_into_parts_and_cleaned_up()
    {
        var store = new CredentialStore("KanbanShift-Test-" + Guid.NewGuid().ToString("N")[..8]);
        var big = string.Concat(Enumerable.Repeat("token-🔑-", 900));
        try
        {
            store.Write("oauth", "c1", big);
            Assert.Equal(big, store.Read("oauth", "c1"));
            store.Write("oauth", "c1", "small");
            Assert.Equal("small", store.Read("oauth", "c1"));
            Assert.Null(new CredentialStore(store.Target("oauth", "c1").Split('/')[0]).Read("oauth", "c1#2"));
            store.Write("oauth", "c1", big);
        }
        finally
        {
            Assert.True(store.Delete("oauth", "c1"));
        }

        Assert.Null(store.Read("oauth", "c1"));
        Assert.Null(store.Read("oauth", "c1#1"));

        store.Write("a", "1", "x");
        store.Write("b", "2", big);
        Assert.Equal(1 + 1 + (System.Text.Encoding.UTF8.GetByteCount(big) + 2559) / 2560, store.DeleteAll());
        Assert.Null(store.Read("b", "2"));
        Assert.Equal(0, store.DeleteAll());
    }
}

public class ProcessTests
{
    private static async Task<(TestDb Db, ProcessRegistry Registry, ProcessLauncher Launcher)> SetupAsync()
    {
        var t = await TestDb.CreateAsync();
        var registry = new ProcessRegistry(t.Db, TimeProvider.System, NullLogger<ProcessRegistry>.Instance);
        return (t, registry, new ProcessLauncher(registry, new SecretRedactor()));
    }

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public async Task Kill_terminates_whole_tree_and_updates_registry()
    {
        var (t, registry, launcher) = await SetupAsync();
        await using var _ = t;
        // cmd → ping (grandchild): both must die with the session job.
        await using var p = await launcher.StartAsync(new ProcessSpec(Cmd, ["/c", "ping -n 60 127.0.0.1 > nul"], Path.GetTempPath(), "test"));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        int[] tree;
        while ((tree = p.Job.ProcessIds()).Length < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(tree.Length >= 2, "expected cmd + ping in the session job");

        await p.KillAsync();
        Assert.All(tree, pid => Assert.False(ProcessInfo.IsAlive(pid)));
        await using var r = await t.Db.OpenReadAsync();
        Assert.Equal("killed", await Dapper.SqlMapper.ExecuteScalarAsync<string>(r, "SELECT status FROM processes WHERE id=@id", new
        {
            id = p.RegistryId
        }));
    }

    [Fact]
    public async Task Child_environment_excludes_provider_secrets()
    {
        var (t, _, launcher) = await SetupAsync();
        await using var _ = t;
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-ant-should-not-leak");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "sk-should-not-leak");
        try
        {
            await using var p = await launcher.StartAsync(new ProcessSpec(Cmd, ["/c", "set"], Path.GetTempPath(), "test",
                InjectEnvironment: new Dictionary<string, string> { ["KS_INJECTED"] = "yes" }));
            var output = await p.Process.StandardOutput.ReadToEndAsync();
            await p.Process.WaitForExitAsync();
            Assert.DoesNotContain("should-not-leak", output, StringComparison.Ordinal);
            Assert.Contains("KS_INJECTED=yes", output, StringComparison.Ordinal);
            Assert.Contains("SystemRoot=", output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
        }
    }

    [Fact]
    public async Task Recovery_kills_matching_orphan_but_never_a_reused_pid()
    {
        var (t, registry, _) = await SetupAsync();
        await using var _ = t;
        using var orphan = Process.Start(new ProcessStartInfo(Cmd, "/c ping -n 60 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true })!;
        await registry.RegisterAsync("agent", orphan.Id, ProcessInfo.CreationTimeUtcTicks(orphan.Id)!.Value, "cmd", null, null);
        var self = Environment.ProcessId;
        await registry.RegisterAsync("reused", self, ProcessInfo.CreationTimeUtcTicks(self)!.Value - 1, "x", null, null);
        await registry.RegisterAsync("gone", 999_999, 1, "y", null, null);

        var decisions = (await registry.RecoverAsync()).ToDictionary(d => d.Kind, d => d.Decision);

        Assert.Equal("killed", decisions["agent"]);
        Assert.Equal("pid-reused-not-killed", decisions["reused"]);
        Assert.Equal("gone", decisions["gone"]);
        Assert.True(orphan.WaitForExit(5000));
        Assert.True(ProcessInfo.IsAlive(self));
        Assert.Empty(await registry.RecoverAsync()); // nothing left marked running
    }

    [Fact]
    public async Task Stop_with_new_process_group_terminates_tree_cleanly()
    {
        var (t, _, launcher) = await SetupAsync();
        await using var _ = t;
        await using var p = await launcher.StartAsync(new ProcessSpec(Cmd, ["/c", "ping -n 60 127.0.0.1 > nul"], Path.GetTempPath(), "test", NewProcessGroup: true));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        int[] tree;
        while ((tree = p.Job.ProcessIds()).Length < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(tree.Length >= 2, "expected cmd + ping in the session job");

        await p.StopAsync(TimeSpan.FromSeconds(5));
        Assert.All(tree, pid => Assert.False(ProcessInfo.IsAlive(pid)));
        await using var r = await t.Db.OpenReadAsync();
        var status = await Dapper.SqlMapper.ExecuteScalarAsync<string>(r, "SELECT status FROM processes WHERE id=@id", new
        {
            id = p.RegistryId
        });
        Assert.NotEqual("running", status);
    }
}
