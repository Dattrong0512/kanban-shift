using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using KanbanShift.Infrastructure.MacOs;

namespace KanbanShift.Infrastructure.Windows;

/// <summary>
/// Moves files to the Trash of macOS or the Windows Recycle Bin (IFileOperation on an STA thread, no dialogs). Windows deletes a file for good when
/// it cannot recycle it, for example on a network drive. The progress sink stops exactly that, so such a file stays.
/// </summary>
internal static partial class RecycleBin
{
    private const uint NoUi = 0x4 | 0x10 | 0x400; // FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI
    private const uint AllowUndo = 0x40;
    private const uint NoConnectedElements = 0x2000; // Without it, "page.html" also takes the folder "page_files".
    private const uint RecycleOnDelete = 0x80000;
    private const uint EarlyFailure = 0x100000;
    private const uint RecycleIfPossible = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE
    private const int Ok = 0;
    private const int Abort = unchecked((int)0x80004004);

    /// <summary>Returns the files that are still in place.</summary>
    public static Task<IReadOnlyList<string>> MoveAsync(IReadOnlyList<string> files) =>
        OperatingSystem.IsWindows()
            ? MoveOnWindowsAsync(files)
            : Task.Run<IReadOnlyList<string>>(() => files.Where(file => !Trash.TryMove(file)).ToList());

    [SupportedOSPlatform("windows")]
    private static Task<IReadOnlyList<string>> MoveOnWindowsAsync(IReadOnlyList<string> files)
    {
        var done = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(files.Where(file => !TryMove(file)).ToList());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "RecycleBin",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryMove(string file)
    {
        IFileOperation? operation = null;
        IShellItem? item = null;

        try
        {
            var itemId = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(file, 0, in itemId, out var pointer));

            try
            {
                item = (IShellItem)Marshal.GetObjectForIUnknown(pointer);
            }
            finally
            {
                Marshal.Release(pointer);
            }

            operation = (IFileOperation)new FileOperation();
            operation.SetOperationFlags(NoUi | AllowUndo | NoConnectedElements | RecycleOnDelete | EarlyFailure);
            operation.DeleteItem(item, new RecycleOnlySink());
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            return !aborted && !File.Exists(file);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or OperationCanceledException or ArgumentException)
        {
            return false;
        }
        finally
        {
            if (operation is not null)
            {
                Marshal.ReleaseComObject(operation);
            }

            if (item is not null)
            {
                Marshal.ReleaseComObject(item);
            }
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint bindContext, in Guid interfaceId, out nint item);

    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperation;

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint bindContext, ref Guid handler, ref Guid interfaceId, out nint result);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(nint dialog);
        void SetProperties(nint properties);
        void SetOwnerWindow(nint owner);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(nint items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
        void RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void MoveItems(nint items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
        void CopyItems(nint items, IShellItem folder);
        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(nint items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int result, nint created);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created);
        [PreserveSig] int PreDeleteItem(uint flags, nint item);
        [PreserveSig] int PostDeleteItem(uint flags, nint item, int result, nint created);
        [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
        [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    private sealed class RecycleOnlySink : IFileOperationProgressSink
    {
        public int StartOperations() => Ok;
        public int FinishOperations(int result) => Ok;
        public int PreRenameItem(uint flags, nint item, nint name) => Ok;
        public int PostRenameItem(uint flags, nint item, nint name, int result, nint created) => Ok;
        public int PreMoveItem(uint flags, nint item, nint folder, nint name) => Ok;
        public int PostMoveItem(uint flags, nint item, nint folder, nint name, int result, nint created) => Ok;
        public int PreCopyItem(uint flags, nint item, nint folder, nint name) => Ok;
        public int PostCopyItem(uint flags, nint item, nint folder, nint name, int result, nint created) => Ok;
        public int PreDeleteItem(uint flags, nint item) => (flags & RecycleIfPossible) != 0 ? Ok : Abort;
        public int PostDeleteItem(uint flags, nint item, int result, nint created) => Ok;
        public int PreNewItem(uint flags, nint folder, nint name) => Ok;
        public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int result, nint created) => Ok;
        public int UpdateProgress(uint total, uint done) => Ok;
        public int ResetTimer() => Ok;
        public int PauseTimer() => Ok;
        public int ResumeTimer() => Ok;
    }
}
