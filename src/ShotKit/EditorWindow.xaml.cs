using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace ShotKit;

public partial class EditorWindow : Window
{
    private static readonly Dictionary<string, EditorWindow> OpenEditors = new();

    private static readonly (string Name, Color Color)[] Palette =
    {
        ("Piros", Color.FromRgb(0xFF, 0x3B, 0x30)),
        ("Narancs", Color.FromRgb(0xFF, 0x95, 0x00)),
        ("Sárga", Color.FromRgb(0xFF, 0xCC, 0x00)),
        ("Zöld", Color.FromRgb(0x34, 0xC7, 0x59)),
        ("Kék", Color.FromRgb(0x0A, 0x84, 0xFF)),
        ("Lila", Color.FromRgb(0xBF, 0x5A, 0xF2)),
        ("Fehér", Color.FromRgb(0xFF, 0xFF, 0xFF)),
        ("Fekete", Color.FromRgb(0x1C, 0x1C, 0x1E)),
    };
    private static readonly double[] Sizes = { 3, 5, 8 };

    private sealed record Snapshot(List<Annotation> Items, Int32Rect? Crop);

    private readonly CaptureRecord _record;
    private readonly BitmapSource _image;
    private readonly List<Annotation> _items = new();
    private readonly Stack<Snapshot> _undo = new(), _redo = new();
    private readonly List<RadioButton> _swatches = new();
    private readonly double _uiScale;
    private Int32Rect? _crop;

    private Tool _tool = Tool.Arrow, _toolBeforeCrop = Tool.Arrow;
    private Color _color = Palette[0].Color;
    private int _sizeIndex = 1;
    private bool _dirty;

    // Pointer interaction state
    private Point _down, _last;
    private Annotation? _drawing;
    private bool _moving, _moved, _cropping;
    private TextAnnotation? _editing; // label whose text box is open; off the canvas meanwhile
    private int _editingIndex;
    private TextBox? _textBox;
    private Point _textOrigin;

