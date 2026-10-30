using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>
/// CleanShot-style window capture: the window's own rounded corners become transparent and a soft
/// shadow is added on a transparent canvas, so the PNG sits nicely on any background.
/// </summary>
internal static class WindowShot
{
    private static readonly bool RoundedCorners = Environment.OSVersion.Version.Build >= 22000; // Windows 11

    /// <summary>Only whole, floating windows get the treatment; maximized or cut-off ones stay plain.</summary>
    public static bool CanDecorate(WindowInfo window, MonitorInfo monitor)
    {
        var b = window.Bounds;
        if (window.Maximized) return false;
        if (b.X == monitor.Bounds.X && b.Y == monitor.Bounds.Y && b.Width == monitor.Bounds.Width && b.Height == monitor.Bounds.Height)
            return false; // full-screen app
        return ScreenCapture.Intersect(b, monitor.Bounds) is { } visible && visible.Equals(b);
    }

    /// <summary>Returns the decorated image and where the window's top-left pixel landed in it.</summary>
    public static BitmapSource Decorate(BitmapSource window, double scale, out Vector offset)
    {
        int w = window.PixelWidth, h = window.PixelHeight;
        double radius = RoundedCorners ? Math.Round(8 * scale) : 0;
        double blur = Math.Round(34 * scale), drop = Math.Round(12 * scale);
        int pad = (int)Math.Ceiling(blur + drop);
        var body = new Rect(pad, pad, w, h);

        // The blur is the expensive part, and a blurred shape loses nothing at quarter resolution.
        const double q = 0.25;
        int fullW = w + 2 * pad, fullH = h + 2 * pad;
        var shadow = new DrawingVisual { Effect = new BlurEffect { Radius = blur * q, KernelType = KernelType.Gaussian } };
        using (var dc = shadow.RenderOpen())
        {
            var r = body;
            r.Offset(0, drop);
            r.Inflate(-scale * 2, -scale * 2);
            dc.PushTransform(new ScaleTransform(q, q));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), null, r, radius + 4, radius + 4);
            dc.Pop();
        }
        var small = new RenderTargetBitmap((int)Math.Ceiling(fullW * q), (int)Math.Ceiling(fullH * q), 96, 96, PixelFormats.Pbgra32);
        small.Render(shadow);
        small.Freeze();

        var content = new DrawingVisual();
        using (var dc = content.RenderOpen())
        {
            dc.DrawImage(small, new Rect(0, 0, small.PixelWidth / q, small.PixelHeight / q));
            dc.PushClip(new RectangleGeometry(body, radius, radius));
            dc.DrawImage(window, body);
            dc.Pop();
            // Hairline edge like DWM draws, so light windows do not melt into light backgrounds.
            var edge = new Pen(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)), Math.Max(1, scale));
            var e = body;
            e.Inflate(-edge.Thickness / 2, -edge.Thickness / 2);
            dc.DrawRoundedRectangle(null, edge, e, Math.Max(0, radius - edge.Thickness / 2), Math.Max(0, radius - edge.Thickness / 2));
        }

        var rtb = new RenderTargetBitmap(fullW, fullH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(content);
        rtb.Freeze();
        offset = new Vector(pad, pad);
        return rtb;
    }
}
