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

    public string Target(string kind, string id) => $"{targetPrefix}/{kind}/{id}";

    public void Write(string kind, string id, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var target = Target(kind, id);
        var blob = Encoding.UTF8.GetBytes(secret);
        if (blob.Length > MaxBlobBytes)
        {
            throw new ArgumentException("Secret too large for Credential Manager.", nameof(secret));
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

    public string? Read(string kind, string id)
    {
        if (!CredReadW(Target(kind, id), CRED_TYPE_GENERIC, 0, out var ptr))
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
            if (cred.CredentialBlobSize == 0)
            {
                return string.Empty;
            }

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            var s = Encoding.UTF8.GetString(bytes);
            Array.Clear(bytes);
            return s;
        }
        finally
        {
            CredFree(ptr);
        }
    }

    /// <returns>true when a credential was deleted.</returns>
    public bool Delete(string kind, string id)
    {
        if (CredDeleteW(Target(kind, id), CRED_TYPE_GENERIC, 0))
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

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(nint buffer);
}
