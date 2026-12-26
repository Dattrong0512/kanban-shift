using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.BrowserQa;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.Providers.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KanbanShift.Tests;

/// <summary>Applications of a project with accounts and parameters, how a run uses them, and how they are found and set up.</summary>
public sealed partial class BrowserQaTests
{
    private const string Password = "premium-pass-word-1";
    private const string ApiKey = "customer-api-key-22";

    /// <summary>The body of a save. Accounts: (id, name, password). Parameters: (id, key, value, secret).</summary>
    private static object Body(Setup s, string name = "Customer Portal", string? url = null, string? command = null, string directory = "", string? loginPath = null,
        (string? Id, string Name, string? Password)[]? accounts = null, (string? Id, string Key, string? Value, bool Secret)[]? parameters = null, bool approved = true) => new
        {
            name,
            workingDirectory = directory,
            startCommand = command ?? s.Command,
            url = url ?? s.Url,
            loginPath,
            timeLimitMinutes = 5,
            approved,
            accounts = (accounts ?? []).Select(a => new
            {
                id = a.Id,
                name = a.Name,
                username = a.Name.Replace(' ', '.').ToLowerInvariant() + "@test.com",
                password = a.Password,
                role = a.Name,
            }).ToArray(),
            parameters = (parameters ?? []).Select(p => new
            {
                id = p.Id,
                key = p.Key,
                value = p.Value,
                secret = p.Secret,
            }).ToArray(),
        };

    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;

    private static async Task<string> EverythingInTheDatabaseAsync(Setup s)
    {
        await using var c = await s.Db.OpenReadAsync();
        var tables = await c.QueryAsync<string>("SELECT name FROM sqlite_schema WHERE type = 'table' AND sql NOT LIKE '%VIRTUAL%' AND name NOT LIKE '%fts%'");
        var text = new List<string>();
        foreach (var table in tables)
        {
            text.AddRange((await c.QueryAsync($"SELECT * FROM \"{table}\"")).Select(row => string.Join('|', ((IDictionary<string, object?>)row).Values)));
        }

        return string.Join('\n', text);
    }

    [Fact]
    public async Task Secrets_go_to_the_credential_manager_and_never_come_back()
    {
        await using var s = await SetupAsync(configure: false);
        var body = Body(s, accounts: [(null, "Default User", null), (null, "Premium User", Password)],
            parameters: [(null, "TENANT_ID", "tenant-01", false), (null, "API_KEY", ApiKey, true)]);

        var app = await AddAsync(s, body);

        Assert.Equal([false, true], app.GetProperty("accounts").EnumerateArray().Select(a => a.GetProperty("hasPassword").GetBoolean()));
        Assert.Equal(["tenant-01", null], app.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("value").GetString()));
        var listed = Assert.Single(await ApplicationsAsync(s));
        Assert.DoesNotMatch($"{Password}|{ApiKey}", app.GetRawText() + listed.GetRawText() + await EverythingInTheDatabaseAsync(s));
        var credentials = s.Env.Ctx.F.Credentials;
        List<string> Stored() => [.. credentials.ListTargets().Where(t => t.Contains("/qa/", StringComparison.Ordinal)).Select(t => credentials.Read("qa", t.Split('/')[^1])!)];
        Assert.Equal([ApiKey, Password], Stored().Order(StringComparer.Ordinal));

        // An unchanged password is not sent, so it stays. The new one replaces the old one. A removed account takes its password with it.
        var premium = Id(app.GetProperty("accounts")[1]);
        var key = Id(app.GetProperty("parameters")[1]);
        var kept = await s.Env.Ctx.JsonAsync(HttpMethod.Put, $"/api/qa/applications/{Id(app)}",
            Body(s, accounts: [(premium, "Premium", null)], parameters: [(key, "API_KEY", "another-key-333", true)], approved: false));
        Assert.True(Assert.Single(kept.GetProperty("accounts").EnumerateArray()).GetProperty("hasPassword").GetBoolean());
        Assert.Equal(["another-key-333", Password], Stored().Order(StringComparer.Ordinal));

        // A refused save changes nothing.
        await s.Env.Ctx.JsonAsync(HttpMethod.Put, $"/api/qa/applications/{Id(app)}",
            Body(s, accounts: [(premium, "Premium", "new-password-9"), (null, "Premium", null)]), HttpStatusCode.BadRequest);
        Assert.Equal(["another-key-333", Password], Stored().Order(StringComparer.Ordinal));

