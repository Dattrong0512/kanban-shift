using System.Net;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>Test connection: starts a saved application in the project folder, checks its address and login page, and stops it.</summary>
internal sealed class QaConnectionTest(QaStore store, QaApplications applications, IProjectsFacade projects, IWorkspaceLeases leases, ProcessLauncher launcher,
    SecretRedactor redactor, BrowserQaOptions options, TimeProvider time)
{
    public async Task<QaConnectionDto> RunAsync(string applicationId, CancellationToken ct = default)
    {
        var stored = await store.ApplicationAsync(applicationId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Application not found.");
        var project = await projects.GetAsync(stored.ProjectId, ct).ConfigureAwait(false) ?? throw new BrowserQaException("not_found", "Project not found.");
        var app = stored.App;
        var directory = QaApplications.ResolveDirectory(app, project.RepoPath);
        applications.CheckCommand(app.StartCommand, directory);
        var url = applications.CheckUrl(app.Url);
        var secrets = applications.ReadSecrets(stored);
        if (await QaApp.AnswersAsync(url, ct).ConfigureAwait(false))
        {
            return new QaConnectionDto(false, $"A program already answers at {url}. Stop it, then test again.", null);
        }

        var id = Ulid.NewUlid(time.GetUtcNow());
        if (await leases.TryAcquireAsync(project.RepoPath, "verification", id, null, ct).ConfigureAwait(false) is not null)
        {
            throw new BrowserQaException("workspace_busy", "The project folder is in use by a test run, an agent or a terminal. Wait until it is free.");
        }

        var scope = "qa:" + id;
        redactor.RegisterScope(scope, [.. secrets.Values]);
        try
        {
            await using var running = await QaApp.StartAsync(launcher, app.StartCommand, directory, QaApplications.EnvironmentOf(app, secrets), ct).ConfigureAwait(false);
            try
            {
                await running.WaitUntilReadyAsync(url, options.AppStartTimeout, ct).ConfigureAwait(false);
            }
            catch (BrowserQaException ex)
            {
                return new QaConnectionDto(false, ex.Code == "app_failed" ? "The start command ended with an error." : $"The app did not answer at {url} in time.",
                    redactor.Redact(running.Tail()));
            }

            return app.LoginPath is { } path && QaAddress.TryResolve(url, path, out var login)
                ? await CheckLoginAsync(login, ct).ConfigureAwait(false)
                : new QaConnectionDto(true, $"The app starts and answers at {url}.", null);
        }
        finally
        {
            redactor.UnregisterScope(scope);
            await leases.ReleaseAsync(id, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<QaConnectionDto> CheckLoginAsync(Uri login, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        using var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        try
        {
            using var response = await http.GetAsync(login, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return response.StatusCode < HttpStatusCode.BadRequest
                ? new QaConnectionDto(true, "The app starts, and its login page answers.", null)
                : new QaConnectionDto(false, $"The app starts, but {login.PathAndQuery} answers with status {(int)response.StatusCode}. Check the login URL.", null);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            return new QaConnectionDto(true, "The app starts and answers with a development certificate.", null);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return new QaConnectionDto(false, "The app starts, but its login page does not answer.", null);
        }
    }
}
