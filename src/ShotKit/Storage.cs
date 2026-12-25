using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>One capture on disk: raw pixels, optional edited export, and a small sidecar.</summary>
internal sealed class CaptureRecord
{
    public required string Directory { get; init; }
    public required string BaseName { get; init; }
    public required DateTime CreatedAt { get; init; }
    public BitmapSource? Bitmap { get; set; }
    public double Scale { get; set; } = 1.0;

    public string RawPath => Path.Combine(Directory, BaseName + ".raw.png");
    public string EditedPath => Path.Combine(Directory, BaseName + ".png");
    public string SidecarPath => Path.Combine(Directory, BaseName + ".json");

    /// <summary>The best version to share: the edited export if it exists, else the raw capture.</summary>
    public string SharePath => File.Exists(EditedPath) ? EditedPath : RawPath;

    public string FriendlyName => $"Képernyőfotó {CreatedAt:yyyy-MM-dd HH.mm.ss}.png";

    /// <summary>Latest edited export (set by the editor), if any.</summary>
    public BitmapSource? Edited { get; set; }

    /// <summary>Boxes already applied from the thumbnail ("Kitakarás + másolás"), in raw-image coordinates.</summary>
    public List<System.Windows.Rect>? Redactions { get; set; }

    /// <summary>Background secret detection for this capture (raw-image coordinates).</summary>
    public Task<List<Finding>>? FindingsTask { get; set; }

    /// <summary>Text read from the captured apps via UI Automation, started at capture time (image coordinates).</summary>
    public Task<List<Finding>>? UiaTask { get; set; }

    public BitmapSource LoadBitmap() => Bitmap ??= Load(RawPath);

    public BitmapSource LoadEditedOrRaw()
    {
        if (Edited != null) return Edited;
        if (File.Exists(EditedPath) && new FileInfo(EditedPath).Length > 0) return Edited = Load(EditedPath);
        return LoadBitmap();
    }

    private static BitmapSource Load(string path)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad; // do not keep the file locked
        img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        img.UriSource = new Uri(path);
        img.EndInit();
        img.Freeze();
        return img;
    }
}

internal static class Storage
{
    /// <summary>
    /// Local, non-synced default. %LOCALAPPDATA% is not part of OneDrive known-folder backup;
    /// captures never go to OneDrive automatically (user decision). Log and settings always live here.
    /// </summary>
    public static string DefaultRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shots");

    /// <summary>Where captures go: the chosen folder (validated as local in <see cref="Settings"/>) or the default.</summary>
    public static string Root => Settings.Current.SaveFolder ?? DefaultRoot;

    private static readonly object NameGate = new();

    /// <param name="png">The bitmap already encoded, if the caller has it.</param>
    public static CaptureRecord Create(BitmapSource bitmap, double scale, byte[]? png = null)
    {
        var now = DateTime.Now;
        string dir, baseName;
        try
        {
            (dir, baseName) = Reserve(Root, now);
        }
        catch (Exception ex) when (Root != DefaultRoot)
        {
            // Chosen folder vanished or refuses files (USB drive pulled, read-only): never lose the capture.
            Log.Write($"save folder unavailable ({ex.Message}), using the default folder");
            (dir, baseName) = Reserve(DefaultRoot, now);
        }

        var rec = new CaptureRecord { Directory = dir, BaseName = baseName, CreatedAt = now, Bitmap = bitmap, Scale = scale };
        Task.Run(() =>
        {
            try
            {
                if (png != null) WriteFile(rec.RawPath, fs => fs.Write(png));
                else WritePng(bitmap, rec.RawPath);
                WriteSidecar(rec, bitmap.PixelWidth, bitmap.PixelHeight);
            }
            catch (Exception ex)
            {
                Log.Write("save failed: " + ex.Message);
            }
        });
        return rec;
    }

    /// <summary>Creates the month folder and reserves a file name in it.</summary>
    private static (string Dir, string BaseName) Reserve(string root, DateTime now)
    {
        string dir = Path.Combine(root, now.ToString("yyyy-MM"));
        System.IO.Directory.CreateDirectory(dir);
        lock (NameGate)
        {
            string baseName = now.ToString("yyyyMMdd-HHmmss-fff");
            int n = 2;
            while (File.Exists(Path.Combine(dir, baseName + ".raw.png")))
                baseName = now.ToString("yyyyMMdd-HHmmss-fff") + "-" + n++;
            // Reserve the name right away so a capture in the same millisecond cannot collide.
            File.WriteAllBytes(Path.Combine(dir, baseName + ".raw.png"), Array.Empty<byte>());
            return (dir, baseName);
        }
    }

