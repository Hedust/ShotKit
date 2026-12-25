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
    private readonly KeyClaims _claims = new(); // hook thread only
    private Native.WinEventProc? _foregroundProc; // kept alive like _hookProc
    private IntPtr _foregroundHook;
    private bool _lettersRegistered;

    /// <summary>How often a fresh keyboard hook replaces the current one (the dev harness shortens it).</summary>
    internal uint HookRefreshMs = 60_000;
    internal volatile int HookRefreshes;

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
        // With the hook it is handled there; see OnForegroundChanged for the time the hook is blind.
        bool fb = hook || RegisterLetters();
        if (hook)
        {
            _foregroundProc = OnForegroundChanged;
            _foregroundHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _foregroundProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
            OnForegroundChanged(default, 0, Native.GetForegroundWindow(), 0, 0, 0, 0); // the window active right now
        }
        Native.RegisterHotKey(_source.Handle, IdDelayed, Native.MOD_SHIFT | Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
        Native.RegisterHotKey(_source.Handle, IdRepeat, Native.MOD_CONTROL | Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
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
        int error = 0;
        bool ok = false;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            _hookProc = HookProc;
            IntPtr hook = InstallHook();
            ok = hook != IntPtr.Zero;
            if (!ok) error = Marshal.GetLastWin32Error();
            _hookThreadId = Native.GetCurrentThreadId();
            ready.Set();
            if (!ok) return;
            // Windows never tells when it has dropped a hook, so a fresh one takes over every minute.
            Native.SetTimer(IntPtr.Zero, UIntPtr.Zero, HookRefreshMs, IntPtr.Zero);
            while (Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message != Native.WM_TIMER) continue;
                IntPtr fresh = InstallHook(); // new one first: no key slips through in between
                if (fresh == IntPtr.Zero) continue;
                Native.UnhookWindowsHookEx(hook);
                hook = fresh;
                HookRefreshes++;
            }
            Native.UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "ShotKit keyboard hook", Priority = ThreadPriority.Highest };
        thread.Start();
        ready.Wait();
        if (!ok) Log.Write("keyboard hook failed: " + error);
        return ok;
    }

    private IntPtr InstallHook() =>
        Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, _hookProc!, Native.GetModuleHandle(null), 0);

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        int vk = nCode >= 0 ? Marshal.ReadInt32(lParam) : 0; // KBDLLHOOKSTRUCT.vkCode
        if (_claims.Watches(vk))
        {
            int m = wParam.ToInt32();
            bool down = m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN;
            var (action, swallow) = _claims.OnKey(vk, down, Environment.TickCount64, PressedMods(), CaptureSession.IsActive);
            if (action != HotkeyAction.None)
            {
                if (vk == Native.VK_SNAPSHOT) HookHits++;
                if (action == HotkeyAction.Capture) CaptureSession.PressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _dispatcher.BeginInvoke(() => Run(action));
            }
            if (swallow) return (IntPtr)1;
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void Run(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.Capture: Capture?.Invoke(); break;
            case HotkeyAction.CaptureDelayed: CaptureDelayed?.Invoke(); break;
            case HotkeyAction.CaptureRepeat: CaptureRepeat?.Invoke(); break;
            case HotkeyAction.CaptureText: CaptureText?.Invoke(); break;
            // Windows does not always let the overlay become the foreground window, and then its key handler
            // never sees Esc / Enter: they go to the app behind the frozen picture. So the hook takes them.
            case HotkeyAction.CancelOverlay: CaptureSession.Active?.Cancel(); break;
            case HotkeyAction.CaptureFullScreen: CaptureSession.Active?.FinishFullScreen(); break;
        }
    }

    private static KeyMods PressedMods() =>
        (Pressed(Native.VK_CONTROL) ? KeyMods.Ctrl : 0) | (Pressed(Native.VK_SHIFT) ? KeyMods.Shift : 0) |
        (Pressed(Native.VK_LMENU) ? KeyMods.LeftAlt : 0) | (Pressed(Native.VK_RMENU) ? KeyMods.RightAlt : 0) |
        (Pressed(Native.VK_LWIN) || Pressed(Native.VK_RWIN) ? KeyMods.Win : 0);

    private static bool Pressed(int vk) => Native.GetAsyncKeyState(vk) < 0;

    // ---------- letter hotkeys (Ctrl+Alt+S / T) ----------

    /// <summary>
    /// The hook gets no input while an admin window has focus, so the letter hotkeys are registered just for that
    /// time. Not permanently: a registered Ctrl+Alt+S also takes AltGr+S, a letter on many layouts.
    /// </summary>
    private void OnForegroundChanged(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
    {
        bool blind = Native.IsHigherPrivileged(hwnd);
        if (blind == _lettersRegistered) return;
        if (blind) RegisterLetters();
        else UnregisterLetters();
    }

    private bool RegisterLetters()
    {
        const uint mods = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
        _lettersRegistered = true;
        Native.RegisterHotKey(_source.Handle, IdText, mods, 0x54 /* T */);
        return Native.RegisterHotKey(_source.Handle, IdFallback, mods, 0x53 /* S */);
    }

    private void UnregisterLetters()
    {
        _lettersRegistered = false;
        Native.UnregisterHotKey(_source.Handle, IdFallback);
        Native.UnregisterHotKey(_source.Handle, IdText);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != Native.WM_HOTKEY) return IntPtr.Zero;
        handled = true;
        int id = wParam.ToInt32();
        if (id is IdFallback or IdText && Pressed(Native.VK_RMENU)) return IntPtr.Zero; // AltGr types a letter
        if (id is IdPrintScreen or IdFallback) CaptureSession.PressedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Run(id switch
        {
            IdDelayed => HotkeyAction.CaptureDelayed,
            IdRepeat => HotkeyAction.CaptureRepeat,
            IdText => HotkeyAction.CaptureText,
            _ => HotkeyAction.Capture,
        });
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hookThreadId != 0) Native.PostThreadMessage(_hookThreadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (_foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(_foregroundHook);
        UnregisterLetters();
        Native.UnregisterHotKey(_source.Handle, IdPrintScreen);
        Native.UnregisterHotKey(_source.Handle, IdDelayed);
        Native.UnregisterHotKey(_source.Handle, IdRepeat);
        _source.Dispose();
    }
}
