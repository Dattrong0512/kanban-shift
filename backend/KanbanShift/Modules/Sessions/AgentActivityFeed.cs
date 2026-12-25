using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Events;
using KanbanShift.Infrastructure.Realtime;
using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions;

/// <summary>
/// What a helper agent thinks and does right now, in the same event form as a session. It lives in memory only: the feed ends with the agent.
/// </summary>
internal sealed class AgentActivityFeed(RealtimeBatcher realtime, SecretRedactor redactor, TimeProvider time)
{
    private const int KeptEvents = 1000;
    private readonly ConcurrentDictionary<string, Feed> _feeds = new(StringComparer.Ordinal);

    public Feed Open(AgentActivityTarget target)
    {
        var feed = new Feed(this, target, redactor.CreateStream());
        _feeds[target.Id] = feed;
        return feed;
    }

    public IReadOnlyList<SessionEventDto> Events(string id) => _feeds.TryGetValue(id, out var feed) ? feed.Snapshot() : [];

    internal sealed class Feed(AgentActivityFeed owner, AgentActivityTarget target, StreamingRedactor thinking) : IDisposable
    {
        private readonly Queue<SessionEventDto> _events = new();
        private long _seq;
        private bool _answering;

        public IReadOnlyList<SessionEventDto> Snapshot()
        {
            lock (_events)
            {
                return [.. _events];
            }
        }

        public void Started(ProviderKind provider, string? model) => Emit("started", new
        {
            provider,
            model,
        });

        public void Report(AgentEvent e)
        {
            switch (e.Kind)
            {
                case AgentEventKind.ReasoningDelta:
                    EmitThinking(thinking.Feed(e.Text ?? ""));
                    break;
                case AgentEventKind.MessageDelta:
                    EmitThinking(thinking.Flush());
                    if (!_answering)
                    {
                        // The answer is data for KanbanShift, so only its start is shown.
                        Emit("answering", new { });
                    }

                    break;
                case AgentEventKind.ToolStarted:
                    EmitThinking(thinking.Flush());
                    Emit("toolStarted", new
                    {
                        callId = e.CallId,
                        name = e.ToolName,
                        actionType = ToolActionClassifier.Classify(e.ToolName, owner.RedactInput(e.Input)),
                    });
                    break;
                case AgentEventKind.ToolCompleted:
                    Emit("toolCompleted", new
                    {
                        callId = e.CallId,
                        isError = e.IsError == true,
                    });
                    break;
                case AgentEventKind.Notice:
                    Emit("notice", new
                    {
                        text = owner.Redact(e.Text),
                    });
                    break;
                default:
                    break;
            }
        }

        private void EmitThinking(string text)
        {
            if (text.Length > 0)
            {
                Emit("reasoningDelta", new
                {
                    text,
                });
            }
        }

        private void Emit<T>(string type, T data)
        {
            var at = owner.Now();
            SessionEventDto dto;
            _answering = type == "answering";
            lock (_events)
            {
                dto = new SessionEventDto(++_seq, type, at, JsonSerializer.SerializeToElement(data, EventEnvelope.Json));
                _events.Enqueue(dto);
                if (_events.Count > KeptEvents)
                {
                    _events.Dequeue();
                }
            }

            owner.Send(target, dto);
        }

        public void Dispose() => owner._feeds.TryRemove(new KeyValuePair<string, Feed>(target.Id, this));
    }

    private long Now() => time.GetUtcNow().ToUnixTimeMilliseconds();

    private string Redact(string? text) => redactor.Redact(text);

    private JsonNode? RedactInput(JsonNode? input) => redactor.RedactJson(input);

    /// <summary>A ticket's feed goes only to the people who look at that ticket.</summary>
    private void Send(AgentActivityTarget target, SessionEventDto dto) =>
        realtime.Enqueue(new EventEnvelope(Ulid.NewUlid(time.GetUtcNow()), SessionEventTypes.Activity, dto.At,
            JsonSerializer.SerializeToElement(dto, EventEnvelope.Json), target.TicketId is null ? target.ProjectId : null, target.TicketId, target.Id, null, dto.Seq));
}
