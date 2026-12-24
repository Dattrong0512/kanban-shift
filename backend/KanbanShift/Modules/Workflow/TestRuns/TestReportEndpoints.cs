using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Infrastructure.Security;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Sessions.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace KanbanShift.Modules.Workflow.TestRuns;

public sealed record TestCodeDto(string File, int FirstLine, int? Line, string Text);

/// <summary>D34: single tests, evidence files and the report export of a ticket.</summary>
internal static class TestReportEndpoints
{
    private const int CodeBefore = 12;
    private const int CodeAfter = 12;
    private const int MaxCodeFileBytes = 2 * 1024 * 1024;

    public static void MapTestReportEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/tickets/{ticketId}/workflow");
        g.MapGet("/tests/{resultId}/cases", async (string ticketId, string resultId, SqliteDatabase db, CancellationToken ct) =>
            await TestReportQueries.ListAsync(db, ticketId, resultId, ct).ConfigureAwait(false) is { } list ? Results.Ok(list) : NotFound("Test run not found."));
        g.MapGet("/test-cases/{caseId}", async (string ticketId, string caseId, SqliteDatabase db, CancellationToken ct) =>
            await TestReportQueries.DetailAsync(db, ticketId, caseId, ct).ConfigureAwait(false) is { } detail ? Results.Ok(detail) : NotFound("Test not found."));
        g.MapGet("/test-cases/{caseId}/code", CodeAsync);
        g.MapGet("/evidence/{evidenceId}", EvidenceAsync);
        g.MapGet("/verification-report", async (string ticketId, string? format, bool? jira, VerificationReport report, CancellationToken ct) =>
        {
            if (format is not (null or "md" or "html"))
            {
                return Error("Choose md or html.", "invalid", StatusCodes.Status400BadRequest);
            }

            return await report.BuildAsync(ticketId, format == "html", jira ?? true, ct).ConfigureAwait(false) is { } file
                ? Results.File(file.Content, format == "html" ? "text/html; charset=utf-8" : "text/markdown; charset=utf-8", file.Name)
                : NotFound("Ticket not found.");
        });
    }

    private static async Task<IResult> EvidenceAsync(string ticketId, string evidenceId, bool? download, HttpContext http, SqliteDatabase db,
        EvidencePaths paths, CancellationToken ct)
    {
        var file = await TestReportQueries.EvidenceAsync(db, ticketId, evidenceId, ct).ConfigureAwait(false);
        if (file is null)
        {
            return NotFound("Evidence not found.");
        }

        if (file.Deleted_At is not null)
        {
            return Deleted();
        }

        if (!PathContainment.TryResolveInsideRoot(paths.Root, file.Relative_Path, out var full, allowRoot: false))
        {
            return NotFound("Evidence not found.");
        }

        FileStream stream;
        try
        {
            // Sharing Delete lets the user delete evidence while a video is open.
            stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Deleted();
        }

        // The type comes from the file's extension again, never from the database or the report.
        var (_, contentType) = EvidenceTypes.Of(full, "");
        var isInline = EvidenceTypes.IsInline(contentType) && download != true;
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(stream, contentType == "text/plain" ? "text/plain; charset=utf-8" : contentType,
            isInline ? null : "evidence-" + evidenceId + Path.GetExtension(full).ToLowerInvariant(), enableRangeProcessing: true);
    }

    /// <summary>The lines around a test, read from the ticket's workspace as it is now.</summary>
    private static async Task<IResult> CodeAsync(string ticketId, string caseId, SqliteDatabase db, ITicketWorkspaceLookup workspaces,
        SecretRedactor redactor, CancellationToken ct)
    {
        var location = await TestReportQueries.LocationAsync(db, ticketId, caseId, ct).ConfigureAwait(false);
        var workspace = location is null ? null : await workspaces.FindWorkspacePathAsync(ticketId, ct).ConfigureAwait(false);
        // The path comes from a report, so only source files are served.
        if (location?.File is null || workspace is null || !XmlReportReader.SourceFile().IsMatch(location.File)
            || !PathContainment.TryResolveInsideRoot(workspace, location.File, out var full, allowRoot: false)
            || !File.Exists(full) || new FileInfo(full).Length > MaxCodeFileBytes)
        {
            return NotFound("The test file is not in the workspace.");
        }

        try
        {
            var lines = redactor.Redact(await File.ReadAllTextAsync(full, ct).ConfigureAwait(false)).ReplaceLineEndings("\n").Split('\n');
            var line = location.Line is { } l && l <= lines.Length ? (int)l : (int?)null;
            var first = Math.Max(1, (line ?? 1) - CodeBefore);
            var last = Math.Min(lines.Length, (line ?? 1) + CodeAfter);
            return Results.Ok(new TestCodeDto(location.File, first, line,
                string.Join('\n', lines[(first - 1)..last].Select(t => t.Length > 500 ? t[..500] + "…" : t))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotFound("The test file could not be read.");
        }
    }

    private static IResult Deleted() => Error("Evidence deleted.", "evidence_deleted", StatusCodes.Status410Gone);

    private static IResult NotFound(string message) => Error(message, "not_found", StatusCodes.Status404NotFound);

    private static IResult Error(string message, string code, int status) => Results.Json(new
    {
        error = message,
        code,
    }, statusCode: status);
}
