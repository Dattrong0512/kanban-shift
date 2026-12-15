using KanbanShift.Infrastructure;
using KanbanShift.Infrastructure.Text;

namespace KanbanShift.Tests;

public class TextTests
{
    [Theory]
    [InlineData("Đăng nhập", "dang nhap")]
    [InlineData("ĐĂNG NHẬP", "dang nhap")]
    [InlineData("Đồng bộ trạng thái Jira", "dong bo trang thai jira")]
    [InlineData("Sửa lỗi SSO callback", "sua loi sso callback")]
    [InlineData("dang nhap", "dang nhap")]
    [InlineData("", "")]
    public void VietFold_folds_diacritics_and_d_stroke(string input, string expected) =>
        Assert.Equal(expected, VietFold.Fold(input));

    [Fact]
    public void VietFold_makes_accented_and_plain_queries_equal() =>
        Assert.Equal(VietFold.Fold("đăng nhập"), VietFold.Fold("dang nhap"));

    [Theory]
    [InlineData("PROJ-102", "Sửa lỗi đăng nhập", "PROJ-102-sua-loi-dang-nhap")]
    [InlineData("PROJ-7", "  Fix: login / SSO!!  ", "PROJ-7-fix-login-sso")]
    [InlineData("PROJ-8", "🚀🚀", "PROJ-8")]
    public void BranchSlug_formats_ticket_branch(string key, string title, string expected) =>
        Assert.Equal(expected, BranchSlug.ForTicket(key, title));

    [Fact]
    public void BranchSlug_cuts_at_word_boundary_within_50_chars()
    {
        var slug = BranchSlug.Slugify("Thêm trang cài đặt dự án cho người dùng quản trị hệ thống nội bộ công ty");
        Assert.True(slug.Length <= 50);
        Assert.False(slug.EndsWith('-'));
        Assert.StartsWith("them-trang-cai-dat-du-an", slug, StringComparison.Ordinal);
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