    internal static void Open(CaptureRecord record)
    {
        if (OpenEditors.TryGetValue(record.BaseName, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var w = new EditorWindow(record);
        OpenEditors[record.BaseName] = w;
        w.Closed += (_, _) => OpenEditors.Remove(record.BaseName);
        w.Show();
        w.Activate();
    }

    internal EditorWindow(CaptureRecord record)
    {
        InitializeComponent();
        _record = record;
        _image = record.LoadBitmap();
        _uiScale = Math.Max(1, record.Scale);
        Surface.Image = _image;
        // Boxes applied from the thumbnail stay applied: this window starts from the raw capture again.
        if (record.Redactions != null)
        {
            foreach (var r in record.Redactions) _items.Add(new RedactAnnotation { R = r, Size = CurrentSize });
            Surface.Items = _items;
        }
        Icon = AppIcon.ImageSource;
        Title = $"ShotKit — {_image.PixelWidth} × {_image.PixelHeight}";
        SizeInfo.Text = $"{_image.PixelWidth} × {_image.PixelHeight} px";

        BuildSwatches();
        WireToolbar();
        BuildShapeMenu();
        SelectTool(Tool.Arrow);
        SelectSize(1);
        SelectColor(0);
        UpdateUndoButtons();

        Surface.MouseLeftButtonDown += OnDown;
        Surface.MouseMove += OnMove;
        Surface.MouseLeftButtonUp += OnUp;
        Surface.LostMouseCapture += (_, _) => AbortDrag(); // Esc, or Alt+Tab in the middle of a drag
        PreviewKeyDown += OnKey;
        PreviewTextInput += OnTextInput;
        Stage.SizeChanged += (_, _) => UpdateViewScale();
        Fit.LayoutUpdated += (_, _) => UpdateViewScale();
        SourceInitialized += (_, _) =>
        {
            Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
            FitToScreen();
        };

        CopyBtn.Click += (_, _) => Copy();
        SaveAsBtn.Click += (_, _) => SaveAs();
        FolderBtn.Click += (_, _) => RevealInFolder();
        PinBtn.Click += (_, _) => Pin();
        AutoRedactBtn.Click += (_, _) => AutoRedact();
        CopyTextBtn.Click += (_, _) => CopyText();
        BeautyBtn.Click += (_, _) => CycleBeauty();
        FindingsRedactBtn.Click += (_, _) => AutoRedact();
        FindingsDismissBtn.Click += (_, _) => ClearSuggestions();
        Loaded += async (_, _) =>
        {
            // Reuse the thumbnail's background detection and let the user review each finding.
            if (!Settings.Current.SmartRedact && _record.FindingsTask == null) return;
            var findings = await OcrService.FindSecretsAsync(_record);
            if (_redactedOnce) return;
            ShowSuggestions(findings);
            // Reviewing needs clicks on the boxes; switch to selection unless the user already started drawing.
            if (Surface.Suggestions.Count > 0 && _items.Count == 0) SelectTool(Tool.Select);
        };
        UndoBtn.Click += (_, _) => Undo();
        RedoBtn.Click += (_, _) => Redo();
    }

    // ---------- setup ----------

    private void FitToScreen()
    {
        var monitors = ScreenCapture.GetMonitors();
        var m = ScreenCapture.MonitorAtCursor(monitors);
        double s = m.Scale;
        double waX = m.WorkArea.X / s, waY = m.WorkArea.Y / s, waW = m.WorkArea.Width / s, waH = m.WorkArea.Height / s;

        // Show the capture 1:1 (physical pixels) when it fits; chrome is ~56 + 52 DIP plus stage margins.
        double imgW = _image.PixelWidth / s, imgH = _image.PixelHeight / s;
        double w = Math.Clamp(imgW + 64 + 16, Math.Max(MinWidth, 860), waW * 0.92);
        double h = Math.Clamp(imgH + 64 + 52 + 50 + 39, Math.Max(MinHeight, 540), waH * 0.92);
        Width = w;
        Height = h;
        Left = waX + (waW - w) / 2;
        Top = waY + (waH - h) / 2;
        BeautyFrame.LayoutTransform = new ScaleTransform(1 / s, 1 / s);
    }

    private void BuildSwatches()
    {
        for (int i = 0; i < Palette.Length; i++)
        {
            int index = i;
            var rb = new RadioButton
            {
                Style = (Style)FindResource("Swatch"),
                GroupName = "color",
                Background = new SolidColorBrush(Palette[i].Color),
                ToolTip = $"{Palette[i].Name}  ({i + 1})",
            };
            rb.Checked += (_, _) => ApplyColor(index);
            rb.Click += (_, _) => ApplyColor(index); // already the current color, but maybe not the selected item's
            _swatches.Add(rb);
            SwatchPanel.Children.Add(rb);
        }
    }

    private static readonly (ShapeKind Kind, string Label, string Icon)[] Shapes =
    {
        (ShapeKind.Rectangle, "Téglalap", "M3,4 H15 V14 H3 Z"),
        (ShapeKind.Rounded, "Lekerekített téglalap", "M7,4 H11 A4,4 0 0 1 15,8 V10 A4,4 0 0 1 11,14 H7 A4,4 0 0 1 3,10 V8 A4,4 0 0 1 7,4 Z"),
        (ShapeKind.Ellipse, "Ellipszis", "M9,3.5 A6.5,5.5 0 1 1 8.99,3.5 Z"),
        (ShapeKind.Triangle, "Háromszög", "M9,3 L15.5,14.5 H2.5 Z"),
        (ShapeKind.Line, "Egyenes vonal", "M3.5,14.5 L14.5,3.5"),
    };

    private ShapeKind _shape = ShapeKind.Rectangle;
    private readonly List<RadioButton> _shapeRows = new();
    private bool _shapeWasActive;
    private DateTime _shapePopupClosedAt;

    private void BuildShapeMenu()
    {
        foreach (var (kind, label, icon) in Shapes)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new System.Windows.Shapes.Path { Style = (Style)FindResource("IconStroke"), Data = Geometry.Parse(icon) });
            row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            if (kind == ShapeKind.Line)
                row.Children.Add(new TextBlock { Text = "L", Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("TextMuted") });
            var rb = new RadioButton { Style = (Style)FindResource("MenuRadio"), GroupName = "shape", Content = row };
            rb.Click += (_, _) =>
            {
                SetShape(kind);
                SelectTool(Tool.Shape);
                ShapePopup.IsOpen = false;
            };
            _shapeRows.Add(rb);
            ShapeList.Children.Add(rb);
        }

        // The chevron opens the list; so does clicking the shape button while the tool is already active.
        ShapeMenuBtn.Click += (_, _) => ToggleShapeMenu();
        ToolShape.PreviewMouseLeftButtonDown += (_, _) => _shapeWasActive = _tool == Tool.Shape;
        ToolShape.Click += (_, _) => { if (_shapeWasActive) ToggleShapeMenu(); };
        ShapePopup.Closed += (_, _) => _shapePopupClosedAt = DateTime.UtcNow;
        SetShape(Enum.IsDefined(Settings.Current.Shape) ? Settings.Current.Shape : ShapeKind.Rectangle, remember: false);
    }

    private void ToggleShapeMenu()
    {
        // StaysOpen=False closes the popup on this very click; do not reopen it right away.
        if (DateTime.UtcNow - _shapePopupClosedAt < TimeSpan.FromMilliseconds(250)) return;
        ShapePopup.IsOpen = !ShapePopup.IsOpen;
    }

