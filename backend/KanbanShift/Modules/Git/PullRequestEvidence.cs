using KanbanShift.Infrastructure.Security;
using KanbanShift.Modules.Workflow.Contracts;

namespace KanbanShift.Modules.Git;

internal sealed record PullRequestEvidenceDto(
    string Id,
    string Source,
    int RunNumber,
    string Name,
    long SizeBytes,
    string ContentType,
    string PreviewUrl);

/// <summary>
/// Reads screenshot evidence stored by Browser QA and Playwright test runs for a ticket
/// strictly through the Workflow Contracts interfaces (<see cref="IEvidenceSource"/> and <see cref="IEvidenceStore"/>).
/// </summary>
internal sealed class PullRequestEvidence(IEnumerable<IEvidenceSource> sources, IEvidenceStore store)
{
    public async Task<IReadOnlyList<PullRequestEvidenceDto>> ListImagesAsync(string ticketId, CancellationToken ct)
    {
        var results = new List<PullRequestEvidenceDto>();

        foreach (var source in sources)
        {
            var runs = (await source.ListRunsAsync(ct).ConfigureAwait(false))
                .Where(r => string.Equals(r.TicketId, ticketId, StringComparison.Ordinal))
                .OrderByDescending(r => r.StartedAt)
                .ThenByDescending(r => r.Number)
                .ToList();

            foreach (var run in runs)
            {
                var files = await source.ListFilesAsync(run.RunId, ct).ConfigureAwait(false);

                foreach (var file in files)
                {
                    if (!TryResolveImage(file.RelativePath, out var fullPath, out var sizeBytes, out var contentType))
                    {
                        continue;
                    }

                    var name = Path.GetFileName(fullPath);
                    var previewUrl = $"/api/tickets/{Uri.EscapeDataString(ticketId)}/pull-request/evidence/{Uri.EscapeDataString(file.Id)}";
                    results.Add(new PullRequestEvidenceDto(
                        file.Id,
                        source.Kind,
                        run.Number,
                        name,
                        sizeBytes,
                        contentType,
                        previewUrl));
                }
            }
        }

        return results;
    }

    public async Task<(byte[] Data, string FileName, string ContentType)?> ReadImageAsync(
        string ticketId,
        string evidenceId,
        CancellationToken ct)
    {
        foreach (var source in sources)
        {
            var runs = (await source.ListRunsAsync(ct).ConfigureAwait(false))
                .Where(r => string.Equals(r.TicketId, ticketId, StringComparison.Ordinal));

            foreach (var run in runs)
            {
                var files = await source.ListFilesAsync(run.RunId, ct).ConfigureAwait(false);
                var match = files.FirstOrDefault(f => string.Equals(f.Id, evidenceId, StringComparison.Ordinal));
                if (match is null)
                {
                    continue;
                }

                if (!TryResolveImage(match.RelativePath, out var fullPath, out _, out var contentType))
                {
                    return null;
                }

                byte[] bytes;
                try
                {
                    bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }

                if (bytes.Length == 0 || bytes.Length > PullRequestImages.MaxImageBytes || !PullRequestImages.TryDetectType(bytes, out _, out contentType))
                {
                    return null;
                }

                return (bytes, Path.GetFileName(fullPath), contentType);
            }
        }

        return null;
    }

    private bool TryResolveImage(string relativePath, out string fullPath, out long sizeBytes, out string contentType)
    {
        fullPath = string.Empty;
        sizeBytes = 0;
        contentType = string.Empty;

        if (!PathContainment.TryResolveInsideRoot(store.Root, relativePath, out var resolved, allowRoot: false))
        {
            return false;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(resolved);
            if (!info.Exists || info.Length <= 0 || info.Length > PullRequestImages.MaxImageBytes)
            {
                return false;
            }

            Span<byte> header = stackalloc byte[16];
            using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (!PullRequestImages.TryDetectType(header[..read], out _, out contentType))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        fullPath = resolved;
        sizeBytes = info.Length;
        return true;
    }
}
