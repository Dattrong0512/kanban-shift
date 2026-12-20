using KanbanShift.Infrastructure.Credentials;

[assembly: AssemblyFixture(typeof(KanbanShift.Tests.TestCredentialCleanup))]

namespace KanbanShift.Tests;

/// <summary>Collect interrupted test runs without touching production credentials or recent, concurrent test hosts.</summary>
public sealed class TestCredentialCleanup
{
    internal const string Prefix = "KanbanShift-Test-";

    public TestCredentialCleanup()
    {
        var cutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var prefix in StalePrefixes(CredentialStore.ListTargetMetadata(Prefix), cutoff))
        {
            new CredentialStore(prefix).DeleteAll();
        }
    }

    internal static IEnumerable<string> StalePrefixes(IEnumerable<(string Name, DateTime WrittenUtc)> targets, DateTime cutoff)
    {
        foreach (var group in targets.GroupBy(t => t.Name.Split('/')[0], StringComparer.Ordinal))
        {
            if (!group.Key.StartsWith(Prefix, StringComparison.Ordinal) || group.Any(t => t.WrittenUtc >= cutoff))
            {
                continue;
            }

            var suffix = group.Key[Prefix.Length..];
            if (suffix.StartsWith("F29-", StringComparison.Ordinal))
            {
                suffix = suffix[4..];
            }

            if (suffix.Length == 8 && suffix.All(char.IsAsciiHexDigit))
            {
                yield return group.Key;
            }
        }
    }
}
