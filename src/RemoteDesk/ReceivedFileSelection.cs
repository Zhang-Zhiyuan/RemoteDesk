using System.Runtime.InteropServices;

namespace RemoteDesk;

// Select received files in their folder without executing them. Explorer
// receives the actual saved names (including any duplicate-name suffixes).
internal static class ReceivedFileSelection
{
    internal static void Show(string[] files, Action<nint, nint[]>? select = null)
    {
        if (files.Length == 0 || Path.GetDirectoryName(files[0]) is not { Length: > 0 } directory ||
            files.Any(file => !Path.IsPathFullyQualified(file) ||
                !string.Equals(directory, Path.GetDirectoryName(file), StringComparison.Ordinal)))
            throw new IOException("文件不在同一个接收目录中，请按保存位置查看。");

        nint folder = 0;
        var absolute = new nint[files.Length];
        var children = new nint[files.Length];
        try
        {
            SHParseDisplayName(directory, 0, out folder, 0, 0);
            for (int i = 0; i < files.Length; i++)
            {
                SHParseDisplayName(files[i], 0, out absolute[i], 0, 0);
                children[i] = ILFindLastID(absolute[i]);
                if (children[i] == 0) throw new IOException("无法定位已接收文件。");
            }
            if (select is null)
                SHOpenFolderAndSelectItems(folder, (uint)children.Length, children, 0);
            else select(folder, children);
        }
        finally
        {
            // Each child is a pointer into the corresponding absolute PIDL.
            foreach (nint item in absolute) Marshal.FreeCoTaskMem(item);
            Marshal.FreeCoTaskMem(folder);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHParseDisplayName(string path, nint context, out nint item, uint attributes, nint result);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILFindLastID(nint item);
    [DllImport("shell32.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void SHOpenFolderAndSelectItems(nint folder, uint count, [In] nint[] items, uint flags);
}
