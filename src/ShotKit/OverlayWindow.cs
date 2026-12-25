using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ShotKit;

/// <summary>
/// Full-screen frozen copy of one monitor. Selection geometry lives in a pixel-space canvas
/// (stretched over the window), so 1 unit = 1 physical pixel on every DPI.
/// UI chrome (size pill, magnifier, hint) lives in a DIP canvas on top.
/// </summary>
internal sealed class OverlayWindow : Window
{
    private const int MagPixels = 15;     // odd, so there is a true center pixel
    private const double MagSize = 120;   // DIPs

    // Not Cascadia Mono: Windows Terminal ships it as a shared font, and an update deletes that file under a running
    // ShotKit. WPF then threw on every mouse move, and the overlay stopped drawing until a restart.
    private static readonly FontFamily Mono = new("Consolas");

    private readonly CaptureSession _session;
    private readonly List<Int32Rect> _windows;
    private readonly bool _primary;

    private readonly Grid _root = new();
    private readonly Canvas _px;
    private readonly RectangleGeometry _hole = new(Rect.Empty);
    private readonly Rectangle _border;
    private readonly Line _hLine, _vLine;
    private readonly Canvas _ui = new() { IsHitTestVisible = false };
    private readonly Border _sizePill;
    private readonly TextBlock _sizeText;
    private readonly Border _magnifier;
    private readonly ImageBrush _magBrush;
    private readonly TextBlock _magCoords;
    private readonly Border _magSwatch;
    private readonly TextBlock _magHex;
    private Border? _hint;

    private Point _startPx;
    private bool _dragging, _moved;
    private Int32Rect? _hover;
    private Int32Rect _selection;
    private readonly byte[] _pixel = new byte[4];

    public MonitorInfo Monitor { get; }
    public BitmapSource Bitmap { get; }
    public bool IsPrimary => _primary;
    internal long FirstFrameMs { get; private set; } = -1;

