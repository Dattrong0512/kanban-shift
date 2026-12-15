using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace KanbanShift.Infrastructure.Credentials;

/// <summary>
/// Windows Credential Manager (P-7, plan §16): CRED_TYPE_GENERIC, target "KanbanShift/&lt;kind&gt;/&lt;id&gt;",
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
    /// mutation in this process is serialized, and a write is read back before it counts as done.
    /// </summary>
    private static readonly Lock MutationLock = new();

    public string Target(string kind, string id) => $"{targetPrefix}/{kind}/{id}";

    public void Write(string kind, string id, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        lock (MutationLock)
        {
            for (var attempt = 1; ; attempt++)
            {
                WriteCore(kind, id, secret);
                if (Read(kind, id) == secret)
                {
                    return;
                }

                if (attempt == 3)
                {
                    throw new Win32Exception("Windows Credential Manager did not keep the secret.");
                }
            }
        }
    }

    private void WriteCore(string kind, string id, string secret)
    {
        var target = Target(kind, id);
        var bytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            var previousParts = ReadPartCount(target);
            if (bytes.Length <= MaxBlobBytes)
            {
                WriteBlob(target, bytes);
                DeleteParts(target, 1, previousParts);
                return;
            }

            // Large secrets (OAuth token sets) are split into parts "<target>#1..n"; the main entry holds a marker.
            var parts = (bytes.Length + MaxBlobBytes - 1) / MaxBlobBytes;
            for (var i = 0; i < parts; i++)
            {
                var offset = i * MaxBlobBytes;
                var length = Math.Min(MaxBlobBytes, bytes.Length - offset);
                WriteBlob(PartTarget(target, i + 1), bytes.AsSpan(offset, length).ToArray());
            }

            WriteBlob(target, Encoding.UTF8.GetBytes(ChunkMarker + parts.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            DeleteParts(target, parts + 1, previousParts);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    public string? Read(string kind, string id)
    {
        var target = Target(kind, id);
        var head = ReadBlob(target);
        if (head is null)
        {
            return null;
        }

        var parts = ParsePartCount(head);
        if (parts == 0)
        {
            var single = Encoding.UTF8.GetString(head);
            Array.Clear(head);
            return single;
        }

        using var buffer = new MemoryStream();
        for (var i = 1; i <= parts; i++)
        {
            var part = ReadBlob(PartTarget(target, i));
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
            var target = Target(kind, id);
            DeleteParts(target, 1, ReadPartCount(target));
            return DeleteTarget(target);
        }
    }

    /// <summary>Target names (never secrets) under this store's prefix.</summary>
    public IReadOnlyList<string> ListTargets()
    {
        if (!CredEnumerateW(targetPrefix + "/*", 0, out var count, out var list))
        {
            var err = Marshal.GetLastPInvokeError();
            return err == ERROR_NOT_FOUND ? [] : throw new Win32Exception(err);
        }

        var targets = new List<string>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                var cred = Marshal.PtrToStructure<CREDENTIALW>(item);
                if (Marshal.PtrToStringUni(cred.TargetName) is { } name)
                {
                    targets.Add(name);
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

    private const string ChunkMarker = "\u0000kanbanshift-parts:";

    private static string PartTarget(string target, int index) => $"{target}#{index}";

    private int ReadPartCount(string target)
    {
        var head = ReadBlob(target);
        return head is null ? 0 : ParsePartCount(head);
    }

    private static int ParsePartCount(byte[] head)
    {
        var marker = Encoding.UTF8.GetBytes(ChunkMarker);
        if (head.Length <= marker.Length || !head.AsSpan(0, marker.Length).SequenceEqual(marker))
        {
            return 0;
        }

        var text = Encoding.UTF8.GetString(head, marker.Length, head.Length - marker.Length);
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    private void DeleteParts(string target, int from, int to)
    {
        for (var i = from; i <= to; i++)
        {
            DeleteTarget(PartTarget(target, i));
        }
    }

    private static void WriteBlob(string target, byte[] blob)
    {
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
        if (CredDeleteW(target, CRED_TYPE_GENERIC, 0))
        {
            return true;
        }

        var err = Marshal.GetLastPInvokeError();
        return err == ERROR_NOT_FOUND ? false : throw new Win32Exception(err);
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
