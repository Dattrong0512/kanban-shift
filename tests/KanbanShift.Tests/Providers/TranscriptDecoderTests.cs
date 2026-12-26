using System.Text;
using System.Text.Json;
using KanbanShift.Modules.Providers.Agents.Transcripts;
using KanbanShift.Modules.Providers.Contracts;
using Xunit;

namespace KanbanShift.Tests.Providers;

public sealed class TranscriptDecoderTests
{
    [Fact]
    public void ClaudeMapsAssistantBlocksAndReportsUsageOncePerMessage()
    {
        var decoder = new ClaudeTranscriptDecoder();

        var first = decoder.Decode("""
            {"type":"assistant","message":{"id":"msg-1","content":[{"type":"thinking","thinking":"Consider the file."},{"type":"text","text":"I will read it."},{"type":"tool_use","id":"call-1","name":"Read","input":{"path":"notes.txt"}}],"usage":{"input_tokens":5,"output_tokens":9,"details":{"thinking_tokens":2}}}}
            """);
        var second = decoder.Decode("""
            {"type":"assistant","message":{"id":"msg-1","content":[{"type":"text","text":"Reading."}],"usage":{"input_tokens":5,"output_tokens":9,"details":{"thinking_tokens":2}}}}
            """);
        var third = decoder.Decode("""
            {"type":"assistant","message":{"id":"msg-2","content":[],"usage":{"input_tokens":5,"output_tokens":9}}}
            """);

        Assert.Collection(first,
            reasoning =>
            {
                Assert.Equal(AgentEventKind.ReasoningDelta, reasoning.Kind);
                Assert.Equal("Consider the file.", reasoning.Text);
            },
            message =>
            {
                Assert.Equal(AgentEventKind.MessageCompleted, message.Kind);
                Assert.Equal("msg-1", message.MessageId);
                Assert.Equal("I will read it.", message.Text);
            },
            tool =>
            {
                Assert.Equal(AgentEventKind.ToolStarted, tool.Kind);
                Assert.Equal("call-1", tool.CallId);
                Assert.Equal("Read", tool.ToolName);
                Assert.Equal("notes.txt", tool.Input?["path"]?.GetValue<string>());
            },
            usage =>
            {
                Assert.Equal(AgentEventKind.Usage, usage.Kind);
                Assert.Equal(2, usage.Usage?["details"]?["thinking_tokens"]?.GetValue<int>());
            });

        Assert.Equal(AgentEventKind.MessageCompleted, Assert.Single(second).Kind);
        Assert.Equal("msg-2", Assert.Single(third).MessageId);
    }

    [Fact]
    public void ClaudeReportsTypedTextAndCompletesEachTurnOnce()
    {
        var decoder = new ClaudeTranscriptDecoder();
        var prompts = new List<string>();
        decoder.UserMessage += prompts.Add;

        Assert.Empty(decoder.Decode("""
            {"type":"user","promptSource":"typed","message":{"content":"hello\nsecond line"}}
            """));

        var result = Assert.Single(decoder.Decode("""
            {"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"call-1","is_error":true,"content":[{"type":"text","text":"first"},{"type":"image"},{"type":"text","text":"second"}]}]}}
            """));
        Assert.Equal(AgentEventKind.ToolCompleted, result.Kind);
        Assert.Equal("call-1", result.CallId);
        Assert.True(result.IsError);
        Assert.Equal("first\nsecond", result.Text);

        const string hook = """{"type":"system","subtype":"stop_hook_summary"}""";
        const string duration = """{"type":"system","subtype":"turn_duration"}""";
        Assert.Equal(new AgentEvent(AgentEventKind.TurnCompleted) { Status = "completed" }, Assert.Single(decoder.Decode(hook)));
        Assert.Empty(decoder.Decode(duration));

        Assert.Empty(decoder.Decode("""
            {"type":"user","message":{"content":[{"type":"text","text":"run it"}]}}
            """));
        Assert.Equal(new AgentEvent(AgentEventKind.TurnCompleted) { Status = "completed" }, Assert.Single(decoder.Decode(duration)));
        Assert.Empty(decoder.Decode(hook));
        Assert.Equal(new[] { "hello\nsecond line", "run it" }, prompts);
    }