        await s.Env.Ctx.JsonAsync(HttpMethod.Delete, $"/api/qa/applications/{Id(app)}");
        Assert.Empty(Stored());
        Assert.Empty(await ApplicationsAsync(s));

        await AddAsync(s, body);
        using var removed = await s.Env.Ctx.SendAsync(HttpMethod.Delete, $"/api/projects/{s.Env.ProjectId}");
        Assert.True(removed.IsSuccessStatusCode);
        Assert.Empty(Stored());
    }

    [Fact]
    public async Task Settings_are_checked_and_only_a_changed_command_needs_a_new_approval()
    {
        await using var s = await SetupAsync(configure: false);
        Directory.CreateDirectory(Path.Combine(s.Env.Repo.Path, "customer"));
        var app = await AddAsync(s, Body(s, directory: "./customer/", loginPath: "/login"));
        Assert.Equal("customer", app.GetProperty("workingDirectory").GetString());

        async Task RefusedAsync(string code, object body) => Assert.Equal(code, Code(await AddAsync(s, body, HttpStatusCode.BadRequest)));
        await RefusedAsync("invalid", Body(s));
        await RefusedAsync("invalid", Body(s, "Other", directory: "..\\outside"));
        await RefusedAsync("invalid", Body(s, "Other", loginPath: "http://example.com/login"));
        await RefusedAsync("invalid", Body(s, "Other", parameters: [(null, "PATH", "C:\\evil", false)]));
        await RefusedAsync("invalid", Body(s, "Other", parameters: [(null, "1X", "a", false)]));
        await RefusedAsync("invalid", Body(s, "Other", parameters: [(null, "A", "1", false), (null, "a", "2", false)]));
        await RefusedAsync("invalid", Body(s, "Other", parameters: [(null, "TOKEN", null, true)]));
        await RefusedAsync("invalid", Body(s, "Other", parameters: [(null, "TOKEN", "sk-ant-abcdefghijklmnop", false)]));
        await RefusedAsync("not_approved", Body(s, "Other", approved: false));

        var url = $"/api/qa/applications/{Id(app)}";
        await s.Env.Ctx.JsonAsync(HttpMethod.Put, url, Body(s, "Renamed", directory: "customer", approved: false));
        Assert.Equal("not_approved", Code(await s.Env.Ctx.JsonAsync(HttpMethod.Put, url, Body(s, "Renamed", approved: false), HttpStatusCode.BadRequest)));
    }

    [Fact]
    public async Task Every_account_has_its_own_browser_and_the_agent_never_sees_a_password()
    {
        await using var s = await SetupAsync(configure: false);
        var second = FreePort();
        await AddAsync(s, Body(s, command: TestOs.Command($"echo tenant %TENANT_ID% key %API_KEY% & {s.Command}"), loginPath: "/login",
            accounts: [(null, "Default User", "default-pass-1"), (null, "Premium User", Password)],
            parameters: [(null, "TENANT_ID", "tenant-01", false), (null, "API_URL", "http://localhost:5000", false), (null, "API_KEY", ApiKey, true)]));
        await AddAsync(s, Body(s, "Admin Portal", $"http://127.0.0.1:{second}/", $"\"{s.Playwright.Exe}\" --serve {second}", accounts: [(null, "Administrator", null)]));
        ScriptMcp(s,
            Call("qa_fill_password", new { @ref = "e1" }),
            Call("qa_switch", new { window = "W2" }),
            Call("qa_open", new { path = "/export" }),
            Call("qa_fill_password", new { @ref = "e1" }),
            Call("qa_screenshot", new { label = "Export" }),
            Call("qa_report_bug", Bug()),
            Call("qa_switch", new { window = "W3" }),
            Call("qa_fill_password", new { @ref = "e1" }),
            Call("qa_switch", new { window = "W9" }),
            Call("qa_finish", Finish(("AC-1", "passed"))));

        await RunAsync(s, instructions: "Check that only Premium User can export.");
        var run = await WaitEndAsync(s);

        Assert.True(run.GetProperty("status").GetString() == "completed", run.GetRawText());
        Assert.Equal(["Customer Portal/Default User", "Customer Portal/Premium User", "Admin Portal/Administrator"], run.GetProperty("scope").EnumerateArray()
            .Select(x => $"{x.GetProperty("application").GetString()}/{x.GetProperty("account").GetString()}"));
        Assert.Equal("Customer Portal · Premium User", Assert.Single(run.GetProperty("bugs").EnumerateArray()).GetProperty("place").GetString());
        Assert.Contains(run.GetProperty("files").EnumerateArray(), f => f.GetProperty("label").GetString() == "Customer Portal · Premium User: Export");

        // W3 has no password and W9 does not exist.
        Assert.Equal([false, false, false, false, false, false, false, true, true, false], Answers(s).Select(a => a["isError"]!.GetValue<bool>()));
        Assert.Contains(second.ToString(System.Globalization.CultureInfo.InvariantCulture), Answers(s)[6]["text"]!.GetValue<string>(), StringComparison.Ordinal);

        // One browser per window. The CLI gets the name of a password; only its private configuration has the text.
        Assert.Equal(3, s.Daemons.Length);
        Assert.DoesNotContain(s.Daemons, ProcessInfo.IsAlive);
        var configs = Directory.GetFiles(s.Playwright.Dir, "fake-browser-*.json").Order(StringComparer.Ordinal).Select(File.ReadAllText).ToList();
        Assert.Equal([true, false], [configs[0].Contains("default-pass-1", StringComparison.Ordinal), configs[0].Contains(Password, StringComparison.Ordinal)]);
        Assert.Contains(Password, configs[1], StringComparison.Ordinal);
        Assert.Contains(";localhost:5000", configs[0], StringComparison.Ordinal);
        Assert.DoesNotContain(";localhost:5000", configs[2], StringComparison.Ordinal);
        var typed = Commands(s).Where(c => c[0] == "fill").Select(c => c[^1]).ToList();
        Assert.Equal(2, typed.Distinct().Count());
        Assert.All(typed, t => Assert.StartsWith("PASSWORD_", t, StringComparison.Ordinal));

        // Nothing that the agent, the database or the evidence got has a secret. The app itself did get it.
        var agent = JsonSerializer.Serialize(s.Env.Claude.Log()) + JsonSerializer.Serialize(Answers(s));
        Assert.DoesNotMatch($"{Password}|default-pass-1|{ApiKey}", agent + JsonSerializer.Serialize(s.Playwright.Log()) + await EverythingInTheDatabaseAsync(s));
        var brief = s.Env.Claude.Log().Select(e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList()).Single(a => a.Contains("--allowedTools"))
            is var args ? args[args.IndexOf("--append-system-prompt") + 1] : "";
        Assert.Contains("Check that only Premium User can export.", brief, StringComparison.Ordinal);
        Assert.Contains("W2: Customer Portal", brief, StringComparison.Ordinal);
        Assert.Contains("premium.user@test.com", brief, StringComparison.Ordinal);
        var log = run.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("label").GetString() == "App output · Customer Portal");
        using var file = await s.Env.Ctx.SendAsync(HttpMethod.Get, $"/api/qa/files/{Id(log)}");
        Assert.Contains($"tenant tenant-01 key {SecretRedactor.Mask}", await file.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await AssertStoppedAsync(new Uri($"http://127.0.0.1:{second}/"));
    }

    [Fact]
    public async Task A_run_needs_a_choice_that_can_work()
    {
        await using var s = await SetupAsync(configure: false);
        var first = await AddAsync(s, Body(s, accounts: [(null, "User", null)]));
        var other = await AddAsync(s, Body(s, "Admin Portal", command: "npm run admin"));
        Task<JsonElement> ChooseAsync(params object[] applications) => s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/tickets/{s.Ticket}/qa/run", new
        {
            applications,
        }, HttpStatusCode.BadRequest);

        Assert.Equal("nothing_selected", Code(await ChooseAsync()));
        Assert.Equal("nothing_selected", Code(await ChooseAsync(new
        {
            id = Id(first),
            guest = false,
        })));
        Assert.Equal("same_port", Code(await ChooseAsync(new
        {
            id = Id(first),
            guest = true,
        }, new
        {
            id = Id(other),
            guest = true,
        })));
        Assert.False(await LeaseHeldAsync(s));
        Assert.Empty(Commands(s));
    }

    [Fact]
    public async Task The_agent_finds_applications_and_the_host_keeps_only_usable_ones()
    {
        await using var s = await SetupAsync(configure: false);
        Directory.CreateDirectory(Path.Combine(s.Env.Repo.Path, "admin"));
        static object Found(string name, string directory, string command, string url, string login = "") => new
        {
            name,
            workingDirectory = directory,
            startCommand = command,
            url,
            loginPath = login,
            reason = "package.json",
        };
        WorkflowTests.Script(s.Env.Claude, new
        {
            text = "Done.",
            structured = new
            {
                applications = new[]
                {
                    Found("Admin Portal", "./admin", "npm run dev", "http://localhost:5174", "/login"),
                    Found("Elsewhere", "", "npm run dev", "http://example.com"),
                    Found("Outside", "..", "npm run dev", "http://localhost:5175"),
                    Found("Missing folder", "shop", "npm run dev", "http://localhost:5176"),
                    Found("Pushes", "", "git push origin main", "http://localhost:5177"),
                },
            },
        });

        var found = Assert.Single((await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{s.Env.ProjectId}/qa/detect")).EnumerateArray());

        Assert.Equal(("Admin Portal", "admin", "npm run dev", "http://localhost:5174/", "/login"), (found.GetProperty("name").GetString(),
            found.GetProperty("workingDirectory").GetString(), found.GetProperty("startCommand").GetString(), found.GetProperty("url").GetString(),
            found.GetProperty("loginPath").GetString()));
        Assert.Empty(await ApplicationsAsync(s));
        var args = s.Env.Claude.Log().Select(e => e["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList()).Single(a => a.Contains("--json-schema"));
        Assert.Equal("Read,Grep,Glob", args[args.IndexOf("--tools") + 1]);
        Assert.DoesNotContain("--allowedTools", args);

        // The place of the agent is free again after a failure.
        WorkflowTests.Script(s.Env.Claude, new
        {
            exitCode = 3,
        });
        Assert.Equal("detect_failed", Code(await s.Env.Ctx.JsonAsync(HttpMethod.Post, $"/api/projects/{s.Env.ProjectId}/qa/detect", expected: HttpStatusCode.Conflict)));
        var slots = await s.Env.Ctx.F.App.Services.GetRequiredService<KanbanShift.Modules.Sessions.Contracts.IAgentSlotCoordinator>().GetSnapshotAsync();
        Assert.Equal(0, slots.ActiveTotal);
    }

    [Fact]
    public async Task Test_connection_starts_the_app_and_stops_it_again()
    {
        await using var s = await SetupAsync(configure: false);
        var app = await AddAsync(s, Body(s, loginPath: "/login", parameters: [(null, "API_KEY", ApiKey, true)]));
        var path = $"/api/qa/applications/{Id(app)}";

        var works = await s.Env.Ctx.JsonAsync(HttpMethod.Post, path + "/test");
        Assert.True(works.GetProperty("ok").GetBoolean(), works.GetRawText());
        await AssertStoppedAsync(new Uri(s.Url));

        using (var other = new TcpListener(IPAddress.Loopback, s.Port))
        {
            other.Start();
            Assert.Contains("already answers", (await s.Env.Ctx.JsonAsync(HttpMethod.Post, path + "/test")).GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        await s.Env.Ctx.JsonAsync(HttpMethod.Put, path, Body(s, command: TestOs.Command("echo key %API_KEY% & exit 3"),
            parameters: [(Id(app.GetProperty("parameters")[0]), "API_KEY", null, true)]));
        var fails = await s.Env.Ctx.JsonAsync(HttpMethod.Post, path + "/test");
        Assert.False(fails.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain(ApiKey, fails.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Mask, fails.GetProperty("output").GetString(), StringComparison.Ordinal);
        Assert.False(await LeaseHeldAsync(s));
    }

    [Fact]
    public async Task The_old_settings_of_a_project_become_its_first_application()
    {
        await using var t = new TestDb();
        var runner = new MigrationRunner(t.Db);
        var all = MigrationRunner.LoadEmbedded();
        await runner.MigrateAsync([.. all.Where(m => m.Version < 56)]);
        await t.Db.WriteAsync((c, tx) => c.ExecuteAsync(
            """
            INSERT INTO projects(id, name, repo_path, created_at) VALUES ('p1', 'Shop', 'C:\shop', 1);
            INSERT INTO qa_settings(project_id, start_command, url, time_limit_minutes, approved_at) VALUES ('p1', 'npm run dev', 'http://localhost:5173/', 15, 7);
            """, transaction: tx));
        await runner.MigrateAsync(all);
        await using var c = await t.Db.OpenReadAsync();
        Assert.Equal(("p1", "App", "", "npm run dev", "http://localhost:5173/", 15, 7), await c.QuerySingleAsync<(string, string, string, string, string, long, long)>(
            "SELECT project_id, name, working_directory, start_command, url, time_limit_minutes, approved_at FROM qa_applications"));
    }

    [Fact]
    public void The_cli_and_node_of_the_installer_need_nothing_on_the_computer()
    {
        using var temp = new TempDir();
        var node = Put(Path.Combine("terminal-daemon", TestOs.Exe("node")), "");
        var script = Put(Path.Combine("tools", "playwright-cli", PlaywrightLocator.Version, "node_modules", "@playwright", "cli", "playwright-cli.js"), "");
        Put(Path.Combine("tools", "playwright-cli", PlaywrightLocator.Version, "node_modules", "@playwright", "cli", "package.json"), "{\"version\":\"0.1.27\"}");
        var locator = new PlaywrightLocator(new BrowserQaOptions
        {
            PathVariableOverride = Path.Combine(temp.Path, "nothing"),
        }, temp.AppPaths, new BundledTools(temp.Path));

        var found = locator.Find();

        Assert.NotNull(found);
        Assert.Equal((node, script, "0.1.27"), (found.FileName, Assert.Single(found.Prefix), found.Version));

        string Put(string file, string text)
        {
            var path = Path.Combine(temp.Path, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
    }

    [Fact]
    public async Task A_computer_without_a_browser_gets_one()
    {
        using var playwright = FakeAgent.Create(ProviderKind.ClaudeCode, new { });
        await using var env = await SessionsTests.SetupAsync(configure: s => s.AddSingleton(new BrowserQaOptions
        {
            CliPath = playwright.Exe,
            BrowserChannel = PlaywrightLocator.Chromium,
        }));
        var installer = env.Ctx.F.App.Services.GetRequiredService<QaBrowserInstaller>();
        Assert.False(installer.IsInstalled);

        await installer.InstallAsync(CancellationToken.None);

        Assert.True(installer.IsInstalled);
        Assert.Equal(PlaywrightLocator.Chromium, await installer.EnsureAsync(CancellationToken.None));
    }

    /// <summary>npm here is a small script, so the test needs no network.</summary>
    [Fact]
    public async Task The_playwright_cli_is_installed_once_into_the_apps_own_folder()
    {
        await using var env = await SessionsTests.SetupAsync();
        using var temp = new TempDir();
        var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
        var log = Path.Combine(temp.Path, "npm.log");
        await File.WriteAllTextAsync(Path.Combine(bin, TestOs.Exe("node")), "");
        TestOs.MakeExecutable(Path.Combine(bin, TestOs.Exe("node")));
        var options = new BrowserQaOptions
        {
            PathVariableOverride = bin,
        };
        var locator = new PlaywrightLocator(options, temp.AppPaths, new BundledTools(null));
        using var installer = new PlaywrightInstaller(locator, options, env.Ctx.F.App.Services.GetRequiredService<ProcessLauncher>(), new SecretRedactor(),
            NullLogger<PlaywrightInstaller>.Instance);
        Assert.Equal("node_missing", (await Assert.ThrowsAsync<BrowserQaException>(() => installer.EnsureAsync(CancellationToken.None))).Code);

        WriteNpm("@echo registry is down 1>&2\r\n@exit /b 1\r\n", "echo registry is down 1>&2\nexit 1\n");
        var failed = await Assert.ThrowsAsync<BrowserQaException>(() => installer.EnsureAsync(CancellationToken.None));
        Assert.Contains("registry is down", failed.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(locator.InstallFolder)!));

        WriteNpm(
            $"@echo %*>> \"{log}\"\r\n@mkdir node_modules\\@playwright\\cli\r\n@echo {{\"version\":\"0.1.27\"}}> node_modules\\@playwright\\cli\\package.json\r\n@echo x> node_modules\\@playwright\\cli\\playwright-cli.js\r\n",
            $"echo \"$@\" >> \"{log}\"\n/bin/mkdir -p node_modules/@playwright/cli\necho '{{\"version\":\"0.1.27\"}}' > node_modules/@playwright/cli/package.json\necho x > node_modules/@playwright/cli/playwright-cli.js\n");
        var both = await Task.WhenAll(installer.EnsureAsync(CancellationToken.None), installer.EnsureAsync(CancellationToken.None));

        Assert.All(both, c => Assert.Equal((Path.Combine(bin, TestOs.Exe("node")), "0.1.27"), (c.FileName, c.Version)));
        Assert.StartsWith(locator.InstallFolder, both[0].Prefix[0], StringComparison.Ordinal);
        Assert.Equal("install @playwright/cli@0.1.27 --save-exact --ignore-scripts --no-audit --no-fund", Assert.Single(await File.ReadAllLinesAsync(log)).Trim());

        void WriteNpm(string windows, string mac)
        {
            var script = TestOs.WriteScript(bin, "npm", windows, mac);
            if (!OperatingSystem.IsWindows())
            {
                File.Move(script, Path.Combine(bin, "npm"), overwrite: true);
            }
        }
    }
}
