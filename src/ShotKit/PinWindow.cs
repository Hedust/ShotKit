using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>
/// A capture floating above everything (reference while you work).
/// Drag to move · wheel to zoom · Ctrl+wheel for opacity · double-click or Esc to close.
/// </summary>
internal sealed class PinWindow : Window
{
    private readonly BitmapSource _bitmap;
    private readonly Border _card;
    private readonly ScaleTransform _zoom = new(1, 1);
    private readonly double _baseW, _baseH;

    public static void Open(BitmapSource bitmap)
    {
        var w = new PinWindow(bitmap);
        w.Show();
        w.Activate();
    }

    private PinWindow(BitmapSource bitmap)
    {
        _bitmap = bitmap;
        Title = "ShotKit — kitűzve";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Icon = AppIcon.ImageSource;

        var monitors = ScreenCapture.GetMonitors();
        var m = ScreenCapture.MonitorAtCursor(monitors);
        // 1:1 with the physical pixels it was captured from, but never larger than ~70% of the screen.
        double s = m.Scale;
        double fit = Math.Min(1, Math.Min(m.WorkArea.Width * 0.7 / bitmap.PixelWidth, m.WorkArea.Height * 0.7 / bitmap.PixelHeight));
        _baseW = bitmap.PixelWidth / s * fit;
        _baseH = bitmap.PixelHeight / s * fit;

        _card = new Border
        {
            Width = _baseW,
            Height = _baseH,
            CornerRadius = new CornerRadius(8),
            Background = new ImageBrush(bitmap) { Stretch = Stretch.Fill },
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x0A, 0x84, 0xFF)),
            BorderThickness = new Thickness(1.5),
            Margin = new Thickness(16),
            Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 4, Direction = 270, Opacity = 0.5 },
            LayoutTransform = _zoom,
            Cursor = Cursors.SizeAll,
            ToolTip = "Húzd a mozgatáshoz · görgő: nagyítás · Ctrl+görgő: átlátszóság · dupla kattintás: bezárás",
        };
        RenderOptions.SetBitmapScalingMode(_card, BitmapScalingMode.HighQuality);
        Content = _card;

        Native.GetCursorPos(out var cur);
        Left = cur.X / s - _baseW / 2 - 16;
        Top = cur.Y / s - _baseH / 2 - 16;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) Close();
            else DragMove();
        };
        MouseWheel += OnWheel;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0) ClipboardService.CopyImage(_bitmap);
        };
        ContextMenu = BuildMenu();
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.1 : -0.1), 0.2, 1);
        }
        else
        {
            double z = Math.Clamp(_zoom.ScaleX * (e.Delta > 0 ? 1.1 : 1 / 1.1), 0.2, 4);
            _zoom.ScaleX = _zoom.ScaleY = z;
        }
        e.Handled = true;
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, string gesture, Action a)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture };
            mi.Click += (_, _) => a();
            return mi;
        }
        menu.Items.Add(Item("Másolás", "Ctrl+C", () => ClipboardService.CopyImage(_bitmap)));
        menu.Items.Add(Item("Eredeti méret", "", () => { _zoom.ScaleX = _zoom.ScaleY = 1; Opacity = 1; }));
        menu.Items.Add(new Separator { Style = (Style)Application.Current.FindResource("MenuSeparator") });
        menu.Items.Add(Item("Bezárás", "Esc", Close));
        return menu;
    }
}
