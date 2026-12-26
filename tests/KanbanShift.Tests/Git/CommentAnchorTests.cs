using KanbanShift.Modules.Git;
using Xunit;

namespace KanbanShift.Tests.Git;

public sealed class CommentAnchorTests
{
    [Fact]
    public void ExactMatchAtOldLineWinsDespiteBetterContextElsewhere()
    {
        const string text = "wrong\r\n  first \t\r\nsecond  \r\nwrong\r\nbefore\r\n  first\r\nsecond\r\nafter";

        var result = CommentAnchor.Find("  first\nsecond", 2, "before", "after", text);

        Assert.Equal(new AnchorResult(2, false), result);
    }

    [Fact]
    public void ClosestMatchWinsDespiteBetterContextFartherAway()
    {
        const string text = "other\nsnippet\nother\nother\nbefore\nsnippet\nafter";

        var result = CommentAnchor.Find("snippet", 3, "before", "after", text);

        Assert.Equal(new AnchorResult(2, false), result);
    }

    [Fact]
    public void MatchingContextBreaksADistanceTie()
    {
        const string text = "near\nsnippet\nother\nold\nolder\nfar \t\r\nnear\r\nsnippet\r\nafter  ";

        var result = CommentAnchor.Find("snippet", 5, "far\nnear", "after", text);

        Assert.Equal(new AnchorResult(8, false), result);
    }

    [Fact]
    public void OverlappingOccurrencesAreConsidered()
    {
        var result = CommentAnchor.Find("abc\nabc", 3, null, null, "abc\nabc\nabc\nother");

        Assert.Equal(new AnchorResult(2, false), result);
    }

    [Theory]
    [InlineData("  \t")]
    [InlineData("x y")]
    public void WeakSnippetRequiresMatchingContextEvenAtOldLine(string snippet)
    {
        var text = $"other\n{snippet}\nother\nbefore\n{snippet}\nafter";

        Assert.Equal(new AnchorResult(null, true), CommentAnchor.Find(snippet, 2, null, null, text));
        Assert.Equal(new AnchorResult(5, false), CommentAnchor.Find(snippet, 2, "before", "after", text));
    }

    [Fact]
    public void MissingSnippetIsOutdated()
    {
        var result = CommentAnchor.Find("  first", 1, null, null, " first\nsecond");

        Assert.Equal(new AnchorResult(null, true), result);
    }

    [Fact]
    public void TakeCapsTheSnippetAndCapturesContextAroundIt()
    {
        var lines = Enumerable.Range(1, 49).Select(number => $"line {number}").ToArray();
        var text = string.Join("\r\n", lines);

        var anchor = CommentAnchor.Take(text, 5, 48);

        Assert.Equal(string.Join("\n", lines[4..44]), anchor.Snippet);
        Assert.Equal(string.Join("\n", lines[1..4]), anchor.Before);
        Assert.Equal(string.Join("\n", lines[44..47]), anchor.After);
    }

    [Fact]
    public void TakeCanAnchorTheEntireFile()
    {
        var anchor = CommentAnchor.Take("first\rsecond", 1, 2);

        Assert.Equal(new CommentAnchorData("first\nsecond", "", ""), anchor);
    }

    [Fact]
    public void FindsTheOnlyMatchInALargeFileWithRepeatedLines()
    {
        var text = string.Join("\n", Enumerable.Repeat("repeat", 49_999).Append("end"));
        var snippet = string.Join("\n", Enumerable.Repeat("repeat", 39).Append("end"));

        var result = CommentAnchor.Find(snippet, 1, null, null, text);

        Assert.Equal(new AnchorResult(49_961, false), result);
    }
}
