using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>"Szép háttér": puts the capture on a gradient with rounded corners and a soft shadow.</summary>
internal static class Beauty
{
    public sealed record Preset(string Name, Color From, Color To);

    public static readonly Preset[] Presets =
    {
        new("Óceán", Color.FromRgb(0x4F, 0x7C, 0xFF), Color.FromRgb(0xA3, 0x5B, 0xFF)),
        new("Naplemente", Color.FromRgb(0xFF, 0x6A, 0x55), Color.FromRgb(0xFF, 0xC0, 0x6B)),
        new("Menta", Color.FromRgb(0x2B, 0xD9, 0xA0), Color.FromRgb(0x3A, 0xA8, 0xF5)),
        new("Grafit", Color.FromRgb(0x4A, 0x4E, 0x58), Color.FromRgb(0x1C, 0x1D, 0x21)),
    };

    public static int Padding(int w, int h) => (int)Math.Round(Math.Max(w, h) * 0.06) + 24;

    public static double Radius(int w, int h) => Math.Clamp(Math.Min(w, h) * 0.02, 8, 18);

    public static Brush Background(Preset p)
    {
        var b = new LinearGradientBrush(p.From, p.To, new Point(0, 0), new Point(1, 1));
        b.Freeze();
        return b;
    }

    public static BitmapSource Apply(BitmapSource image, Preset preset)
    {
        int w = image.PixelWidth, h = image.PixelHeight, pad = Padding(w, h);
        int W = w + 2 * pad, H = h + 2 * pad;
        double r = Radius(w, h);
        var rect = new Rect(pad, pad, w, h);

        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Background(preset), null, new Rect(0, 0, W, H));

            // Soft shadow from stacked translucent rounded rects (no blur effect needed, renders anywhere).
            var shade = new SolidColorBrush(Color.FromArgb(9, 0, 0, 0));
            shade.Freeze();
            for (int i = 14; i >= 1; i--)
            {
                var s = rect;
                s.Offset(0, i * 0.9);
                s.Inflate(i * 1.5, i * 1.5);
                dc.DrawRoundedRectangle(shade, null, s, r + i * 1.5, r + i * 1.5);
            }

            dc.PushClip(new RectangleGeometry(rect, r, r));
            dc.DrawImage(image, rect);
            dc.Pop();
            var edge = new Pen(new SolidColorBrush(Color.FromArgb(0x38, 255, 255, 255)), 1);
            edge.Freeze();
            dc.DrawRoundedRectangle(null, edge, rect, r, r);
        }
        var rtb = new RenderTargetBitmap(W, H, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        rtb.Freeze();
        return rtb;
    }
}
