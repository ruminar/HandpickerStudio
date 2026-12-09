using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using NativeDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace HandpickerStudio;

internal static class ShellImageTransfer
{
    private const string PreferredEffect = "Preferred DropEffect";
    private const string PerformedEffect = "Performed DropEffect";
    private const string PasteSucceeded = "Paste Succeeded";
    private const string LogicalEffect = "Logical Performed DropEffect";

    internal sealed record Input(string[] Paths, NativeDataObject? Native, DragDropEffects Preferred, uint ClipboardSequence = 0);

    internal static DataObject CreateFiles(string[] paths)
    {
        var files = new StringCollection();
        files.AddRange(paths);
        var data = new DataObject();
        data.SetFileDropList(files);
        return data;
    }

    internal static void WriteCut(string[] paths) =>
        WriteClipboard(paths, DragDropEffects.Move, bitmap: null, png: null);

    internal static void WriteCopy(string[] paths, BitmapSource? bitmap, byte[]? png) =>
        WriteClipboard(paths, DragDropEffects.Copy, bitmap, png);

    private static void WriteClipboard(string[] paths, DragDropEffects action, BitmapSource? bitmap, byte[]? png)
    {
        // CF_HDROP lets Explorer move the real files after the source process exits.
        var data = CreateFiles(paths);
        using var preferred = new MemoryStream(BitConverter.GetBytes((int)action), writable: false);
        data.SetData(PreferredEffect, preferred, autoConvert: false);
        if (bitmap is not null)
            data.SetImage(bitmap);
        using var pngStream = png is null ? null : new MemoryStream(png, writable: false);
        if (pngStream is not null)
            data.SetData("PNG", pngStream, autoConvert: false);
        Clipboard.SetDataObject(data, copy: true);
    }

    internal static Input ReadClipboard()
    {
        Marshal.ThrowExceptionForHR(OleGetClipboard(out var data));
        if (data is null)
            return new([], null, DragDropEffects.None, GetClipboardSequenceNumber());
        return new(ReadPaths(new DataObject(data)), data, ReadEffect(data, PreferredEffect), GetClipboardSequenceNumber());
    }

    internal static Input Read(System.Windows.IDataObject data)
    {
        var native = data as NativeDataObject;
        return new(ReadPaths(data), native, native is null ? DragDropEffects.None : ReadEffect(native, PreferredEffect));
    }

    private static string[] ReadPaths(System.Windows.IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop, autoConvert: false) &&
        data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] files ? files : [];

    internal static void ReportMove(Input input, bool allMoved, bool paste)
    {
        if (input.Native is not { } data)
            return;
        try
        {
            SetEffect(data, PerformedEffect, DragDropEffects.None);
            if (!allMoved)
                return;
            SetEffect(data, LogicalEffect, DragDropEffects.Move);
            if (paste)
                SetEffect(data, PasteSucceeded, DragDropEffects.Move);
        }
        catch (Exception error) when (MainWindow.IsOperationError(error)) { }
    }

    internal static DragDropEffects ChooseDropEffect(DragDropEffects allowed, DragDropKeyStates keys, bool sameVolume)
    {
        allowed &= DragDropEffects.Copy | DragDropEffects.Move;
        var modifiers = keys & (DragDropKeyStates.ControlKey | DragDropKeyStates.ShiftKey);
        return modifiers switch
        {
            DragDropKeyStates.ControlKey => allowed & DragDropEffects.Copy,
            DragDropKeyStates.ShiftKey => allowed & DragDropEffects.Move,
            DragDropKeyStates.None when allowed == (DragDropEffects.Copy | DragDropEffects.Move) =>
                sameVolume ? DragDropEffects.Move : DragDropEffects.Copy,
            DragDropKeyStates.None => allowed,
            _ => DragDropEffects.None
        };
    }

    internal static void SelectInExplorer(string path)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out var item, 0, out _));
        try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    private static DragDropEffects ReadEffect(NativeDataObject data, string format)
    {
        var descriptor = Format(format);
        try
        {
            if (data.QueryGetData(ref descriptor) != 0)
                return DragDropEffects.None;
            data.GetData(ref descriptor, out var medium);
            try
            {
                if (medium.tymed != TYMED.TYMED_HGLOBAL || GlobalSize(medium.unionmember) < sizeof(int))
                    return DragDropEffects.None;
                IntPtr value = GlobalLock(medium.unionmember);
                if (value == IntPtr.Zero)
                    return DragDropEffects.None;
                try { return (DragDropEffects)Marshal.ReadInt32(value); }
                finally { GlobalUnlock(medium.unionmember); }
            }
            finally { ReleaseStgMedium(ref medium); }
        }
        catch (COMException) { return DragDropEffects.None; }
    }

    private static void SetEffect(NativeDataObject data, string format, DragDropEffects effect) =>
        SetGlobalData(data, format, BitConverter.GetBytes((int)effect));

    private static void SetGlobalData(NativeDataObject data, string format, byte[] bytes)
    {
        var descriptor = Format(format);
        IntPtr memory = GlobalAlloc(2, (nuint)bytes.Length);
        if (memory == IntPtr.Zero)
            throw new OutOfMemoryException();
        try
        {
            IntPtr value = GlobalLock(memory);
            if (value == IntPtr.Zero)
                throw new COMException();
            try { Marshal.Copy(bytes, 0, value, bytes.Length); }
            finally { GlobalUnlock(memory); }
            var medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = memory };
            data.SetData(ref descriptor, ref medium, release: true);
            memory = IntPtr.Zero;
        }
        finally
        {
            if (memory != IntPtr.Zero)
                GlobalFree(memory);
        }
    }

    private static FORMATETC Format(string name) => new()
    {
        cfFormat = unchecked((short)DataFormats.GetDataFormat(name).Id),
        dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = -1,
        tymed = TYMED.TYMED_HGLOBAL
    };

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();
    [DllImport("ole32.dll")]
    private static extern int OleGetClipboard([MarshalAs(UnmanagedType.Interface)] out NativeDataObject? data);
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr memory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item, uint attributes, out uint result);
    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr items, uint flags);
}
