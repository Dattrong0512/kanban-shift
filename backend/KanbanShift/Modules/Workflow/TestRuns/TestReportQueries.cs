using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Sqlite;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>A row of the test table: no long text, so a run with thousands of tests stays small.</summary>
public sealed record TestCaseRowDto(string Id, string Title, string? Suite, string? File, int? Line, string? Browser, string Status, bool Regression,
    long DurationMs, int Retries, IReadOnlyList<string> CriterionIds, string CommandName, string? Cause);

/// <summary>The same test in one run.</summary>
public sealed record TestHistoryDto(string CaseId, string ResultId, int RunNumber, string Status, long DurationMs, long StartedAt);

/// <summary>Everything about one test. <paramref name="History"/> is newest first and includes the shown run.</summary>
public sealed record TestCaseDetailDto(TestCaseDto Case, IReadOnlyList<TestEvidenceDto> Evidence, IReadOnlyList<TestHistoryDto> History);

/// <summary>Read side of the Verification tab. Everything is scoped to a ticket, so an id of another ticket is never served.</summary>
internal static class TestReportQueries
{
    /// <summary>How many tests the workflow payload carries. The Verification tab loads the rest when it needs them.</summary>
    internal const int MaxPayloadCases = 200;
    private const int PayloadText = 500;
    private const int HistoryRuns = 10;

    /// <summary>Failed, flaky, passed, skipped; then the order of the report.</summary>
    private const string Order = "CASE status WHEN 'failed' THEN 0 WHEN 'flaky' THEN 1 WHEN 'passed' THEN 2 ELSE 3 END, sort";

    private sealed record CaseRow(string Id, string Command_Name, string Test_Key, string Title, string? Suite, string? File, long? Line, string? Browser,
        string Status, long Regression, long Duration_Ms, long Retries, string? Expected, string? Actual, string? Error, string Steps_Json,
        string Criteria_Json, string? Cause, string? Cause_Detail, string? Cause_Source);

    private sealed record ListRow(string Id, string Title, string? Suite, string? File, long? Line, string? Browser, string Status, long Regression,
        long Duration_Ms, long Retries, string Criteria_Json, string Command_Name, string? Cause);

    private sealed record EvidenceRow(string Id, string? Test_Case_Id, string Kind, string Label, string Content_Type, long Size_Bytes, long? Deleted_At);

    private sealed record HistoryRow(string Id, string Test_Result_Id, long Run_Number, string Status, long Duration_Ms, long Started_At);

    internal sealed record EvidenceFile(string Relative_Path, string Content_Type, long? Deleted_At);

    internal sealed record CodeLocation(string? File, long? Line);

