using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using KanbanShift.Infrastructure.MacOs;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Windows;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

public sealed class MacOsTests
{
    private const string GuardFile = "KS_TEST_GUARD_FILE";
    private const string OrphanFile = "KS_TEST_ORPHAN_FILE";

    public static bool IsMac => OperatingSystem.IsMacOS();

    [Fact]
    public void Keychain_list_reads_names_and_times_of_generic_passwords()
    {
        const string Dump = """
            keychain: "/Users/me/Library/Keychains/login.keychain-db"
            version: 512
            class: "genp"
            attributes:
                "acct"<blob>="KanbanShift"
                "mdat"<timedate>=0x32303236313232353034303530365A00  "20261225040506Z\000"
                "svce"<blob>="KanbanShift/oauth/c1"
            keychain: "/Users/me/Library/Keychains/login.keychain-db"
            version: 512
            class: "genp"
            attributes:
                "acct"<blob>="me"
                "mdat"<timedate>=0x32303236313232353034303530365A00  "20261225040506Z\000"
                "svce"<blob>=<NULL>
            """;

        var item = Assert.Single(Keychain.Parse(Dump.ReplaceLineEndings("\n")));

        Assert.Equal(("KanbanShift/oauth/c1", new DateTime(2026, 12, 25, 4, 5, 6, DateTimeKind.Utc)), item);
    }

    [Fact]
    public void Sign_in_script_quotes_every_value()
    {
        var script = MacTerminalApp.Script("Codex login", "/Applications/My Tools/co'dex", ["login"], new Dictionary<string, string> { ["CODEX_HOME"] = "/Users/me/a $(b)" });

        Assert.Contains("export CODEX_HOME='/Users/me/a $(b)'\n", script, StringComparison.Ordinal);
        Assert.Contains("\n'/Applications/My Tools/co'\\''dex' 'login' || read", script, StringComparison.Ordinal);
    }

    [Fact]
    public void App_icon_holds_the_large_image_of_the_windows_icon()
    {
        var icns = AppBundle.Icon(SystemTrayIcon.LoadEmbeddedIconBytes());

        Assert.Equal("icns"u8, icns.AsSpan(0, 4));
        Assert.Equal((uint)icns.Length, BinaryPrimitives.ReadUInt32BigEndian(icns.AsSpan(4)));
        Assert.Equal("ic08"u8, icns.AsSpan(8, 4));
        Assert.Equal("PNG"u8, icns.AsSpan(17, 3));
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(IsMac))]
    public async Task Job_ends_programs_that_left_the_session_or_lost_their_parent()
    {
        await using var db = await TestDb.CreateAsync();
        var launcher = new ProcessLauncher(new ProcessRegistry(db.Db, TimeProvider.System, NullLogger<ProcessRegistry>.Instance), new SecretRedactor());
        // The second program starts in a session of its own and its parent ends at once. macOS shows the environment only of programs that are not its own.
        const string Script = "perl -e 'use POSIX; exit 0 if fork; POSIX::setsid(); exec @ARGV' \"$0\" -method KanbanShift.Tests.MacOsTests.Orphan_helper; sleep 60; true";
        using var folder = new TempDir();
        var file = Path.Combine(folder.Path, "pid");
        await using var child = await launcher.StartAsync(new ProcessSpec("/bin/sh", ["-c", Script, TestProgram], folder.Path, "test",
            new Dictionary<string, string> { [OrphanFile] = file }));
        await WaitForFileAsync(file);
        var orphan = int.Parse(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, MacProcess.Find(orphan)!.Value.Parent);

        var ids = child.Job.ProcessIds();
        Assert.Contains(child.Process.Id, ids);
        Assert.Contains(orphan, ids);
        await child.KillAsync();

        Assert.All(ids, id => Assert.False(ProcessInfo.IsAlive(id)));
    }

    [Fact]
    public async Task Orphan_helper()
    {
        if (Environment.GetEnvironmentVariable(OrphanFile) is not { } file)
        {
            return;
        }

        await File.WriteAllTextAsync(file + ".new", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), TestContext.Current.CancellationToken);
        File.Move(file + ".new", file);
        await Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    private static string TestProgram => Path.Combine(AppContext.BaseDirectory, "KanbanShift.Tests");

    private static async Task WaitForFileAsync(string file)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(file) && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(IsMac))]
    public async Task Children_end_when_the_program_is_killed()
    {
        using var folder = new TempDir();
        var file = Path.Combine(folder.Path, "pids");
        var start = new ProcessStartInfo(TestProgram, ["-method", "KanbanShift.Tests.MacOsTests.Guard_helper", "-reporter", "silent"])
        {
            Environment = { [GuardFile] = file },
        };
        using var host = Process.Start(start)!;
        await WaitForFileAsync(file);
        var ids = (await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken)).Split(' ').Select(int.Parse).ToList();
        Assert.True(ids.Count >= 2);
        host.Kill();
        await host.WaitForExitAsync(TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        while (ids.Any(ProcessInfo.IsAlive) && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.All(ids, id => Assert.False(ProcessInfo.IsAlive(id)));
    }

    [Fact]
    public async Task Guard_helper()
    {
        if (Environment.GetEnvironmentVariable(GuardFile) is not { } file)
        {
            return;
        }

        await using var db = await TestDb.CreateAsync();
        var launcher = new ProcessLauncher(new ProcessRegistry(db.Db, TimeProvider.System, NullLogger<ProcessRegistry>.Instance), new SecretRedactor());
        await using var child = await launcher.StartAsync(new ProcessSpec(TestOs.Shell, TestOs.ShellArguments(TestOs.WaitInChild), Path.GetTempPath(), "test"));
        int[] ids;
        while ((ids = child.Job.ProcessIds()).Length < 2)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await File.WriteAllTextAsync(file + ".new", string.Join(' ', ids), TestContext.Current.CancellationToken);
        File.Move(file + ".new", file);
        await Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(IsMac))]
    public void Socket_path_is_short_enough_for_macos()
    {
        var identity = new InstanceIdentity(new string('x', 200));

        Assert.StartsWith("/var/folders/", identity.PipeName, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(identity.PipeName) < 104, identity.PipeName);
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(IsMac))]
    public void Login_shell_gives_its_path()
    {
        var path = MacShell.ReadLoginPath("/bin/zsh");

        Assert.NotNull(path);
        Assert.Contains("/usr/bin", path.Split(':'));
    }

    [Fact(Skip = "macOS only", SkipUnless = nameof(IsMac))]
    public async Task Files_go_to_the_trash()
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"kanban-shift-test-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, "text", TestContext.Current.CancellationToken);

        Assert.Empty(await RecycleBin.MoveAsync([file]));

        Assert.False(File.Exists(file));
    }
}
