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
    [InlineData(VietnameseSamples.SignIn, VietnameseSamples.SignInFoldedPreserveCase)]
    [InlineData(VietnameseSamples.SignInUpper, VietnameseSamples.SignInFoldedUpper)]
    [InlineData(VietnameseSamples.FixSsoCallbackBug, VietnameseSamples.FixSsoCallbackBugFoldedPreserveCase)]
    [InlineData("", "")]
    public void VietFold_FoldPreserveCase_folds_diacritics_and_d_stroke_while_keeping_case(string input, string expected) =>
        Assert.Equal(expected, VietFold.FoldPreserveCase(input));

    [Theory]
    [InlineData("PROJ-102", VietnameseSamples.FixLoginBug, VietnameseSamples.FixLoginBugBranch)]
    [InlineData("PROJ-7", "  Fix: login / SSO!!  ", "PROJ-7-Fix-login-SSO")]
    [InlineData("PROJ-8", "🚀🚀", "PROJ-8")]
    [InlineData(
        "SHOP-1010",
        "Online Store: Add Gift Card Option 1 - Checkout Page Layout & Customer Email Notification",
        "SHOP-1010-Online-Store-Add-Gift-Card-Option-1-Checkout-Page-Layout-Customer-Email-Notification")]
    [InlineData("SHOP-1051", "SHOP-1051", "SHOP-1051")]
    [InlineData("SHOP-1051", "  shop-1051  ", "SHOP-1051")]
    [InlineData("SHOP-1051", "SHOP-1051: Fix Jira import", "SHOP-1051-Fix-Jira-import")]
    [InlineData("SHOP-1051", "shop-1051 - Fix Jira import", "SHOP-1051-Fix-Jira-import")]
    [InlineData("SHOP-1051", "[SHOP-1051] Fix Jira import", "SHOP-1051-Fix-Jira-import")]
    [InlineData("SHOP-1051", "SHOP-10510 Other issue", "SHOP-1051-SHOP-10510-Other-issue")]
    public void BranchSlug_formats_ticket_branch(string key, string title, string expected) =>
        Assert.Equal(expected, BranchSlug.ForTicket(key, title));

    [Fact]
    public void BranchSlug_cuts_at_word_boundary_within_max_length()
    {
        var slug50 = BranchSlug.Slugify(VietnameseSamples.LongProjectSettingsTitle, 50);
        Assert.True(slug50.Length <= 50);
        Assert.False(slug50.EndsWith('-'));
        Assert.StartsWith(VietnameseSamples.LongProjectSettingsSlugPrefix, slug50, StringComparison.Ordinal);

        const string VeryLongTitle =
            "Online Store Add Gift Card Option 1 Checkout Page Layout Customer Email Notification Monthly Sales Report Print Improvements";
        var slug120 = BranchSlug.Slugify(VeryLongTitle);
        Assert.Equal(120, BranchSlug.MaxSlugLength);
        Assert.True(slug120.Length <= BranchSlug.MaxSlugLength);
        Assert.False(slug120.EndsWith('-'));
        Assert.StartsWith("Online-Store-Add-Gift-Card-Option-1-Checkout-Page-Layout-Customer-Email-Notification", slug120, StringComparison.Ordinal);
        Assert.EndsWith("Print", slug120, StringComparison.Ordinal);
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
