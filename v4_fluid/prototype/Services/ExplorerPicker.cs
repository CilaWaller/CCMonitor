using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Windows.Storage.Pickers;

namespace CCMonitor.V4.Prototype.Services;

/// <summary>
/// Windows 资源管理器风格的文件/文件夹选择器。
///
/// 4.6.16：设置页的“选择文件夹 / 选择文件”不再依赖 WinRT picker 的呈现方式，
/// 直接走 Shell 的 IFileOpenDialog（和资源管理器里“打开/选择文件夹”是同一套
/// 原生对话框），保证窗口归属、键盘操作、路径栏、网络位置等行为一致。
/// 如果 Shell 对话框在极端环境下不可用，再回退到 WinRT picker。
/// </summary>
public static class ExplorerPicker
{
    private const uint FOS_PICKFOLDERS = 0x00000020;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_NOCHANGEDIR = 0x00000008;
    private const uint FOS_PATHMUSTEXIST = 0x00000800;
    private const uint FOS_FILEMUSTEXIST = 0x00001000;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const int ERROR_CANCELLED_HRESULT = unchecked((int)0x800704C7);

    public static async Task<string?> PickFolderAsync(Window window, string title)
    {
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        try
        {
            return PickFolder(hwnd, title);
        }
        catch (Exception ex)
        {
            Program.Log("ExplorerPicker.PickFolderAsync", ex);
            return await PickFolderFallbackAsync(window);
        }
    }

    public static async Task<string?> PickBackupFileAsync(Window window, string title)
    {
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        try
        {
            return PickFile(hwnd, title);
        }
        catch (Exception ex)
        {
            Program.Log("ExplorerPicker.PickBackupFileAsync", ex);
            return await PickFileFallbackAsync(window);
        }
    }

    private static string? PickFolder(IntPtr owner, string title)
    {
        IFileOpenDialog? dialog = null;
        IShellItem? item = null;
        try
        {
            dialog = CreateDialog();
            dialog.SetOptions(FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST);
            dialog.SetTitle(title);
            dialog.SetOkButtonLabel("选择此文件夹");

            int hr = dialog.Show(owner);
            if (hr == ERROR_CANCELLED_HRESULT) return null;
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = dialog.GetResult(out item);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            return GetFileSystemPath(item);
        }
        finally
        {
            ReleaseComObject(item);
            ReleaseComObject(dialog);
        }
    }

    private static string? PickFile(IntPtr owner, string title)
    {
        IFileOpenDialog? dialog = null;
        IShellItem? item = null;
        IntPtr filters = IntPtr.Zero;
        try
        {
            dialog = CreateDialog();
            dialog.SetOptions(FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST | FOS_FILEMUSTEXIST);
            dialog.SetTitle(title);
            dialog.SetOkButtonLabel("打开");
            dialog.SetFileTypeIndex(1);

            var specs = new[]
            {
                new FilterSpec("CCMonitor 备份文件", "*.conf;*.txt"),
                new FilterSpec("所有文件", "*.*"),
            };
            filters = AllocFilters(specs);
            dialog.SetFileTypes((uint)specs.Length, filters);

            int hr = dialog.Show(owner);
            if (hr == ERROR_CANCELLED_HRESULT) return null;
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            hr = dialog.GetResult(out item);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            return GetFileSystemPath(item);
        }
        finally
        {
            if (filters != IntPtr.Zero) Marshal.FreeCoTaskMem(filters);
            ReleaseComObject(item);
            ReleaseComObject(dialog);
        }
    }

    private static async Task<string?> PickFolderFallbackAsync(Window window)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var folder = await picker.PickSingleFolderAsync();
            return string.IsNullOrWhiteSpace(folder?.Path) ? null : folder.Path;
        }
        catch (Exception ex)
        {
            Program.Log("ExplorerPicker.PickFolderFallbackAsync", ex);
            return null;
        }
    }

    private static async Task<string?> PickFileFallbackAsync(Window window)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(".conf");
            picker.FileTypeFilter.Add(".txt");
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            var file = await picker.PickSingleFileAsync();
            return string.IsNullOrWhiteSpace(file?.Path) ? null : file.Path;
        }
        catch (Exception ex)
        {
            Program.Log("ExplorerPicker.PickFileFallbackAsync", ex);
            return null;
        }
    }

    private static IFileOpenDialog CreateDialog()
    {
        var clsid = new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
        var type = Type.GetTypeFromCLSID(clsid, throwOnError: true)
            ?? throw new InvalidOperationException("无法创建 Windows 文件对话框类型。");
        return (IFileOpenDialog)Activator.CreateInstance(type)!;
    }

    private static IntPtr AllocFilters(FilterSpec[] specs)
    {
        int size = Marshal.SizeOf<COMDLG_FILTERSPEC>();
        IntPtr memory = Marshal.AllocCoTaskMem(size * specs.Length);
        for (int i = 0; i < specs.Length; i++)
        {
            var native = new COMDLG_FILTERSPEC
            {
                pszName = specs[i].Name,
                pszSpec = specs[i].Spec,
            };
            Marshal.StructureToPtr(native, memory + i * size, fDeleteOld: false);
        }
        return memory;
    }

    private static string? GetFileSystemPath(IShellItem item)
    {
        IntPtr pathPtr = IntPtr.Zero;
        try
        {
            int hr = item.GetDisplayName(SIGDN_FILESYSPATH, out pathPtr);
            if (hr < 0 || pathPtr == IntPtr.Zero) return null;
            return Marshal.PtrToStringUni(pathPtr);
        }
        finally
        {
            if (pathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is null) return;
        try { Marshal.ReleaseComObject(value); } catch { }
    }

    private sealed class FilterSpec
    {
        public FilterSpec(string name, string spec)
        {
            Name = name;
            Spec = spec;
        }

        public string Name { get; }
        public string Spec { get; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport]
    [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);

        [PreserveSig] void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);

        [PreserveSig] void SetFileTypeIndex(uint iFileType);

        [PreserveSig] void GetFileTypeIndex(out uint piFileType);

        [PreserveSig] void Advise(IntPtr pfde, out uint pdwCookie);

        [PreserveSig] void Unadvise(uint dwCookie);

        [PreserveSig] void SetOptions(uint fos);

        [PreserveSig] void GetOptions(out uint pfos);

        [PreserveSig] void SetDefaultFolder(IntPtr psi);

        [PreserveSig] void SetFolder(IntPtr psi);

        [PreserveSig] void GetFolder(out IntPtr ppsi);

        [PreserveSig] void GetCurrentSelection(out IntPtr ppsi);

        [PreserveSig] void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);

        [PreserveSig] void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);

        [PreserveSig] void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);

        [PreserveSig] void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);

        [PreserveSig] void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);

        [PreserveSig] int GetResult(out IShellItem ppsi);

        [PreserveSig] void AddPlace(IntPtr psi, int fdap);

        [PreserveSig] void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);

        [PreserveSig] void Close([MarshalAs(UnmanagedType.Error)] int hr);

        [PreserveSig] void SetClientGuid(ref Guid guid);

        [PreserveSig] void ClearClientData();

        [PreserveSig] void SetFilter([MarshalAs(UnmanagedType.IUnknown)] object pFilter);

        [PreserveSig] void GetResults(out IntPtr ppenum);

        [PreserveSig] void GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);

        [PreserveSig] int GetParent(out IShellItem ppsi);

        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);

        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }
}
