using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace ShotKit;

public partial class App : Application
{
    private const string MutexName = "ShotKit.SingleInstance";
    private const string SignalName = "ShotKit.CaptureSignal";

    private Mutex? _mutex;
    private EventWaitHandle? _signal;
    private HotkeyService? _hotkeys;
    private TrayIcon? _tray;
    private volatile bool _quitting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            LogUnhandled(ex.Exception);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Write("crash: " + ex.ExceptionObject);

        if (e.Args.Length >= 2 && e.Args[0] == "--render-ui")
        {
            DevHarness.RenderUi(e.Args[1]);
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--write-icon")
        {
            AppIcon.WriteIco(e.Args[1]);
            Shutdown();
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--ocr")
        {
            DevHarness.OcrTest(e.Args[1], e.Args.Length >= 3 ? e.Args[2] : null);
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--uiatest")
        {
            DevHarness.UiaTest(e.Args[1]);
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--uia-fixture")
        {
            DevHarness.UiaFixture(e.Args[1]);
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--hooktest")
        {
            DevHarness.HookTest(e.Args[1]);
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            DevHarness.SelfTest(e.Args[1]);
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool first);
        if (first) Settings.Load();
        _signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
        if (!first)
        {
            // Already running: launching the exe again means "take a screenshot".
            _signal.Set();
            Shutdown();
            return;
        }

        var listener = new Thread(() =>
        {
            while (_signal.WaitOne())
            {
                if (_quitting) return;
                Dispatcher.BeginInvoke(StartCapture);
            }
        }) { IsBackground = true, Name = "ShotKit signal" };
        listener.Start();

        _hotkeys = new HotkeyService();
        _hotkeys.Capture += StartCapture;
        _hotkeys.CaptureDelayed += StartCaptureDelayed;
        _hotkeys.CaptureText += StartCaptureText;
        _hotkeys.CaptureRepeat += StartRepeatArea;
        var status = _hotkeys.Register();

        _tray = new TrayIcon(this, status);
        if (!status.PrintScreen)
        {
            _tray.Notify("ShotKit fut — Ctrl+Alt+S",
                status.WindowsOwnsPrintScreen
                    ? "A PrtScn-t most a Windows kivágóeszköze használja. Kattints ide, és kapcsold ki a „Print Screen billentyű a képernyőkivágáshoz” opciót."
                    : "A PrtScn-t egy másik alkalmazás foglalja. Addig a Ctrl+Alt+S működik.");
        }
        else if (!e.Args.Contains("--background"))
        {
            _tray.Notify("ShotKit fut", "Nyomd meg a PrtScn-t egy képernyőfotóhoz.");
        }

        // Warm up WPF rendering + JIT for the hot path so the first PrtScn is instant.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Warmup);

        // Retention: once shortly after startup, then every few hours.
        var cleanup = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        cleanup.Tick += (_, _) =>
        {
            cleanup.Interval = TimeSpan.FromHours(3);
            RunCleanup();
        };
        cleanup.Start();
    }

    private string? _lastError;
    private int _errorRepeats;

    /// <summary>An error in layout comes back on every frame; logged each time it pushes all history out of the log in a second.</summary>
    private void LogUnhandled(Exception ex)
    {
        string text = ex.ToString();
        if (text != _lastError)
        {
            _lastError = text;
            _errorRepeats = 0;
            Log.Write("unhandled: " + text);
        }
        else if (++_errorRepeats % 100 == 0)
        {
            Log.Write($"unhandled: the same error {_errorRepeats} more times ({ex.Message})");
        }
    }

    internal static void RunCleanup()
    {
        int days = Settings.Current.RetentionDays;
        System.Threading.Tasks.Task.Run(() => Storage.Cleanup(days)); // with 0 only the temporary drag copies go
    }

    /// <summary>Ctrl+PrtScn: the same screen area again, no overlay. Falls back to a normal capture.</summary>
    public void StartRepeatArea()
    {
        if (CaptureSession.IsActive) return;
        var a = Settings.Current.LastArea;
        var result = a is { Length: 4 } ? CaptureSession.CaptureArea(new Int32Rect(a[0], a[1], a[2], a[3]), Settings.Current.LastAreaWasWindow) : null;
        if (result == null)
        {
            StartCapture();
            return;
        }
        OnCaptured(result);
    }

    public void StartCapture()
    {
        if (CaptureSession.IsActive) return;
        CaptureSession.Start(OnCaptured);
    }

    /// <summary>Select a region and copy its text (local OCR) instead of the image.</summary>
    public void StartCaptureText()
    {
        if (CaptureSession.IsActive) return;
        CaptureSession.Start(rememberArea: false, done: async result =>
        {
            if (result == null) return;
            string? text = await OcrService.ReadTextAsync(result.Bitmap);
            if (string.IsNullOrWhiteSpace(text))
            {
                _tray?.Notify("Nem találtam szöveget",
                    text == null ? "A Windows szövegfelismerő (OCR) nem érhető el ezen a gépen." : "A kijelölt területen nincs felismerhető szöveg.");
                return;
            }
            if (ClipboardService.CopyText(text))
                _tray?.Notify($"Szöveg másolva ({text.Length} karakter)", text.Length > 120 ? text[..120] + "…" : text);
            else
                _tray?.Notify("A szöveg nem került a vágólapra", ClipboardService.BusyMessage);
            ScheduleTrim(TimeSpan.FromSeconds(8));
        });
    }

    private DispatcherTimer? _delay;

    public void StartCaptureDelayed()
    {
        // One countdown: pressing again restarts it instead of queueing a second capture.
        if (_delay == null)
        {
            _delay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _delay.Tick += (_, _) =>
            {
                _delay.Stop();
                StartCapture();
            };
        }
        _delay.Stop();
        _delay.Start();
    }

    private void OnCaptured(CaptureResult? result)
    {
        if (result != null) Deliver(result);
        ScheduleTrim(TimeSpan.FromSeconds(8));
    }

    /// <summary>Capture → local save (background) → clipboard → corner thumbnail.</summary>
    internal static (CaptureRecord Record, ThumbnailWindow Thumbnail) Deliver(CaptureResult result)
    {
        // Clipboard first: if saving fails, the capture is still there to paste.
        byte[] png = Storage.EncodePng(result.Bitmap); // encoded once, for the clipboard and the file
        bool copied = ClipboardService.CopyImage(result.Bitmap, png);
        var record = Storage.Create(result.Bitmap, result.Monitor.Scale, png);
        // App text was read when the screen froze; keep what lies inside the capture, in image coordinates.
        if (result.UiaFindings != null)
            record.UiaTask = result.UiaFindings.ContinueWith(t => UiaText.ToImage(t.Result, result.ScreenRect, result.Offset),
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnRanToCompletion);
        var thumb = ThumbnailManager.Show(record, result.Monitor);
        if (!copied) thumb.ShowToast("Foglalt a vágólap");
        Log.Write($"capture: delivered {result.Bitmap.PixelWidth}x{result.Bitmap.PixelHeight} in {CaptureSession.Clock.ElapsedMilliseconds} ms since hotkey");

        if (!Settings.Current.SmartRedact) return (record, thumb);
        // Local OCR looks for possible secrets in the background; the thumbnail offers one-click redaction.
        OcrService.FindSecretsAsync(record).ContinueWith(t =>
        {
            if (t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && t.Result.Count > 0)
                thumb.Dispatcher.BeginInvoke(() => thumb.ShowFindings(t.Result));
        });
        return (record, thumb);
    }

    /// <summary>
    /// Runs the hot path once off-screen (capture, overlay, thumbnail) so JIT and WPF's first-window
    /// costs are paid at startup instead of on the first PrtScn.
    /// </summary>
    internal static void Warmup()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (bmp, _) = ScreenCapture.CaptureVirtualScreen();
            var small = ScreenCapture.Crop(bmp, new Int32Rect(0, 0, Math.Min(64, bmp.PixelWidth), Math.Min(64, bmp.PixelHeight)));
            ScreenCapture.GetWindows();
            var monitor = ScreenCapture.GetMonitors()[0];
            Storage.EncodePng(small);

            var overlay = OverlayWindow.CreateWarmup(monitor, small);
            overlay.ContentRendered += (_, _) => overlay.Close();
            overlay.Show();

            var rec = new CaptureRecord { Directory = Storage.Root, BaseName = "warmup", CreatedAt = DateTime.Now, Bitmap = small };
            var thumb = new ThumbnailWindow(rec, monitor) { Left = -32000, Top = -32000 };
            thumb.ContentRendered += (_, _) => thumb.Close();
            thumb.Show();
            Log.Write($"warmup done in {sw.ElapsedMilliseconds} ms on .NET {Environment.Version}");
            ScheduleTrim(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            Log.Write("warmup failed: " + ex.Message);
        }
    }

    private static DispatcherTimer? _trimTimer;

    /// <summary>Debounced memory trim once the app has gone idle again.</summary>
    internal static void ScheduleTrim(TimeSpan delay)
    {
        _trimTimer ??= new DispatcherTimer(DispatcherPriority.ApplicationIdle);
        _trimTimer.Stop();
        _trimTimer.Interval = delay;
        _trimTimer.Tick -= OnTrim;
        _trimTimer.Tick += OnTrim;
        _trimTimer.Start();
    }

    private static void OnTrim(object? sender, EventArgs e)
    {
        _trimTimer?.Stop();
        if (CaptureSession.IsActive) return;
        Native.TrimMemory();
    }

    public void Quit()
    {
        _quitting = true;
        _signal?.Set();
        _tray?.Dispose();
        _hotkeys?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
