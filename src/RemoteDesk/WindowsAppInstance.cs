using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RemoteDesk;

// One GUI/host per interactive user session. The cross-integrity message can only show the UI.
internal sealed class WindowsAppInstance : IDisposable
{
    private const string ActivationName = "RemoteDesk.ShowMainWindow.v1";
    internal static readonly uint ActivateMessage = RegisterWindowMessage(ActivationName);
    private static readonly string WindowMarker = ActivationName + "." + WindowsPersistentStartup.UserSid;
    private readonly Mutex mutex;
    public bool IsOwner { get; }

    public WindowsAppInstance()
    {
        mutex = new Mutex(false, $"Local\\RemoteDesk.Gui.{WindowsPersistentStartup.UserSid}.{Process.GetCurrentProcess().SessionId}");
        try { IsOwner = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsOwner = true; }
    }

    public static void AllowActivation(IntPtr window)
    {
        if (ActivateMessage == 0) return;
        ChangeWindowMessageFilterEx(window, ActivateMessage, 1, IntPtr.Zero);
        SetProp(window, WindowMarker, new IntPtr(1));
    }

    internal static void RemoveActivation(IntPtr window) => RemoveProp(window, WindowMarker);

    public static void ActivateExisting()
    {
        if (ActivateMessage == 0) return;
        // ShowInTaskbar=false can leave a hidden, owned WinForms window out of
        // HWND_BROADCAST. Find the marked HWND again on every launch because
        // showing or hiding the taskbar entry recreates it. Only the duplicate
        // launcher waits, never the host's UI thread.
        bool sent = false;
        bool Visit(IntPtr hwnd, IntPtr unused)
        {
            if (GetProp(hwnd, WindowMarker) == new IntPtr(1))
                sent = PostMessage(hwnd, ActivateMessage, IntPtr.Zero, IntPtr.Zero);
            return !sent;
        }
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (attempt != 0) Thread.Sleep(100);
            EnumWindows(Visit, IntPtr.Zero);
            if (sent) return;
        }
        // Compatibility with an older instance still running during an update.
        PostMessage(new IntPtr(0xffff), ActivateMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        if (IsOwner) mutex.ReleaseMutex();
        mutex.Dispose();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    private delegate bool WindowVisitor(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowVisitor visitor, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(IntPtr hwnd, string name, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr hwnd, string name);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr changeInfo);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
