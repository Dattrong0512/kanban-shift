namespace KanbanShift.Modules.Git;

/// <summary>Reads files of a checkout without getting in the way: editors, agents and Git can write, replace or delete them meanwhile.</summary>
internal static class WorkingFile
{
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 16 * 1024, useAsync: true);

    public static async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken ct)
    {
        await using var stream = OpenRead(path);
        using var content = new MemoryStream((int)Math.Min(stream.Length, Array.MaxLength));
        await stream.CopyToAsync(content, ct).ConfigureAwait(false);

        return content.Length == content.Capacity ? content.GetBuffer() : content.ToArray();
    }
}
