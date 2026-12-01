using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AirDropPro.Desktop.Bluetooth;

[SupportedOSPlatform("windows")]
internal static class WindowsBluetooth
{
    private const string WizardHint = "Open Windows Bluetooth File Transfer and choose Send files.";
    private const uint Copy = 1;
    private static readonly Guid DataObjectHandler = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private static readonly Guid DataObjectInterface = new("0000010E-0000-0000-C000-000000000046");
    private static readonly Guid DropTargetInterface = typeof(IDropTarget).GUID;

    internal static void OpenWizard()
    {
        var path = Path.Combine(Environment.SystemDirectory, "fsquirt.exe");
        if (!File.Exists(path))
            throw new NotSupportedException("Windows Bluetooth File Transfer is unavailable. Check Bluetooth & devices in Windows Settings.");
        using var wizard = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
    }

    internal static void Send(IReadOnlyList<string> absolutePaths)
    {
        if (absolutePaths.Count == 0)
            throw new ArgumentException("Select at least one file.", nameof(absolutePaths));
        foreach (string path in absolutePaths)
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new FileNotFoundException("Select an existing local file.", path);
        }
        // BHID_DataObject on a shell item array supports a flat selection.
        string? folder = Path.GetDirectoryName(absolutePaths[0]);
        if (absolutePaths.Any(p => !StringComparer.OrdinalIgnoreCase.Equals(folder, Path.GetDirectoryName(p))))
            throw new NotSupportedException("Select files from one folder per Bluetooth send. " + WizardHint);

        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Start Bluetooth sharing on the application's desktop thread.");

        try
        {
            using var registration = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\fsquirt.exe");
            if (!Guid.TryParse(registration?.GetValue("DropTarget") as string, out var classId))
                throw new NotSupportedException("Windows has no registered Bluetooth file drop target. " + WizardHint);

            // Keep the data object on the application's STA, which continues pumping messages
            // after the native wizard opens. Balance this OLE reference even if already initialized.
            Marshal.ThrowExceptionForHR(OleInitialize(0));
            try { DropFiles(classId, absolutePaths); }
            finally { OleUninitialize(); }
        }
        catch (COMException ex)
        {
            throw new NotSupportedException($"Windows could not open the selected files for Bluetooth transfer (0x{ex.HResult:X8}). {WizardHint}", ex);
        }
    }

    private static void DropFiles(Guid classId, IReadOnlyList<string> paths)
    {
        var itemIds = new nint[paths.Count];
        IShellItemArray? items = null;
        IDropTarget? target = null;
        nint data = 0;
        try
        {
            for (int i = 0; i < paths.Count; i++)
                Marshal.ThrowExceptionForHR(SHParseDisplayName(paths[i], 0, out itemIds[i], 0, 0));
            Marshal.ThrowExceptionForHR(SHCreateShellItemArrayFromIDLists((uint)itemIds.Length, itemIds, out items));
            Marshal.ThrowExceptionForHR(items.BindToHandler(0, DataObjectHandler, DataObjectInterface, out data));
            const uint localServer = 4;
            Marshal.ThrowExceptionForHR(CoCreateInstance(classId, 0, localServer, DropTargetInterface, out target));

            uint effect = Copy;
            const uint leftButton = 1;
            Marshal.ThrowExceptionForHR(target.DragEnter(data, leftButton, default, ref effect));
            if ((effect & Copy) == 0)
            {
                target.DragLeave();
                throw new NotSupportedException("Windows declined this file selection. " + WizardHint);
            }
            effect = Copy;
            int result = target.Drop(data, 0, default, ref effect);
            Marshal.ThrowExceptionForHR(result);
            if (result != 0 || (effect & Copy) == 0)
                throw new NotSupportedException("Windows did not accept the files for sending. " + WizardHint);
        }
        finally
        {
            if (target is not null) Marshal.ReleaseComObject(target);
            if (data != 0) Marshal.Release(data);
            if (items is not null) Marshal.ReleaseComObject(items);
            foreach (var id in itemIds) Marshal.FreeCoTaskMem(id);
        }
    }

    // These shell interfaces are invoked on the Windows UI thread. Only the first
    // vtable entry of IShellItemArray is needed for binding Explorer's data object.
    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(nint bindContext, in Guid handler, in Guid iid, out nint result);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointL { public int X; public int Y; }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter(nint data, uint keys, PointL point, ref uint effect);
        [PreserveSig] int DragOver(uint keys, PointL point, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(nint data, uint keys, PointL point, ref uint effect);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void OleUninitialize();
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IDropTarget target);
    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string path, nint bindContext, out nint itemId, uint attributes, nint attributesOut);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHCreateShellItemArrayFromIDLists(uint count,
        [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] itemIds, [MarshalAs(UnmanagedType.Interface)] out IShellItemArray items);
}