    public OverlayWindow(CaptureSession session, MonitorInfo monitor, BitmapSource bitmap, List<Int32Rect> windows, bool primary)
    {
        _session = session;
        _windows = windows;
        _primary = primary;
        Monitor = monitor;
        Bitmap = bitmap;

        Title = "ShotKit";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = primary;
        Background = Brushes.Black;
        Cursor = Cursors.Cross;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = monitor.Bounds.X / monitor.Scale;
        Top = monitor.Bounds.Y / monitor.Scale;
        Width = monitor.Bounds.Width / monitor.Scale;
        Height = monitor.Bounds.Height / monitor.Scale;

        int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
        _px = new Canvas { Width = w, Height = h };

        var image = new Image { Source = bitmap, Width = w, Height = h, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        _px.Children.Add(image);

        var dimGeometry = new GeometryGroup { FillRule = FillRule.EvenOdd };
        dimGeometry.Children.Add(new RectangleGeometry(new Rect(0, 0, w, h)));
        dimGeometry.Children.Add(_hole);
        _px.Children.Add(new Path
        {
            Data = dimGeometry,
            Fill = new SolidColorBrush(Color.FromArgb(0x7A, 0, 0, 0)),
            IsHitTestVisible = false,
        });

        var crossBrush = new SolidColorBrush(Color.FromArgb(0x8C, 255, 255, 255));
        _hLine = new Line { Stroke = crossBrush, StrokeThickness = 1, X1 = 0, X2 = w, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        _vLine = new Line { Stroke = crossBrush, StrokeThickness = 1, Y1 = 0, Y2 = h, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        _px.Children.Add(_hLine);
        _px.Children.Add(_vLine);

        _border = new Rectangle { Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        _px.Children.Add(_border);

        _root.Children.Add(new Viewbox { Stretch = Stretch.Fill, Child = _px });
        _root.Children.Add(_ui);

        // Size pill
        _sizeText = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI") };
        _sizePill = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 4),
            Child = _sizeText,
            Visibility = Visibility.Collapsed,
        };
        _ui.Children.Add(_sizePill);

        // Magnifier
        _magBrush = new ImageBrush(bitmap) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
        var magView = new Rectangle { Width = MagSize, Height = MagSize, RadiusX = 8, RadiusY = 8, Fill = _magBrush };
        RenderOptions.SetBitmapScalingMode(magView, BitmapScalingMode.NearestNeighbor);
        double cell = MagSize / MagPixels;
        var center = new Rectangle
        {
            Width = cell + 2,
            Height = cell + 2,
            Stroke = Brushes.White,
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var magGrid = new Grid { Width = MagSize, Height = MagSize };
        magGrid.Children.Add(magView);
        magGrid.Children.Add(new Rectangle { Width = MagSize, Height = 1, Fill = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center });
        magGrid.Children.Add(new Rectangle { Width = 1, Height = MagSize, Fill = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Center });
        magGrid.Children.Add(center);

        _magCoords = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0xD1, 0xD6)), FontSize = 11, FontFamily = Mono };
        _magSwatch = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255)), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        _magHex = new TextBlock { Foreground = Brushes.White, FontSize = 11, FontFamily = Mono };
        var hexRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        hexRow.Children.Add(_magSwatch);
        hexRow.Children.Add(_magHex);
        var info = new Grid { Margin = new Thickness(5, 5, 5, 2), Width = MagSize - 10 };
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        info.Children.Add(_magCoords);
        Grid.SetColumn(hexRow, 1);
        info.Children.Add(hexRow);

        var magStack = new StackPanel();
        magStack.Children.Add(magGrid);
        magStack.Children.Add(info);
        _magnifier = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x1C, 0x1C, 0x1E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(3),
            Child = magStack,
            Visibility = Visibility.Collapsed,
        };
        _ui.Children.Add(_magnifier);

        Content = _root;

        SourceInitialized += (_, _) => PlaceOnMonitor();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(PlaceOnMonitor);
        Loaded += OnLoaded;
        ContentRendered += (_, _) =>
        {
            if (!_primary) return;
            FirstFrameMs = CaptureSession.Clock.ElapsedMilliseconds;
            Log.Write($"capture: first overlay frame {FirstFrameMs} ms after hotkey");
        };
        MouseLeftButtonDown += OnDown;
        MouseMove += OnMove;
        MouseLeftButtonUp += OnUp;
        MouseRightButtonDown += OnRightDown;
        LostMouseCapture += (_, _) => AbortDrag(); // e.g. Alt+Tab in the middle of a drag
        MouseLeave += (_, _) => { if (!_dragging) HideCursorChrome(); };
        KeyDown += OnKey;
    }

    private bool _warmup;

    /// <summary>An invisible, off-screen instance used once at startup to pre-JIT the overlay.</summary>
    internal static OverlayWindow CreateWarmup(MonitorInfo monitor, BitmapSource bitmap)
    {
        var w = new OverlayWindow(CaptureSession.Preview(), monitor, bitmap, new List<Int32Rect>(), primary: false)
        {
            _warmup = true,
            Topmost = false,
            Left = -32000,
            Top = -32000,
            Width = 64,
            Height = 64,
        };
        return w;
    }

    private void PlaceOnMonitor()
    {
        if (_warmup) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var b = Monitor.Bounds;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, b.X, b.Y, b.Width, b.Height, Native.SWP_NOACTIVATE);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        PlaceOnMonitor();
        if (!_primary) return;

        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.SetForegroundWindow(hwnd);
        Keyboard.Focus(this);
        // Windows may refuse the foreground switch. Esc / Enter still work then, through the keyboard hook.
        if (Native.GetForegroundWindow() != hwnd)
            Log.Write("capture: the overlay did not get keyboard focus");
        ShowHint();

        // Start in a meaningful state: show what is under the cursor right away.
        var p = Mouse.GetPosition(_px);
        if (p.X >= 0 && p.Y >= 0 && p.X < _px.Width && p.Y < _px.Height)
            UpdateHover(p);
    }

    private void ShowHint()
    {
        var text = new TextBlock
        {
            Text = "Húzással jelölj ki  ·  Kattints egy ablakra  ·  Enter: teljes képernyő  ·  Esc: mégse",
            Foreground = Brushes.White,
            FontSize = 13,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        };
        _hint = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16, 8, 16, 9),
            Child = text,
        };
        _hint.Loaded += (_, _) =>
        {
            Canvas.SetLeft(_hint, (_root.ActualWidth - _hint.ActualWidth) / 2);
            Canvas.SetTop(_hint, 28);
        };
        _ui.Children.Add(_hint);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(400)) { BeginTime = TimeSpan.FromSeconds(2.2) };
        _hint.BeginAnimation(OpacityProperty, fade);
    }

    // ---------- input ----------

    private Point ClampPx(Point p) =>
        new(Math.Clamp(p.X, 0, _px.Width - 1), Math.Clamp(p.Y, 0, _px.Height - 1));

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        _startPx = ClampPx(e.GetPosition(_px));
        _dragging = true;
        _moved = false;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        var p = ClampPx(e.GetPosition(_px));
        if (_dragging)
        {
            if (!_moved && (Math.Abs(p.X - _startPx.X) > 3 || Math.Abs(p.Y - _startPx.Y) > 3))
            {
                _moved = true;
                _hover = null;
            }
            if (_moved)
            {
                _selection = FromPoints(_startPx, p);
                ShowSelection(_selection, isWindow: false);
            }
            UpdateCrosshair(p, show: !_moved);
            UpdateMagnifier(p);
            return;
        }
        UpdateHover(p);
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();

        if (_moved && (_selection.Width < 2 || _selection.Height < 2))
        {
            // A drag along one line selects nothing. It is not a click either: do not grab the whole screen.
            ClearSelection();
            UpdateHover(ClampPx(e.GetPosition(_px)));
        }
        else if (_moved)
            _session.Finish(this, _selection);
        else if (_hover is { } win)
            _session.Finish(this, win, isWindow: true);
        else
            _session.Finish(this, FullRect);
        e.Handled = true;
    }

    private void OnRightDown(object sender, MouseButtonEventArgs e)
    {
        if (_dragging && _moved)
        {
            // Abort the current drag but stay in capture mode.
            ReleaseMouseCapture();
            AbortDrag();
            UpdateHover(ClampPx(e.GetPosition(_px)));
        }
        else
        {
            _session.Cancel();
        }
        e.Handled = true;
    }

    private void AbortDrag()
    {
        if (!_dragging) return;
        _dragging = _moved = false;
        ClearSelection();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        // Same rules as the keyboard hook: a key still held from before the capture (Enter in the tray menu)
        // and combinations such as Ctrl+Enter are not meant for the overlay.
        if (e.IsRepeat || (Keyboard.Modifiers & ~ModifierKeys.Shift) != 0) return;
        switch (e.Key)
        {
            case Key.Escape:
                _session.Cancel();
                e.Handled = true;
                break;
            case Key.Enter:
                _session.Finish(this, FullRect);
                e.Handled = true;
                break;
        }
    }

    private Int32Rect FullRect => new(0, 0, Bitmap.PixelWidth, Bitmap.PixelHeight);

    private static Int32Rect FromPoints(Point a, Point b)
    {
        int x1 = (int)Math.Floor(Math.Min(a.X, b.X)), y1 = (int)Math.Floor(Math.Min(a.Y, b.Y));
        int x2 = (int)Math.Floor(Math.Max(a.X, b.X)), y2 = (int)Math.Floor(Math.Max(a.Y, b.Y));
        return new Int32Rect(x1, y1, x2 - x1 + 1, y2 - y1 + 1);
    }

    // ---------- visuals ----------

    private void UpdateHover(Point p)
    {
        _hover = null;
        foreach (var r in _windows)
        {
            if (p.X >= r.X && p.Y >= r.Y && p.X < r.X + r.Width && p.Y < r.Y + r.Height)
            {
                _hover = r;
                break;
            }
        }
        if (_hover is { } win) ShowSelection(win, isWindow: true);
        else ClearSelection();
        UpdateCrosshair(p, show: true);
        UpdateMagnifier(p);
    }

    private void ShowSelection(Int32Rect r, bool isWindow)
    {
        _hole.Rect = new Rect(r.X, r.Y, r.Width, r.Height);
        double t = isWindow ? Math.Max(2, Math.Round(2 * Monitor.Scale)) : 1;
        _border.StrokeThickness = t;
        _border.Stroke = isWindow ? (Brush)new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)) : Brushes.White;
        Canvas.SetLeft(_border, r.X - t);
        Canvas.SetTop(_border, r.Y - t);
        _border.Width = r.Width + 2 * t;
        _border.Height = r.Height + 2 * t;
        _border.Visibility = Visibility.Visible;

        _sizeText.Text = $"{r.Width} × {r.Height}";
        _sizePill.Visibility = Visibility.Visible;
        _sizePill.UpdateLayout();
        var tl = _px.TranslatePoint(new Point(r.X, r.Y), _ui);
        var br = _px.TranslatePoint(new Point(r.X + r.Width, r.Y + r.Height), _ui);
        double x = Math.Clamp(tl.X, 6, Math.Max(6, _root.ActualWidth - _sizePill.ActualWidth - 6));
        double y = br.Y + 8;
        if (y + _sizePill.ActualHeight > _root.ActualHeight - 6)
            y = tl.Y - _sizePill.ActualHeight - 8;
        if (y < 6) y = tl.Y + 8; // full-height selection: put it inside
        Canvas.SetLeft(_sizePill, x);
        Canvas.SetTop(_sizePill, y);
    }

    private void ClearSelection()
    {
        _hole.Rect = Rect.Empty;
        _border.Visibility = Visibility.Collapsed;
        _sizePill.Visibility = Visibility.Collapsed;
    }

    private void UpdateCrosshair(Point p, bool show)
    {
        if (!show)
        {
            _hLine.Visibility = _vLine.Visibility = Visibility.Collapsed;
            return;
        }
        double x = Math.Floor(p.X) + 0.5, y = Math.Floor(p.Y) + 0.5;
        _hLine.Y1 = _hLine.Y2 = y;
        _vLine.X1 = _vLine.X2 = x;
        _hLine.Visibility = _vLine.Visibility = Visibility.Visible;
    }

    private void UpdateMagnifier(Point p)
    {
        int px = (int)p.X, py = (int)p.Y;
        _magBrush.Viewbox = new Rect(px - MagPixels / 2, py - MagPixels / 2, MagPixels, MagPixels);

        Bitmap.CopyPixels(new Int32Rect(px, py, 1, 1), _pixel, 4, 0);
        var c = Color.FromRgb(_pixel[2], _pixel[1], _pixel[0]);
        _magSwatch.Background = new SolidColorBrush(c);
        _magHex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _magCoords.Text = $"{px}, {py}";

        _magnifier.Visibility = Visibility.Visible;
        _magnifier.UpdateLayout();
        var d = _px.TranslatePoint(p, _ui);
        double mw = _magnifier.ActualWidth, mh = _magnifier.ActualHeight;
        double x = d.X + 22, y = d.Y + 22;
        if (x + mw > _root.ActualWidth - 4) x = d.X - 22 - mw;
        if (y + mh > _root.ActualHeight - 4) y = d.Y - 22 - mh;
        Canvas.SetLeft(_magnifier, x);
        Canvas.SetTop(_magnifier, y);
    }

    internal void SimulateSelection(Int32Rect selection, Point cursorPx)
    {
        ShowSelection(selection, isWindow: false);
        UpdateCrosshair(cursorPx, show: false);
        UpdateMagnifier(cursorPx);
    }

    private void HideCursorChrome()
    {
        _hLine.Visibility = _vLine.Visibility = Visibility.Collapsed;
        _magnifier.Visibility = Visibility.Collapsed;
        _hover = null;
        ClearSelection();
    }
}
