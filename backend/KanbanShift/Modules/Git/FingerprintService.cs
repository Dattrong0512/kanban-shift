using KanbanShift.Infrastructure;
using KanbanShift.Modules.Git.Contracts;

namespace KanbanShift.Modules.Git;

/// <summary>
/// Workspace content fingerprint (D6, PoC-Fingerprint F1/F2/F4): tree hash of the working tree computed through a
/// temporary copy of the index — the real index is only read. At most one computation per workspace runs at a time;
/// requests that arrive during a run are served together by the next run (coalescing).
/// </summary>
internal sealed class FingerprintService(TimeProvider time) : IDisposable
{
    public const long LargeUntrackedBytes = 50L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    private readonly KeyedResources<Slot> _slots = new(() => new Slot(), StringComparer.OrdinalIgnoreCase);
    private int _tempCounter;

    public async Task<Fingerprint> ComputeAsync(string workspace, CancellationToken ct = default)
    {
        using var lease = _slots.Rent(Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar));
        var slot = lease.Value;
        var requested = Interlocked.Increment(ref slot.Requested);

        await slot.Gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // A run that started after this request was made already reflects the working tree we were asked about.
            if (slot.Last is not null && slot.CoveredRequest >= requested)
            {
                return slot.Last;
            }

            var covering = Volatile.Read(ref slot.Requested);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);

            var result = await RunWithIndexAsync(workspace, async (tree, _, token) =>
            {
                var computedAt = time.GetUtcNow().ToUnixTimeMilliseconds();
                return new Fingerprint(tree, computedAt, await FindLargeUntrackedAsync(workspace, token).ConfigureAwait(false));
            }, cts.Token).ConfigureAwait(false);
            slot.Last = result;
            slot.CoveredRequest = covering;
            return result;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="use"/> with the tree of the working files and a private index that matches them. No fingerprint of the same folder is
    /// computed meanwhile, so <paramref name="use"/> must not ask for one.
    /// </summary>
    internal async Task<T> WithIndexAsync<T>(string workspace, IndexUse<T> use, CancellationToken ct = default)
    {
        using var lease = _slots.Rent(Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar));
        await lease.Value.Gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await RunWithIndexAsync(workspace, use, ct).ConfigureAwait(false);
        }
        finally
        {
            lease.Value.Gate.Release();
        }
    }

    internal delegate Task<T> IndexUse<T>(string tree, IReadOnlyDictionary<string, string> environment, CancellationToken ct);

    private async Task<T> RunWithIndexAsync<T>(string workspace, IndexUse<T> use, CancellationToken ct)
    {
        var gitDir = (await GitRunner
            .RunCheckedAsync(workspace, ["rev-parse", "--path-format=absolute", "--git-dir"], "not_git", readOnly: true, ct: ct)
            .ConfigureAwait(false)).Trim();

        var tempIndex = Path.Combine(gitDir, $"ks-fp-{Environment.ProcessId}-{Interlocked.Increment(ref _tempCounter)}.index");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tempIndex };

        try
        {
            var realIndex = Path.Combine(gitDir, "index");

            if (File.Exists(realIndex))
            {
                // Index writes are atomic (rename from index.lock), so the copy is always a complete old or new index.
                File.Copy(realIndex, tempIndex, overwrite: true);
            }
            else
            {
                var head = await GitRunner.RunAsync(workspace, ["rev-parse", "--verify", "--quiet", "HEAD"], readOnly: true, ct: ct).ConfigureAwait(false);

                if (head.Ok)
                {
                    await GitRunner.RunCheckedAsync(workspace, ["read-tree", "HEAD"], "fingerprint_failed", environment: env, ct: ct).ConfigureAwait(false);
                }
            }

            return await use(await AddAllAsync(workspace, env, ct).ConfigureAwait(false), env, ct).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(tempIndex);
            TryDelete(tempIndex + ".lock");
        }
    }

    /// <summary>Brings a private index up to date with the working files and returns their tree.</summary>
    internal static async Task<string> AddAllAsync(string workspace, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        await GitRunner.RunCheckedAsync(workspace, ["add", "--all", "--", "."], "fingerprint_failed", environment: env, ct: ct).ConfigureAwait(false);
        var tree = await GitRunner.RunCheckedAsync(workspace, ["write-tree"], "fingerprint_failed", environment: env, ct: ct).ConfigureAwait(false);
        return tree.Trim();
    }

    /// <summary>F4: `git add` would write big untracked, non-ignored files into .git/objects — warn, never edit .gitignore.</summary>
    private static async Task<IReadOnlyList<LargeFile>> FindLargeUntrackedAsync(string workspace, CancellationToken ct)
    {
        var output = await GitRunner
            .RunCheckedAsync(workspace, ["ls-files", "--others", "--exclude-standard", "-z"], "fingerprint_failed", readOnly: true, ct: ct)
            .ConfigureAwait(false);

        var large = new List<LargeFile>();

        foreach (var relative in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var info = new FileInfo(Path.Combine(workspace, relative));

            if (info.Exists && info.Length > LargeUntrackedBytes)
            {
                large.Add(new LargeFile(relative, info.Length));
            }
        }

        return large;
    }

    public void Dispose() => _slots.Dispose();

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort; a leftover temp index is harmless and has a unique name.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }

    private sealed class Slot : IDisposable
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Requested;
        public long CoveredRequest;
        public Fingerprint? Last;

        public void Dispose() => Gate.Dispose();
    }
}
