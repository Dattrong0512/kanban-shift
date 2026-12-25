namespace KanbanShift.Infrastructure.MacOs;

/// <summary>Applications of this Mac, by the name of their bundle.</summary>
internal static class MacApp
{
    private static readonly string[] Roots =
    [
        "/Applications",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"),
        "/System/Applications",
    ];

    /// <summary>The path of the first bundle that exists.</summary>
    public static string? Find(params string[] names) =>
        Roots.SelectMany(root => names.Select(name => Path.Combine(root, name + ".app"))).FirstOrDefault(Directory.Exists);
}
