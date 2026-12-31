using System.Runtime.InteropServices;
using OleData = System.Runtime.InteropServices.ComTypes.IDataObject;

// Ask the filesystem Shell namespace for the same COM objects used by a
// folder view. This does not require opening Explorer or using the user's
// pointer. Only pass paths under the owning test's private directory.
internal static class ShellFileDropProbe
{
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid type,
            [MarshalAs(UnmanagedType.Interface)] out object result);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        void DragEnter(OleData source, uint keys, long position, ref uint effect);
        void DragOver(uint keys, long position, ref uint effect);
        void DragLeave();
        void Drop(OleData source, uint keys, long position, ref uint effect);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, in Guid type, out IShellItem item);

    private static T Bind<T>(string path, Guid handler)
    {
        SHCreateItemFromParsingName(path, 0, typeof(IShellItem).GUID, out var item);
        try
        {
            item.BindToHandler(0, handler, typeof(T).GUID, out var result);
            return (T)result;
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    internal static DataObject GetFileData(string file) =>
        new(Bind<OleData>(file, new Guid("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4")));

    internal static async Task CopyIntoFolderAsync(DataObject data, string directory, string expectedFile)
    {
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("Shell fixture needs a fresh, empty destination");
        var folder = Bind<IDropTarget>(directory, new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"));
        try
        {
            const uint copy = 1, control = 8, left = 1;
            uint effect = copy;
            folder.DragEnter(data, control | left, 0, ref effect);
            folder.DragOver(control | left, 0, ref effect);
            if (effect != copy)
            {
                folder.DragLeave();
                throw new IOException("Shell folder rejected COPY");
            }
            folder.Drop(data, control, 0, ref effect);
            if (effect != copy) throw new IOException("Shell folder did not complete COPY");
            for (int n = 0; n < 200 && !File.Exists(expectedFile); n++) await Task.Delay(25);
        }
        finally { Marshal.ReleaseComObject(folder); }
    }
}
