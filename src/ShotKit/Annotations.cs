using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

internal enum Tool { Select, Arrow, Shape, Highlight, Step, Text, Redact, Pixelate, Crop }

internal enum ShapeKind { Rectangle, Rounded, Ellipse, Triangle, Line }

/// <summary>Everything an annotation needs to draw itself. Coordinates are image pixels.</summary>
internal sealed class RenderContext
{
    public required BitmapSource Source { get; init; }
}

internal abstract class Annotation
{
    public Color Color { get; set; }
    /// <summary>Stroke thickness in image pixels.</summary>
    public double Size { get; set; }

    public abstract Rect Bounds { get; }
    public abstract void Move(Vector delta);
    public abstract void Render(DrawingContext dc, RenderContext rc);
    public virtual bool HitTest(Point p) => Inflate(Bounds, Math.Max(6, Size)).Contains(p);
    public Annotation Clone() => (Annotation)MemberwiseClone();

    protected static Rect Inflate(Rect r, double by)
    {
        r.Inflate(by, by);
        return r;
    }

    protected Brush ShadowBrush { get; } = Freeze(new SolidColorBrush(Color.FromArgb(0x50, 0, 0, 0)));
    protected Vector ShadowOffset => new(0, Math.Max(1, Size * 0.35));

    protected static T Freeze<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    protected SolidColorBrush Fill(byte? alpha = null) =>
        Freeze(new SolidColorBrush(alpha is { } a ? Color.FromArgb(a, Color.R, Color.G, Color.B) : Color));

    protected static Rect Normalize(Point a, Point b) => new(a, b);
}

internal sealed class ArrowAnnotation : Annotation
{
    public Point Start { get; set; }
    public Point End { get; set; }

    public override Rect Bounds => Normalize(Start, End);
    public override void Move(Vector d) { Start += d; End += d; }

    public override bool HitTest(Point p)
    {
        var ab = End - Start;
        double len2 = ab.LengthSquared;
        double t = len2 < 1e-6 ? 0 : Math.Clamp(Vector.Multiply(p - Start, ab) / len2, 0, 1);
        return (p - (Start + ab * t)).Length <= Size * 1.5 + 6;
    }

    public override void Render(DrawingContext dc, RenderContext rc)
    {
        var geo = BuildGeometry();
        if (geo == null) return;
        dc.PushTransform(new TranslateTransform(ShadowOffset.X, ShadowOffset.Y));
        dc.DrawGeometry(ShadowBrush, null, geo);
        dc.Pop();
        dc.DrawGeometry(Fill(), null, geo);
    }

    /// <summary>Tapered shaft + solid head, drawn as one filled shape (crisp, no pen joins).</summary>
    private Geometry? BuildGeometry()
    {
        var d = End - Start;
        double len = d.Length;
        if (len < 2) return null;
        var u = d / len;
        var n = new Vector(-u.Y, u.X);
        double t = Size;
        double headLen = Math.Min(len * 0.85, t * 3.4 + 10);
        double headW = t * 2.8 + 8;
        var basePt = End - u * headLen;
        double tail = Math.Max(1, t * 0.35);

        var g = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(Start + n * tail / 2, true, true);
            ctx.LineTo(basePt + u * 1 + n * t / 2, true, true);
            ctx.LineTo(basePt + u * 1 - n * t / 2, true, true);
            ctx.LineTo(Start - n * tail / 2, true, true);

            ctx.BeginFigure(End, true, true);
            ctx.LineTo(basePt + n * headW / 2, true, true);
            ctx.LineTo(basePt + u * (headLen * 0.18), true, true);
            ctx.LineTo(basePt - n * headW / 2, true, true);
        }
        g.Freeze();
        return g;
    }
}

/// <summary>An outline shape (rectangle, rounded rectangle, ellipse, triangle) or a straight line between the drag points.</summary>
internal sealed class ShapeAnnotation : Annotation
{
    public ShapeKind Kind { get; set; }
    public Point Start { get; set; }
    public Point End { get; set; }

    public override Rect Bounds => Normalize(Start, End);
    public override void Move(Vector d) { Start += d; End += d; }

