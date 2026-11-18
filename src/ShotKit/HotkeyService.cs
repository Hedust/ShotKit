using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ShotKit;

internal sealed record HotkeyStatus(bool PrintScreen, bool Fallback, bool WindowsOwnsPrintScreen, bool Hook = false)
{
    public string Describe() =>
        PrintScreen ? "PrtScn" : Fallback ? "Ctrl+Alt+S" : "nincs gyorsbillentyű";
}

/// <summary>
/// Global hotkeys via a message-only window, plus a low-level keyboard hook that claims PrtScn / Shift+PrtScn
/// while ShotKit runs, so Windows' "Print screen opens Snipping Tool" shortcut never fires. The hook dies
/// with the process, so no Windows setting is ever changed.
/// </summary>
internal sealed class HotkeyService : IDisposable
{
    private const int IdPrintScreen = 1, IdFallback = 2, IdDelayed = 3, IdText = 4, IdRepeat = 5;
    private readonly HwndSource _source;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private Native.LowLevelKeyboardProc? _hookProc; // field keeps the delegate alive while native code holds it
    private uint _hookThreadId;
    private bool _printScreenHeld, _fallbackHeld;
    private int _overlayKeyHeld; // Esc or Enter taken for the open overlay, until its key-up

    /// <summary>PrtScn presses taken by the hook (dev harness checks this).</summary>
    internal int HookHits;

    public event Action? Capture;
    public event Action? CaptureDelayed;
    public event Action? CaptureText;
    public event Action? CaptureRepeat;

