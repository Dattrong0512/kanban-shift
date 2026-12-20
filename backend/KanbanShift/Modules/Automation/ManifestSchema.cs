namespace KanbanShift.Modules.Automation;

internal static class ManifestSchema
{
    public static string Json { get; } = Load();

    private static string Load()
    {
        using var stream = typeof(ManifestSchema).Assembly.GetManifestResourceStream("KanbanShift.RepositoryManifestSchema.json")
            ?? throw new InvalidOperationException("The repository manifest schema is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
