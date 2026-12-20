using System.Runtime.InteropServices;

namespace KanbanShift.Infrastructure.Windows;

/// <summary>Shows the Windows "Select folder" dialog (IFileOpenDialog + FOS_PICKFOLDERS) on a dedicated STA thread.</summary>
public static partial class FolderPicker
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static async Task<string?> PickAsync(string title, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!await OneAtATime.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return null; // a dialog is already open
        }

        try
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    tcs.TrySetResult(Show(title));
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException)
                {
                    tcs.TrySetResult(null);
                }
            })
            {
                IsBackground = true,
                Name = "FolderPicker"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private static string? Show(string title)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogRCW();
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
            dialog.SetTitle(title);
            var hr = dialog.Show(User32.GetForegroundWindow());
            if (hr != 0)
            {
                return null; // ERROR_CANCELLED or failure
            }

            dialog.GetResult(out var item);
            try
            {
                item.GetDisplayName(SIGDN_FILESYSPATH, out var ptr);
                try
                {
                    return Marshal.PtrToStringUni(ptr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    private const uint FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_PATHMUSTEXIST = 0x800;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialogRCW;

    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
    }

    private static partial class User32
    {
        [LibraryImport("user32.dll")]
        public static partial IntPtr GetForegroundWindow();
    }
}
