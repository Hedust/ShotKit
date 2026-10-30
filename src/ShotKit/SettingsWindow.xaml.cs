using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using WinForms = System.Windows.Forms;

namespace ShotKit;

/// <summary>Settings apply and save immediately; there is no OK/Cancel.</summary>
public partial class SettingsWindow : Window
{
    private static SettingsWindow? _open;

    private static readonly (int Days, string Label)[] Retention =
        { (0, "Soha"), (1, "1 nap"), (7, "1 hét"), (30, "30 nap"), (90, "90 nap") };

    private static readonly int[] ThumbSeconds = { 3, 6, 10, 20 };

    private static readonly (string Action, string Keys)[] Keys =
    {
        ("Képernyőfotó", "PrtScn"),
        ("Képernyőfotó 3 mp múlva", "Shift+PrtScn"),
        ("Előző terület újra", "Ctrl+PrtScn"),
        ("Szöveg kiolvasása (OCR)", "Ctrl+Alt+T"),
        ("Tartalék fotó-billentyű", "Ctrl+Alt+S"),
    };

    private bool _loading = true;

    public static void Open()
    {
        if (_open != null)
        {
            _open.Activate();
            return;
        }
        _open = new SettingsWindow();
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _open.Activate();
    }

    internal static SettingsWindow CreateForPreview() => new();

    private const double ScreenMargin = 16;

    private void FitTo(MonitorInfo m, bool place)
    {
        double s = m.Scale;
        MaxHeight = m.WorkArea.Height / s - 2 * ScreenMargin;
        MaxWidth = m.WorkArea.Width / s - 2 * ScreenMargin;
        Width = Math.Min(560, MaxWidth);
        if (!place) return;
        // Provisional spot until the real height is known; never above the work area.
        Left = m.WorkArea.X / s + (m.WorkArea.Width / s - Width) / 2;
        Top = m.WorkArea.Y / s + ScreenMargin;
    }

    private void CenterOn(MonitorInfo m)
    {
        double s = m.Scale, waY = m.WorkArea.Y / s, waH = m.WorkArea.Height / s;
        Top = Math.Max(waY + ScreenMargin, waY + (waH - ActualHeight) / 2);
    }

