using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ShotKit;

/// <summary>
/// `ShotKit.exe --render-ui &lt;dir&gt;` renders the main surfaces to PNGs with a synthetic screenshot,
/// so the look can be reviewed without clicking through the app.
/// </summary>
internal static class DevHarness
{
    public static void RenderUi(string dir)
    {
        Directory.CreateDirectory(dir);
        var sample = SampleScreenshot(1280, 760);
        var rec = new CaptureRecord { Directory = dir, BaseName = "sample", CreatedAt = DateTime.Now, Bitmap = sample, Scale = 1 };
        var app = Application.Current;

        // 0) Window shot: rounded corners + shadow on transparency, shown on a light and a dark backdrop.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var shot = WindowShot.Decorate(ScreenCapture.Crop(sample, new Int32Rect(0, 0, 900, 560)), 1.0, out _);
        long shotMs = sw.ElapsedMilliseconds;
        Storage.WritePng(shot, Path.Combine(dir, "window-shot.png"));
        foreach (var (name, bg) in new[] { ("light", Color.FromRgb(0xEE, 0xF0, 0xF4)), ("dark", Color.FromRgb(0x1C, 0x1C, 0x1E)) })
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, shot.PixelWidth, shot.PixelHeight));
                dc.DrawImage(shot, new Rect(0, 0, shot.PixelWidth, shot.PixelHeight));
            }
            var rtb = new RenderTargetBitmap(shot.PixelWidth, shot.PixelHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(v);
            Storage.WritePng(rtb, Path.Combine(dir, $"window-shot-{name}.png"));
        }
        sw.Restart();
        WindowShot.Decorate(SampleScreenshot(2560, 1400), 1.5, out _);
        File.WriteAllText(Path.Combine(dir, "window-shot-timing.txt"), $"900x560 @1x: {shotMs} ms (first call, cold), 2560x1400 @1.5x: {sw.ElapsedMilliseconds} ms");

        // Run detection first so the editor shows its findings notice in the render.
        OcrService.FindSecretsAsync(rec).GetAwaiter().GetResult();

        // 1) Editor with a few annotations
        var editor = new EditorWindow(rec);
        var red = Color.FromRgb(0xFF, 0x3B, 0x30);
        editor.AddForPreview(new RedactAnnotation { R = new Rect(441, 188, 392, 28), Size = 5 });
        editor.AddForPreview(new ShapeAnnotation { Start = new Point(304, 236), End = new Point(664, 282), Color = red, Size = 5 });
        editor.AddForPreview(new StepAnnotation { Center = new Point(304, 236), Number = 1, Color = red, Size = 5 });
        editor.AddForPreview(new HighlightAnnotation { R = new Rect(312, 300, 470, 34), Color = Color.FromRgb(0xFF, 0xCC, 0x00), Size = 5 });
        editor.AddForPreview(new StepAnnotation { Center = new Point(304, 300), Number = 2, Color = red, Size = 5 });
        editor.AddForPreview(new ArrowAnnotation { Start = new Point(960, 470), End = new Point(690, 272), Color = red, Size = 5 });
        editor.AddForPreview(new TextAnnotation { Origin = new Point(900, 478), Text = "Ezt kell átírni", Color = red, Size = 5 });
        editor.AddForPreview(new PixelateAnnotation { R = new Rect(430, 534, 360, 34), Size = 5 });
        editor.Show();

        app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            Snap((FrameworkElement)editor.Content, Path.Combine(dir, "editor.png"));
            var flat = AnnotationSurface.Export(sample, editor.ItemsForPreview, null);
            Storage.WritePng(flat, Path.Combine(dir, "export.png"));
            Storage.WritePng(Beauty.Apply(flat, Beauty.Presets[0]), Path.Combine(dir, "beauty.png"));

            // Every shape once, as exported, plus the shape dropdown.
            var kinds = Enum.GetValues<ShapeKind>();
            var shapes = new System.Collections.Generic.List<Annotation>();
            for (int i = 0; i < kinds.Length; i++)
                shapes.Add(new ShapeAnnotation { Kind = kinds[i], Start = new Point(60 + i * 240, 590), End = new Point(250 + i * 240, 720), Color = red, Size = 5 });
            Storage.WritePng(AnnotationSurface.Export(sample, shapes, null), Path.Combine(dir, "shapes.png"));
            Snap(editor.OpenShapeMenuForPreview(), Path.Combine(dir, "shape-menu.png"), dark: true);
            editor.Close();

            // 2) Thumbnail, idle and hovered
            var monitor = ScreenCapture.GetMonitors()[0];
            var thumb = new ThumbnailWindow(rec, monitor);
            thumb.ShowFindings(OcrService.FindSecretsAsync(rec).GetAwaiter().GetResult());
            thumb.Show();
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                Snap(thumb.Root, Path.Combine(dir, "thumb.png"), dark: true);
                thumb.HoverLayer.Opacity = 1;
                thumb.UpdateLayout();
                Snap(thumb.Root, Path.Combine(dir, "thumb-hover.png"), dark: true);
                thumb.Close();

                // 3) Capture overlay with a selection in progress
                var overlay = new OverlayWindow(CaptureSession.Preview(), monitor, sample, new(), primary: false);
                overlay.Show();
                app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    overlay.SimulateSelection(new Int32Rect(300, 200, 560, 300), new Point(860, 500));
                    overlay.UpdateLayout();
                    Snap((FrameworkElement)overlay.Content, Path.Combine(dir, "overlay.png"));
                    overlay.Close();

                    // 4) Settings
                    var settings = SettingsWindow.CreateForPreview();
                    settings.Show();
                    app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                    {
                        Snap((FrameworkElement)settings.Content, Path.Combine(dir, "settings.png"));
                        // A short screen (e.g. 1366×768 at 125 %): the content must scroll, the window must stay on screen.
                        settings.MaxHeight = 520;
                        settings.UpdateLayout();
                        Snap((FrameworkElement)settings.Content, Path.Combine(dir, "settings-short.png"));
                        Log.Write($"render-ui: settings window {settings.ActualWidth:0}×{settings.ActualHeight:0} at top {settings.Top:0}");
                        settings.Close();
                        app.Shutdown();
                    });
                });
            });
        });
    }

    /// <summary>
    /// `ShotKit.exe --selftest &lt;dir&gt;`: runs the real pipeline on the live desktop without touching
    /// mouse or keyboard (cold + warm capture, region select, save, clipboard, thumbnail, editor).
    /// </summary>
    public static void SelfTest(string dir)
    {
        Directory.CreateDirectory(dir);
        var app = Application.Current;
        var report = new System.Collections.Generic.List<string>();
        void Check(bool ok, string what) => report.Add((ok ? "OK    " : "FAIL  ") + what);

        void After(int ms, Action a)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (_, _) => { t.Stop(); a(); };
            t.Start();
        }

        void Finish()
        {
            File.WriteAllLines(Path.Combine(dir, "report.txt"), report);
            app.Shutdown();
        }

        void OnResult(CaptureResult? result)
        {
            Check(result != null, "capture returned a result");
            if (result == null) { Finish(); return; }
            Check(result.Bitmap.PixelWidth == 900 && result.Bitmap.PixelHeight == 560,
                $"region size {result.Bitmap.PixelWidth}x{result.Bitmap.PixelHeight} (expected 900x560)");

            var (rec, _) = App.Deliver(result);
            long delivered = CaptureSession.Clock.ElapsedMilliseconds;
            Check(Clipboard.ContainsImage(), "clipboard holds the image");
            var formats = Clipboard.GetDataObject()?.GetFormats() ?? Array.Empty<string>();
            Check(Array.IndexOf(formats, "ExcludeClipboardContentFromMonitorProcessing") >= 0, "clipboard excluded from Win+V history / cloud");
            Check(Array.IndexOf(formats, "PNG") >= 0, "clipboard has PNG format");
            report.Add($"INFO  delivered (thumbnail shown) {delivered} ms after capture start");
            var detectWatch = System.Diagnostics.Stopwatch.StartNew();
            var found = OcrService.FindSecretsAsync(rec).GetAwaiter().GetResult();
            report.Add($"INFO  background OCR + secret detection: {found.Count} finding(s), {detectWatch.ElapsedMilliseconds} ms after delivery");

            After(600, () =>
            {
                // Grab the real composited desktop corner where the thumbnail sits: like any later capture,
                // this image must NOT show it (the thumbnail is excluded from screen capture).
                var monitors = ScreenCapture.GetMonitors();
                var m = result.Monitor;
                var (desk, virt) = ScreenCapture.CaptureVirtualScreen();
                int w = Math.Min(520, m.WorkArea.Width), h = Math.Min(420, m.WorkArea.Height);
                var corner = new Int32Rect(m.WorkArea.X - virt.X, m.WorkArea.Y + m.WorkArea.Height - h - virt.Y, w, h);
                Storage.WritePng(ScreenCapture.Crop(desk, corner), Path.Combine(dir, "screen-thumbnail.png"));

                EditorWindow.Open(rec);
                After(700, () =>
                {
                    foreach (Window win in app.Windows)
                        if (win is EditorWindow ed)
                        {
                            Snap((FrameworkElement)ed.Content, Path.Combine(dir, "editor-real.png"));
                            ed.Close();
                        }

                    var deadline = DateTime.Now.AddSeconds(4);
                    while (DateTime.Now < deadline && (!File.Exists(rec.RawPath) || new FileInfo(rec.RawPath).Length == 0))
                        System.Threading.Thread.Sleep(50);
                    Check(File.Exists(rec.RawPath) && new FileInfo(rec.RawPath).Length > 0, "raw PNG saved: " + rec.RawPath);
                    Check(File.Exists(rec.SidecarPath), "sidecar JSON saved");
                    Check(!rec.RawPath.Contains("OneDrive", StringComparison.OrdinalIgnoreCase), "save location is not under OneDrive");
                    Check(monitors.Count > 0, $"{monitors.Count} monitor(s): " + string.Join(", ",
                        monitors.ConvertAll(x => $"{x.Bounds.Width}x{x.Bounds.Height}@{x.Scale:0.##}")));
                    Finish();
                });
            });
        }

        // Startup warm-up exactly like the tray app does; then the first real capture (cancelled);
        // then a second capture that selects a region and goes through the whole pipeline.
        App.Warmup();
        After(1500, () =>
        {
            CaptureSession.Start(_ => { });
            app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                long first = CaptureSession.Active?.PrimaryOverlay?.FirstFrameMs ?? -1;
                CaptureSession.Active?.Cancel();
                report.Add($"INFO  first capture after startup: overlay frame {first} ms after hotkey");
                Check(first >= 0 && first < 300, "first capture overlay appears < 300 ms");
                After(300, WarmRun);
            });
        });

        void WarmRun()
        {
                CaptureSession.Start(OnResult);
                app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    var s = CaptureSession.Active;
                    long warm = s?.PrimaryOverlay?.FirstFrameMs ?? -1;
                    report.Add($"INFO  warm: first overlay frame {warm} ms after hotkey");
                    Check(warm >= 0 && warm < 250, "warm overlay appears < 250 ms");
                    if (s?.PrimaryOverlay is { } o)
                    {
                        o.SimulateSelection(new Int32Rect(80, 80, 900, 560), new Point(980, 640));
                        o.UpdateLayout();
                        Snap((FrameworkElement)o.Content, Path.Combine(dir, "overlay-real.png"));
                    }
                    s?.FinishForTest(new Int32Rect(80, 80, 900, 560));
                });
        }
    }

    /// <summary>
    /// `ShotKit.exe --hooktest &lt;dir&gt;`: presses a synthetic PrtScn and checks that the keyboard hook takes it
    /// and starts exactly one capture. (Injected PrtScn never reaches RegisterHotKey dispatch, so whether the
    /// Snipping shortcut stays silent can only be checked with a real key press.)
    /// </summary>
    public static void HookTest(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new System.Collections.Generic.List<string>();
        void Check(bool ok, string what) => report.Add((ok ? "OK    " : "FAIL  ") + what);

        var svc = new HotkeyService { HookRefreshMs = 100 }; // the hook must keep working across its own replacements
        int captures = 0, repeats = 0, texts = 0;
        svc.CaptureText += () => texts++;
        svc.Capture += () => captures++;
        svc.CaptureRepeat += () => repeats++;
        var status = svc.Register();
        Native.keybd_event((byte)Native.VK_SNAPSHOT, 0x37, 0x1 /* extended */, UIntPtr.Zero);
        Native.keybd_event((byte)Native.VK_SNAPSHOT, 0x37, 0x1 | Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        // Ctrl+PrtScn = capture previous area.
        Native.keybd_event((byte)Native.VK_CONTROL, 0x1D, 0, UIntPtr.Zero);
        Native.keybd_event((byte)Native.VK_SNAPSHOT, 0x37, 0x1, UIntPtr.Zero);
        Native.keybd_event((byte)Native.VK_SNAPSHOT, 0x37, 0x1 | Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        Native.keybd_event((byte)Native.VK_CONTROL, 0x1D, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        // Ctrl + left Alt + S = the fallback capture key. (AltGr+S must pass through, but injecting it would type into the focused app.)
        Native.keybd_event((byte)Native.VK_CONTROL, 0x1D, 0, UIntPtr.Zero);
        Native.keybd_event((byte)Native.VK_LMENU, 0x38, 0, UIntPtr.Zero);
        Tap(0x53, 0x1F);
        Tap(0x54, 0x14); // Ctrl+Alt+T = text capture
        Native.keybd_event((byte)Native.VK_LMENU, 0x38, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        Native.keybd_event((byte)Native.VK_CONTROL, 0x1D, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            Check(status.Hook, "hook installs");
            Check(svc.HookHits == 2, $"hook takes PrtScn and Ctrl+PrtScn once each, key-ups swallowed (hits={svc.HookHits})");
            Check(captures == 2, $"PrtScn and Ctrl+Alt+S start exactly one capture each (captures={captures})");
            Check(repeats == 1, $"Ctrl+PrtScn repeats the previous area once (repeats={repeats})");
            Check(texts == 1, $"Ctrl+Alt+T starts one text capture (texts={texts})");
            Check(svc.HookRefreshes > 0, $"the hook was replaced while running (refreshes={svc.HookRefreshes})");
            if (status.Hook) OverlayKeys();
            else Done();
        };
        t.Start();

        void Done()
        {
            svc.Dispose();
            File.WriteAllLines(Path.Combine(dir, "report.txt"), report);
            Application.Current.Shutdown();
        }

        void After(int ms, Action then)
        {
            var d = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            d.Tick += (_, _) => { d.Stop(); then(); };
            d.Start();
        }

        // Esc and Enter must work on an open overlay even when it is not the foreground window, so the test
        // hands the foreground back to the window that had it before the capture.
        // A key is only injected while a capture is open: the hook swallows it, so it cannot reach another app.
        void OverlayKeys()
        {
            bool gotImage = false;
            IntPtr before = Native.GetForegroundWindow();
            bool Unfocus()
            {
                Native.SetForegroundWindow(before);
                var o = CaptureSession.Active?.PrimaryOverlay;
                return o != null && Native.GetForegroundWindow() != new System.Windows.Interop.WindowInteropHelper(o).Handle;
            }

            CaptureSession.Start(_ => { }, rememberArea: false);
            After(400, () =>
            {
                bool unfocused = Unfocus();
                if (CaptureSession.IsActive) Tap(Native.VK_ESCAPE, 0x01);
                After(300, () =>
                {
                    Check(unfocused && !CaptureSession.IsActive, $"Esc closes an overlay without keyboard focus (unfocused={unfocused})");
                    CaptureSession.Active?.Cancel();
                    CaptureSession.Start(r => gotImage = r != null, rememberArea: false);
                    After(400, () =>
                    {
                        unfocused = Unfocus();
                        if (CaptureSession.IsActive) Tap(Native.VK_RETURN, 0x1C);
                        After(400, () =>
                        {
                            Check(unfocused && !CaptureSession.IsActive && gotImage, $"Enter captures the whole monitor without keyboard focus (unfocused={unfocused})");
                            CaptureSession.Active?.Cancel();
                            Done();
                        });
                    });
                });
            });
        }

        static void Tap(int vk, byte scan)
        {
            Native.keybd_event((byte)vk, scan, 0, UIntPtr.Zero);
            Native.keybd_event((byte)vk, scan, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
    }

    /// <summary>
    /// `ShotKit.exe --uiatest &lt;dir&gt;`: opens a fixture window (a separate ShotKit process with a text box,
    /// so no real app is touched), reads it through UI Automation and checks the glued KEY=value secrets OCR misses.
    /// </summary>
    public static void UiaTest(string dir)
    {
        Directory.CreateDirectory(dir);
        var report = new System.Collections.Generic.List<string>();
        void Check(bool ok, string what) => report.Add((ok ? "OK    " : "FAIL  ") + what);

        string file = Path.Combine(dir, "uia-sample.txt");
        File.WriteAllText(file, "DATABASE_URL=postgres://admin:S3cretPass@db:5432/app\nGITHUB_TOKEN=ghp_8fK2xQ9vLmN4pR7sT1uW3yZ6aB0cD5eF2gH8\nLOG_LEVEL=info\n");
        var child = System.Diagnostics.Process.Start(Environment.ProcessPath!, $"--uia-fixture \"{file}\"");
        try
        {
            WindowInfo? win = null;
            for (int i = 0; i < 80 && win == null; i++)
            {
                System.Threading.Thread.Sleep(100);
                win = ScreenCapture.GetWindows().Find(w => Native.GetWindowThreadProcessId(w.Handle, out uint pid) != 0 && pid == child.Id);
            }
            Check(win != null, "fixture window appears");
            if (win != null)
            {
                System.Threading.Thread.Sleep(300); // let it finish layout
                var sw = System.Diagnostics.Stopwatch.StartNew();
                // Same path as a capture: snapshot of the whole desktop, then cut to the captured window.
                var all = System.Threading.Tasks.Task.Run(() => UiaText.Find(ScreenCapture.VirtualScreen, TimeSpan.FromSeconds(3))).Result;
                var found = UiaText.ToImage(all, win.Bounds, default);
                report.Add($"INFO  {found.Count} finding(s) in {sw.ElapsedMilliseconds} ms: " + string.Join(", ", found.ConvertAll(f => $"{f.Kind} {f.Box}")));
                Check(found.Exists(f => f.Kind == "GitHub token" && f.Certain), "glued GITHUB_TOKEN=ghp_… found");
                Check(found.Exists(f => f.Kind == "Jelszó a kapcsolatban"), "password in connection string found");
                var inside = new Rect(0, 0, win.Bounds.Width, win.Bounds.Height);
                inside.Inflate(8, 8);
                Check(found.Count > 0 && found.TrueForAll(f => inside.Contains(f.Box)), "boxes are in capture coordinates");
                Check(!found.Exists(f => f.Kind == "Titkos érték" && f.Box.Y > found.Find(g => g.Kind == "GitHub token")?.Box.Bottom), "LOG_LEVEL=info is not flagged");
            }
        }
        finally
        {
            try { child.Kill(); } catch { }
        }
        File.WriteAllLines(Path.Combine(dir, "report.txt"), report);
        Application.Current.Shutdown();
    }

    /// <summary>Fixture for <see cref="UiaTest"/>: a plain window with a read-only text box.</summary>
    public static void UiaFixture(string file)
    {
        var box = new System.Windows.Controls.TextBox
        {
            Text = File.ReadAllText(file),
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 16,
            Padding = new Thickness(12),
        };
        new Window { Title = "ShotKit UIA fixture", Content = box, Width = 900, Height = 260, Left = 120, Top = 120, Topmost = true, ShowActivated = false }.Show();
    }

    /// <summary>`ShotKit.exe --ocr &lt;dir&gt; [image.png]`: OCR + secret detection, writes findings and a redacted export.</summary>
    public static void OcrTest(string dir, string? imagePath)
    {
        Directory.CreateDirectory(dir);
        BitmapSource image = imagePath != null ? LoadPng(imagePath) : SampleScreenshot(1280, 760);
        var app = Application.Current;
        System.Threading.Tasks.Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ocr = WinOcr.Recognize(image, preferEnglish: true);
            long ocrMs = sw.ElapsedMilliseconds;
            var findings = ocr == null ? new System.Collections.Generic.List<Finding>() : SecretDetector.Detect(ocr);
            var lines = new System.Collections.Generic.List<string>
            {
                $"ocr: {(ocr == null ? "UNAVAILABLE" : ocr.Language)} in {ocrMs} ms, detect total {sw.ElapsedMilliseconds} ms",
                "--- text ---",
                ocr?.Text ?? "",
                "--- findings ---",
            };
            foreach (var f in findings) lines.Add($"{(f.Certain ? "SECRET " : "maybe  ")} {f.Kind,-22} {f.Box}");
            File.WriteAllLines(Path.Combine(dir, "ocr-report.txt"), lines);
            app.Dispatcher.Invoke(() =>
            {
                var items = new System.Collections.Generic.List<Annotation>();
                foreach (var f in findings) items.Add(new RedactAnnotation { R = f.Box });
                Storage.WritePng(AnnotationSurface.Export(image, items, null), Path.Combine(dir, "ocr-redacted.png"));
                app.Shutdown();
            });
        });
    }

    private static BitmapSource LoadPng(string path)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.UriSource = new Uri(Path.GetFullPath(path));
        img.EndInit();
        img.Freeze();
        return img;
    }

    private static void Snap(FrameworkElement el, string path, bool dark = false)
    {
        var dpi = VisualTreeHelper.GetDpi(el);
        int w = (int)Math.Ceiling(el.ActualWidth * dpi.DpiScaleX), h = (int)Math.Ceiling(el.ActualHeight * dpi.DpiScaleY);
        var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Draw through a VisualBrush so the element's own margin/offset does not shift it out of frame.
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            var bounds = new Rect(0, 0, el.ActualWidth, el.ActualHeight);
            if (dark) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x3A, 0x4A, 0x5E)), null, bounds);
            dc.DrawRectangle(new VisualBrush(el), null, bounds);
        }
        rtb.Render(v);
        Storage.WritePng(rtb, path);
    }

    /// <summary>A fake dark code editor, including fake secrets for redaction tests.</summary>
    public static BitmapSource SampleScreenshot(int w, int h)
    {
        var v = new DrawingVisual();
        var mono = new Typeface("Cascadia Mono, Consolas");
        var ui = new Typeface("Segoe UI");
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x32, 0x32, 0x33)), null, new Rect(0, 0, w, 36));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x25, 0x25, 0x26)), null, new Rect(0, 36, 240, h - 36));
            Text(dc, "app — settings.env — Visual Studio Code", ui, 13, Color.FromRgb(0xCC, 0xCC, 0xCC), 16, 9);
            string[] files = { "src", "  api", "  web", "settings.env", "README.md", "package.json" };
            for (int i = 0; i < files.Length; i++)
                Text(dc, files[i], ui, 13, Color.FromRgb(0xB0, 0xB0, 0xB0), 22, 60 + i * 26);

            string[] lines =
            {
                "# Production settings",
                "DATABASE_URL=postgres://app@db.internal:5432/prod",
                "GITHUB_TOKEN=ghp_8fK2xQ9vLmN4pR7sT1uW3yZ6aB0cD5eF2gH8",
                "ADMIN_EMAIL=ops-team@example.com",
                "FEATURE_FLAGS=new-checkout,dark-mode",
                "LOG_LEVEL=info",
                "",
                "# Payments",
                "STRIPE_KEY=sk_live_51Hx9mQ2eZvKYlo2C8Wn4Tq7Rb",
                "WEBHOOK_URL=https://hooks.example.com/pay",
            };
            for (int i = 0; i < lines.Length; i++)
            {
                Text(dc, (i + 1).ToString(CultureInfo.InvariantCulture), mono, 14, Color.FromRgb(0x6E, 0x76, 0x81), 262, 78 + i * 58);
                var color = lines[i].StartsWith('#') ? Color.FromRgb(0x6A, 0x99, 0x55) : Color.FromRgb(0xD4, 0xD4, 0xD4);
                Text(dc, lines[i], mono, 16, color, 318, 76 + i * 58);
            }
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        rtb.Freeze();
        return rtb;
    }

    private static void Text(DrawingContext dc, string s, Typeface tf, double size, Color c, double x, double y) =>
        dc.DrawText(new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, new SolidColorBrush(c), 1.0), new Point(x, y));
}
