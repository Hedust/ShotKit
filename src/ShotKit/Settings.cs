using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace ShotKit;

/// <summary>User settings, stored as JSON next to the log (local, never synced).</summary>
internal sealed class Settings
{
    /// <summary>Custom capture folder; null = the default local folder.</summary>
    public string? SaveFolder { get; set; }

    /// <summary>Delete captures older than this many days; 0 = keep forever.</summary>
    public int RetentionDays { get; set; }

    public int ThumbnailSeconds { get; set; } = 6;
    public bool WindowShadow { get; set; } = true;
    public bool SmartRedact { get; set; } = true;
    public bool UiAutomationText { get; set; } = true;

    /// <summary>Last shape picked in the editor's shape tool.</summary>
    public ShapeKind Shape { get; set; } = ShapeKind.Rectangle;

    /// <summary>Folders used before, so history and retention still reach captures saved there.</summary>
    public System.Collections.Generic.List<string> PreviousFolders { get; set; } = new();

    /// <summary>Last captured area in virtual-screen pixels, for "capture previous area".</summary>
    public int[]? LastArea { get; set; }
    public bool LastAreaWasWindow { get; set; }

    public static Settings Current { get; private set; } = new();

    private static string FilePath => Path.Combine(Storage.DefaultRoot, "settings.json");

    private static bool _loaded;
    private static readonly object SaveGate = new();

    public static void Load()
    {
        _loaded = true;
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch (Exception ex)
        {
            Log.Write("settings unreadable, using defaults: " + ex.Message);
            Current = new Settings();
        }
        // A folder that became synced (or vanished) since it was chosen falls back to the local default.
        if (Current.SaveFolder != null && FolderProblem(Current.SaveFolder) != null)
        {
            Log.Write("save folder rejected at startup: " + Current.SaveFolder);
            // Keep it for history and retention: an unplugged drive may come back.
            if (!Current.PreviousFolders.Contains(Current.SaveFolder, StringComparer.OrdinalIgnoreCase))
                Current.PreviousFolders.Add(Current.SaveFolder);
            Current.SaveFolder = null;
        }
    }

    /// <summary>Writes the settings; a no-op in dev-harness runs, which never call <see cref="Load"/>.</summary>
    public void Save()
    {
        if (!_loaded) return;
        lock (SaveGate)
        try
        {
            Directory.CreateDirectory(Storage.DefaultRoot);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write("settings save failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Why a folder cannot hold captures, or null if it is fine. Captures must stay on this machine:
    /// OneDrive, other cloud sync roots and network locations are refused (user decision).
    /// </summary>
    public static string? FolderProblem(string path)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\') + "\\"; }
        catch { return "Érvénytelen elérési út."; }

        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return "Hálózati mappába nem menthetsz, a fotók csak ezen a gépen maradhatnak.";
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(full)!);
            if (drive.DriveType == DriveType.Network) return "Hálózati meghajtóra nem menthetsz, a fotók csak ezen a gépen maradhatnak.";
            if (drive.DriveType == DriveType.NoRootDirectory || !drive.IsReady) return "A meghajtó nem érhető el.";
        }
        catch { return "A meghajtó nem érhető el."; }

        // A junction or symlink can lead into a synced folder: check the real target of every existing level too.
        foreach (string candidate in RealPaths(full))
        {
            foreach (string root in SyncRoots())
            {
                string r = root.TrimEnd('\\') + "\\";
                if (candidate.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                    return "Ez a mappa felhőbe szinkronizálódik (pl. OneDrive), ide nem menthetsz automatikusan.";
            }
        }
        if (IsCloudPlaceholder(full)) return "Ez a mappa felhőbe szinkronizálódik, ide nem menthetsz automatikusan.";
        return null;
    }

    /// <summary>The path itself plus, for each existing link on the way up, the path through its final target.</summary>
    private static System.Collections.Generic.IEnumerable<string> RealPaths(string full)
    {
        yield return full;
        string? dir = full.TrimEnd('\\');
        string rest = "";
        while (!string.IsNullOrEmpty(dir))
        {
            string? target = null;
            try
            {
                var info = new DirectoryInfo(dir);
                if (info.Exists && info.LinkTarget != null) target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            }
            catch { /* unreadable link: the plain path check still applies */ }
            if (target != null) yield return Path.Combine(target, rest).TrimEnd('\\') + "\\";
            rest = Path.Combine(Path.GetFileName(dir), rest);
            dir = Path.GetDirectoryName(dir);
        }
    }

    /// <summary>Cloud Files placeholders (any provider) carry pinned/unpinned/recall attributes.</summary>
    private static bool IsCloudPlaceholder(string full)
    {
        const int Pinned = 0x80000, Unpinned = 0x100000, RecallOnOpen = 0x40000, RecallOnDataAccess = 0x400000;
        for (string? dir = full.TrimEnd('\\'); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                int a = (int)File.GetAttributes(dir);
                if ((a & (Pinned | Unpinned | RecallOnOpen | RecallOnDataAccess)) != 0) return true;
            }
            catch { }
        }
        return false;
    }

    private static System.Collections.Generic.IEnumerable<string> SyncRoots()
    {
        foreach (string env in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            if (Environment.GetEnvironmentVariable(env) is { Length: > 0 } p) yield return p;

        var found = new System.Collections.Generic.List<string>();
        try
        {
            using var accounts = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            foreach (string name in accounts?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var k = accounts!.OpenSubKey(name);
                if (k?.GetValue("UserFolder") is string f && f.Length > 0) found.Add(f);
            }
            // Every Cloud Files provider (OneDrive, Dropbox, Google Drive, iCloud, ...) registers its roots here.
            using var mgr = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager");
            foreach (string name in mgr?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var roots = mgr!.OpenSubKey(name + @"\UserSyncRoots");
                foreach (string v in roots?.GetValueNames() ?? Array.Empty<string>())
                    if (roots!.GetValue(v) is string f && f.Length > 0) found.Add(f);
            }
        }
        catch (Exception ex)
        {
            Log.Write("sync root lookup failed: " + ex.Message);
        }
        foreach (string f in found.Distinct(StringComparer.OrdinalIgnoreCase)) yield return f;

        // Older sync clients that do not use Cloud Files.
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string n in new[] { "Dropbox", "Google Drive", "iCloudDrive", "Box" })
            yield return Path.Combine(home, n);
    }
}