    private SettingsWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle);

        // Fit the monitor it opens on (the tray click's): on short screens the content scrolls
        // instead of pushing the title bar off-screen. Re-fit when dragged to a monitor with another DPI.
        var monitor = ScreenCapture.MonitorAtCursor(ScreenCapture.GetMonitors());
        FitTo(monitor, place: true);
        Loaded += (_, _) => CenterOn(monitor);
        DpiChanged += (_, _) => FitTo(ScreenCapture.MonitorAtCursor(ScreenCapture.GetMonitors()), place: false);
        var s = Settings.Current;

        ShowFolder();
        ChangeFolderBtn.Click += (_, _) => ChangeFolder();
        ResetFolderBtn.Click += (_, _) => SetFolder(null);

        foreach (var (days, label) in Retention)
            RetentionPanel.Children.Add(Segment("retention", label, s.RetentionDays == days, () => SetRetention(days), days));
        ShowRetentionHint();

        foreach (int sec in ThumbSeconds)
            ThumbPanel.Children.Add(Segment("thumb", $"{sec} mp", s.ThumbnailSeconds == sec, () => Update(x => x.ThumbnailSeconds = sec)));

        Bind(ShadowSwitch, s.WindowShadow, v => Update(x => x.WindowShadow = v));
        Bind(RedactSwitch, s.SmartRedact, v =>
        {
            Update(x => x.SmartRedact = v);
            UiaSwitch.IsEnabled = v;
        });
        Bind(UiaSwitch, s.UiAutomationText, v => Update(x => x.UiAutomationText = v));
        UiaSwitch.IsEnabled = s.SmartRedact;
        Bind(AutostartSwitch, TrayIcon.IsAutostart(), TrayIcon.SetAutostart);

        for (int i = 0; i < Keys.Length; i++)
        {
            KeysGrid.RowDefinitions.Add(new RowDefinition());
            var action = new TextBlock { Text = Keys[i].Action, Margin = new Thickness(0, 3, 0, 3) };
            var keys = new TextBlock { Text = Keys[i].Keys, Foreground = (System.Windows.Media.Brush)FindResource("TextMuted"), Margin = new Thickness(0, 3, 0, 3) };
            Grid.SetRow(action, i);
            Grid.SetRow(keys, i);
            Grid.SetColumn(keys, 1);
            KeysGrid.Children.Add(action);
            KeysGrid.Children.Add(keys);
        }
        _loading = false;
    }

    private static void Update(Action<Settings> change)
    {
        change(Settings.Current);
        Settings.Current.Save();
    }

    private void Bind(CheckBox box, bool value, Action<bool> onChange)
    {
        box.IsChecked = value;
        box.Checked += (_, _) => { if (!_loading) onChange(true); };
        box.Unchecked += (_, _) => { if (!_loading) onChange(false); };
    }

    private RadioButton Segment(string group, string label, bool isChecked, Action onChecked, object? tag = null)
    {
        var rb = new RadioButton { Style = (Style)FindResource("Segment"), GroupName = group, Content = label, IsChecked = isChecked, Tag = tag };
        rb.Checked += (_, _) => { if (!_loading) onChecked(); };
        return rb;
    }

    // ---------- folder ----------

    private void ShowFolder()
    {
        FolderText.Text = Storage.Root + (Settings.Current.SaveFolder == null ? "  (alapértelmezett, helyi)" : "");
        FolderText.ToolTip = Storage.Root;
        ResetFolderBtn.Visibility = Settings.Current.SaveFolder == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ChangeFolder()
    {
        using var dialog = new WinForms.FolderBrowserDialog
        {
            Description = "Hová mentse a ShotKit a fotókat? (Csak helyi mappa; OneDrive és hálózat nem lehet.)",
            UseDescriptionForTitle = true,
            InitialDirectory = Storage.Root,
        };
        if (dialog.ShowDialog() != WinForms.DialogResult.OK) return;
        SetFolder(dialog.SelectedPath);
    }

    private void SetFolder(string? path)
    {
        if (path != null)
        {
            string? problem = Settings.FolderProblem(path) ?? WriteProblem(path);
            if (problem != null)
            {
                FolderError.Text = problem;
                FolderError.Visibility = Visibility.Visible;
                return;
            }
            if (string.Equals(Path.GetFullPath(path).TrimEnd('\\'), Storage.DefaultRoot, StringComparison.OrdinalIgnoreCase)) path = null;
        }
        FolderError.Visibility = Visibility.Collapsed;
        Update(x =>
        {
            if (x.SaveFolder != null && !x.PreviousFolders.Contains(x.SaveFolder, StringComparer.OrdinalIgnoreCase))
                x.PreviousFolders.Add(x.SaveFolder);
            x.SaveFolder = path;
        });
        ShowFolder();
        ShowRetentionHint();
    }

    private static string? WriteProblem(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            string probe = Path.Combine(path, ".shotkit-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (Exception ex)
        {
            return "Ebbe a mappába nem tudok írni: " + ex.Message;
        }
    }

    // ---------- retention ----------

    private void SetRetention(int days)
    {
        int doomed = Storage.Expired(days).Count(f => f.EndsWith(".raw.png", StringComparison.OrdinalIgnoreCase));
        if (doomed > 0)
        {
            var answer = MessageBox.Show(this,
                $"Ez a beállítás most azonnal {doomed} fotót töröl véglegesen (a {Older(days)} régebbieket), és utána folyamatosan törli, ami ennél régebbi lesz.\n\nFolytatod?",
                "Régi fotók törlése", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                // Put the selection back without re-triggering.
                _loading = true;
                int current = Settings.Current.RetentionDays;
                foreach (RadioButton rb in RetentionPanel.Children)
                    rb.IsChecked = rb.Tag is int d && d == current;
                _loading = false;
                return;
            }
        }
        Update(x => x.RetentionDays = days);
        ShowRetentionHint();
        App.RunCleanup();
    }

    /// <summary>"1 napnál", "1 hétnél", "30 napnál" (Hungarian suffix harmony).</summary>
    private static string Older(int days) => days == 7 ? "1 hétnél" : $"{days} napnál";

    private void ShowRetentionHint()
    {
        int days = Settings.Current.RetentionDays;
        RetentionHint.Text = days == 0
            ? "A fotók megmaradnak, amíg kézzel nem törlöd őket."
            : $"A {Older(days)} régebbi fotók véglegesen törlődnek (nem kerülnek a Lomtárba). Csak a ShotKit saját fájljait törli.";
    }
}
