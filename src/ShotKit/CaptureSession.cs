using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ShotKit;

internal sealed record CaptureResult(BitmapSource Bitmap, MonitorInfo Monitor);

/// <summary>Freezes every monitor, shows one overlay per monitor, and returns the chosen region.</summary>
internal sealed class CaptureSession
{
    private static CaptureSession? _active;
    private readonly List<OverlayWindow> _overlays = new();
    private readonly Action<CaptureResult?> _done;
    private bool _finished;

    private CaptureSession(Action<CaptureResult?> done) => _done = done;

    public static bool IsActive => _active != null;

    /// <summary>A detached session for rendering an overlay in the dev harness.</summary>
    internal static CaptureSession Preview() => new(_ => { });

    internal static CaptureSession? Active => _active;
    internal static Stopwatch Clock { get; } = new();
    internal OverlayWindow? PrimaryOverlay => _overlays.Find(o => o.IsPrimary);

    /// <summary>Self-test hook: completes the session as if the user dragged <paramref name="region"/>.</summary>
    internal void FinishForTest(Int32Rect region)
    {
        var o = PrimaryOverlay ?? _overlays[0];
        Finish(o, ScreenCapture.Intersect(region, new Int32Rect(0, 0, o.Bitmap.PixelWidth, o.Bitmap.PixelHeight)) ?? region);
    }

    public static void Start(Action<CaptureResult?> done)
    {
        if (_active != null) return;
        var sw = Stopwatch.StartNew();
        Clock.Restart();

        var monitors = ScreenCapture.GetMonitors();
        var (desktop, virt) = ScreenCapture.CaptureVirtualScreen();
        long blitMs = sw.ElapsedMilliseconds;
        var windows = ScreenCapture.GetWindowRects();
        var cursorMonitor = ScreenCapture.MonitorAtCursor(monitors);

        var session = new CaptureSession(done);
        _active = session;
        var desktopRect = new Int32Rect(0, 0, desktop.PixelWidth, desktop.PixelHeight);

        foreach (var m in monitors)
        {
            var local = ScreenCapture.Intersect(
                new Int32Rect(m.Bounds.X - virt.X, m.Bounds.Y - virt.Y, m.Bounds.Width, m.Bounds.Height), desktopRect);
            if (local == null) continue;

            var frozen = new CroppedBitmap(desktop, local.Value);
            frozen.Freeze();

            var winRects = windows
                .Select(w => ScreenCapture.Intersect(w, m.Bounds))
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
        Log.Write($"capture: blit {blitMs} ms, overlays visible {sw.ElapsedMilliseconds} ms, {monitors.Count} monitor(s)");
    }

    public void Finish(OverlayWindow source, Int32Rect regionPx)
    {
        if (_finished) return;
        _finished = true;
        var bitmap = ScreenCapture.Crop(source.Bitmap, regionPx);
        CloseAll();
        _done(new CaptureResult(bitmap, source.Monitor));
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
