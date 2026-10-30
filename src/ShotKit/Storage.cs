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

    /// <summary>Background secret detection for this capture (raw-image coordinates).</summary>
    public Task<List<Finding>>? FindingsTask { get; set; }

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
    /// Local, non-synced root. %LOCALAPPDATA% is not part of OneDrive known-folder backup;
    /// captures never go to OneDrive automatically (user decision).
    /// </summary>
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Shots");

    private static readonly object NameGate = new();

    public static CaptureRecord Create(BitmapSource bitmap, double scale)
    {
        var now = DateTime.Now;
        string dir = Path.Combine(Root, now.ToString("yyyy-MM"));
        System.IO.Directory.CreateDirectory(dir);

        string baseName;
        lock (NameGate)
        {
            baseName = now.ToString("yyyyMMdd-HHmmss-fff");
            int n = 2;
            while (File.Exists(Path.Combine(dir, baseName + ".raw.png")))
                baseName = now.ToString("yyyyMMdd-HHmmss-fff") + "-" + n++;
            // Reserve the name right away so a capture in the same millisecond cannot collide.
            File.WriteAllBytes(Path.Combine(dir, baseName + ".raw.png"), Array.Empty<byte>());
        }

        var rec = new CaptureRecord { Directory = dir, BaseName = baseName, CreatedAt = now, Bitmap = bitmap, Scale = scale };
        Task.Run(() =>
        {
            try
            {
                WritePng(bitmap, rec.RawPath);
                WriteSidecar(rec, bitmap.PixelWidth, bitmap.PixelHeight);
            }
            catch (Exception ex)
            {
                Log.Write("save failed: " + ex.Message);
            }
        });
        return rec;
    }

    public static void WritePng(BitmapSource bitmap, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bitmap));
        string tmp = path + ".tmp";
        using (var fs = File.Create(tmp))
            enc.Save(fs);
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
        if (!System.IO.Directory.Exists(Root)) return list;
        foreach (var month in System.IO.Directory.GetDirectories(Root).OrderByDescending(d => d, StringComparer.Ordinal))
        {
            foreach (var raw in System.IO.Directory.GetFiles(month, "*.raw.png").OrderByDescending(f => f, StringComparer.Ordinal))
            {
                if (new FileInfo(raw).Length == 0) continue;
                string name = Path.GetFileName(raw)[..^".raw.png".Length];
                if (!DateTime.TryParseExact(name.Length >= 19 ? name[..19] : name, "yyyyMMdd-HHmmss-fff", null,
                        System.Globalization.DateTimeStyles.None, out var created))
                    created = File.GetCreationTime(raw);
                list.Add(new CaptureRecord { Directory = month, BaseName = name, CreatedAt = created });
                if (list.Count >= count) return list;
            }
        }
        return list;
    }

    /// <summary>A nicely named copy for drag &amp; drop into chats and mail.</summary>
    public static string ShareCopy(CaptureRecord rec)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ShotKit");
        System.IO.Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, rec.FriendlyName);
        if (File.Exists(rec.SharePath) && new FileInfo(rec.SharePath).Length > 0)
            File.Copy(rec.SharePath, target, overwrite: true);
        else if (rec.Bitmap != null)
            WritePng(rec.Bitmap, target);
        return target;
    }
}
