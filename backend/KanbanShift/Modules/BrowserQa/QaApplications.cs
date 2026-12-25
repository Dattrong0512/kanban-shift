using System.ComponentModel;
using System.Text.RegularExpressions;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Credentials;
using KanbanShift.Infrastructure.Processes;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.BrowserQa.Contracts;
using KanbanShift.Modules.Projects.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>
/// The applications of a project with their accounts and parameters. Passwords and secret values go to Windows Credential Manager under a
/// new id on every change, so a failed save never loses the value that is in use.
/// </summary>
internal sealed partial class QaApplications(QaStore store, CredentialStore credentials, SecretRedactor redactor, IHookPolicy hookPolicy,
    IProjectsFacade projects, LocalEndpoint endpoint, TimeProvider time)
{
    private const string SecretKind = "qa";
    private const int MaxApplications = 20;
    private const int MaxRows = 30;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    public async Task<IReadOnlyList<QaApplicationDto>> ListAsync(string projectId, CancellationToken ct = default) =>
        [.. (await store.ApplicationsAsync(projectId, ct).ConfigureAwait(false)).Select(a => a.App)];

    public async Task<QaApplicationDto> AddAsync(string projectId, SaveQaApplicationRequest request, CancellationToken ct = default)
    {
        var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false) ?? throw NotFound("Project");
        if ((await store.ApplicationsAsync(projectId, ct).ConfigureAwait(false)).Count >= MaxApplications)
        {
            throw Invalid($"A project can have at most {MaxApplications} applications.");
        }

        return await SaveAsync(project, null, request, ct).ConfigureAwait(false);
    }

    public async Task<QaApplicationDto> UpdateAsync(string id, SaveQaApplicationRequest request, CancellationToken ct = default)
    {
        var old = await store.ApplicationAsync(id, ct).ConfigureAwait(false) ?? throw NotFound("Application");
        var project = await projects.GetAsync(old.ProjectId, ct).ConfigureAwait(false) ?? throw NotFound("Project");
        return await SaveAsync(project, old, request, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        var old = await store.ApplicationAsync(id, ct).ConfigureAwait(false) ?? throw NotFound("Application");
        await store.DeleteApplicationAsync(id, ct).ConfigureAwait(false);
        DeleteSecrets(old.SecretIds.Values);
    }

    /// <summary>Secrets of the stored application by account id and parameter id. A value that Windows lost is an error, not an empty text.</summary>
    public IReadOnlyDictionary<string, string> ReadSecrets(StoredQaApplication stored)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (owner, secretId) in stored.SecretIds)
        {
            values[owner] = credentials.Read(SecretKind, secretId)
                            ?? throw new BrowserQaException("secret_missing",
                                $"Windows no longer has a stored secret of {stored.App.Name}. Enter it again in the Browser QA settings.");
        }

        return values;
    }

    public static IReadOnlyDictionary<string, string> EnvironmentOf(QaApplicationDto app, IReadOnlyDictionary<string, string> secrets) =>
        app.Parameters.ToDictionary(p => p.Key, p => p.Value ?? secrets[p.Id], StringComparer.OrdinalIgnoreCase);

    // ================================================================ rules, also used for suggestions and before every start

    /// <summary>A folder of the repository in the form backend\api, or empty for its root.</summary>
    public static string NormalizeDirectory(string? text, string root)
    {
        var value = (text ?? "").Trim().Replace('/', Path.DirectorySeparatorChar);
        while (value.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            value = value[2..];
        }

        value = value.TrimEnd(Path.DirectorySeparatorChar);
        if (value is "" or ".")
        {
            return "";
        }

        if (Path.IsPathRooted(value) || value.Split('\\', '/').Contains("..") || !PathContainment.TryResolveInsideRoot(root, value, out _))
        {
            throw Invalid("The working directory must be a folder of the repository.");
        }

        return value;
    }

    /// <summary>The folder where the start command runs, in the repository or in a ticket's workspace.</summary>
    public static string ResolveDirectory(QaApplicationDto app, string workspace)
    {
        if (app.WorkingDirectory.Length == 0)
        {
            return workspace;
        }

        return PathContainment.TryResolveInsideRoot(workspace, app.WorkingDirectory, out var full) && Directory.Exists(full)
            ? full
            : throw new BrowserQaException("no_directory", $"The working directory of {app.Name} does not exist here: {app.WorkingDirectory}");
    }

    public string CheckCommand(string? text, string directory)
    {
        var command = (text ?? "").Trim();
        if (command.Length is 0 or > 2000 || command.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw Invalid("Enter the start command on one line.");
        }

        if (redactor.Redact(command) != command)
        {
            throw Invalid("The start command contains a secret. Add it as a secret parameter instead.");
        }

        if (!hookPolicy.CanRun(command, directory))
        {
            throw new BrowserQaException("forbidden_command", "KanbanShift does not run this command. Commands that change Git history, read credentials or leave the project are blocked.");
        }

        return command;
    }

    public Uri CheckUrl(string? text)
    {
        if (!QaAddress.TryParse(text, out var url))
        {
            throw Invalid("Enter an address on this computer, such as http://localhost:5173.");
        }

        return IsOwnPort(url)
            ? throw new BrowserQaException("own_port", "This is KanbanShift's own address. Enter the address of the app you want to test.")
            : url;
    }

    public static string? CheckLoginPath(Uri url, string? text)
    {
        var path = (text ?? "").Trim();
        if (path.Length == 0)
        {
            return null;
        }

        return QaAddress.TryResolve(url, path, out _) ? path : throw Invalid("Enter the login URL as a path of the app, such as /login.");
    }

    /// <summary>
    /// Addresses of this computer that the pages of an application may load: its own, and those in its visible parameters, such as the API
    /// it calls. Never KanbanShift itself.
    /// </summary>
    public IReadOnlyList<Uri> AllowedAddresses(QaApplicationDto app)
    {
        var addresses = new List<Uri> { new(app.Url) };
        foreach (var parameter in app.Parameters)
        {
            if (parameter.Value is { } value && QaAddress.TryParse(value, out var url) && !IsOwnPort(url))
            {
                addresses.Add(url);
            }
        }

        return addresses;
    }

    private bool IsOwnPort(Uri url) => url.Port == new Uri(endpoint.Origin).Port;

    // ================================================================ save

    private async Task<QaApplicationDto> SaveAsync(ProjectDto project, StoredQaApplication? old, SaveQaApplicationRequest request, CancellationToken ct)
    {
        var name = Line(request.Name, 80, "Enter a name for the application.");
        var directory = NormalizeDirectory(request.WorkingDirectory, project.RepoPath);
        var command = CheckCommand(request.StartCommand, Path.Combine(project.RepoPath, directory));
        var url = CheckUrl(request.Url);
        var loginPath = CheckLoginPath(url, request.LoginPath);
        var minutes = request.TimeLimitMinutes ?? BrowserQaOptions.DefaultTimeLimitMinutes;
        if (minutes is < BrowserQaOptions.MinTimeLimitMinutes or > BrowserQaOptions.MaxTimeLimitMinutes)
        {
            throw Invalid($"The timeout must be between {BrowserQaOptions.MinTimeLimitMinutes} and {BrowserQaOptions.MaxTimeLimitMinutes} minutes.");
        }

        var sameCommand = old is not null && old.App.StartCommand == command && old.App.WorkingDirectory == directory;
        if (!sameCommand && !request.Approved)
        {
            throw new BrowserQaException("not_approved", "Confirm that KanbanShift may run this command.");
        }

        var written = new List<string>();
        var secretIds = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var accounts = Accounts(request.Accounts ?? [], old, secretIds, written);
            var parameters = Parameters(request.Parameters ?? [], old, secretIds, written);
            var app = new QaApplicationDto(old?.App.Id ?? NewId(), name, directory, command, url.AbsoluteUri, loginPath, minutes,
                sameCommand ? old!.App.ApprovedAt : time.GetUtcNow().ToUnixTimeMilliseconds(), accounts, parameters);
            if (!await store.SaveApplicationAsync(new StoredQaApplication(project.Id, app, secretIds), ct).ConfigureAwait(false))
            {
                throw Invalid("This project already has an application with this name.");
            }

            if (old is not null)
            {
                DeleteSecrets(old.SecretIds.Values.Except(secretIds.Values));
            }

            return app;
        }
        catch (Win32Exception)
        {
            DeleteSecrets(written);
            throw new BrowserQaException("secret_failed", "Windows Credential Manager did not store the secret.");
        }
        catch
        {
            DeleteSecrets(written);
            throw;
        }
    }

    private List<QaAccountDto> Accounts(IReadOnlyList<SaveQaAccountRequest> requests, StoredQaApplication? old, Dictionary<string, string> secretIds,
        List<string> written)
    {
        CheckRows(requests.Count, "accounts");
        var result = new List<QaAccountDto>();
        foreach (var request in requests)
        {
            var known = old?.App.Accounts.FirstOrDefault(a => a.Id == request.Id);
            var id = known?.Id ?? NewId();
            var name = Line(request.Name, 80, "Enter a name for every account.");
            var username = Line(request.Username, 200, $"Enter the username of {name}.");
            if (result.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                throw Invalid($"Two accounts have the name {name}.");
            }

            KeepOrWrite(id, request.Password, known is not null, old, secretIds, written);
            result.Add(new QaAccountDto(id, name, username, Optional(request.Role, 80), secretIds.ContainsKey(id)));
        }

        return result;
    }

    private List<QaParameterDto> Parameters(IReadOnlyList<SaveQaParameterRequest> requests, StoredQaApplication? old, Dictionary<string, string> secretIds,
        List<string> written)
    {
        CheckRows(requests.Count, "parameters");
        var result = new List<QaParameterDto>();
        foreach (var request in requests)
        {
            var known = old?.App.Parameters.FirstOrDefault(p => p.Id == request.Id);
            var id = known?.Id ?? NewId();
            var key = (request.Key ?? "").Trim();
            if (!KeyPattern().IsMatch(key))
            {
                throw Invalid("A parameter key may have letters, digits and _, and must not start with a digit.");
            }

            if (ChildEnvironment.Allowed.Contains(key))
            {
                throw Invalid($"{key} is a variable of Windows. Choose another key.");
            }

            if (result.Any(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                throw Invalid($"Two parameters have the key {key}.");
            }

            if (request.Secret)
            {
                KeepOrWrite(id, request.Value, known is { Secret: true }, old, secretIds, written);
                if (!secretIds.ContainsKey(id))
                {
                    throw Invalid($"Enter the value of {key}.");
                }

                result.Add(new QaParameterDto(id, key, null, true));
                continue;
            }

            var value = request.Value ?? (known is { Secret: false } ? known.Value : null) ?? "";
            CheckValue(value);
            if (redactor.Redact(value) != value)
            {
                throw Invalid($"The value of {key} looks like a secret. Tick Secret for it.");
            }

            result.Add(new QaParameterDto(id, key, value, false));
        }

        return result;
    }

    private void KeepOrWrite(string owner, string? value, bool known, StoredQaApplication? old, Dictionary<string, string> secretIds, List<string> written)
    {
        if (value is null)
        {
            if (known && old!.SecretIds.TryGetValue(owner, out var existing))
            {
                secretIds[owner] = existing;
            }

            return;
        }

        if (value.Length == 0)
        {
            return;
        }

        CheckValue(value);
        var secretId = NewId();
        written.Add(secretId);
        credentials.Write(SecretKind, secretId, value);
        secretIds[owner] = secretId;
    }

    private void DeleteSecrets(IEnumerable<string> secretIds) => DeleteSecrets(credentials, secretIds);

    public static void DeleteSecrets(CredentialStore credentials, IEnumerable<string> secretIds)
    {
        foreach (var secretId in secretIds)
        {
            try
            {
                credentials.Delete(SecretKind, secretId);
            }
            catch (Win32Exception)
            {
                // The reference is gone from the database, so nothing reads it any more.
            }
        }
    }

    private string NewId() => Ulid.NewUlid(time.GetUtcNow());

    private static void CheckRows(int count, string what)
    {
        if (count > MaxRows)
        {
            throw Invalid($"An application can have at most {MaxRows} {what}.");
        }
    }

    private static void CheckValue(string value)
    {
        if (value.Length > 4000 || value.Any(char.IsControl))
        {
            throw Invalid("Passwords and values must be one line of at most 4000 characters.");
        }
    }

    private static string Line(string? text, int max, string missing)
    {
        var value = Optional(text, max);
        return value.Length > 0 ? value : throw Invalid(missing);
    }

    private static string Optional(string? text, int max)
    {
        var value = (text ?? "").Trim();
        return value.Length <= max && !value.Any(char.IsControl) ? value : throw Invalid($"Use one line of at most {max} characters.");
    }

    private static BrowserQaException Invalid(string message) => new("invalid", message);

    private static BrowserQaException NotFound(string what) => new("not_found", what + " not found.");
}
