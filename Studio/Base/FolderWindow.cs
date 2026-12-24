// Resonance Toolkit: Studio - gets Windows' "choose a folder" window ready, so it opens at once on the first press.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using Serilog;

namespace ResonanceStudio.Base;

/// <summary>The first folder window of a program is slow, because Windows then loads everything Explorer is made of. This loads it
/// after the start, on a thread of its own, by listing the export folder in a window that is never shown. The thread stays, since
/// Windows would drop the parts again when it ends.</summary>
public static class FolderWindow
{
    private const uint PickFolders = 0x20, FileSystemOnly = 0x40, WithFrame = 2;
    private static int _started;

    public static void Prepare(string folder)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        var thread = new Thread(() =>
        {
            try { Load(folder); }
            catch (Exception e) { Log.Debug("The folder window could not be made ready: {Error}", e.Message); }   // it then opens as slowly as before
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Folder window", Priority = ThreadPriority.BelowNormal };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void Load(string folder)
    {
        if (!Directory.Exists(folder)) folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        SHCreateItemFromParsingName(folder, IntPtr.Zero, typeof(IShellItem).GUID, out var item);

        var dialog = (IFileDialog)Make("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
        dialog.SetOptions(PickFolders | FileSystemOnly);
        dialog.SetFolder(item);
        Marshal.FinalReleaseComObject(dialog);

        using var window = new HwndSource(new HwndSourceParameters("Folder window") { WindowStyle = unchecked((int)0x80000000), Width = 900, Height = 600 });   // a popup without the visible flag
        var browser = (IExplorerBrowser)Make("71f96385-ddd6-48d3-a0c1-ae06e8b055fb");
        var area = new Rect { Right = 900, Bottom = 600 };
        browser.SetOptions(WithFrame);
        browser.Initialize(window.Handle, ref area, IntPtr.Zero);
        browser.BrowseToObject(item, 0);
        var turn = new DispatcherFrame();   // a moment for what the list does after it was filled
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) => { timer.Stop(); turn.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(turn);
        browser.Destroy();
    }

    private static object Make(string id) => Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(id), true)!);

    [DllImport("shell32", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, [MarshalAs(UnmanagedType.LPStruct)] Guid id, out IShellItem item);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    // the methods stand in Windows' own order; only the ones up to the last one used are listed
    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, IntPtr types);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
    }

    [ComImport, Guid("dfd3b6b5-c10c-4be9-85f6-a66969f402f6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IExplorerBrowser
    {
        void Initialize(IntPtr parent, ref Rect area, IntPtr settings);
        void Destroy();
        void SetRect(IntPtr later, Rect area);
        void SetPropertyBag([MarshalAs(UnmanagedType.LPWStr)] string name);
        void SetEmptyText([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFolderSettings(IntPtr settings);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void BrowseToIDList(IntPtr list, uint flags);
        void BrowseToObject([MarshalAs(UnmanagedType.IUnknown)] object item, uint flags);
    }
}
