using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace EstreamAssistant.App.Services;

/// <summary>
/// Brings the app back in front of eStream when its work is done or it needs the owner (a Yes/No, a typed sheet
/// number). The scripts leave eStream in front, and Windows doesn't let a background app simply take focus, so this
/// borrows the foreground window's input for a moment; if Windows still refuses, the taskbar button flashes.
/// </summary>
public static class WindowFocus
{
    public static void BringToFront(Window? w)
    {
        if (w is null) return;
        if (!w.Dispatcher.CheckAccess()) { w.Dispatcher.BeginInvoke(() => BringToFront(w)); return; }
        if (!w.IsVisible) return;
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            var fg = GetForegroundWindow();
            if (fg == hwnd) return;
            uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
            uint me = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                w.Activate();
            }
            finally
            {
                if (attached) AttachThreadInput(me, fgThread, false);
            }
            if (GetForegroundWindow() != hwnd)
            {
                // At least on top of eStream, and the taskbar button flashes until the owner clicks it.
                w.Topmost = true;
                w.Topmost = false;
                var info = new FlashInfo
                {
                    Size = (uint)Marshal.SizeOf<FlashInfo>(),
                    Hwnd = hwnd,
                    Flags = FlashAll | FlashTimerNoForeground,
                    Count = uint.MaxValue,
                };
                FlashWindowEx(ref info);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            w.Activate();
        }
    }

    private const int SwRestore = 9;
    private const uint FlashAll = 3, FlashTimerNoForeground = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FlashWindowEx(ref FlashInfo info);
}
