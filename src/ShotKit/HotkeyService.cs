using System;
using System.Windows.Interop;
using Microsoft.Win32;

namespace ShotKit;

internal sealed record HotkeyStatus(bool PrintScreen, bool Fallback, bool WindowsOwnsPrintScreen)
{
    public string Describe() =>
        PrintScreen ? "PrtScn" : Fallback ? "Ctrl+Alt+S" : "nincs gyorsbillentyű";
}

/// <summary>Global hotkeys via a message-only window.</summary>
internal sealed class HotkeyService : IDisposable
{
    private const int IdPrintScreen = 1, IdFallback = 2, IdDelayed = 3, IdText = 4;
    private readonly HwndSource _source;

    public event Action? Capture;
    public event Action? CaptureDelayed;
    public event Action? CaptureText;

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
        bool ps = Native.RegisterHotKey(_source.Handle, IdPrintScreen, Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
        // Always keep a fallback so the app is usable even when PrtScn belongs to Windows or another tool.
        bool fb = Native.RegisterHotKey(_source.Handle, IdFallback, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x53 /* S */);
        Native.RegisterHotKey(_source.Handle, IdDelayed, Native.MOD_SHIFT | Native.MOD_NOREPEAT, Native.VK_SNAPSHOT);
        Native.RegisterHotKey(_source.Handle, IdText, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 0x54 /* T */);
        var status = new HotkeyStatus(ps, fb, windowsOwns);
        Log.Write($"hotkeys: PrtScn={ps} Ctrl+Alt+S={fb} windowsSnipping={windowsOwns}");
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

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == IdDelayed) CaptureDelayed?.Invoke();
            else if (id == IdText) CaptureText?.Invoke();
            else Capture?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Native.UnregisterHotKey(_source.Handle, IdPrintScreen);
        Native.UnregisterHotKey(_source.Handle, IdFallback);
        Native.UnregisterHotKey(_source.Handle, IdDelayed);
        Native.UnregisterHotKey(_source.Handle, IdText);
        _source.Dispose();
    }
}
