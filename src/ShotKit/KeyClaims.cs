using System;
using System.Collections.Generic;

namespace ShotKit;

public enum HotkeyAction { None, Capture, CaptureDelayed, CaptureRepeat, CaptureText, CancelOverlay, CaptureFullScreen }

[Flags]
public enum KeyMods { None = 0, Ctrl = 1, Shift = 2, LeftAlt = 4, RightAlt = 8, Win = 16 }

/// <summary>
/// Decides which key presses belong to ShotKit. A press is judged once, on its first key-down; its auto-repeat
/// and key-up then share its fate, so an app never sees half of a key press and a held key never fires twice.
/// </summary>
internal sealed class KeyClaims
{
    private const int S = 0x53, T = 0x54;

    /// <summary>
    /// Windows repeats a held key within a second. A key-down after a longer silence is a new press whose key-up
    /// got lost (lock screen, UAC prompt, an admin window taking focus): it must work, not be swallowed.
    /// </summary>
    internal const long RepeatGapMs = 1500;

    private sealed class KeyState { public bool Down, Taken; public long LastDown; }

    private readonly Dictionary<int, KeyState> _keys = new()
    {
        [(int)Native.VK_SNAPSHOT] = new(), [S] = new(), [T] = new(), [Native.VK_ESCAPE] = new(), [Native.VK_RETURN] = new(),
    };

    public bool Watches(int vk) => _keys.ContainsKey(vk);

    /// <returns>What to start (once per press) and whether to keep the event from other apps.</returns>
    public (HotkeyAction Action, bool Swallow) OnKey(int vk, bool down, long nowMs, KeyMods mods, bool overlayOpen)
    {
        var key = _keys[vk];
        if (!down)
        {
            bool taken = key.Down && key.Taken;
            key.Down = key.Taken = false;
            return (HotkeyAction.None, taken);
        }
        bool repeat = key.Down && nowMs - key.LastDown < RepeatGapMs;
        key.Down = true;
        key.LastDown = nowMs;
        if (repeat) return (HotkeyAction.None, key.Taken);

        var action = ActionFor(vk, mods, overlayOpen);
        key.Taken = action != HotkeyAction.None;
        return (action, key.Taken);
    }

    private static HotkeyAction ActionFor(int vk, KeyMods mods, bool overlayOpen) => vk switch
    {
        // Alt/Win+PrtScn stay with Windows (Alt+PrtScn copies the active window), and so does Ctrl+Shift.
        (int)Native.VK_SNAPSHOT => mods switch
        {
            KeyMods.None => HotkeyAction.Capture,
            KeyMods.Shift => HotkeyAction.CaptureDelayed,
            KeyMods.Ctrl => HotkeyAction.CaptureRepeat,
            _ => HotkeyAction.None,
        },
        // Ctrl + left Alt only: AltGr (Ctrl + right Alt) types letters, e.g. AltGr+S = "đ" on the Hungarian layout.
        S when mods == (KeyMods.Ctrl | KeyMods.LeftAlt) => HotkeyAction.Capture,
        T when mods == (KeyMods.Ctrl | KeyMods.LeftAlt) => HotkeyAction.CaptureText,
        // Ctrl+Shift+Esc, Alt+Esc, Alt+Enter and the like stay with Windows. Shift alone is harmless here.
        Native.VK_ESCAPE when overlayOpen && (mods & ~KeyMods.Shift) == 0 => HotkeyAction.CancelOverlay,
        Native.VK_RETURN when overlayOpen && (mods & ~KeyMods.Shift) == 0 => HotkeyAction.CaptureFullScreen,
        _ => HotkeyAction.None,
    };
}
