using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <param name="ScreenRect">The captured screen area in virtual-screen pixels.</param>
/// <param name="Offset">Where <paramref name="ScreenRect"/>'s top-left sits in <paramref name="Bitmap"/> (window shadow padding).</param>
/// <param name="UiaFindings">App text read through UI Automation when the screen was frozen (screen coordinates).</param>
internal sealed record CaptureResult(BitmapSource Bitmap, MonitorInfo Monitor, Int32Rect ScreenRect, Vector Offset = default,
    System.Threading.Tasks.Task<List<Finding>>? UiaFindings = null);

/// <summary>Freezes every monitor, shows one overlay per monitor, and returns the chosen region.</summary>
internal sealed class CaptureSession
{
    private static volatile CaptureSession? _active; // also read by the keyboard hook thread
    private readonly List<OverlayWindow> _overlays = new();
    private readonly Action<CaptureResult?> _done;
    private List<WindowInfo> _windows = new();
    private System.Threading.Tasks.Task<List<Finding>>? _uia;
    private bool _remember = true;
    private bool _finished;

    private CaptureSession(Action<CaptureResult?> done) => _done = done;

    public static bool IsActive => _active != null;

    /// <summary>A detached session for rendering an overlay in the dev harness.</summary>
    internal static CaptureSession Preview() => new(_ => { });

    internal static CaptureSession? Active => _active;
    internal static Stopwatch Clock { get; } = new();

    /// <summary>Stopwatch timestamp of the PrtScn key-down seen by the keyboard hook (0 = not from the hook).</summary>
    internal static long PressedAt;
    internal OverlayWindow? PrimaryOverlay => _overlays.Find(o => o.IsPrimary);

    /// <summary>Self-test hook: completes the session as if the user dragged <paramref name="region"/>.</summary>
    internal void FinishForTest(Int32Rect region)
    {
        var o = PrimaryOverlay ?? _overlays[0];
        Finish(o, ScreenCapture.Intersect(region, new Int32Rect(0, 0, o.Bitmap.PixelWidth, o.Bitmap.PixelHeight)) ?? region);
    }

    /// <param name="rememberArea">False for OCR text captures, so Ctrl+PrtScn keeps repeating the last screenshot.</param>
    public static void Start(Action<CaptureResult?> done, bool rememberArea = true)
    {
        if (_active != null) return;
        var sw = Stopwatch.StartNew();
        Clock.Restart();
        long faults = Native.PageFaults();
        long pressed = System.Threading.Interlocked.Exchange(ref PressedAt, 0);
        string keyDelay = pressed == 0 ? "" : $"key to start {Stopwatch.GetElapsedTime(pressed).TotalMilliseconds:0} ms, ";

        var monitors = ScreenCapture.GetMonitors();
        var (desktop, virt) = ScreenCapture.CaptureVirtualScreen();
        long blitMs = sw.ElapsedMilliseconds;
        var windows = ScreenCapture.GetWindows();
        var cursorMonitor = ScreenCapture.MonitorAtCursor(monitors);

        var session = new CaptureSession(done) { _windows = windows, _remember = rememberArea, _uia = UiaText.StartSnapshot(virt) };
        _active = session;
        var desktopRect = new Int32Rect(0, 0, desktop.PixelWidth, desktop.PixelHeight);

        try
        {
            foreach (var m in monitors)
            {
                var local = ScreenCapture.Intersect(
                    new Int32Rect(m.Bounds.X - virt.X, m.Bounds.Y - virt.Y, m.Bounds.Width, m.Bounds.Height), desktopRect);
                if (local == null) continue;

                var frozen = new CroppedBitmap(desktop, local.Value);
                frozen.Freeze();

                var winRects = windows
                    .Select(w => ScreenCapture.Intersect(w.Bounds, m.Bounds))
                    .Where(r => r != null)
                    .Select(r => new Int32Rect(r!.Value.X - m.Bounds.X, r.Value.Y - m.Bounds.Y, r.Value.Width, r.Value.Height))
                    .ToList();

                session._overlays.Add(new OverlayWindow(session, m, frozen, winRects, ReferenceEquals(m, cursorMonitor)));
            }

            if (session._overlays.Count == 0)
            {
                _active = null;
                done(null);
                return;
            }

            foreach (var o in session._overlays) o.Show();
        }
        catch (Exception ex)
        {
            // A session that stays "active" would block every later capture until the app restarts.
            Log.Write("capture: cannot show the overlay: " + ex);
            session._finished = true;
            session.CloseAll();
            done(null);
            return;
        }
        Log.Write($"capture: {keyDelay}blit {blitMs} ms, overlays visible {sw.ElapsedMilliseconds} ms, " +
                  $"{Native.PageFaults() - faults} page faults, {monitors.Count} monitor(s)");
    }

