using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>The app icon is drawn in code: a blue squircle with white viewfinder corners.</summary>
internal static class AppIcon
{
    private static ImageSource? _image;

    public static ImageSource ImageSource => _image ??= CreateImageSource(64);

    public static Icon CreateTrayIcon(int size)
    {
        using var bmp = Draw(size);
        IntPtr h = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(h);
            return (Icon)tmp.Clone();
        }
        finally
        {
            Native.DestroyIcon(h);
        }
    }

    private static ImageSource CreateImageSource(int size)
    {
        // LockBits keeps the alpha channel (GetHbitmap would flatten it onto black).
        using var bmp = Draw(size);
        var data = bmp.LockBits(new Rectangle(0, 0, size, size), System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var src = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, data.Scan0, data.Stride * size, data.Stride);
            src.Freeze();
            return src;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(System.Drawing.Color.Transparent);

        float s = size;
        float pad = s * 0.04f, r = s * 0.26f;
        var rect = new RectangleF(pad, pad, s - 2 * pad, s - 2 * pad);
        using (var path = RoundedRect(rect, r))
        using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(rect, System.Drawing.Color.FromArgb(0x3D, 0xA0, 0xFF), System.Drawing.Color.FromArgb(0x00, 0x66, 0xE0), 90f))
            g.FillPath(brush, path);

        float w = Math.Max(1.6f, s * 0.085f);
        using var pen = new System.Drawing.Pen(System.Drawing.Color.White, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float a = s * 0.27f, b = s * 0.73f, len = s * 0.17f;
        g.DrawLines(pen, new[] { new PointF(a, a + len), new PointF(a, a), new PointF(a + len, a) });
        g.DrawLines(pen, new[] { new PointF(b - len, a), new PointF(b, a), new PointF(b, a + len) });
        g.DrawLines(pen, new[] { new PointF(a, b - len), new PointF(a, b), new PointF(a + len, b) });
        g.DrawLines(pen, new[] { new PointF(b - len, b), new PointF(b, b), new PointF(b, b - len) });
        using var dot = new SolidBrush(System.Drawing.Color.White);
        float d = s * 0.12f;
        g.FillEllipse(dot, s / 2 - d / 2, s / 2 - d / 2, d, d);
        return bmp;
    }

    /// <summary>Writes a multi-size .ico (PNG-compressed entries), used as the exe icon.</summary>
    public static void WriteIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var images = new System.Collections.Generic.List<byte[]>();
        foreach (int s in sizes)
        {
            using var bmp = Draw(s);
            using var ms = new System.IO.MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            images.Add(ms.ToArray());
        }
        using var fs = System.IO.File.Create(path);
        using var w = new System.IO.BinaryWriter(fs);
        w.Write((short)0);
        w.Write((short)1);
        w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(images[i].Length);
            w.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