    public override bool HitTest(Point p)
    {
        // Only the outline is grabbable, so you can still click things inside a frame.
        return Outline().StrokeContains(Freeze(new Pen(Brushes.Black, Size + 12)), p);
    }

    public override void Render(DrawingContext dc, RenderContext rc)
    {
        var outline = Outline();
        var cap = Kind == ShapeKind.Line ? PenLineCap.Round : PenLineCap.Flat;
        Pen PenOf(Brush b) => Freeze(new Pen(b, Size) { LineJoin = PenLineJoin.Round, StartLineCap = cap, EndLineCap = cap });
        dc.PushTransform(new TranslateTransform(ShadowOffset.X, ShadowOffset.Y));
        dc.DrawGeometry(null, PenOf(ShadowBrush), outline);
        dc.Pop();
        dc.DrawGeometry(null, PenOf(Fill()), outline);
    }

    private Geometry Outline()
    {
        var r = Bounds;
        double side = Math.Min(r.Width, r.Height);
        Geometry g = Kind switch
        {
            ShapeKind.Line => new LineGeometry(Start, End),
            ShapeKind.Ellipse => new EllipseGeometry(r),
            ShapeKind.Triangle => Triangle(r),
            ShapeKind.Rounded => Rounded(r, Math.Min(side / 2, Math.Max(Size * 3, side * 0.22))),
            _ => Rounded(r, Math.Min(Size * 1.4, side / 2)),
        };
        g.Freeze();
        return g;
    }

    private static Geometry Rounded(Rect r, double radius) => new RectangleGeometry(r, radius, radius);

    private static Geometry Triangle(Rect r)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(r.Left + r.Width / 2, r.Top), false, true);
            ctx.LineTo(r.BottomRight, true, true);
            ctx.LineTo(r.BottomLeft, true, true);
        }
        return g;
    }
}

internal sealed class HighlightAnnotation : Annotation
{
    public Rect R { get; set; }
    public override Rect Bounds => R;
    public override void Move(Vector d) => R = Rect.Offset(R, d);

    public override void Render(DrawingContext dc, RenderContext rc) =>
        dc.DrawRoundedRectangle(Fill(0x5C), null, R, 3, 3);
}

/// <summary>Solid box. This is the only safe way to hide secrets (blur can be reversed).</summary>
internal sealed class RedactAnnotation : Annotation
{
    private static readonly Brush Black = Freeze(new SolidColorBrush(Color.FromRgb(0x0B, 0x0B, 0x0C)));
    public Rect R { get; set; }
    public override Rect Bounds => R;
    public override void Move(Vector d) => R = Rect.Offset(R, d);
    public override void Render(DrawingContext dc, RenderContext rc) => dc.DrawRoundedRectangle(Black, null, R, 2, 2);
}

/// <summary>Coarse pixelation. Decorative: it hides detail, but is not a guarantee for secrets.</summary>
internal sealed class PixelateAnnotation : Annotation
{
    private BitmapSource? _cache;
    private Rect _cacheRect;

    public Rect R { get; set; }
    public override Rect Bounds => R;
    public override void Move(Vector d) => R = Rect.Offset(R, d);

    public override void Render(DrawingContext dc, RenderContext rc)
    {
        var clip = Rect.Intersect(R, new Rect(0, 0, rc.Source.PixelWidth, rc.Source.PixelHeight));
        if (clip.IsEmpty || clip.Width < 1 || clip.Height < 1) return;
        if (_cache == null || _cacheRect != clip)
        {
            _cache = Pixelate(rc.Source, clip);
            _cacheRect = clip;
        }
        dc.DrawImage(_cache, clip);
    }