    [Theory]
    [InlineData("[Request interrupted by user]", false)]
    [InlineData("[Request interrupted by user for tool use]", true)]
    public void ClaudeRecognizesInterruptionWithoutReportingItAsUserText(string marker, bool useBlocks)
    {
        var decoder = new ClaudeTranscriptDecoder();
        var prompts = new List<string>();
        decoder.UserMessage += prompts.Add;

        Assert.Empty(decoder.Decode("""{"type":"user","message":{"content":"run it"}}"""));

        object content = useBlocks ? new[] { new { type = "text", text = marker } } : marker;
        Assert.Empty(decoder.Decode(JsonSerializer.Serialize(new { type = "user", message = new { content } })));

        var turn = Assert.Single(decoder.Decode("""{"type":"system","subtype":"turn_duration"}"""));
        Assert.Equal(AgentEventKind.TurnCompleted, turn.Kind);
        Assert.Equal("interrupted", turn.Status);
        Assert.Equal("run it", Assert.Single(prompts));
    }

    [Fact]
    public void AntigravityProcessesFinishedStepsOnceAndMatchesToolResultsInOrder()
    {
        var decoder = new AntigravityTranscriptDecoder();
        var prompts = new List<string>();
        decoder.UserMessage += prompts.Add;

        Assert.Empty(decoder.Decode("""
            {"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"<USER_REQUEST>\nfix the test\n</USER_REQUEST>\n<ADDITIONAL_METADATA>internal</ADDITIONAL_METADATA>"}
            """));
        Assert.Equal("fix the test", Assert.Single(prompts));

        Assert.Empty(decoder.Decode("""
            {"step_index":1,"type":"PLANNER_RESPONSE","status":"RUNNING","content":"Partial"}
            """));

        var plan = decoder.Decode("""
            {"step_index":1,"type":"PLANNER_RESPONSE","status":"DONE","thinking":"Check both files.","content":"I will read the files.","tool_calls":[{"name":"view_file","args":{"path":"a.ts"}},{"name":"view_file","args":{"path":"b.ts"}}],"input_tokens":2100,"cache_read_tokens":900,"output_tokens":80}
            """);
        Assert.Collection(plan,
            reasoning =>
            {
                Assert.Equal(AgentEventKind.ReasoningDelta, reasoning.Kind);
                Assert.Equal("Check both files.", reasoning.Text);
            },
            message =>
            {
                Assert.Equal(AgentEventKind.MessageCompleted, message.Kind);
                Assert.Equal("step-1", message.MessageId);
                Assert.Equal("I will read the files.", message.Text);
            },
            first =>
            {
                Assert.Equal(AgentEventKind.ToolStarted, first.Kind);
                Assert.Equal("step-1-0", first.CallId);
                Assert.Equal("view_file", first.ToolName);
                Assert.Equal("a.ts", first.Input?["path"]?.GetValue<string>());
            },
            second =>
            {
                Assert.Equal(AgentEventKind.ToolStarted, second.Kind);
                Assert.Equal("step-1-1", second.CallId);
                Assert.Equal("b.ts", second.Input?["path"]?.GetValue<string>());
            },
            usage =>
            {
                Assert.Equal(AgentEventKind.Usage, usage.Kind);
                Assert.Equal(2100, usage.Usage?["input_tokens"]?.GetValue<int>());
                Assert.Equal(900, usage.Usage?["cache_read_tokens"]?.GetValue<int>());
                Assert.Equal(80, usage.Usage?["output_tokens"]?.GetValue<int>());
            });

        Assert.Empty(decoder.Decode("""{"step_index":2,"type":"GENERIC","status":"RUNNING"}"""));

        const string firstResult = """{"step_index":2,"type":"GENERIC","status":"DONE","content":"file text"}""";
        Assert.Equal(
            new AgentEvent(AgentEventKind.ToolCompleted) { CallId = "step-1-0", IsError = false, Text = "file text" },
            Assert.Single(decoder.Decode(firstResult)));
        Assert.Empty(decoder.Decode(firstResult));

        Assert.Equal(
            new AgentEvent(AgentEventKind.ToolCompleted) { CallId = "step-1-1", IsError = true, Text = "file missing" },
            Assert.Single(decoder.Decode("""{"step_index":3,"type":"GENERIC","status":"ERROR","content":"file missing"}""")));

        const string final = """
            {"step_index":4,"type":"PLANNER_RESPONSE","status":"DONE","content":"Fixed.","tool_calls":[]}
            """;
        Assert.Collection(decoder.Decode(final),
            message => Assert.Equal(new AgentEvent(AgentEventKind.MessageCompleted) { MessageId = "step-4", Text = "Fixed." }, message),
            turn => Assert.Equal(new AgentEvent(AgentEventKind.TurnCompleted) { Status = "completed" }, turn));
        Assert.Empty(decoder.Decode(final));
    }

