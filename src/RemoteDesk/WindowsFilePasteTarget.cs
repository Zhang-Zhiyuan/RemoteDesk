using System.Runtime.InteropServices;
using System.Text;

namespace RemoteDesk;

// A folder change or a switch to the address bar can leave the top-level
// Explorer HWND unchanged. Compare only in memory, never log the caption.
internal readonly record struct WindowsFilePasteTarget(nint Window, nint Focus, string? ExplorerCaption)
{
    internal static WindowsFilePasteTarget Capture()
    {
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref info) || info.Active == 0 || info.Focus == 0 ||
            info.Active != WindowsInputIntegrityGuard.GetForegroundWindow()) return default;
        var name = new StringBuilder(256);
        if (GetClassName(info.Active, name, name.Capacity) == 0) return default;
        if (name.ToString() is not ("CabinetWClass" or "ExploreWClass"))
            return new(info.Active, info.Focus, null);
        var title = new StringBuilder(1024);
        int length = GetWindowText(info.Active, title, title.Capacity);
        return length > 0 && length < title.Capacity - 1
            ? new(info.Active, info.Focus, title.ToString()) : default;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder buffer, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder buffer, int length);
}
