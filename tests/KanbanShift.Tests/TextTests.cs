using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Text;

namespace KanbanShift.Tests;

public class TextTests
{
    [Theory]
    [InlineData(VietnameseSamples.SignIn, VietnameseSamples.SignInFolded)]
    [InlineData(VietnameseSamples.SignInUpper, VietnameseSamples.SignInFolded)]
    [InlineData(VietnameseSamples.SyncJiraStatus, VietnameseSamples.SyncJiraStatusFolded)]
    [InlineData(VietnameseSamples.FixSsoCallbackBug, VietnameseSamples.FixSsoCallbackBugFolded)]
    [InlineData(VietnameseSamples.SignInFolded, VietnameseSamples.SignInFolded)]
    [InlineData("", "")]
    public void VietFold_folds_diacritics_and_d_stroke(string input, string expected) =>
        Assert.Equal(expected, VietFold.Fold(input));

    [Fact]
    public void VietFold_makes_accented_and_plain_queries_equal() =>
        Assert.Equal(VietFold.Fold(VietnameseSamples.SignInLower), VietFold.Fold(VietnameseSamples.SignInFolded));

    [Theory]
    [InlineData("PROJ-102", VietnameseSamples.FixLoginBug, VietnameseSamples.FixLoginBugBranch)]
    [InlineData("PROJ-7", "  Fix: login / SSO!!  ", "PROJ-7-fix-login-sso")]
    [InlineData("PROJ-8", "🚀🚀", "PROJ-8")]
    public void BranchSlug_formats_ticket_branch(string key, string title, string expected) =>
        Assert.Equal(expected, BranchSlug.ForTicket(key, title));

    [Fact]
    public void BranchSlug_cuts_at_word_boundary_within_50_chars()
    {
        var slug = BranchSlug.Slugify(VietnameseSamples.LongProjectSettingsTitle);
        Assert.True(slug.Length <= 50);
        Assert.False(slug.EndsWith('-'));
        Assert.StartsWith(VietnameseSamples.LongProjectSettingsSlugPrefix, slug, StringComparison.Ordinal);
    }

    [Fact]
    public void Ulid_is_26_chars_time_sortable_and_unique()
    {
        var t = DateTimeOffset.FromUnixTimeMilliseconds(1_765_700_000_000);
        var a = Ulid.NewUlid(t);
        var b = Ulid.NewUlid(t.AddMilliseconds(1));
        Assert.Equal(26, a.Length);
        Assert.True(string.CompareOrdinal(a, b) < 0);
        Assert.Equal(t.ToUnixTimeMilliseconds(), Ulid.TimestampMs(a));
        Assert.Equal(1000, Enumerable.Range(0, 1000).Select(_ => Ulid.NewUlid(t)).Distinct().Count());
    }
}
