using System.Text;
using KanbanShift.Modules.Providers.Agents.Transcripts;
using Xunit;

namespace KanbanShift.Tests.Providers;

public sealed class TranscriptTailTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"kanbanshift-transcript-{Guid.NewGuid():N}.jsonl");

    [Fact]
    public async Task ReadWaitsForNewlineAndPreservesSplitUtf8()
    {
        var ct = TestContext.Current.CancellationToken;
        var tail = new TranscriptTail(_path);
        const string first = """{"text":"first"}""";
        const string second = """{"text":"caf\u00e9"}""";
        var decodedSecond = second.Replace(@"\u00e9", "\u00e9", StringComparison.Ordinal);
        var firstBytes = Encoding.UTF8.GetBytes(first + "\r\n");
        var secondBytes = Encoding.UTF8.GetBytes(decodedSecond + "\n");
        var split = Array.IndexOf(secondBytes, (byte)0xC3) + 1;

        Assert.Empty(await tail.ReadAsync(ct));

        await AppendAsync(firstBytes, ct);
        await AppendAsync(secondBytes.AsMemory(0, split), ct);
        Assert.Equal(new[] { first }, await tail.ReadAsync(ct));
        Assert.Equal((long)firstBytes.Length, tail.Offset);

        await AppendAsync(secondBytes.AsMemory(split, secondBytes.Length - split - 1), ct);
        Assert.Empty(await tail.ReadAsync(ct));
        Assert.Equal((long)firstBytes.Length, tail.Offset);

        await AppendAsync(secondBytes.AsMemory(secondBytes.Length - 1), ct);
        Assert.Equal(new[] { decodedSecond }, await tail.ReadAsync(ct));
        Assert.Equal((long)firstBytes.Length + secondBytes.Length, tail.Offset);
        Assert.Empty(await tail.ReadAsync(ct));
    }

    [Fact]
    public async Task ReadRestartsAfterTruncationAndDiscardsTheOldPartialLine()
    {
        var ct = TestContext.Current.CancellationToken;
        var tail = new TranscriptTail(_path);
        await File.WriteAllTextAsync(_path, "{}\n{\"old\":", ct);
        Assert.Equal(new[] { "{}" }, await tail.ReadAsync(ct));

        await File.WriteAllTextAsync(_path, string.Empty, ct);
        Assert.Empty(await tail.ReadAsync(ct));
        Assert.Equal(0L, tail.Offset);

        await AppendAsync("{\"new\":true}\n"u8.ToArray(), ct);
        Assert.Equal(new[] { """{"new":true}""" }, await tail.ReadAsync(ct));
        Assert.Equal(13L, tail.Offset);
    }

    [Fact]
    public async Task ReadDetectsTruncationWhenTheFileHasAlreadyGrownPastTheOldOffset()
    {
        var ct = TestContext.Current.CancellationToken;
        var tail = new TranscriptTail(_path);
        await File.WriteAllTextAsync(_path, "\"old\"\n", ct);
        Assert.Equal(new[] { "\"old\"" }, await tail.ReadAsync(ct));

        await File.WriteAllTextAsync(_path, "\"replacement\"\n", ct);
        Assert.Equal(new[] { "\"replacement\"" }, await tail.ReadAsync(ct));
        Assert.Equal(14L, tail.Offset);
    }

    [Fact]
    public async Task ReadResumesFromTheLastCompleteByteOffset()
    {
        var ct = TestContext.Current.CancellationToken;
        const string first = "\"caf\u00e9\"";
        var original = new TranscriptTail(_path);
        await File.WriteAllTextAsync(_path, first + "\n{\"next\":", ct);

        Assert.Equal(new[] { first }, await original.ReadAsync(ct));
        var offset = original.Offset;
        Assert.Equal((long)Encoding.UTF8.GetByteCount(first + "\n"), offset);

        var resumed = new TranscriptTail(_path, offset);
        Assert.Empty(await resumed.ReadAsync(ct));
        Assert.Equal(offset, resumed.Offset);

        await AppendAsync("true}\n"u8.ToArray(), ct);
        Assert.Equal(new[] { """{"next":true}""" }, await resumed.ReadAsync(ct));
        Assert.Equal(new FileInfo(_path).Length, resumed.Offset);
        Assert.Empty(await resumed.ReadAsync(ct));
    }

    [Fact]
    public async Task ReadSkipsAnOversizedLineAndCommitsItsOffsetOnlyAfterTheNewline()
    {
        var ct = TestContext.Current.CancellationToken;
        var tail = new TranscriptTail(_path);
        var oversized = new byte[32 * 1024 * 1024 + 1];
        await AppendAsync(oversized, ct);

        Assert.Empty(await tail.ReadAsync(ct));
        Assert.Equal(0L, tail.Offset);

        await AppendAsync("\n"u8.ToArray(), ct);
        Assert.Empty(await tail.ReadAsync(ct));
        Assert.Equal((long)oversized.Length + 1, tail.Offset);

        await AppendAsync("{}\n"u8.ToArray(), ct);
        var resumed = new TranscriptTail(_path, tail.Offset);
        Assert.Equal(new[] { "{}" }, await resumed.ReadAsync(ct));
        Assert.Equal(new FileInfo(_path).Length, resumed.Offset);
    }

    public void Dispose()
    {
        File.Delete(_path);
    }

    private async Task AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        using var stream = new FileStream(
            _path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, options: FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, ct);
    }
}