    /// <summary>The tests the workflow payload shows for one run: failed first, then tests with a criterion, long text cut.</summary>
    public static async Task<List<TestCaseDto>> PayloadCasesAsync(SqliteConnection c, string resultId, CancellationToken ct)
    {
        var rows = await c.QueryAsync<CaseRow>(new CommandDefinition(
            $"""
             SELECT id, command_name, test_key, title, suite, file, line, browser, status, regression, duration_ms, retries,
                 expected, actual, error, steps_json, criteria_json, cause, cause_detail, cause_source
             FROM (
                 SELECT * FROM test_cases WHERE test_result_id = @resultId
                 ORDER BY CASE WHEN status = 'failed' THEN 0 WHEN status = 'flaky' THEN 1 WHEN criteria_json <> '[]' THEN 2 ELSE 3 END, sort
                 LIMIT @limit
             ) ORDER BY {Order}
             """, new
            {
                resultId,
                limit = MaxPayloadCases,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(ToCase).Select(x => x with
        {
            Expected = Cut(x.Expected),
            Actual = Cut(x.Actual),
            Error = Cut(x.Error),
            Steps = [],
        })];
    }

    private static string? Cut(string? text) => text is { Length: > PayloadText } ? text[..PayloadText] : text;

    public static async Task<List<TestEvidenceDto>> RunEvidenceAsync(SqliteConnection c, string resultId, CancellationToken ct) =>
        [.. (await c.QueryAsync<EvidenceRow>(new CommandDefinition(
            """
            SELECT id, test_case_id, kind, label, content_type, size_bytes, deleted_at FROM test_evidence
            WHERE test_result_id = @resultId AND test_case_id IS NULL ORDER BY rowid LIMIT 100
            """, new
            {
                resultId,
            }, cancellationToken: ct)).ConfigureAwait(false)).Select(ToEvidence)];

    public static TestSummaryDto? Summary(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<TestSummaryDto>(json, EventEnvelope.Json);

    public static async Task<IReadOnlyList<TestCaseRowDto>?> ListAsync(SqliteDatabase db, string ticketId, string resultId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        if (!await c.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS(SELECT 1 FROM test_results WHERE id = @resultId AND ticket_id = @ticketId)", new
        {
            resultId,
            ticketId,
        }, cancellationToken: ct)).ConfigureAwait(false))
        {
            return null;
        }

        var rows = await c.QueryAsync<ListRow>(new CommandDefinition(
            $"""
             SELECT id, title, suite, file, line, browser, status, regression, duration_ms, retries, criteria_json, command_name, cause
             FROM test_cases WHERE test_result_id = @resultId ORDER BY {Order}
             """, new
            {
                resultId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Select(r => new TestCaseRowDto(r.Id, r.Title, r.Suite, r.File, (int?)r.Line, r.Browser, r.Status, r.Regression == 1, r.Duration_Ms,
            (int)r.Retries, Parse(r.Criteria_Json), r.Command_Name, r.Cause))];
    }

    public static async Task<TestCaseDetailDto?> DetailAsync(SqliteDatabase db, string ticketId, string caseId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var row = await c.QueryFirstOrDefaultAsync<CaseRow>(new CommandDefinition(
            """
            SELECT x.id, x.command_name, x.test_key, x.title, x.suite, x.file, x.line, x.browser, x.status, x.regression, x.duration_ms, x.retries,
                x.expected, x.actual, x.error, x.steps_json, x.criteria_json, x.cause, x.cause_detail, x.cause_source
            FROM test_cases x JOIN test_results r ON r.id = x.test_result_id WHERE x.id = @caseId AND r.ticket_id = @ticketId
            """, new
            {
                caseId,
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var evidence = await c.QueryAsync<EvidenceRow>(new CommandDefinition(
            "SELECT id, test_case_id, kind, label, content_type, size_bytes, deleted_at FROM test_evidence WHERE test_case_id = @caseId ORDER BY rowid", new
            {
                caseId,
            }, cancellationToken: ct)).ConfigureAwait(false);
        // Later runs are left out: the history explains the run on the screen.
        var history = await c.QueryAsync<HistoryRow>(new CommandDefinition(
            """
            WITH runs AS (
                SELECT id, started_at, ROW_NUMBER() OVER (ORDER BY started_at, rowid) AS run_number FROM test_results WHERE ticket_id = @ticketId
            )
            SELECT x.id, x.test_result_id, r.run_number, x.status, x.duration_ms, r.started_at
            FROM runs r JOIN test_cases x ON x.test_result_id = r.id
            WHERE x.test_key = @key AND x.command_name = @command
                AND r.run_number <= (SELECT s.run_number FROM runs s JOIN test_cases y ON y.test_result_id = s.id WHERE y.id = @caseId)
            ORDER BY r.run_number DESC LIMIT @limit
            """, new
            {
                ticketId,
                caseId,
                key = row.Test_Key,
                command = row.Command_Name,
                limit = HistoryRuns,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return new TestCaseDetailDto(ToCase(row), [.. evidence.Select(ToEvidence)],
            [.. history.Select(h => new TestHistoryDto(h.Id, h.Test_Result_Id, (int)h.Run_Number, h.Status, h.Duration_Ms, h.Started_At))]);
    }

    public static async Task<EvidenceFile?> EvidenceAsync(SqliteDatabase db, string ticketId, string evidenceId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<EvidenceFile>(new CommandDefinition(
            """
            SELECT e.relative_path, e.content_type, e.deleted_at FROM test_evidence e JOIN test_results r ON r.id = e.test_result_id
            WHERE e.id = @evidenceId AND r.ticket_id = @ticketId
            """, new
            {
                evidenceId,
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public static async Task<CodeLocation?> LocationAsync(SqliteDatabase db, string ticketId, string caseId, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        return await c.QueryFirstOrDefaultAsync<CodeLocation>(new CommandDefinition(
            "SELECT x.file, x.line FROM test_cases x JOIN test_results r ON r.id = x.test_result_id WHERE x.id = @caseId AND r.ticket_id = @ticketId", new
            {
                caseId,
                ticketId,
            }, cancellationToken: ct)).ConfigureAwait(false);
    }

    /// <summary>
    /// The keys whose most recent earlier result was a clean pass. A test that passed only after a retry says nothing about a regression,
    /// and a run without the test is skipped.
    /// </summary>
    public static async Task<HashSet<string>> PassedLastTimeAsync(SqliteDatabase db, string ticketId, string resultId, string commandName,
        IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        await using var c = await db.OpenReadAsync(ct).ConfigureAwait(false);
        var rows = await c.QueryAsync<(string Key, string Status)>(new CommandDefinition(
            """
            SELECT test_key, status FROM (
                SELECT x.test_key, x.status, ROW_NUMBER() OVER (PARTITION BY x.test_key ORDER BY r.started_at DESC, r.rowid DESC) AS newest
                FROM test_cases x JOIN test_results r ON r.id = x.test_result_id
                WHERE r.ticket_id = @ticketId AND r.id <> @resultId AND x.command_name = @commandName AND x.status <> 'skipped' AND x.test_key IN @keys
            ) WHERE newest = 1
            """, new
            {
                ticketId,
                resultId,
                commandName,
                keys,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return [.. rows.Where(r => r.Status == ParsedTest.Passed).Select(r => r.Key)];
    }

    private static TestCaseDto ToCase(CaseRow r) => new(r.Id, r.Test_Key, r.Title, r.Suite, r.File, (int?)r.Line, r.Browser, r.Status, r.Regression == 1,
        r.Duration_Ms, (int)r.Retries, r.Expected, r.Actual, r.Error, Parse(r.Steps_Json), Parse(r.Criteria_Json))
    {
        CommandName = r.Command_Name,
        Cause = r.Cause,
        CauseDetail = r.Cause_Detail,
        CauseSource = r.Cause_Source,
    };

    private static TestEvidenceDto ToEvidence(EvidenceRow r) =>
        new(r.Id, r.Test_Case_Id, r.Kind, r.Label, r.Content_Type, r.Size_Bytes, r.Deleted_At);

    private static List<string> Parse(string json) => JsonSerializer.Deserialize<List<string>>(json, EventEnvelope.Json) ?? [];
}
