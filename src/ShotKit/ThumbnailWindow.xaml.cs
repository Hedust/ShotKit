using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ShotKit;

/// <summary>
/// Quick-access preview in the corner after a capture: already on the clipboard,
/// hover for actions, click to annotate, drag out as a file. Never steals focus.
/// </summary>
public partial class ThumbnailWindow : Window
{
    private const double MaxWidthDip = 244, MaxHeightDip = 190, MinSideDip = 72;
    private static TimeSpan Linger => TimeSpan.FromSeconds(Math.Clamp(Settings.Current.ThumbnailSeconds, 2, 60));

    private readonly CaptureRecord _record;
    internal MonitorInfo Monitor { get; }
    private readonly DispatcherTimer _timer;
    private Point? _pressAt;
    private bool _closing;

    internal int HeightPx { get; private set; }

    internal ThumbnailWindow(CaptureRecord record, MonitorInfo monitor)
    {
        InitializeComponent();
        _record = record;
        Monitor = monitor;

        var bmp = record.LoadBitmap();
        Img.ImageSource = bmp;
        double aspect = bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight);
        double w = MaxWidthDip, h = w / aspect;
        if (h > MaxHeightDip) { h = MaxHeightDip; w = Math.Max(MinSideDip * 1.6, h * aspect); }
        if (h < MinSideDip) h = MinSideDip;
        ImageHost.Width = w;
        ImageHost.Height = h;

