using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace KanbanShift.Infrastructure.Security;

/// <summary>Per-Windows-user names for the single-instance mutex and command pipe (D12).</summary>
public sealed class InstanceIdentity
{
    public InstanceIdentity(string? suffixOverride = null)
    {
        var suffix = suffixOverride ?? Environment.GetEnvironmentVariable("KANBANSHIFT_INSTANCE");
        if (string.IsNullOrWhiteSpace(suffix))
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? Environment.UserName;
            suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..16];
        }
        MutexName = $@"Local\KanbanShift-{suffix}";
        PipeName = $"KanbanShift-{suffix}";
        // Cookie name unique per running instance so two dev instances never share a session cookie.
        CookieName = "ks_sid_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    }

    public string MutexName { get; }
    public string PipeName { get; }
    public string CookieName { get; }
}

/// <summary>Named mutex held for the lifetime of the process: one KanbanShift per Windows user session.</summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private bool _owned;

    private SingleInstance(Mutex mutex, bool owned)
    {
        _mutex = mutex;
        _owned = owned;
    }

    public bool IsPrimary => _owned;

    public static SingleInstance Acquire(InstanceIdentity identity)
    {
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
        return new SingleInstance(mutex, owned);
    }

    public void Dispose()
    {
        if (_owned)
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

            _owned = false;
        }
        _mutex.Dispose();
    }
}
