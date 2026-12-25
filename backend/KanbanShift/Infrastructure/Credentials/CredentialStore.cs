using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Infrastructure.Credentials;

/// <summary>
/// Windows Credential Manager (P-7): CRED_TYPE_GENERIC, or the login keychain on macOS. Target "KanbanShift/&lt;kind&gt;/&lt;id&gt;",
/// persisted per user on this machine (not roamed). SQLite stores only the reference (target name), never the secret.
/// </summary>
public sealed partial class CredentialStore(string targetPrefix = "KanbanShift")
{
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;
    private const int MaxBlobBytes = 5 * 512;

    /// <summary>
    /// Concurrent CredWrite/CredDelete calls from several threads can lose a write (observed under parallel tests): every
    /// mutation is serialized, also with other KanbanShift processes of the user, and a write is read back before it counts as done.
    /// </summary>
    private static readonly Lock MutationLock = new();

    private static readonly Mutex? OtherProcesses = OperatingSystem.IsWindows() ? new Mutex(false, @"Local\KanbanShift.CredentialStore") : null;

    public string Target(string kind, string id) => $"{targetPrefix}/{kind}/{id}";

    public void Write(string kind, string id, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        lock (MutationLock)
        {
            using var turn = new Turn();
            var target = Target(kind, id);
            var previous = ReadHeader(target);
            for (var attempt = 1; ; attempt++)
            {
                var written = WriteCore(target, secret);
                if (ReadCore(kind, id) == secret)
                {
                    if (previous.Count > 0 && (written.Generation != previous.Generation || written.Count < previous.Count))
                    {
                        var from = written.Generation == previous.Generation ? written.Count + 1 : 1;
                        DeleteParts(target, previous.Generation, from, previous.Count);
                    }

                    return;
                }

                if (written.Count > 0 && written.Generation != previous.Generation)
                {
                    DeleteParts(target, written.Generation, 1, written.Count);
                }

                if (attempt == 3)
                {
                    throw new Win32Exception("The credential store of this computer did not keep the secret.");
                }
            }
        }
    }

    private MultipartHeader WriteCore(string target, string secret)
    {
        var bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            if (bytes.Length <= MaxBlobBytes)
            {
                WriteBlob(target, bytes);
                return default;
            }

            // Large secrets (OAuth token sets) are written to a fresh generation "<target>#g<gen>#1..n"
            // before atomically switching the main marker, so readers never observe torn chunks.
            var generation = Guid.NewGuid().ToString("N")[..8];
            var parts = (bytes.Length + MaxBlobBytes - 1) / MaxBlobBytes;
            var writtenParts = 0;
            try
            {
                for (var i = 0; i < parts; i++)
                {
                    var offset = i * MaxBlobBytes;
                    var length = Math.Min(MaxBlobBytes, bytes.Length - offset);
                    WriteBlob(PartTarget(target, generation, i + 1), bytes.AsSpan(offset, length).ToArray());
                    writtenParts = i + 1;
                }

                var marker = $"{ChunkMarker}g{generation}:{parts.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                WriteBlob(target, Encoding.UTF8.GetBytes(marker));
                return new MultipartHeader(generation, parts);
            }
            catch
            {
                DeleteParts(target, generation, 1, writtenParts);
                throw;
            }
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    public string? Read(string kind, string id)
    {
        lock (MutationLock)
        {
            using var turn = new Turn();
            return ReadCore(kind, id);
        }
    }

    private string? ReadCore(string kind, string id)
    {
        var target = Target(kind, id);
        var head = ReadBlob(target);
        if (head is null)
        {
            return null;
        }

        var header = ParseHeader(head);
        if (header.Count == 0)
        {
            var single = Encoding.UTF8.GetString(head);
            Array.Clear(head);
            return single;
        }

        Array.Clear(head);
        using var buffer = new MemoryStream();
        for (var i = 1; i <= header.Count; i++)
        {
            var part = ReadBlob(PartTarget(target, header.Generation, i));
            if (part is null)
            {
                return null;
            }

            buffer.Write(part);
            Array.Clear(part);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <returns>true when a credential was deleted.</returns>
    public bool Delete(string kind, string id)
    {
        lock (MutationLock)
        {
            using var turn = new Turn();
            var target = Target(kind, id);
            var header = ReadHeader(target);
            DeleteParts(target, header.Generation, 1, header.Count);
            return DeleteTarget(target);
        }
    }

    /// <summary>Target names (never secrets) under this store's prefix.</summary>
    public IReadOnlyList<string> ListTargets() => [.. ListTargetMetadata(targetPrefix + "/").Select(t => t.Name)];

    internal static IReadOnlyList<(string Name, DateTime WrittenUtc)> ListTargetMetadata(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (OperatingSystem.IsMacOS())
        {
            return Keychain.List(prefix);
        }

        if (!CredEnumerateW(prefix + "*", 0, out var count, out var list))
        {
            var err = Marshal.GetLastPInvokeError();
            return err == ERROR_NOT_FOUND ? [] : throw new Win32Exception(err);
        }

        var targets = new List<(string Name, DateTime WrittenUtc)>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                var cred = Marshal.PtrToStructure<CREDENTIALW>(item);
                if (cred.Type == CRED_TYPE_GENERIC && Marshal.PtrToStringUni(cred.TargetName) is { } name)
                {
                    targets.Add((name, DateTime.FromFileTimeUtc(cred.LastWritten)));
                }
            }
        }
        finally
        {
            CredFree(list);
        }

        return targets;
    }

    /// <summary>Deletes every credential under this store's prefix (test isolation and "forget all").</summary>
    /// <returns>Number of credentials deleted.</returns>
    public int DeleteAll()
    {
        lock (MutationLock)
        {
            using var turn = new Turn();
            var deleted = 0;
            foreach (var target in ListTargets())
            {
                if (DeleteTarget(target))
                {
                    deleted++;
                }
            }

            return deleted;
        }
    }

    /// <summary>Waits until no other KanbanShift process changes a secret.</summary>
    private readonly ref struct Turn
    {
        public Turn()
        {
            try
            {
                OtherProcesses?.WaitOne();
            }
            catch (AbandonedMutexException)
            {
                // The other process ended in the middle. This one has the turn now.
            }
        }

        public void Dispose() => OtherProcesses?.ReleaseMutex();
    }

    private const string ChunkMarker = "\u0000kanbanshift-parts:";

    private readonly record struct MultipartHeader(string? Generation, int Count);

    private static string PartTarget(string target, string? generation, int index) =>
        generation is null ? $"{target}#{index}" : $"{target}#g{generation}#{index}";

    private static MultipartHeader ReadHeader(string target)
    {
        var head = ReadBlob(target);
        if (head is null)
        {
            return default;
        }

        try
        {
            return ParseHeader(head);
        }
        finally
        {
            Array.Clear(head);
        }
    }

    private static MultipartHeader ParseHeader(byte[] head)
    {
        var marker = Encoding.UTF8.GetBytes(ChunkMarker);
        if (head.Length <= marker.Length || !head.AsSpan(0, marker.Length).SequenceEqual(marker))
        {
            return default;
        }

        var text = Encoding.UTF8.GetString(head, marker.Length, head.Length - marker.Length);
        if (text.StartsWith('g'))
        {
            var colon = text.IndexOf(':');
            if (colon > 1
                && int.TryParse(text.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var versionedCount)
                && versionedCount > 0)
            {
                return new MultipartHeader(text[1..colon], versionedCount);
            }

            return default;
        }

        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var legacyCount) && legacyCount > 0
            ? new MultipartHeader(null, legacyCount)
            : default;
    }