        _timer = new DispatcherTimer { Interval = Linger };
        _timer.Tick += (_, _) => Dismiss();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
            // The preview of the last capture must not end up in the next one.
            Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        };

        Root.MouseEnter += (_, _) => { _timer.Stop(); Fade(HoverLayer, 1, 120); };
        Root.MouseLeave += (_, _) => { Fade(HoverLayer, 0, 160); _pressAt = null; RestartTimer(TimeSpan.FromSeconds(3)); };
        Root.PreviewMouseLeftButtonDown += (_, e) =>
            _pressAt = IsInsideButton(e.OriginalSource as DependencyObject) ? null : e.GetPosition(this);
        Root.MouseMove += OnMouseMove;
        Root.MouseLeftButtonUp += (_, _) =>
        {
            if (_pressAt != null) OpenEditor();
            _pressAt = null;
        };

        CopyBtn.Click += (_, _) =>
        {
            ShowToast(ClipboardService.CopyImage(_record.LoadEditedOrRaw()) ? "Másolva" : "Foglalt a vágólap");
        };
        SaveBtn.Click += (_, _) => SaveAs();
        RedactCopyBtn.Click += (_, _) => RedactAndCopy();
        EditBtn.Click += (_, _) => OpenEditor();
        PinBtn.Click += (_, _) =>
        {
            PinWindow.Open(_record.LoadEditedOrRaw());
            Dismiss();
        };
        CloseBtn.Click += (_, _) => Dismiss();
    }

    private List<Finding> _findings = new();

    /// <summary>Called when background detection finishes with hits.</summary>
    internal void ShowFindings(List<Finding> findings)
    {
        if (_closing || findings.Count == 0) return;
        _findings = findings;
        BadgeText.Text = $"⚠ {findings.Count} lehetséges titok";
        Badge.Visibility = Visibility.Visible;
        SaveBtn.Visibility = Visibility.Collapsed;
        RedactCopyBtn.Visibility = Visibility.Visible;
        HintText.Visibility = Visibility.Collapsed;
        // Give the user time to react to the warning.
        if (!Root.IsMouseOver) RestartTimer(TimeSpan.FromSeconds(20));
    }

    private void RedactAndCopy()
    {
        var items = new List<Annotation>();
        var boxes = new List<Rect>();
        foreach (var f in _findings)
        {
            items.Add(new RedactAnnotation { R = f.Box });
            boxes.Add(f.Box);
        }
        _record.Redactions = boxes; // the editor starts from the raw capture and must keep these
        var bmp = AnnotationSurface.Export(_record.LoadBitmap(), items, null);
        bool copied = ClipboardService.CopyImage(bmp);
        _record.Edited = bmp;
        string path = _record.EditedPath;
        System.Threading.Tasks.Task.Run(() =>
        {
            try { Storage.WritePng(bmp, path); }
            catch (Exception ex) { Log.Write("redacted save failed: " + ex.Message); }
        });
        Img.ImageSource = bmp;
        BadgeText.Text = "✓ kitakarva";
        Badge.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x30, 0xD1, 0x58));
        RedactCopyBtn.Visibility = Visibility.Collapsed;
        SaveBtn.Visibility = Visibility.Visible;
        // On failure the clipboard still holds the uncovered capture: never claim otherwise.
        ShowToast(copied ? "Kitakarva · másolva" : "Kitakarva, de NEM másolva");
    }

    internal void ShowToast(string text)
    {
        ToastText.Text = text;
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1100))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
        Toast.BeginAnimation(OpacityProperty, a);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_pressAt is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - start.X) < 6 && Math.Abs(p.Y - start.Y) < 6) return;
        _pressAt = null;

        // Drag the capture out as a real file (chat apps, mail, Explorer...).
        string file = Storage.ShareCopy(_record);
        var data = new DataObject(DataFormats.FileDrop, new[] { file });
        data.SetImage(_record.LoadEditedOrRaw());
        Opacity = 0.5;
        var result = DragDrop.DoDragDrop(Root, data, DragDropEffects.Copy | DragDropEffects.Move);
        Opacity = 1;
        if (result != DragDropEffects.None) Dismiss();
    }

    private void SaveAs()
    {
        _timer.Stop();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = _record.FriendlyName,
            Filter = "PNG kép|*.png",
            DefaultExt = ".png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                Storage.WritePng(_record.LoadEditedOrRaw(), dlg.FileName);
                ShowToast("Mentve");
            }
            catch (Exception ex)
            {
                Log.Write("save as failed: " + ex.Message);
                MessageBox.Show($"Nem sikerült ide menteni:\n{dlg.FileName}\n\n{ex.Message}", "Mentés", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        RestartTimer(TimeSpan.FromSeconds(3));
    }

    private void OpenEditor()
    {
        EditorWindow.Open(_record);
        Dismiss();
    }

    private void RestartTimer(TimeSpan interval)
    {
        if (_closing) return;
        _timer.Stop();
        _timer.Interval = interval;
        _timer.Start();
    }

    // ---------- lifecycle & placement ----------

    internal void Present()
    {
        Opacity = 0;
        Show();
        HeightPx = MeasurePhysicalHeight();
        Slide.X = -40;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        Slide.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
            new DoubleAnimation(-40, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        RestartTimer(Linger);
    }

    private int MeasurePhysicalHeight()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        // Move onto the target monitor first so WPF applies that monitor's DPI before we measure.
        Native.SetWindowPos(hwnd, IntPtr.Zero, Monitor.WorkArea.X, Monitor.WorkArea.Y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        UpdateLayout();
        Native.GetWindowRect(hwnd, out var r);
        return r.Height;
    }

    /// <summary>Bottom-left of the work area; <paramref name="offsetPx"/> stacks older thumbnails upward.</summary>
    internal void PlaceAt(int offsetPx)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.GetWindowRect(hwnd, out var r);
        var wa = Monitor.WorkArea;
        int x = wa.X; // bottom-left: Windows toasts own the bottom-right corner
        int y = wa.Y + wa.Height - r.Height - offsetPx;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        Log.Write($"thumbnail at {x},{y} size {r.Width}x{r.Height}");
    }

    internal void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _timer.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        fade.Completed += (_, _) => Close();
        Slide.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
            new DoubleAnimation(-40, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        BeginAnimation(OpacityProperty, fade);
    }

    private static bool IsInsideButton(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is System.Windows.Controls.Primitives.ButtonBase) return true;
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private static void Fade(UIElement el, double to, int ms) =>
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));
}

/// <summary>Stacks thumbnails in the corner of the monitor where each capture was taken.</summary>
internal static class ThumbnailManager
{
    private const int MaxVisible = 4;
    private static readonly List<ThumbnailWindow> Open = new();

    public static ThumbnailWindow Show(CaptureRecord record, MonitorInfo monitor)
    {
        var w = new ThumbnailWindow(record, monitor);
        w.Closed += (_, _) => { Open.Remove(w); Relayout(); };
        Open.Insert(0, w);
        // Dismiss only starts the fade; the window leaves Open when it has closed, so never wait for that here.
        for (int i = MaxVisible; i < Open.Count; i++) Open[i].Dismiss();
        w.Present();
        Relayout();
        return w;
    }

    private static void Relayout()
    {
        var offsets = new Dictionary<IntPtr, int>();
        foreach (var w in Open)
        {
            offsets.TryGetValue(w.Monitor.Handle, out int offset);
            w.PlaceAt(offset);
            // Each window carries an 18 DIP transparent margin for its shadow; overlap it so cards sit ~8 DIP apart.
            offsets[w.Monitor.Handle] = offset + w.HeightPx - (int)Math.Round(28 * w.Monitor.Scale);
        }
    }
}
