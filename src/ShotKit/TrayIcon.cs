using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace ShotKit;

/// <summary>Notification-area icon with a styled WPF menu (WinForms menus look dated).</summary>
internal sealed class TrayIcon : IDisposable
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ShotKit";

    private readonly App _app;
    private readonly WinForms.NotifyIcon _icon;
    private readonly Window _menuHost;
    private HotkeyStatus _hotkeys;

    public TrayIcon(App app, HotkeyStatus hotkeys)
    {
        _app = app;
        _hotkeys = hotkeys;
        _icon = new WinForms.NotifyIcon
        {
            Icon = AppIcon.CreateTrayIcon(32),
            Text = $"ShotKit — {hotkeys.Describe()}",
            Visible = true,
        };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) _app.StartCapture();
            else if (e.Button == WinForms.MouseButtons.Right) ShowMenu();
        };
        _icon.BalloonTipClicked += (_, _) =>
        {
            if (!_hotkeys.PrintScreen) OpenKeyboardSettings();
        };

        // An invisible owner so the popup menu closes when clicking elsewhere.
        _menuHost = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false,
            Width = 1,
            Height = 1,
            Left = -100,
            Top = -100,
            Topmost = true,
        };
    }

    public void Notify(string title, string text) =>
        _icon.ShowBalloonTip(5000, title, text, WinForms.ToolTipIcon.None);

    private void ShowMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(Item("Képernyőfotó", _hotkeys.Describe(), () => _app.StartCapture()));
        menu.Items.Add(Item("Képernyőfotó 3 mp múlva", _hotkeys.PrintScreen ? "Shift+PrtScn" : "", () => _app.StartCaptureDelayed()));
        menu.Items.Add(Item("Szöveg kiolvasása (OCR)", "Ctrl+Alt+T", () => _app.StartCaptureText()));

        var recent = new MenuItem { Header = "Legutóbbi fotók" };
        var records = Storage.Recent(10);
        if (records.Count == 0)
            recent.Items.Add(new MenuItem { Header = "Még nincs fotó", IsEnabled = false });
        foreach (var r in records)
        {
            var rec = r;
            recent.Items.Add(Item(rec.CreatedAt.ToString("MMM d., HH:mm:ss"), "", () => EditorWindow.Open(rec)));
        }
        menu.Items.Add(recent);
        menu.Items.Add(Separator());

        menu.Items.Add(Item("Fotók mappája", "", OpenFolder));
        var autostart = new MenuItem { Header = "Indítás a Windowszal", IsCheckable = true, IsChecked = IsAutostart() };
        autostart.Click += (_, _) => SetAutostart(autostart.IsChecked);
        menu.Items.Add(autostart);
        if (!_hotkeys.PrintScreen)
            menu.Items.Add(Item("PrtScn átvétele a Windowstól…", "", OpenKeyboardSettings));
        menu.Items.Add(Separator());
        menu.Items.Add(Item("Kilépés", "", () => _app.Quit()));

        _menuHost.Show();
        _menuHost.Activate();
        Native.SetForegroundWindow(new WindowInteropHelper(_menuHost).Handle);
        menu.PlacementTarget = _menuHost;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.Closed += (_, _) => _menuHost.Hide();
        menu.IsOpen = true;
    }

    private static MenuItem Item(string header, string gesture, Action onClick)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture };
        mi.Click += (_, _) => onClick();
        return mi;
    }

    private static Separator Separator() =>
        new() { Style = (Style)Application.Current.FindResource("MenuSeparator") };

    public void UpdateHotkeys(HotkeyStatus status)
    {
        _hotkeys = status;
        _icon.Text = $"ShotKit — {status.Describe()}";
    }

    private static void OpenFolder()
    {
        Directory.CreateDirectory(Storage.Root);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Storage.Root}\"") { UseShellExecute = true });
    }

    private static void OpenKeyboardSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:easeofaccess-keyboard") { UseShellExecute = true });

    private static bool IsAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValue) is string;
    }

    private static void SetAutostart(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --background");
        else key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _menuHost.Close();
    }
}