    public static void WritePng(BitmapSource bitmap, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bitmap));
        WriteFile(path, enc.Save);
    }

    /// <summary>Through a temporary file, so a crash never leaves half an image under the real name.</summary>
    private static void WriteFile(string path, Action<Stream> write)
    {
        string tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
            write(fs);
        File.Move(tmp, path, overwrite: true);
    }

    public static byte[] EncodePng(BitmapSource bitmap)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static void WriteSidecar(CaptureRecord rec, int width, int height)
    {
        var json = JsonSerializer.Serialize(new
        {
            created = rec.CreatedAt,
            width,
            height,
            scale = rec.Scale,
        }, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(rec.SidecarPath, json);
    }

    /// <summary>Most recent captures, newest first.</summary>
    public static List<CaptureRecord> Recent(int count)
    {
        var list = new List<CaptureRecord>();
        var months = Roots.Where(System.IO.Directory.Exists)
            .SelectMany(r => System.IO.Directory.GetDirectories(r).Where(d => MonthFolder.IsMatch(Path.GetFileName(d))))
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal);
        string? enough = null;
        foreach (var month in months)
        {
            // Once full, only the same month in another root can still hold newer captures.
            if (enough != null && Path.GetFileName(month) != enough) break;
            foreach (var raw in System.IO.Directory.GetFiles(month, "*.raw.png").OrderByDescending(f => f, StringComparer.Ordinal))
            {
                if (new FileInfo(raw).Length == 0) continue;
                string name = Path.GetFileName(raw)[..^".raw.png".Length];
                if (!DateTime.TryParseExact(name.Length >= 19 ? name[..19] : name, "yyyyMMdd-HHmmss-fff", null,
                        System.Globalization.DateTimeStyles.None, out var created))
                    created = File.GetCreationTime(raw);
                list.Add(new CaptureRecord { Directory = month, BaseName = name, CreatedAt = created });
            }
            if (list.Count >= count) enough ??= Path.GetFileName(month);
        }
        var recent = list.OrderByDescending(r => r.CreatedAt).Take(count).ToList();
        foreach (var r in recent) r.Scale = ReadScale(r.SidecarPath);
        return recent;
    }

    /// <summary>Display scale the capture was taken at (the editor sizes its tools by it); 1 without a sidecar.</summary>
    private static double ReadScale(string sidecar)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(sidecar));
            return doc.RootElement.GetProperty("scale").GetDouble();
        }
        catch
        {
            return 1.0;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex CaptureFile =
        new(@"^(\d{8}-\d{6}-\d{3})(?:-\d+)?(?:\.raw\.png|\.png|\.json)(?:\.tmp)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex MonthFolder =
        new(@"^\d{4}-\d{2}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// True if <paramref name="fileName"/> is one of ShotKit's own capture files and older than the retention.
    /// Anything else (the user's own files in a custom folder) is never touched.
    /// </summary>
    internal static bool IsExpired(string fileName, DateTime now, int retentionDays)
    {
        if (retentionDays <= 0) return false;
        var m = CaptureFile.Match(fileName);
        if (!m.Success) return false;
        if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd-HHmmss-fff", null,
                System.Globalization.DateTimeStyles.None, out var created)) return false;
        return now - created > TimeSpan.FromDays(retentionDays);
    }

    /// <summary>Current folder first, then the default and any folder used before.</summary>
    private static IEnumerable<string> Roots =>
        new[] { Root, DefaultRoot }.Concat(Settings.Current.PreviousFolders).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Capture files older than the retention, in the current and the default folder.</summary>
    public static List<string> Expired(int retentionDays) => Expired(retentionDays, Roots);

    internal static List<string> Expired(int retentionDays, IEnumerable<string> roots)
    {
        var result = new List<string>();
        if (retentionDays <= 0) return result;
        var now = DateTime.Now;
        foreach (string root in roots)
        {
            if (!System.IO.Directory.Exists(root)) continue;
            foreach (string month in System.IO.Directory.GetDirectories(root))
            {
                if (!MonthFolder.IsMatch(Path.GetFileName(month))) continue;
                result.AddRange(System.IO.Directory.GetFiles(month).Where(f => IsExpired(Path.GetFileName(f), now, retentionDays)));
            }
        }
        return result;
    }

    /// <summary>Permanently deletes expired captures (and old drag &amp; drop copies); returns how many photos went.</summary>
    public static int Cleanup(int retentionDays)
    {
        int photos = Cleanup(retentionDays, Roots);
        // Drag & drop copies are temporary whatever the retention says, "never" included.
        var keep = TimeSpan.FromDays(retentionDays is > 0 and < 7 ? retentionDays : 7);
        string share = Path.Combine(Path.GetTempPath(), "ShotKit");
        if (System.IO.Directory.Exists(share))
            foreach (string f in System.IO.Directory.GetFiles(share))
                try { if (DateTime.Now - File.GetLastWriteTime(f) > keep) File.Delete(f); } catch { }
        return photos;
    }

    internal static int Cleanup(int retentionDays, IEnumerable<string> roots)
    {
        var files = Expired(retentionDays, roots);
        int photos = 0;
        foreach (string f in files)
        {
            try
            {
                File.Delete(f);
                if (f.EndsWith(".raw.png", StringComparison.OrdinalIgnoreCase)) photos++;
            }
            catch (Exception ex)
            {
                Log.Write($"cleanup: cannot delete {Path.GetFileName(f)}: {ex.Message}");
            }
        }
        foreach (string? month in files.Select(Path.GetDirectoryName).Distinct())
        {
            try
            {
                if (month != null && !System.IO.Directory.EnumerateFileSystemEntries(month).Any()) System.IO.Directory.Delete(month);
            }
            catch { /* still in use: next run */ }
        }
        if (files.Count > 0) Log.Write($"cleanup: deleted {photos} capture(s) older than {retentionDays} day(s)");
        return photos;
    }

    /// <summary>A nicely named copy for drag &amp; drop into chats and mail.</summary>
    public static string ShareCopy(CaptureRecord rec)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShotKit");
        System.IO.Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, rec.FriendlyName);
        if (rec.Edited != null)
            WritePng(rec.Edited, target); // its file may still be on the way to disk; never fall back to the raw one
        else if (File.Exists(rec.SharePath) && new FileInfo(rec.SharePath).Length > 0)
            File.Copy(rec.SharePath, target, overwrite: true);
        else if (rec.Bitmap != null)
            WritePng(rec.Bitmap, target);
        return target;
    }
}