    private static void DeleteParts(string target, string? generation, int from, int to)
    {
        for (var i = from; i <= to; i++)
        {
            DeleteTarget(PartTarget(target, generation, i));
        }
    }

    private static void WriteBlob(string target, byte[] blob)
    {
        if (OperatingSystem.IsMacOS())
        {
            Keychain.Write(target, blob);
            Array.Clear(blob);
            return;
        }

        var handle = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var cred = new CREDENTIALW
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = Marshal.StringToHGlobalUni(target),
                UserName = Marshal.StringToHGlobalUni("KanbanShift"),
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = handle.AddrOfPinnedObject(),
                Persist = CRED_PERSIST_LOCAL_MACHINE,
            };
            try
            {
                if (!CredWriteW(ref cred, 0))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }
            finally
            {
                Marshal.FreeHGlobal(cred.TargetName);
                Marshal.FreeHGlobal(cred.UserName);
            }
        }
        finally
        {
            Array.Clear(blob);
            handle.Free();
        }
    }

    private static byte[]? ReadBlob(string target)
    {
        if (OperatingSystem.IsMacOS())
        {
            return Keychain.Read(target);
        }

        if (!CredReadW(target, CRED_TYPE_GENERIC, 0, out var ptr))
        {
            var err = Marshal.GetLastPInvokeError();
            if (err == ERROR_NOT_FOUND)
            {
                return null;
            }

            throw new Win32Exception(err);
        }

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIALW>(ptr);
            var bytes = new byte[cred.CredentialBlobSize];
            if (bytes.Length > 0)
            {
                Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            }

            return bytes;
        }
        finally
        {
            CredFree(ptr);
        }
    }

    private static bool DeleteTarget(string target)
    {
        if (OperatingSystem.IsMacOS())
        {
            return Keychain.Delete(target);
        }

        // Another program that writes at the same moment can bring the item back, so it is deleted until it is gone.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!CredDeleteW(target, CRED_TYPE_GENERIC, 0))
            {
                var err = Marshal.GetLastPInvokeError();
                return err == ERROR_NOT_FOUND ? attempt > 0 : throw new Win32Exception(err);
            }
        }

        throw new Win32Exception("The credential store of this computer did not delete the secret.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CREDENTIALW
    {
        public uint Flags;
        public int Type;
        public nint TargetName;
        public nint Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public int Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWriteW(ref CREDENTIALW credential, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string target, int type, uint flags, out nint credential);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string target, int type, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredEnumerateW(string filter, uint flags, out int count, out nint credentials);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(nint buffer);
}
