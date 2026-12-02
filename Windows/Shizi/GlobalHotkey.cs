using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Shizi;

internal sealed class GlobalHotkey : IDisposable
{
    private const int HotkeyMessage = 0x0312;
    private const int HotkeyId = 0x532;
    private const uint Control = 0x0002, Shift = 0x0004, NoRepeat = 0x4000;
    private const uint NumberTwo = 0x32;
    private readonly HwndSource source;
    private readonly Action callback;
    private bool disposed;

    private GlobalHotkey(HwndSource source, Action callback)
    {
        this.source = source;
        this.callback = callback;
    }

    public static GlobalHotkey? TryRegister(Window window, Action callback)
    {
        window.Dispatcher.VerifyAccess();
        nint handle = new WindowInteropHelper(window).EnsureHandle();
        var source = HwndSource.FromHwnd(handle);
        if (source is null || !RegisterHotKey(handle, HotkeyId, Control | Shift | NoRepeat, NumberTwo))
            return null;

        var hotkey = new GlobalHotkey(source, callback);
        try
        {
            source.AddHook(hotkey.OnMessage);
            return hotkey;
        }
        catch
        {
            UnregisterHotKey(handle, HotkeyId);
            throw;
        }
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == HotkeyMessage && wParam == HotkeyId && !disposed)
        {
            handled = true;
            source.Dispatcher.InvokeAsync(() =>
            {
                if (!disposed) callback();
            }, DispatcherPriority.Normal);
        }
        return 0;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (!source.IsDisposed)
        {
            UnregisterHotKey(source.Handle, HotkeyId);
            source.RemoveHook(OnMessage);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
}
