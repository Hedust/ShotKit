using Xunit;

namespace ShotKit.Tests;

public class KeyClaimsTests
{
    private const int PrtScn = 0x2C, S = 0x53, T = 0x54, Esc = 0x1B, Enter = 0x0D;
    private const KeyMods CtrlAlt = KeyMods.Ctrl | KeyMods.LeftAlt;
    private readonly KeyClaims _keys = new();

    private (HotkeyAction, bool) Down(int vk, long at = 0, KeyMods mods = KeyMods.None, bool overlay = false) => _keys.OnKey(vk, true, at, mods, overlay);
    private (HotkeyAction, bool) Up(int vk, long at = 0) => _keys.OnKey(vk, false, at, KeyMods.None, false);

    [Theory]
    [InlineData(PrtScn, KeyMods.None, HotkeyAction.Capture)]
    [InlineData(PrtScn, KeyMods.Shift, HotkeyAction.CaptureDelayed)]
    [InlineData(PrtScn, KeyMods.Ctrl, HotkeyAction.CaptureRepeat)]
    [InlineData(PrtScn, KeyMods.LeftAlt, HotkeyAction.None)]               // Windows: active window
    [InlineData(PrtScn, KeyMods.Win, HotkeyAction.None)]                   // Windows: save screenshot
    [InlineData(PrtScn, KeyMods.Ctrl | KeyMods.Shift, HotkeyAction.None)]
    [InlineData(S, CtrlAlt, HotkeyAction.Capture)]
    [InlineData(T, CtrlAlt, HotkeyAction.CaptureText)]
    [InlineData(S, KeyMods.None, HotkeyAction.None)]
    [InlineData(S, KeyMods.Ctrl, HotkeyAction.None)]
    [InlineData(S, KeyMods.Ctrl | KeyMods.RightAlt, HotkeyAction.None)]    // AltGr+S types a letter
    [InlineData(T, KeyMods.Ctrl | KeyMods.RightAlt, HotkeyAction.None)]
    [InlineData(T, CtrlAlt | KeyMods.Shift, HotkeyAction.None)]
    [InlineData(Esc, KeyMods.None, HotkeyAction.None)]                     // no capture open: not ours
    [InlineData(Enter, KeyMods.None, HotkeyAction.None)]
    public void Only_its_own_combinations_are_taken(int vk, KeyMods mods, HotkeyAction expected)
    {
        bool taken = expected != HotkeyAction.None;
        Assert.Equal((expected, taken), Down(vk, mods: mods));
        Assert.Equal((HotkeyAction.None, taken), Up(vk)); // the key-up goes where the key-down went
    }

    [Theory]
    [InlineData(Esc, KeyMods.None, HotkeyAction.CancelOverlay)]
    [InlineData(Enter, KeyMods.None, HotkeyAction.CaptureFullScreen)]
    [InlineData(Esc, KeyMods.Ctrl | KeyMods.Shift, HotkeyAction.None)] // Task Manager
    [InlineData(Enter, KeyMods.LeftAlt, HotkeyAction.None)]
    public void Overlay_keys_work_while_a_capture_is_open(int vk, KeyMods mods, HotkeyAction expected) =>
        Assert.Equal((expected, expected != HotkeyAction.None), Down(vk, mods: mods, overlay: true));

    [Fact]
    public void A_held_key_fires_once()
    {
        Assert.Equal((HotkeyAction.Capture, true), Down(PrtScn, 0));
        for (long t = 1000; t < 5000; t += 30) Assert.Equal((HotkeyAction.None, true), Down(PrtScn, t));
    }

    [Fact]
    public void A_key_held_from_before_the_capture_does_not_end_it()
    {
        // Enter picks "Képernyőfotó" in the tray menu; its auto-repeat must not take the full screen.
        Assert.Equal((HotkeyAction.None, false), Down(Enter, 0));
        Assert.Equal((HotkeyAction.None, false), Down(Enter, 500, overlay: true));
        Up(Enter, 600);
        Assert.Equal((HotkeyAction.CaptureFullScreen, true), Down(Enter, 700, overlay: true));
    }

    [Fact]
    public void A_lost_key_up_does_not_eat_the_next_press()
    {
        Assert.Equal((HotkeyAction.Capture, true), Down(PrtScn, 0)); // key-up lost: the screen was locked
        Assert.Equal((HotkeyAction.Capture, true), Down(PrtScn, 5000));

        Assert.Equal((HotkeyAction.CancelOverlay, true), Down(Esc, 0, overlay: true));
        Assert.Equal((HotkeyAction.None, false), Down(Esc, 5000)); // no capture any more: Esc belongs to the app
    }
}
