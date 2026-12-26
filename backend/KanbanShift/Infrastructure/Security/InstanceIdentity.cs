using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Infrastructure.Security;

/// <summary>Per-Windows-user names for the single-instance mutex and command pipe (D12).</summary>
public sealed class InstanceIdentity
{
    public InstanceIdentity(string? suffixOverride = null)
    {
        var suffix = suffixOverride ?? Environment.GetEnvironmentVariable("KANBANSHIFT_INSTANCE");
        if (string.IsNullOrWhiteSpace(suffix))
        {
            suffix = Hash(UserId());
        }

        if (OperatingSystem.IsWindows())
        {
            MutexName = $@"Local\KanbanShift-{suffix}";
            PipeName = $"KanbanShift-{suffix}";
        }
        else
        {
            var folder = Path.Combine(MacShell.CacheFolder(), "KanbanShift");
            Directory.CreateDirectory(folder);
            suffix = suffix.Length > 32 ? Hash(suffix) : suffix;
            MutexName = Path.Combine(folder, suffix + ".lock");
            PipeName = Path.Combine(folder, suffix + ".sock");
        }

        // Cookie name unique per running instance so two dev instances never share a session cookie.
        CookieName = "ks_sid_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static string UserId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Environment.UserName;
        }

        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? Environment.UserName;
    }

    /// <summary>On macOS a file that the running instance locks.</summary>
    public string MutexName { get; }
    public string PipeName { get; }
    public string CookieName { get; }
}

/// <summary>Named mutex held for the lifetime of the process: one KanbanShift per user session.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex? _mutex;
    private readonly FileStream? _lockFile;
    private bool _owned;

    private SingleInstance(Mutex? mutex, FileStream? lockFile, bool owned)
    {
        _mutex = mutex;
        _lockFile = lockFile;
        _owned = owned;
    }

    public bool IsPrimary => _owned;

    public static SingleInstance Acquire(InstanceIdentity identity)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                // The system unlocks it when the process ends in any way.
                return new SingleInstance(null, new FileStream(identity.MutexName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), owned: true);
            }
            catch (IOException)
            {
                return new SingleInstance(null, null, owned: false);
            }
        }

        var mutex = new Mutex(initiallyOwned: false, identity.MutexName);
        bool owned;
        try
        {
            owned = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // previous instance crashed: we take over
            owned = true;
        }
        return new SingleInstance(mutex, null, owned);
    }

    /// <summary>The app lets go of its lock when it ends.</summary>
    /// <returns>False when it still runs after <paramref name="limit"/>.</returns>
    public static async Task<bool> WaitUntilFreeAsync(InstanceIdentity identity, TimeSpan limit)
    {
        var deadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(100).ConfigureAwait(false);
            // The mutex belongs to a thread, so take and release it on the same one.
            var free = await Task.Factory.StartNew(() =>
            {
                using var probe = Acquire(identity);
                return probe.IsPrimary;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            if (free)
            {
                return true;
            }
        }

        return false;
    }

    public void Dispose()
    {
        _lockFile?.Dispose();
        if (_owned && _mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Program.Main resumes on a pool thread after its awaits, not the thread that acquired the mutex.
                // Windows releases it when the process exits; the next start takes over (AbandonedMutexException).
            }

        }

        _owned = false;
        _mutex?.Dispose();
    }
}
