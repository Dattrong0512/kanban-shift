using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Providers.Contracts;
using KanbanShift.Modules.Sessions.Contracts;

namespace KanbanShift.Modules.Sessions.SessionLogs;

/// <summary>Publicly exposed via <see cref="ISessionLogReader"/> for ticket cards and conversation search.</summary>
internal sealed class SessionLogReader(SecretRedactor redactor, TimeProvider time) : ISessionLogReader
{
    public ISessionLogTailer CreateTailer(ProviderKind provider, string filePath, string? permissionMode = null, string? defaultModel = null) =>
        new SessionLogTailer(provider, filePath, redactor, time, permissionMode, defaultModel);

    public async Task<SessionLogConversationBatch> ReadConversationTurnsAsync(
        ProviderKind provider,
        string filePath,
        long byteOffset,
        CancellationToken ct = default)
    {
        if (provider is not (ProviderKind.ClaudeCode or ProviderKind.Codex))
        {
            return new SessionLogConversationBatch(provider, null, null, [], byteOffset, FileMissing: false, WasReset: false, LastTimestampMs: 0);
        }

        var read = await SessionLogFileReader.ReadLinesFromOffsetAsync(filePath, byteOffset, ct).ConfigureAwait(false);
        if (read.FileMissing)
        {
            return new SessionLogConversationBatch(provider, null, null, [], read.NewByteOffset, FileMissing: true, read.WasReset, LastTimestampMs: 0);
        }

        var fallbackMs = read.FileLastWriteMs > 0 ? read.FileLastWriteMs : time.GetUtcNow().ToUnixTimeMilliseconds();
        if (read.Lines.Count == 0)
        {
            return new SessionLogConversationBatch(provider, null, null, [], read.NewByteOffset, FileMissing: false, read.WasReset, fallbackMs);
        }

        var (cliSessionId, workspacePath, turns, lastTs) = ConversationLogParser.ParseLines(provider, read.Lines, fallbackMs, redactor);
        return new SessionLogConversationBatch(provider, cliSessionId, workspacePath, turns, read.NewByteOffset, FileMissing: false, read.WasReset, lastTs);
    }

    private sealed class SessionLogTailer : ISessionLogTailer
    {
        private readonly SessionLogFileReader _reader;
        private readonly TimeProvider _time;
        private readonly ClaudeSessionLogParser? _claude;
        private readonly CodexRolloutLogParser? _codex;
        private SessionLogSnapshot? _lastEmitted;

        internal SessionLogTailer(ProviderKind provider, string filePath, SecretRedactor redactor, TimeProvider time, string? permissionMode,
            string? defaultModel)
        {
            _reader = new SessionLogFileReader(filePath);
            _time = time;
            if (provider == ProviderKind.ClaudeCode)
            {
                _claude = new ClaudeSessionLogParser(redactor, permissionMode, defaultModel);
            }
            else if (provider == ProviderKind.Codex)
            {
                _codex = new CodexRolloutLogParser(redactor, defaultModel);
            }
        }

        public long ByteOffset => _reader.ByteOffset;

        public async Task<SessionLogSnapshot?> PollAsync(CancellationToken ct = default)
        {
            if (_claude is null && _codex is null)
            {
                return null;
            }

            var batch = await _reader.ReadNewLinesAsync(includeTrailingIncompleteLine: false, ct).ConfigureAwait(false);
            if (batch.WasReset)
            {
                _claude?.Reset();
                _codex?.Reset();
                _lastEmitted = null;
            }

            if (batch.Lines.Count == 0)
            {
                return null;
            }

            var fallbackMs = batch.FileLastWriteMs > 0 ? batch.FileLastWriteMs : _time.GetUtcNow().ToUnixTimeMilliseconds();
            var fedAny = false;
            foreach (var line in batch.Lines)
            {
                if (_claude is not null)
                {
                    fedAny |= _claude.FeedLine(line, fallbackMs);
                }
                else if (_codex is not null)
                {
                    fedAny |= _codex.FeedLine(line, fallbackMs);
                }
            }

            if (!fedAny)
            {
                return null;
            }

            var snapshot = _claude is not null
                ? _claude.BuildSnapshot(fallbackMs)
                : _codex!.BuildSnapshot(fallbackMs);
            if (snapshot is null || snapshot == _lastEmitted)
            {
                return null;
            }

            _lastEmitted = snapshot;
            return snapshot;
        }
    }
}