    private static BitmapSource Pixelate(BitmapSource src, Rect r)
    {
        var area = new Int32Rect((int)r.X, (int)r.Y, Math.Max(1, (int)r.Width), Math.Max(1, (int)r.Height));
        var bgra = new FormatConvertedBitmap(new CroppedBitmap(src, area), PixelFormats.Bgra32, null, 0);
        int w = area.Width, h = area.Height, stride = w * 4;
        var px = new byte[stride * h];
        bgra.CopyPixels(px, stride, 0);

        int block = Math.Clamp((int)(Math.Min(w, h) / 4.0), 8, 36);
        for (int by = 0; by < h; by += block)
        for (int bx = 0; bx < w; bx += block)
        {
            int bw = Math.Min(block, w - bx), bh = Math.Min(block, h - by);
            long b = 0, g = 0, rr = 0;
            for (int y = by; y < by + bh; y++)
            for (int x = bx; x < bx + bw; x++)
            {
                int i = y * stride + x * 4;
                b += px[i]; g += px[i + 1]; rr += px[i + 2];
            }
            int count = bw * bh;
            byte ab = (byte)(b / count), ag = (byte)(g / count), ar = (byte)(rr / count);
            for (int y = by; y < by + bh; y++)
            for (int x = bx; x < bx + bw; x++)
            {
                int i = y * stride + x * 4;
                px[i] = ab; px[i + 1] = ag; px[i + 2] = ar; px[i + 3] = 255;
            }
        }
        var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        result.Freeze();
        return result;
    }
}

internal sealed class StepAnnotation : Annotation
{
    public Point Center { get; set; }
    public int Number { get; set; }
    public double Radius => 9 + Size * 2.2;

    public override Rect Bounds => new(Center.X - Radius, Center.Y - Radius, Radius * 2, Radius * 2);
    public override void Move(Vector d) => Center += d;

    public override void Render(DrawingContext dc, RenderContext rc)
    {
        double r = Radius;
        dc.DrawEllipse(ShadowBrush, null, Center + ShadowOffset, r, r);
        dc.DrawEllipse(Fill(), Freeze(new Pen(Brushes.White, Math.Max(1.5, r * 0.11))), Center, r, r);
        var text = new FormattedText(Number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, Typefaces.Bold, r * 1.1, TextOn(Color), 1.0);
        dc.DrawText(text, new Point(Center.X - text.Width / 2, Center.Y - text.Height / 2));
    }

    private static Brush TextOn(Color c) => Luminance(c) > 0.72 ? Brushes.Black : Brushes.White;

    internal static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
}

/// <summary>A label: text on a rounded pill of the chosen color. Readable on any background.</summary>
internal sealed class TextAnnotation : Annotation
{
    public Point Origin { get; set; }
    public string Text { get; set; } = "";
    public double FontSize => FontSizeFor(Size);

    public static double FontSizeFor(double size) => 11 + size * 2.2;
    public static Thickness PaddingFor(double fontSize) => new(fontSize * 0.5, fontSize * 0.22, fontSize * 0.5, fontSize * 0.26);
    public static double RadiusFor(double fontSize) => fontSize * 0.38;
    public static Color TextColorOn(Color c) => StepAnnotation.Luminance(c) > 0.72 ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Colors.White;

    public override Rect Bounds
    {
        get
        {
            var ft = Format();
            var pad = PaddingFor(FontSize);
            return new Rect(Origin.X, Origin.Y,
                Math.Max(ft.WidthIncludingTrailingWhitespace, 4) + pad.Left + pad.Right,
                ft.Height + pad.Top + pad.Bottom);
        }
    }

    public override void Move(Vector d) => Origin += d;

    internal FormattedText Format() =>
        new(Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typefaces.SemiBold, FontSize,
            Freeze(new SolidColorBrush(TextColorOn(Color))), 1.0);

    public override void Render(DrawingContext dc, RenderContext rc)
    {
        if (string.IsNullOrEmpty(Text)) return;
        var ft = Format();
        var pad = PaddingFor(FontSize);
        var box = new Rect(Origin.X, Origin.Y,
            ft.WidthIncludingTrailingWhitespace + pad.Left + pad.Right, ft.Height + pad.Top + pad.Bottom);
        double r = RadiusFor(FontSize);
        dc.DrawRoundedRectangle(ShadowBrush, null, Rect.Offset(box, new Vector(0, Math.Max(1, FontSize * 0.08))), r, r);
        dc.DrawRoundedRectangle(Fill(), null, box, r, r);
        dc.DrawText(ft, new Point(Origin.X + pad.Left, Origin.Y + pad.Top));
    }
}

internal static class Typefaces
{
    private static readonly FontFamily Ui = new("Segoe UI Variable Display, Segoe UI");
    public static readonly Typeface SemiBold = new(Ui, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static readonly Typeface Bold = new(Ui, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
}