    private void SetShape(ShapeKind kind, bool remember = true)
    {
        _shape = kind;
        int i = Array.FindIndex(Shapes, s => s.Kind == kind);
        ShapeIcon.Data = Geometry.Parse(Shapes[i].Icon);
        _shapeRows[i].IsChecked = true;
        if (Surface.Selected is ShapeAnnotation sel && sel.Kind != kind)
        {
            PushUndo();
            sel.Kind = kind;
            Changed();
        }
        if (remember && Settings.Current.Shape != kind)
        {
            Settings.Current.Shape = kind;
            System.Threading.Tasks.Task.Run(Settings.Current.Save);
        }
    }

    private void WireToolbar()
    {
        void Bind(RadioButton rb, Tool t) => rb.Checked += (_, _) => SetTool(t);
        Bind(ToolSelect, Tool.Select);
        Bind(ToolArrow, Tool.Arrow);
        Bind(ToolShape, Tool.Shape);
        Bind(ToolHighlight, Tool.Highlight);
        Bind(ToolStep, Tool.Step);
        Bind(ToolText, Tool.Text);
        Bind(ToolRedact, Tool.Redact);
        Bind(ToolPixelate, Tool.Pixelate);
        Bind(ToolCrop, Tool.Crop);
        foreach (var (rb, i) in new[] { (SizeS, 0), (SizeM, 1), (SizeL, 2) })
        {
            rb.Checked += (_, _) => ApplySize(i);
            rb.Click += (_, _) => ApplySize(i);
        }
    }

    private RadioButton ToolButtonFor(Tool t) => t switch
    {
        Tool.Select => ToolSelect,
        Tool.Arrow => ToolArrow,
        Tool.Shape => ToolShape,
        Tool.Highlight => ToolHighlight,
        Tool.Step => ToolStep,
        Tool.Text => ToolText,
        Tool.Redact => ToolRedact,
        Tool.Pixelate => ToolPixelate,
        _ => ToolCrop,
    };

    private void SelectTool(Tool t) => ToolButtonFor(t).IsChecked = true;
    private void SelectColor(int i) => _swatches[i].IsChecked = true;
    private void SelectSize(int i) => (i switch { 0 => SizeS, 1 => SizeM, _ => SizeL }).IsChecked = true;

    private void SetTool(Tool t)
    {
        CommitText();
        if (t == Tool.Crop && _tool != Tool.Crop) _toolBeforeCrop = _tool;
        _tool = t;
        if (t != Tool.Select) Surface.Selected = null;
        Surface.Cursor = t == Tool.Select ? Cursors.Arrow : t == Tool.Text ? Cursors.IBeam : Cursors.Cross;
        Surface.InvalidateVisual();
    }

    private void ApplyColor(int i)
    {
        _color = Palette[i].Color;
        if (Surface.Selected is { } sel and not RedactAnnotation and not PixelateAnnotation && sel.Color != _color)
        {
            PushUndo();
            sel.Color = _color;
            Changed();
        }
        if (_textBox != null)
        {
            _textBox.Background = new SolidColorBrush(_color);
            _textBox.Foreground = _textBox.CaretBrush = new SolidColorBrush(TextAnnotation.TextColorOn(_color));
        }
    }

    private void ApplySize(int i)
    {
        _sizeIndex = i;
        if (_textBox != null) SizeTextBox(_textBox);
        if (Surface.Selected is { } sel and not RedactAnnotation and not PixelateAnnotation and not HighlightAnnotation
            && Math.Abs(sel.Size - CurrentSize) > 0.01)
        {
            PushUndo();
            sel.Size = CurrentSize;
            Changed();
        }
    }

    /// <summary>Picks a color / size from the keyboard: also applies when it is the current one already.</summary>
    private void PickColor(int i) { SelectColor(i); ApplyColor(i); }
    private void PickSize(int i) { SelectSize(i); ApplySize(i); }

    private double CurrentSize => Sizes[_sizeIndex] * _uiScale;

    private void UpdateViewScale()
    {
        if (!Surface.IsLoaded || _image.PixelWidth == 0) return;
        try
        {
            var t = Surface.TransformToAncestor(this);
            var a = t.Transform(new Point(0, 0));
            var b = t.Transform(new Point(100, 0));
            double dipPerPx = (b.X - a.X) / 100.0;
            if (dipPerPx > 0 && Math.Abs(dipPerPx - Surface.ViewScale) > 0.001)
            {
                Surface.ViewScale = dipPerPx;
                Surface.InvalidateVisual();
            }
        }
        catch (InvalidOperationException)
        {
            // Not connected yet.
        }
    }

    // ---------- pointer ----------

