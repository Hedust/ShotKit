using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>A display in physical pixels (the process is PerMonitorV2 aware).</summary>
internal sealed class MonitorInfo
{
    public required IntPtr Handle { get; init; }
    public required Int32Rect Bounds { get; init; }
    public required Int32Rect WorkArea { get; init; }
    public required double Scale { get; init; }
    public bool IsPrimary { get; init; }

    public bool Contains(int x, int y) =>
        x >= Bounds.X && y >= Bounds.Y && x < Bounds.X + Bounds.Width && y < Bounds.Y + Bounds.Height;
}

/// <summary>A visible top-level window: frame bounds in physical pixels (without the DWM shadow).</summary>
internal sealed record WindowInfo(IntPtr Handle, Int32Rect Bounds, bool Maximized, string ClassName);

internal static class ScreenCapture
{
    public static List<MonitorInfo> GetMonitors()
    {
        var list = new List<MonitorInfo>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (!Native.GetMonitorInfo(h, ref info)) return true;
            double scale = 1.0;
            if (Native.GetDpiForMonitor(h, 0, out uint dx, out _) == 0 && dx > 0) scale = dx / 96.0;
            list.Add(new MonitorInfo
            {
                Handle = h,
                Bounds = ToRect(info.rcMonitor),
                WorkArea = ToRect(info.rcWork),
                Scale = scale,
                IsPrimary = (info.dwFlags & 1) != 0,
            });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static MonitorInfo MonitorAtCursor(List<MonitorInfo> monitors)
    {
        Native.GetCursorPos(out var p);
        foreach (var m in monitors)
            if (m.Contains(p.X, p.Y)) return m;
        return monitors.Find(m => m.IsPrimary) ?? monitors[0];
    }

    /// <summary>One BitBlt of the whole virtual desktop; every monitor is cropped from it.</summary>
    public static (BitmapSource Bitmap, Int32Rect Virtual) CaptureVirtualScreen()
    {
        var v = VirtualScreen;
        return (CaptureRect(v), v);
    }

    public static Int32Rect VirtualScreen => new(
        Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
        Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN), Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

    /// <summary>BitBlt of one screen rectangle (virtual-screen pixels).</summary>
    public static BitmapSource CaptureRect(Int32Rect r)
    {
        int x = r.X, y = r.Y, w = r.Width, h = r.Height;

        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        IntPtr memDc = Native.CreateCompatibleDC(screenDc);
        IntPtr hbmp = Native.CreateCompatibleBitmap(screenDc, w, h);
        IntPtr old = Native.SelectObject(memDc, hbmp);
        try
        {
            Native.BitBlt(memDc, 0, 0, w, h, screenDc, x, y, Native.SRCCOPY | Native.CAPTUREBLT);
            Native.SelectObject(memDc, old);
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            Native.DeleteObject(hbmp);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>Copies a region into a standalone bitmap so the big desktop capture can be released.</summary>
    public static BitmapSource Crop(BitmapSource source, Int32Rect rect)
    {
        var fmt = source.Format;
        int stride = (rect.Width * fmt.BitsPerPixel + 7) / 8;
        var pixels = new byte[stride * rect.Height];
        source.CopyPixels(rect, pixels, stride, 0);
        // Screen captures are opaque; Bgr32 keeps clipboard consumers happy.
        var bmp = BitmapSource.Create(rect.Width, rect.Height, 96, 96, fmt, null, pixels, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Visible top-level windows in z-order (topmost first), physical pixels.</summary>
    public static List<WindowInfo> GetWindows()
    {
        var result = new List<WindowInfo>();
        uint self = (uint)Environment.ProcessId;
        var cls = new StringBuilder(64);
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (pid == self) return true;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;

            cls.Clear();
            Native.GetClassName(h, cls, cls.Capacity);
            string c = cls.ToString();
            if (c is "Progman" or "WorkerW") return true; // the desktop itself: clicking it means "whole monitor"

            Native.RECT r;
            if (Native.DwmGetWindowAttribute(h, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out r, System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) != 0)
                Native.GetWindowRect(h, out r);
            if (r.Width < 40 || r.Height < 24) return true;
            result.Add(new WindowInfo(h, ToRect(r), Native.IsZoomed(h), c));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static Int32Rect ToRect(Native.RECT r) => new(r.Left, r.Top, r.Width, r.Height);

    public static Int32Rect? Intersect(Int32Rect a, Int32Rect b)
    {
        int x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
        int x2 = Math.Min(a.X + a.Width, b.X + b.Width), y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        if (x2 <= x1 || y2 <= y1) return null;
        return new Int32Rect(x1, y1, x2 - x1, y2 - y1);
    }
}

internal static class Log
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1 << 20;

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Storage.DefaultRoot);
                string path = System.IO.Path.Combine(Storage.DefaultRoot, "shotkit.log");
                // The log only matters for recent problems: past 1 MB it becomes the single old file.
                if (new System.IO.FileInfo(path) is { Exists: true, Length: > MaxBytes })
                    System.IO.File.Move(path, System.IO.Path.Combine(Storage.DefaultRoot, "shotkit.old.log"), overwrite: true);
                System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never break a capture.
        }
        Debug.WriteLine(message);
    }
}
