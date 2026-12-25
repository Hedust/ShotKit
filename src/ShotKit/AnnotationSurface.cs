using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>A possible secret the user can keep (Chosen = will be covered) or skip before redacting.</summary>
internal sealed class Suggestion
{
    public required Rect Box { get; init; }
    public required string Kind { get; init; }
    public bool Chosen { get; set; } = true;
}

/// <summary>Draws the screenshot plus annotations. Its coordinate space is image pixels.</summary>
internal sealed class AnnotationSurface : FrameworkElement
{
    private static readonly Brush CropShade = Frozen(new SolidColorBrush(Color.FromArgb(0xB0, 0x0B, 0x0B, 0x0C)));
    private static readonly Pen SelectionPen = FrozenPen(new Pen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), 1.5) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) });
    private static readonly Brush SuggestionColor = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A)));
    private static readonly Brush ChosenFill = Frozen(new SolidColorBrush(Color.FromArgb(0x4C, 0xFF, 0x9F, 0x0A)));
    private static readonly Pen CropPen = FrozenPen(new Pen(Brushes.White, 1.5));

    private BitmapSource? _image;
    private RenderContext? _rc;

    public List<Annotation> Items { get; set; } = new();

    /// <summary>Detected possible secrets awaiting review; drawn on screen only, never exported.</summary>
    public List<Suggestion> Suggestions { get; } = new();
    public Annotation? Preview { get; set; }
    public Annotation? Selected { get; set; }
    public Int32Rect? Crop { get; set; }
    /// <summary>While dragging a new crop, show this rect instead of the committed one.</summary>
    public Rect? CropPreview { get; set; }
    /// <summary>Zoom-independent UI sizes (selection handles) are divided by this.</summary>
    public double ViewScale { get; set; } = 1;

    public BitmapSource? Image
    {
        get => _image;
        set
        {
            _image = value;
            _rc = value == null ? null : new RenderContext { Source = value };
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize) =>
        _image == null ? new Size(0, 0) : new Size(_image.PixelWidth, _image.PixelHeight);

    protected override void OnRender(DrawingContext dc)
    {
        if (_image == null || _rc == null) return;
        var full = new Rect(0, 0, _image.PixelWidth, _image.PixelHeight);
        dc.DrawImage(_image, full);

        RenderItems(dc, Preview == null ? Items : Items.Append(Preview), _rc);

        foreach (var sug in Suggestions)
        {
            // A suggestion is not exported, so it must not look covered: the text stays readable under a tint
            // (chosen) or a dashed frame (skipped) until the user turns it into a real box.
            var pen = new Pen(SuggestionColor, (sug.Chosen ? 2 : 1.5) / ViewScale);
            if (!sug.Chosen) pen.DashStyle = new DashStyle(new double[] { 4, 3 }, 0);
            pen.Freeze();
            dc.DrawRectangle(sug.Chosen ? ChosenFill : null, pen, sug.Box);
        }

        if (Selected != null)
        {
            var b = Selected.Bounds;
            double pad = 5 / ViewScale;
            b.Inflate(pad, pad);
            var pen = SelectionPen.Clone();
            pen.Thickness = 1.5 / ViewScale;
            pen.Freeze();
            dc.DrawRectangle(null, pen, b);
        }

        Rect? crop = CropPreview ?? (Crop is { } c ? new Rect(c.X, c.Y, c.Width, c.Height) : null);
        if (crop is { } cr)
        {
            var shade = new GeometryGroup { FillRule = FillRule.EvenOdd };
            shade.Children.Add(new RectangleGeometry(full));
            shade.Children.Add(new RectangleGeometry(cr));
            dc.DrawGeometry(CropShade, null, shade);
            var pen = CropPen.Clone();
            pen.Thickness = 1.5 / ViewScale;
            pen.Freeze();
            dc.DrawRectangle(null, pen, cr);
        }
    }

    /// <summary>
    /// Draws the annotations in order. Pixelation samples the raw capture, so over an earlier solid box it would
    /// bring the hidden text back as weak blocks: the boxes under it are drawn again on top.
    /// </summary>
    private static void RenderItems(DrawingContext dc, IEnumerable<Annotation> items, RenderContext rc)
    {
        var boxes = new List<RedactAnnotation>();
        foreach (var a in items)
        {
            a.Render(dc, rc);
            if (a is RedactAnnotation box) boxes.Add(box);
            else if (a is PixelateAnnotation)
                foreach (var b in boxes.Where(b => b.R.IntersectsWith(a.Bounds))) b.Render(dc, rc);
        }
    }

    /// <summary>Renders the final image (annotations baked in, crop applied) at native resolution.</summary>
    public static BitmapSource Export(BitmapSource image, IEnumerable<Annotation> items, Int32Rect? crop)
    {
        var area = crop ?? new Int32Rect(0, 0, image.PixelWidth, image.PixelHeight);
        var rc = new RenderContext { Source = image };
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-area.X, -area.Y));
            dc.DrawImage(image, new Rect(0, 0, image.PixelWidth, image.PixelHeight));
            RenderItems(dc, items, rc);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(area.Width, area.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static Brush Frozen(Brush b)
    {
        b.Freeze();
        return b;
    }

    private static Pen FrozenPen(Pen p)
    {
        p.Freeze();
        return p;
    }
}
