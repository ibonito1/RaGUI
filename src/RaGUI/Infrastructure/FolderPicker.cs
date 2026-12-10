using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RaGUI.Infrastructure;

/// <summary>
/// The modern Windows folder picker (IFileOpenDialog with FOS_PICKFOLDERS). .NET Framework WPF has none built in,
/// and the WinForms FolderBrowserDialog is the old tree-view dialog.
/// </summary>
public static class FolderPicker
{
    public static string? PickFolder(Window? owner, string title, string? initial = null) =>
        Pick(owner, title, initial, multi: false) is { Count: > 0 } l ? l[0] : null;

    public static IReadOnlyList<string> PickFolders(Window? owner, string title, string? initial = null) =>
        Pick(owner, title, initial, multi: true);

    private static List<string> Pick(Window? owner, string title, string? initial, bool multi)
    {
        var result = new List<string>();
        var dialog = (IFileOpenDialog)new FileOpenDialogRCW();
        try
        {
            dialog.GetOptions(out var opts);
            opts |= FOS.PICKFOLDERS | FOS.FORCEFILESYSTEM | FOS.NOCHANGEDIR | FOS.PATHMUSTEXIST;
            if (multi) opts |= FOS.ALLOWMULTISELECT;
            dialog.SetOptions(opts);
            dialog.SetTitle(title);
            if (!string.IsNullOrEmpty(initial) && System.IO.Directory.Exists(initial))
            {
                var iid = typeof(IShellItem).GUID;
                if (SHCreateItemFromParsingName(initial!, IntPtr.Zero, ref iid, out var item) == 0)
                    dialog.SetFolder(item);
            }
            var hwnd = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle;
            if (dialog.Show(hwnd) != 0) return result; // cancelled

            if (multi)
            {
                dialog.GetResults(out var items);
                items.GetCount(out var count);
                for (uint i = 0; i < count; i++)
                {
                    items.GetItemAt(i, out var it);
                    if (Path(it) is { } p) result.Add(p);
                }
            }
            else
            {
                dialog.GetResult(out var it);
                if (Path(it) is { } p) result.Add(p);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
        return result;
    }

    private static string? Path(IShellItem item)
    {
        item.GetDisplayName(SIGDN.FILESYSPATH, out var ptr);
        try { return Marshal.PtrToStringUni(ptr); }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, out IShellItem item);

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialogRCW { }

    [Flags]
    private enum FOS : uint
    {
        NOCHANGEDIR = 0x8,
        PICKFOLDERS = 0x20,
        FORCEFILESYSTEM = 0x40,
        ALLOWMULTISELECT = 0x200,
        PATHMUSTEXIST = 0x800,
    }

    private enum SIGDN : uint { FILESYSPATH = 0x80058000 }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(SIGDN sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
        void GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        void GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
        void GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        void GetCount(out uint pdwNumItems);
        void GetItemAt(uint dwIndex, out IShellItem ppsi);
        void EnumItems(out IntPtr ppenumShellItems);
    }

    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(FOS fos);
        void GetOptions(out FOS pfos);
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
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
        void GetResults(out IShellItemArray ppenum);
        void GetSelectedItems(out IShellItemArray ppsai);
    }
}