    private Point Clamp(Point p) => new(Math.Clamp(p.X, 0, _image.PixelWidth), Math.Clamp(p.Y, 0, _image.PixelHeight));

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        var p = Clamp(e.GetPosition(Surface));
        if (_textBox != null)
        {
            CommitText();
            if (_tool == Tool.Text) { e.Handled = true; return; }
        }
        _down = _last = p;

        // Reviewing findings (selection tool): a click on a suggested box toggles whether it gets covered.
        // Drawing tools keep working on top of suggestions, e.g. a manual redaction over the same text.
        if (_tool == Tool.Select && HitTest(p) == null && Surface.Suggestions.FindLast(sg => sg.Box.Contains(p)) is { } hit)
        {
            hit.Chosen = !hit.Chosen;
            UpdateFindingsBar();
            Surface.InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2 && HitTest(p) is TextAnnotation ta)
        {
            EditExistingText(ta);
            e.Handled = true;
            return;
        }

        switch (_tool)
        {
            case Tool.Select:
                Surface.Selected = HitTest(p);
                if (Surface.Selected != null)
                {
                    _moving = true;
                    _moved = false;
                    Surface.CaptureMouse();
                }
                Surface.InvalidateVisual();
                break;

            case Tool.Step:
                PushUndo();
                _items.Add(new StepAnnotation { Center = p, Number = NextStepNumber(), Color = _color, Size = CurrentSize });
                Changed();
                break;

            case Tool.Text:
                StartText(p, "");
                break;

            case Tool.Crop:
                _cropping = true;
                Surface.CropPreview = new Rect(p, p);
                Surface.CaptureMouse();
                break;

            default:
                _drawing = Create(_tool, p);
                Surface.Preview = _drawing;
                Surface.CaptureMouse();
                break;
        }
        e.Handled = true;
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!Surface.IsMouseCaptured) return;
        var p = Clamp(e.GetPosition(Surface));
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (_moving && Surface.Selected != null)
        {
            if (p == _last) return;
            // The undo step is taken on the first real move: a plain click must not wipe the redo history.
            if (!_moved) PushUndo();
            _moved = true;
            Surface.Selected.Move(p - _last);
            _last = p;
            _dirty = true;
        }
        else if (_cropping)
        {
            Surface.CropPreview = new Rect(_down, shift ? Square(_down, p) : p);
        }
        else if (_drawing != null)
        {
            Update(_drawing, _down, p, shift);
        }
        Surface.InvalidateVisual();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (!Surface.IsMouseCaptured) return;

        if (_moving)
        {
            _moving = false;
        }
        else if (_cropping)
        {
            _cropping = false;
            var r = Surface.CropPreview ?? Rect.Empty;
            Surface.CropPreview = null;
            if (r.Width >= 4 && r.Height >= 4)
            {
                PushUndo();
                // Round the edges, not the size: X and width rounded up separately could end past the image.
                int x1 = (int)Math.Round(r.Left), y1 = (int)Math.Round(r.Top);
                _crop = new Int32Rect(x1, y1, (int)Math.Round(r.Right) - x1, (int)Math.Round(r.Bottom) - y1);
                Surface.Crop = _crop;
                Changed();
                SizeInfo.Text = $"{_crop.Value.Width} × {_crop.Value.Height} px  (vágva)";
            }
            SelectTool(_toolBeforeCrop);
        }
        else if (_drawing != null)
        {
            if (IsMeaningful(_drawing))
            {
                PushUndo();
                _items.Add(_drawing);
                Changed();
            }
            _drawing = null;
            Surface.Preview = null;
        }
        Surface.ReleaseMouseCapture(); // last: losing the capture earlier means the drag was aborted
        Surface.InvalidateVisual();
    }

    private void AbortDrag()
    {
        _moving = _cropping = false;
        _drawing = null;
        Surface.Preview = null;
        Surface.CropPreview = null;
        Surface.InvalidateVisual();
    }

    private Annotation? HitTest(Point p)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
            if (_items[i].HitTest(p)) return _items[i];
        return null;
    }

    private Annotation Create(Tool t, Point p) => t switch
    {
        Tool.Arrow => new ArrowAnnotation { Start = p, End = p, Color = _color, Size = CurrentSize },
        Tool.Shape => new ShapeAnnotation { Kind = _shape, Start = p, End = p, Color = _color, Size = CurrentSize },
        Tool.Highlight => new HighlightAnnotation { R = new Rect(p, p), Color = _color, Size = CurrentSize },
        Tool.Redact => new RedactAnnotation { R = new Rect(p, p), Color = _color, Size = CurrentSize },
        _ => new PixelateAnnotation { R = new Rect(p, p), Color = _color, Size = CurrentSize },
    };

    private static void Update(Annotation a, Point start, Point p, bool shift)
    {
        switch (a)
        {
            case ArrowAnnotation arrow:
                arrow.End = shift ? SnapAngle(start, p) : p;
                break;
            case ShapeAnnotation s:
                s.End = !shift ? p : s.Kind == ShapeKind.Line ? SnapAngle(start, p) : Square(start, p);
                break;
            case HighlightAnnotation h:
                h.R = new Rect(start, p);
                break;
            case RedactAnnotation rd:
                rd.R = new Rect(start, p);
                break;
            case PixelateAnnotation px:
                px.R = new Rect(start, p);
                break;
        }
    }

    private static bool IsMeaningful(Annotation a) => a switch
    {
        ArrowAnnotation arrow => (arrow.End - arrow.Start).Length >= 6,
        ShapeAnnotation { Kind: ShapeKind.Line } line => (line.End - line.Start).Length >= 6,
        _ => a.Bounds.Width >= 3 && a.Bounds.Height >= 3,
    };

    private static Point Square(Point a, Point b)
    {
        double d = Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
        return new Point(a.X + Math.Sign(b.X - a.X) * d, a.Y + Math.Sign(b.Y - a.Y) * d);
    }

    private static Point SnapAngle(Point a, Point b)
    {
        var v = b - a;
        double angle = Math.Round(Math.Atan2(v.Y, v.X) / (Math.PI / 4)) * (Math.PI / 4);
        return a + new Vector(Math.Cos(angle), Math.Sin(angle)) * v.Length;
    }

    private int NextStepNumber() => _items.OfType<StepAnnotation>().Select(s => s.Number).DefaultIfEmpty(0).Max() + 1;

    // ---------- text ----------

    private void StartText(Point p, string initial)
    {
        // The editing box looks exactly like the finished label (WYSIWYG).
        var fg = new SolidColorBrush(TextAnnotation.TextColorOn(_color));
        _textOrigin = p;
        _textBox = new TextBox
        {
            Style = (Style)FindResource("PillTextBox"),
            Text = initial,
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            CaretBrush = fg,
            Background = new SolidColorBrush(_color),
            AcceptsReturn = true,
            SelectionBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)),
        };
        SizeTextBox(_textBox);
        Canvas.SetLeft(_textBox, p.X);
        Canvas.SetTop(_textBox, p.Y);
        _textBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { CommitText(); e.Handled = true; }
            else if (e.Key == Key.Escape) { CancelText(); e.Handled = true; }
        };
        _textBox.LostKeyboardFocus += (_, _) => CommitText();
        TextLayer.Children.Add(_textBox);
        _textBox.Focus();
        _textBox.CaretIndex = initial.Length;
    }

    private void SizeTextBox(TextBox box)
    {
        double fontSize = TextAnnotation.FontSizeFor(CurrentSize);
        var pad = TextAnnotation.PaddingFor(fontSize);
        box.FontSize = fontSize;
        box.Tag = new CornerRadius(TextAnnotation.RadiusFor(fontSize));
        // TextBox adds ~2px of its own inset on each side.
        box.Padding = new Thickness(Math.Max(0, pad.Left - 2), pad.Top, Math.Max(0, pad.Right - 2), pad.Bottom);
        box.MinWidth = fontSize * 1.2 + pad.Left + pad.Right;
    }

    private void EditExistingText(TextAnnotation ta)
    {
        _editing = ta;
        _editingIndex = _items.IndexOf(ta);
        _items.Remove(ta);
        Surface.Selected = null;
        // The toolbar takes over the label's own color and size, so finishing the edit keeps them.
        int color = Array.FindIndex(Palette, c => c.Color == ta.Color);
        if (color >= 0) SelectColor(color); else _color = ta.Color;
        int size = Array.FindIndex(Sizes, s => Math.Abs(s * _uiScale - ta.Size) < 0.01);
        if (size >= 0) SelectSize(size);
        Surface.InvalidateVisual();
        StartText(ta.Origin, ta.Text);
    }

    /// <summary>Puts the label being edited back where it was; returns its index, or the end of the list for a new label.</summary>
    private int RestoreEditedLabel()
    {
        if (_editing is not { } original) return _items.Count;
        _editing = null;
        int at = Math.Min(_editingIndex, _items.Count);
        _items.Insert(at, original);
        return at;
    }

    private void CommitText()
    {
        if (_textBox == null) return;
        var box = _textBox;
        _textBox = null;
        string text = box.Text.TrimEnd();
        TextLayer.Children.Remove(box);
        var original = _editing;
        int at = RestoreEditedLabel(); // the undo step below must show the label as it was
        bool same = original != null && original.Text == text && original.Color == _color && Math.Abs(original.Size - CurrentSize) < 0.01;
        if (!same && (text.Length > 0 || original != null))
        {
            PushUndo();
            if (original != null) _items.RemoveAt(at);
            if (text.Length > 0)
                _items.Insert(at, new TextAnnotation { Origin = _textOrigin, Text = text, Color = _color, Size = CurrentSize });
            Changed();
        }
        Surface.InvalidateVisual();
        Keyboard.Focus(this);
    }

    private void CancelText()
    {
        if (_textBox == null) return;
        var box = _textBox;
        _textBox = null;
        TextLayer.Children.Remove(box);
        RestoreEditedLabel();
        Surface.InvalidateVisual();
        Keyboard.Focus(this);
    }

    // ---------- keyboard ----------

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_textBox != null && _textBox.IsKeyboardFocused) return;
        // Alt and AltGr (= Ctrl+Alt) combinations are menus and letters, not shortcuts: AltGr+C types "&" on the
        // Hungarian layout and must not copy.
        if ((Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        var key = e.Key;

        if (Surface.IsMouseCaptured)
        {
            // In the middle of a drag only Esc means something: it drops the drag, not the window.
            if (key == Key.Escape) Surface.ReleaseMouseCapture();
            e.Handled = key is not (Key.LeftShift or Key.RightShift);
            return;
        }
        // A held key must not pin, copy or switch over and over; stepping through the history may repeat.
        if (e.IsRepeat && !(ctrl && key is Key.Z or Key.Y))
        {
            e.Handled = true;
            return;
        }

        if (ctrl)
        {
            switch (key)
            {
                case Key.Z when shift: Redo(); break;
                case Key.Z: Undo(); break;
                case Key.Y: Redo(); break;
                case Key.C: Copy(); break;
                case Key.S when shift: SaveAs(); break;
                case Key.S: Save(); break;
                default: return;
            }
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.V: SelectTool(Tool.Select); break;
            case Key.A: SelectTool(Tool.Arrow); break;
            case Key.R:
                // R picks the shape tool; pressed again it steps to the next shape.
                if (_tool == Tool.Shape) SetShape((ShapeKind)(((int)_shape + 1) % Shapes.Length));
                SelectTool(Tool.Shape);
                break;
            case Key.L: SetShape(ShapeKind.Line); SelectTool(Tool.Shape); break;
            case Key.H: SelectTool(Tool.Highlight); break;
            case Key.N: SelectTool(Tool.Step); break;
            case Key.T: SelectTool(Tool.Text); break;
            case Key.B: SelectTool(Tool.Redact); break;
            case Key.U: SelectTool(Tool.Pixelate); break;
            case Key.C: SelectTool(Tool.Crop); break;
            case Key.P: Pin(); break;
            case Key.K: AutoRedact(); break;
            case Key.G: CycleBeauty(); break;
            case >= Key.D1 and <= Key.D8: PickColor(key - Key.D1); break;
            case >= Key.NumPad1 and <= Key.NumPad8: PickColor(key - Key.NumPad1); break;
            case Key.OemOpenBrackets: PickSize(Math.Max(0, _sizeIndex - 1)); break;
            case Key.OemCloseBrackets: PickSize(Math.Min(2, _sizeIndex + 1)); break;
            case Key.Delete or Key.Back:
                if (Surface.Selected is { } sel)
                {
                    PushUndo();
                    _items.Remove(sel);
                    Surface.Selected = null;
                    Changed();
                }
                break;
            case Key.Escape:
                if (ShapePopup.IsOpen) ShapePopup.IsOpen = false;
                else if (Surface.Selected != null) { Surface.Selected = null; Surface.InvalidateVisual(); }
                else Close();
                break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>"[" and "]" typed with AltGr (Hungarian, German, ... layouts), where they have no key of their own.</summary>
    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_textBox != null || e.Text is not ("[" or "]")) return;
        PickSize(Math.Clamp(_sizeIndex + (e.Text == "[" ? -1 : 1), 0, 2));
        e.Handled = true;
    }

    // ---------- undo ----------

    private void PushUndo()
    {
        _undo.Push(new Snapshot(_items.Select(a => a.Clone()).ToList(), _crop));
        _redo.Clear();
        UpdateUndoButtons();
    }

    private void Undo()
    {
        CommitText();
        if (_undo.Count == 0) return;
        _redo.Push(new Snapshot(_items.Select(a => a.Clone()).ToList(), _crop));
        Restore(_undo.Pop());
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Push(new Snapshot(_items.Select(a => a.Clone()).ToList(), _crop));
        Restore(_redo.Pop());
    }

    private void Restore(Snapshot s)
    {
        _items.Clear();
        _items.AddRange(s.Items);
        _crop = s.Crop;
        Surface.Crop = _crop;
        Surface.Selected = null;
        SizeInfo.Text = _crop is { } c ? $"{c.Width} × {c.Height} px  (vágva)" : $"{_image.PixelWidth} × {_image.PixelHeight} px";
        Changed();
    }

    private void UpdateUndoButtons()
    {
        UndoBtn.IsEnabled = _undo.Count > 0;
        RedoBtn.IsEnabled = _redo.Count > 0;
    }

    private void Changed()
    {
        _dirty = true;
        Surface.Items = _items;
        Surface.InvalidateVisual();
        UpdateUndoButtons();
    }

    // ---------- beauty background ----------

    private int _beauty = -1;

    /// <summary>Off → each preset → off. Preview is a live gradient frame; export renders the same look.</summary>
    private void CycleBeauty()
    {
        _beauty = _beauty + 1 >= Beauty.Presets.Length ? -1 : _beauty + 1;
        _dirty = true;
        if (_beauty < 0)
        {
            BeautyFrame.Background = null;
            BeautyFrame.Padding = new Thickness(0);
            Surface.Clip = null;
            ShadowCard.Clip = null;
            ShowToast("Háttér kikapcsolva");
            return;
        }
        int w = _image.PixelWidth, h = _image.PixelHeight;
        double r = Beauty.Radius(w, h);
        BeautyFrame.Background = Beauty.Background(Beauty.Presets[_beauty]);
        BeautyFrame.Padding = new Thickness(Beauty.Padding(w, h));
        Surface.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
        ShowToast($"Háttér: {Beauty.Presets[_beauty].Name}");
    }

    // ---------- OCR features ----------

    private bool _redactedOnce;

    private void ShowSuggestions(List<Finding> findings)
    {
        var bounds = new Rect(0, 0, _image.PixelWidth, _image.PixelHeight);
        Surface.Suggestions.Clear();
        foreach (var f in findings)
        {
            var r = Rect.Intersect(f.Box, bounds);
            if (r.IsEmpty || _items.OfType<RedactAnnotation>().Any(a => a.R.Contains(r))) continue;
            Surface.Suggestions.Add(new Suggestion { Box = r, Kind = f.Kind });
        }
        Surface.InvalidateVisual();
        UpdateFindingsBar();
    }

    private void UpdateFindingsBar()
    {
        int all = Surface.Suggestions.Count, chosen = Surface.Suggestions.Count(sg => sg.Chosen);
        FindingsBar.Visibility = all > 0 ? Visibility.Visible : Visibility.Collapsed;
        FindingsText.Text = $"⚠  {all} lehetséges titok · kattints arra, amit nem kell kitakarni";
        FindingsRedactBtn.Content = $"Kitakarás ({chosen})";
        FindingsRedactBtn.IsEnabled = chosen > 0;
    }

    private void ClearSuggestions()
    {
        Surface.Suggestions.Clear();
        Surface.InvalidateVisual();
        FindingsBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Covers the chosen suggestions with solid boxes (one undo step). Without open suggestions (bar dismissed,
    /// detection still running, smart redaction off) it detects now and covers everything found.
    /// </summary>
    private async void AutoRedact()
    {
        CommitText();
        AutoRedactBtn.IsEnabled = false;
        try
        {
            List<Rect> boxes;
            int total;
            if (Surface.Suggestions.Count > 0)
            {
                boxes = Surface.Suggestions.Where(sg => sg.Chosen).Select(sg => sg.Box).ToList();
                total = Surface.Suggestions.Count;
            }
            else
            {
                var findings = await OcrService.FindSecretsAsync(_record);
                var bounds = new Rect(0, 0, _image.PixelWidth, _image.PixelHeight);
                boxes = findings.Select(f => Rect.Intersect(f.Box, bounds)).Where(r => !r.IsEmpty).ToList();
                total = findings.Count;
            }
            ClearSuggestions();
            int covered = Cover(boxes);
            ShowToast(covered > 0 ? $"{covered} terület kitakarva · Ctrl+Z visszavonja"
                : total == 0 ? "Nem találtam titkot — azért nézd át szemmel" : "Nincs több kitakarnivaló");
        }
        finally
        {
            AutoRedactBtn.IsEnabled = true;
        }
    }

    /// <summary>Adds solid boxes over the areas not covered yet (one undo step); returns how many were added.</summary>
    private int Cover(List<Rect> boxes)
    {
        var fresh = boxes.Where(r => !_items.OfType<RedactAnnotation>().Any(a => a.R.Contains(r))).ToList();
        if (fresh.Count == 0) return 0;
        PushUndo();
        foreach (var r in fresh) _items.Add(new RedactAnnotation { R = r, Size = CurrentSize });
        _redactedOnce = true;
        Changed();
        return fresh.Count;
    }

    private bool _exportUncovered;

    /// <summary>
    /// Suggested boxes are a preview only and never part of the exported image. Before the image leaves the
    /// editor, the user decides what happens to the ones still chosen (asked once per window).
    /// False = the user cancelled the export.
    /// </summary>
    private bool ConfirmPendingSecrets()
    {
        CommitText();
        var chosen = Surface.Suggestions.Where(sg => sg.Chosen).Select(sg => sg.Box).ToList();
        if (chosen.Count == 0 || _exportUncovered) return true;
        var answer = MessageBox.Show(this,
            $"{chosen.Count} lehetséges titok még nincs kitakarva: a narancs keret csak javaslat, a képbe nem kerül bele.\n\n" +
            "Igen: kitakarom, és úgy megy tovább a kép.\nNem: így megy tovább, kitakarás nélkül.",
            "Kitakaratlan titkok", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes)
        {
            ClearSuggestions();
            Cover(chosen);
            return true;
        }
        if (answer != MessageBoxResult.No) return false;
        _exportUncovered = true;
        return true;
    }

    private async void CopyText()
    {
        CopyTextBtn.IsEnabled = false;
        try
        {
            string? text = await OcrService.ReadTextAsync(_crop is { } c ? ScreenCapture.Crop(_image, c) : _image);
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowToast(text == null ? "A szövegfelismerés nem érhető el" : "Nem találtam szöveget");
                return;
            }
            ShowToast(ClipboardService.CopyText(text) ? $"Szöveg másolva · {text.Length} karakter" : ClipboardService.BusyMessage);
        }
        catch (Exception ex)
        {
            Log.Write("copy text failed: " + ex.Message);
        }
        finally
        {
            CopyTextBtn.IsEnabled = true;
        }
    }

    // ---------- output ----------

    private BitmapSource Export()
    {
        CommitText();
        var flat = AnnotationSurface.Export(_image, _items, _crop);
        return _beauty >= 0 ? Beauty.Apply(flat, Beauty.Presets[_beauty]) : flat;
    }

    private void Pin()
    {
        if (!ConfirmPendingSecrets()) return;
        PinWindow.Open(Export());
    }

    private void Copy()
    {
        if (!ConfirmPendingSecrets()) return;
        var bmp = Export();
        ShowToast(ClipboardService.CopyImage(bmp) ? "Másolva a vágólapra" : ClipboardService.BusyMessage);
        PersistEdited(bmp);
    }

    private void Save()
    {
        if (!ConfirmPendingSecrets()) return;
        var bmp = Export();
        PersistEdited(bmp);
        ShowToast("Mentve a Shots mappába");
    }

    private void SaveAs()
    {
        if (!ConfirmPendingSecrets()) return;
        var bmp = Export();
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = _record.FriendlyName,
            Filter = "PNG kép|*.png",
            DefaultExt = ".png",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            Storage.WritePng(bmp, dlg.FileName);
        }
        catch (Exception ex)
        {
            Log.Write("save as failed: " + ex.Message);
            MessageBox.Show(this, $"Nem sikerült ide menteni:\n{dlg.FileName}\n\n{ex.Message}", "Mentés", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        PersistEdited(bmp);
        ShowToast("Mentve");
    }

    private void PersistEdited(BitmapSource bmp)
    {
        _record.Edited = bmp;
        _dirty = false;
        string path = _record.EditedPath;
        // One write at a time, in order: two saves in quick succession must not fight over the .tmp file.
        _saving = _saving.ContinueWith(_ =>
        {
            try { Storage.WritePng(bmp, path); }
            catch (Exception ex) { Log.Write("edited save failed: " + ex.Message); }
        }, TaskScheduler.Default);
    }

    private Task _saving = Task.CompletedTask;

    private void RevealInFolder()
    {
        string target = System.IO.File.Exists(_record.EditedPath) ? _record.EditedPath : _record.RawPath;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
    }

    private void ShowToast(string text)
    {
        ToastText.Text = text;
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1600))));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1900))));
        Toast.BeginAnimation(OpacityProperty, a);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Never lose work: unsaved annotations are kept next to the raw capture.
        CommitText();
        if (_dirty && (_items.Count > 0 || _crop != null || _beauty >= 0))
            PersistEdited(Export());
        // The write runs on a background thread, which dies with the process when the app is quitting.
        _saving.Wait();
        base.OnClosing(e);
    }

    // ---------- dev harness ----------

    internal IReadOnlyList<Annotation> ItemsForPreview => _items;

    internal void AddForPreview(Annotation a)
    {
        _items.Add(a);
        Changed();
    }

    /// <summary>Opens the shape dropdown and returns its content for a snapshot.</summary>
    internal FrameworkElement OpenShapeMenuForPreview()
    {
        SelectTool(Tool.Shape);
        ShapePopup.IsOpen = true;
        ShapePopup.Child.UpdateLayout();
        return (FrameworkElement)ShapePopup.Child;
    }
}