    [Fact]
    public void DecodersSkipMalformedAndUnrelatedEntries()
    {
        var claude = new ClaudeTranscriptDecoder();
        var antigravity = new AntigravityTranscriptDecoder();
        var prompts = new List<string>();
        claude.UserMessage += prompts.Add;
        antigravity.UserMessage += prompts.Add;

        Assert.Empty(claude.Decode("{"));
        Assert.Empty(claude.Decode("""{"type":"assistant","message":17}"""));
        Assert.Empty(claude.Decode("""{"type":"user","isSidechain":true,"message":{"content":"sidechain"}}"""));
        Assert.Empty(claude.Decode("""{"type":"user","isMeta":true,"message":{"content":"meta"}}"""));
        Assert.Empty(claude.Decode("""{"type":"attachment","message":{"content":"attachment"}}"""));
        Assert.Empty(claude.Decode("""{"type":"summary","summary":"summary"}"""));

        Assert.Empty(antigravity.Decode("{"));
        Assert.Empty(antigravity.Decode("""{"step_index":[],"type":"USER_INPUT","status":"DONE"}"""));
        Assert.Empty(antigravity.Decode("""{"step_index":0,"type":"SYSTEM_MESSAGE","status":"DONE","content":"internal"}"""));
        Assert.Empty(antigravity.Decode("""{"step_index":1,"type":"USER_INPUT","status":"DONE","content":"<USER_REQUEST>unfinished"}"""));
        Assert.Empty(prompts);
    }

    [Fact]
    public void DecodersLimitToolResultTextWithoutSplittingUtf8Characters()
    {
        var claude = new ClaudeTranscriptDecoder();
        var antigravity = new AntigravityTranscriptDecoder();
        var prefix = new string('a', 64 * 1024 - 1);
        var content = prefix + "\U0001F642b";

        var claudeLine = JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { content = new[] { new { type = "tool_result", tool_use_id = "call-1", content } } },
        });
        Assert.Equal(prefix, Assert.Single(claude.Decode(claudeLine)).Text);

        Assert.Single(antigravity.Decode("""
            {"step_index":1,"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"view_file"}]}
            """));
        var antigravityLine = JsonSerializer.Serialize(new { step_index = 2, type = "GENERIC", status = "DONE", content });
        var text = Assert.IsType<string>(Assert.Single(antigravity.Decode(antigravityLine)).Text);
        Assert.Equal(prefix, text);
        Assert.Equal(64 * 1024 - 1, Encoding.UTF8.GetByteCount(text));
    }
}