    public void Finish(OverlayWindow source, Int32Rect regionPx, bool isWindow = false)
    {
        if (_finished) return;
        _finished = true;
        var m = source.Monitor;
        var screen = new Int32Rect(m.Bounds.X + regionPx.X, m.Bounds.Y + regionPx.Y, regionPx.Width, regionPx.Height);
        CaptureResult? result = null;
        try
        {
            var window = isWindow ? _windows.Find(w => w.Bounds.Equals(screen)) : null;
            result = Build(ScreenCapture.Crop(source.Bitmap, regionPx), m, screen, window) with { UiaFindings = _uia };
        }
        catch (Exception ex)
        {
            Log.Write("capture: cannot build the image: " + ex);
        }
        finally
        {
            // Whatever happened, the full-screen overlays must go: Esc can no longer cancel a finished session.
            CloseAll();
        }
        if (result != null && _remember) Remember(screen, isWindow);
        _done(result);
    }

    /// <summary>Enter: the whole monitor the capture started on.</summary>
    internal void FinishFullScreen()
    {
        if (PrimaryOverlay is { } o) Finish(o, new Int32Rect(0, 0, o.Bitmap.PixelWidth, o.Bitmap.PixelHeight));
    }

    /// <summary>"Capture previous area": grabs the same screen rectangle again without an overlay.</summary>
    public static CaptureResult? CaptureArea(Int32Rect screen, bool wasWindow)
    {
        Clock.Restart();
        if (ScreenCapture.Intersect(screen, ScreenCapture.VirtualScreen) is not { } shown || shown.Width < 2 || shown.Height < 2)
            return null; // monitor layout changed
        var bitmap = ScreenCapture.CaptureRect(shown);
        var uia = UiaText.StartSnapshot(shown);
        var monitors = ScreenCapture.GetMonitors();
        int cx = shown.X + shown.Width / 2, cy = shown.Y + shown.Height / 2;
        var monitor = monitors.Find(mo => mo.Contains(cx, cy)) ?? monitors.Find(mo => mo.IsPrimary) ?? monitors[0];
        // Same window still there with the same frame? Decorate it again so before/after shots match.
        var window = wasWindow ? ScreenCapture.GetWindows().Find(w => w.Bounds.Equals(shown)) : null;
        return Build(bitmap, monitor, shown, window) with { UiaFindings = uia };
    }

    private static CaptureResult Build(BitmapSource bitmap, MonitorInfo monitor, Int32Rect screen, WindowInfo? window)
    {
        if (window != null && Settings.Current.WindowShadow && WindowShot.CanDecorate(window, monitor))
        {
            var decorated = WindowShot.Decorate(bitmap, monitor.Scale, out var offset);
            return new CaptureResult(decorated, monitor, screen, offset);
        }
        return new CaptureResult(bitmap, monitor, screen);
    }

    private static void Remember(Int32Rect screen, bool isWindow)
    {
        var s = Settings.Current;
        s.LastArea = new[] { screen.X, screen.Y, screen.Width, screen.Height };
        s.LastAreaWasWindow = isWindow;
        System.Threading.Tasks.Task.Run(s.Save); // keep disk I/O off the capture path
    }

    public void Cancel()
    {
        if (_finished) return;
        _finished = true;
        CloseAll();
        _done(null);
    }

    private void CloseAll()
    {
        _active = null;
        foreach (var o in _overlays) o.Close();
        _overlays.Clear();
    }
}