    public HotkeyService()
    {
        var p = new HwndSourceParameters("ShotKitHotkeys")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    public HotkeyStatus Register()
    {
        bool windowsOwns = IsPrintScreenSnippingEnabled();
        bool hook = StartHook();
        bool ps = Native.RegisterHotKey(_source.Handle, IdPrintScreen, Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
        // Always keep a fallback so the app is usable even when PrtScn belongs to Windows or another tool.
        // With the hook it is handled there: RegisterHotKey would also take AltGr+S, a letter on many layouts.
        bool fb = hook || Native.RegisterHotKey(_source.Handle, IdFallback, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x53 /* S */);
        Native.RegisterHotKey(_source.Handle, IdDelayed, Native.MOD_SHIFT | Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
        Native.RegisterHotKey(_source.Handle, IdRepeat, Native.MOD_CONTROL | Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
        Native.RegisterHotKey(_source.Handle, IdText, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x54 /* T */);
        // RegisterHotKey stays as a backup: the hook gets no input while an elevated (admin) window has focus.
        var status = new HotkeyStatus(ps || hook, fb, windowsOwns, hook);
        Log.Write($"hotkeys: hook={hook} PrtScn={ps} Ctrl+Alt+S={fb} windowsSnipping={windowsOwns}");
        return status;
    }

    /// <summary>Windows 11 maps PrtScn to the Snipping Tool by default ("Use the Print screen key to open screen capture").</summary>
    public static bool IsPrintScreenSnippingEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard");
            return key?.GetValue("PrintScreenKeyForSnippingEnabled") is int v && v == 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Runs the hook on its own thread: Windows silently drops a low-level hook that answers slowly,
    /// and the UI thread can be busy for a moment during a capture.</summary>
    private bool StartHook()
    {
        bool ok = false;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            _hookProc = HookProc;
            IntPtr hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _hookProc, Native.GetModuleHandle(null), 0);
            ok = hook != IntPtr.Zero;
            _hookThreadId = Native.GetCurrentThreadId();
            ready.Set();
            if (!ok) return;
            while (Native.GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "ShotKit keyboard hook" };
        thread.Start();
        ready.Wait();
        if (!ok) Log.Write("keyboard hook failed: " + Marshal.GetLastWin32Error());
        return ok;
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int vk = nCode >= 0 ? Marshal.ReadInt32(lParam) : 0; // KBDLLHOOKSTRUCT.vkCode
        if (vk == 0x53 /* S */)
        {
            int m = wParam.ToInt32();
            bool down = m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN;
            // Ctrl + left Alt only: AltGr (Ctrl + right Alt) + S types a letter, e.g. "đ" on the Hungarian layout.
            if (down && !_fallbackHeld && Pressed(Native.VK_CONTROL) && Pressed(Native.VK_LMENU) && !Pressed(Native.VK_RMENU)
                && !Pressed(Native.VK_SHIFT) && !Pressed(Native.VK_LWIN) && !Pressed(Native.VK_RWIN))
            {
                _fallbackHeld = true;
                CaptureSession.PressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _dispatcher.BeginInvoke(() => Capture?.Invoke());
                return (IntPtr)1;
            }
            if (_fallbackHeld)
            {
                if (!down) _fallbackHeld = false; // swallow auto-repeat and the matching key-up too
                return (IntPtr)1;
            }
        }
        else if (vk == Native.VK_SNAPSHOT)
        {
            int m = wParam.ToInt32();
            bool down = m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN;
            if (down && !_printScreenHeld)
            {
                // Alt/Win+PrtScn stay with Windows (Alt+PrtScn copies the active window), and so does Ctrl+Shift.
                bool ctrl = Pressed(Native.VK_CONTROL), shift = Pressed(Native.VK_SHIFT);
                if (Pressed(Native.VK_MENU) || Pressed(Native.VK_LWIN) || Pressed(Native.VK_RWIN) || (ctrl && shift))
                    return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                _printScreenHeld = true;
                HookHits++;
                if (!ctrl && !shift) CaptureSession.PressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _dispatcher.BeginInvoke(() => (ctrl ? CaptureRepeat : shift ? CaptureDelayed : Capture)?.Invoke());
                return (IntPtr)1;
            }
            if (_printScreenHeld)
            {
                if (!down) _printScreenHeld = false; // swallow auto-repeat and the matching key-up too
                return (IntPtr)1;
            }
        }
        else if (vk == Native.VK_ESCAPE || vk == Native.VK_RETURN)
        {
            // Windows does not always let the overlay become the foreground window, and then its key handler
            // never sees Esc / Enter: they go to the app behind the frozen picture. So they are taken here.
            int m = wParam.ToInt32();
            bool down = m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN;
            // Plain keys only: Ctrl+Shift+Esc, Alt+Esc, Alt+Enter and the like stay with Windows.
            if (down && _overlayKeyHeld == 0 && CaptureSession.IsActive
                && !Pressed(Native.VK_CONTROL) && !Pressed(Native.VK_MENU) && !Pressed(Native.VK_LWIN) && !Pressed(Native.VK_RWIN))
            {
                _overlayKeyHeld = vk;
                bool cancel = vk == Native.VK_ESCAPE;
                _dispatcher.BeginInvoke(() =>
                {
                    if (cancel) CaptureSession.Active?.Cancel();
                    else CaptureSession.Active?.FinishFullScreen();
                });
                return (IntPtr)1;
            }
            if (_overlayKeyHeld == vk)
            {
                if (!down) _overlayKeyHeld = 0; // swallow auto-repeat and the matching key-up too
                return (IntPtr)1;
            }
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool Pressed(int vk) => Native.GetAsyncKeyState(vk) < 0;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == IdDelayed) CaptureDelayed?.Invoke();
            else if (id == IdRepeat) CaptureRepeat?.Invoke();
            else if (id == IdText) CaptureText?.Invoke();
            else
            {
                CaptureSession.PressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                Capture?.Invoke();
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hookThreadId != 0) Native.PostThreadMessage(_hookThreadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        Native.UnregisterHotKey(_source.Handle, IdPrintScreen);
        Native.UnregisterHotKey(_source.Handle, IdFallback);
        Native.UnregisterHotKey(_source.Handle, IdDelayed);
        Native.UnregisterHotKey(_source.Handle, IdText);
        Native.UnregisterHotKey(_source.Handle, IdRepeat);
        _source.Dispose();
    }
}
