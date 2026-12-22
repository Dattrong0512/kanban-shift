namespace KanbanShift.Tests;

/// <summary>
/// Consolidated Vietnamese test fixtures exercising Vietnamese-aware product features:
/// diacritic folding (<see cref="KanbanShift.Infrastructure.Text.VietFold"/>, D22/D29),
/// branch slugging (<see cref="KanbanShift.Infrastructure.Text.BranchSlug"/>, D29),
/// diacritic-insensitive FTS5 memory recall and acceptance criteria matching (D22/D30),
/// and multilingual embedding tokenization and cross-lingual recall (D22).
/// Kept in this single allowlisted file so the rest of the codebase stays 100% English.
/// </summary>
internal static class VietnameseSamples
{
    // Diacritic folding and search samples ("Sign in").
    public const string SignIn = "Đăng nhập";
    public const string SignInLower = "đăng nhập";
    public const string SignInUpper = "ĐĂNG NHẬP";
    public const string SignInFolded = "dang nhap";
    public const string SignInFoldedPreserveCase = "Dang nhap";
    public const string SignInFoldedUpper = "DANG NHAP";

    // Memory recall and cross-lingual embedding samples ("Sign in with email", "Sync token").
    public const string SignInWithEmail = "Đăng nhập bằng email";
    public const string SyncToken = "Đồng bộ token";
    public const string SyncUpper = "ĐỒNG BỘ";
    public const string SyncFolded = "dong bo";

    // Mixed Vietnamese/English and multi-word folding samples.
    public const string SyncJiraStatus = "Đồng bộ trạng thái Jira";
    public const string SyncJiraStatusFolded = "dong bo trang thai jira";
    public const string FixSsoCallbackBug = "Sửa lỗi SSO callback";
    public const string FixSsoCallbackBugFolded = "sua loi sso callback";
    public const string FixSsoCallbackBugFoldedPreserveCase = "Sua loi SSO callback";

    // Ticket title and branch slug samples ("Fix login bug" -> "PROJ-102-Sua-loi-dang-nhap").
    public const string FixLoginBug = "Sửa lỗi đăng nhập";
    public const string FixLoginBugBranch = "PROJ-102-Sua-loi-dang-nhap";

    // Long title sample for word-boundary branch slug truncation.
    public const string LongProjectSettingsTitle = "Thêm trang cài đặt dự án cho người dùng quản trị hệ thống nội bộ công ty";
    public const string LongProjectSettingsSlugPrefix = "Them-trang-cai-dat-du-an";

    // Acceptance criteria custom heading and normalization samples ("Acceptance Criteria", "Show error", "Sign in succeeded.").
    public const string AcHeading = "Tiêu chí chấp nhận";
    public const string AcHeadingFolded = "Tieu chi chap nhan";
    public const string ShowError = "Hiển thị lỗi";
    public const string SignInSucceededWithExtraSpace = "Đăng  nhập thành công.";
    public const string SignInSucceededFoldedMixedCase = "dang nhap THANH cong";

    // Pinned multilingual tokenizer reference sentence ("Sync user sign-in.").
    public const string SyncUserSignInSentence = "Đồng bộ đăng nhập của người dùng.";

    // UTF-8 scrollback boundary test sample ("Correct result: mapping complete").
    public const string TerminalUtf8Result = "KẾT QUẢ ĐÚNG: ánh xạ hoàn tất";

    // PowerShell UTF-8 ConPTY Vietnamese output test sample (split in command so input echo cannot satisfy output assertions).
    public const string TerminalVietnamesePart1 = "Tiếng ";
    public const string TerminalVietnamesePart2 = "Việt ổn định";
    public const string TerminalVietnameseFull = TerminalVietnamesePart1 + TerminalVietnamesePart2;

    // Conversation FTS5 diacritic-insensitive search samples ("Director").
    public const string DirectorTitle = "giám đốc";
    public const string DirectorSentence = "Phê duyệt quyền giám đốc điều hành cho hệ thống nội bộ.";
    public const string DirectorFoldedQuery = "giam doc";
}
