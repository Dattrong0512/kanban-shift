using System.Text.Json;
using Dapper;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Modules.Workflow.Contracts;
using Microsoft.Data.Sqlite;

namespace KanbanShift.Modules.Workflow.TestRuns;

/// <summary>SQL for <c>test_cases</c> and <c>test_evidence</c>. All text must be redacted before it gets here.</summary>
internal static class TestRunStore
{
    private sealed record CaseRow(string Id, string Test_Result_Id, string Command_Name, string Test_Key, string Title, string? Suite, string? File,
        long? Line, string? Browser, string Status, long Regression, long Duration_Ms, long Retries, string? Expected, string? Actual, string? Error,
        string Steps_Json, string Criteria_Json, string? Cause, string? Cause_Detail, string? Cause_Source);

    private sealed record EvidenceRow(string Id, string Test_Result_Id, string? Test_Case_Id, string Kind, string Label, string Content_Type,
        long Size_Bytes, long? Deleted_At);

    public static async Task SaveAsync(SqliteConnection c, SqliteTransaction tx, string resultId, IReadOnlyList<TestCaseRecord> cases,
        IReadOnlyList<TestEvidenceRecord> runEvidence, IReadOnlyDictionary<string, CaseCause> causes, long now)
    {
        var sort = 0;
        foreach (var (item, evidence) in cases)
        {
            var cause = causes.GetValueOrDefault(item.Id);
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO test_cases(id, test_result_id, command_name, test_key, title, suite, file, line, browser, status, regression, duration_ms,
                    retries, expected, actual, error, steps_json, criteria_json, cause, cause_detail, cause_source, sort)
                VALUES (@id, @resultId, @command, @key, @title, @suite, @file, @line, @browser, @status, @regression, @duration,
                    @retries, @expected, @actual, @error, @steps, @criteria, @cause, @causeDetail, @causeSource, @sort)
                """, new
                {
                    id = item.Id,
                    resultId,
                    command = item.CommandName,
                    key = item.Key,
                    title = item.Title,
                    suite = item.Suite,
                    file = item.File,
                    line = item.Line,
                    browser = item.Browser,
                    status = item.Status,
                    regression = item.Regression ? 1 : 0,
                    duration = item.DurationMs,
                    retries = item.Retries,
                    expected = item.Expected,
                    actual = item.Actual,
                    error = item.Error,
                    steps = StepContracts.Json(item.Steps),
                    criteria = StepContracts.Json(item.CriterionIds),
                    cause = cause?.Cause ?? item.Cause,
                    causeDetail = cause?.Detail ?? item.CauseDetail,
                    causeSource = cause?.Source ?? item.CauseSource,
                    sort = sort++,
                }, tx)).ConfigureAwait(false);
            await SaveEvidenceAsync(c, tx, resultId, item.Id, evidence, now).ConfigureAwait(false);
        }

        await SaveEvidenceAsync(c, tx, resultId, null, runEvidence, now).ConfigureAwait(false);
    }

    private static async Task SaveEvidenceAsync(SqliteConnection c, SqliteTransaction tx, string resultId, string? caseId,
        IReadOnlyList<TestEvidenceRecord> evidence, long now)
    {
        foreach (var file in evidence)
        {
            await c.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO test_evidence(id, test_result_id, test_case_id, kind, label, relative_path, content_type, size_bytes, created_at)
                VALUES (@id, @resultId, @caseId, @kind, @label, @path, @contentType, @size, @now)
                """, new
                {
                    id = Ulid.NewUlid(),
                    resultId,
                    caseId,
                    kind = file.Kind,
                    label = file.Label,
                    path = file.RelativePath,
                    contentType = file.ContentType,
                    size = file.SizeBytes,
                    now,
                }, tx)).ConfigureAwait(false);
        }
    }

    public static async Task<(ILookup<string, TestCaseDto> Cases, ILookup<string, TestEvidenceDto> Evidence)> ReadAsync(SqliteConnection c,
        string[] resultIds, CancellationToken ct)
    {
        var cases = await ReadCasesAsync(c, null, resultIds, ct).ConfigureAwait(false);
        var evidence = await c.QueryAsync<EvidenceRow>(new CommandDefinition(
            """
            SELECT id, test_result_id, test_case_id, kind, label, content_type, size_bytes, deleted_at
            FROM test_evidence WHERE test_result_id IN @resultIds ORDER BY rowid
            """, new
            {
                resultIds,
            }, cancellationToken: ct)).ConfigureAwait(false);
        return (cases, evidence.ToLookup(r => r.Test_Result_Id, r => new TestEvidenceDto(r.Id, r.Test_Case_Id, r.Kind, r.Label, r.Content_Type, r.Size_Bytes,
            r.Deleted_At)));
    }

    public static async Task<ILookup<string, TestCaseDto>> ReadCasesAsync(SqliteConnection c, SqliteTransaction? tx, string[] resultIds, CancellationToken ct)
    {
        var cases = await c.QueryAsync<CaseRow>(new CommandDefinition(
            """
            SELECT id, test_result_id, command_name, test_key, title, suite, file, line, browser, status, regression, duration_ms, retries,
                expected, actual, error, steps_json, criteria_json, cause, cause_detail, cause_source
            FROM test_cases WHERE test_result_id IN @resultIds ORDER BY sort
            """, new
            {
                resultIds,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);
        return cases.ToLookup(r => r.Test_Result_Id, r => new TestCaseDto(r.Id, r.Test_Key, r.Title, r.Suite, r.File, (int?)r.Line, r.Browser, r.Status,
            r.Regression == 1, r.Duration_Ms, (int)r.Retries, r.Expected, r.Actual, r.Error, Parse(r.Steps_Json), Parse(r.Criteria_Json))
        {
            CommandName = r.Command_Name,
            Cause = r.Cause,
            CauseDetail = r.Cause_Detail,
            CauseSource = r.Cause_Source,
        });
    }

    private static List<string> Parse(string json) => JsonSerializer.Deserialize<List<string>>(json, EventEnvelope.Json) ?? [];
}
