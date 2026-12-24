using KanbanShift.Infrastructure.Redaction;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.BrowserQa;

/// <summary>Moves what a run produced into the shared evidence folder. The host chooses every file name.</summary>
internal sealed class QaEvidence(IEvidenceStore evidence, QaStore store, SecretRedactor redactor)
{
    private const long MaxScreenshot = 10 * 1024 * 1024;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>False when the CLI did not write a usable PNG.</summary>
    public async Task<bool> SaveScreenshotAsync(ActiveQaRun run, string folder, string name, string label)
    {
        var source = new FileInfo(Path.Combine(folder, name));
        if (!source.Exists || source.Length > MaxScreenshot || !IsPng(source.FullName))
        {
            return false;
        }

        var target = Path.Combine(FolderOf(run), name);
        source.MoveTo(target);
        await store.AddFileAsync(run, "screenshot", name, label, target).ConfigureAwait(false);
        return true;
    }

    public async Task SaveLogAsync(ActiveQaRun run, string name, string label, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var target = Path.Combine(FolderOf(run), name);
        await File.WriteAllTextAsync(target, redactor.Redact(text)).ConfigureAwait(false);
        await store.AddFileAsync(run, "log", name, label, target).ConfigureAwait(false);
    }

    private string FolderOf(ActiveQaRun run) => Directory.CreateDirectory(evidence.DirectoryOf(run.TicketId, run.RunId)).FullName;

    private static bool IsPng(string path)
    {
        using var stream = File.OpenRead(path);
        var head = new byte[PngSignature.Length];
        return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.AsSpan().SequenceEqual(PngSignature);
    }
}
