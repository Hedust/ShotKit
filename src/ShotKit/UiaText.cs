using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace ShotKit;

/// <summary>
/// Second text source for secret detection: asks the captured windows for their text through UI Automation.
/// Unlike OCR it sees every character exactly (including KEY=value lines OCR drops), but only for apps that
/// expose text: terminals, Notepad, Office, WPF/WinForms apps.
/// </summary>
internal static class UiaText
{
    // Chromium/Electron (Chrome, Edge, VS Code, Slack, Discord) and Firefox turn on their accessibility engine
    // for the rest of the session once a UIA client reads them (VS Code even switches to screen-reader mode),
    // so they are left to OCR.
    private static readonly string[] SkipClasses = { "Chrome_WidgetWin_", "MozillaWindowClass" };

    private const int MaxWindows = 4;

    /// <summary>
    /// Starts reading app text for <paramref name="screen"/> right when the screen is frozen, so the positions
    /// match the captured pixels even if an app scrolls while the user is still selecting. Null when disabled.
    /// </summary>
    public static Task<List<Finding>>? StartSnapshot(Int32Rect screen)
    {
        var s = Settings.Current;
        if (!s.SmartRedact || !s.UiAutomationText) return null;
        return Task.Run(() => Find(screen, TimeSpan.FromSeconds(2)));
    }

    /// <summary>Keeps the findings inside <paramref name="screen"/> and moves them into image coordinates.</summary>
    public static List<Finding> ToImage(List<Finding> found, Int32Rect screen, Vector offset)
    {
        var area = new Rect(screen.X, screen.Y, screen.Width, screen.Height);
        var result = new List<Finding>();
        foreach (var f in found)
        {
            var center = new Point(f.Box.X + f.Box.Width / 2, f.Box.Y + f.Box.Height / 2);
            if (!area.Contains(center)) continue;
            var box = new Rect(f.Box.X - area.X + offset.X, f.Box.Y - area.Y + offset.Y, f.Box.Width, f.Box.Height);
            double pad = Math.Max(3, box.Height * 0.2);
            box.Inflate(pad, pad);
            result.Add(f with { Box = box });
        }
        return result;
    }

    /// <summary>Findings in screen coordinates (unpadded) for text visible in <paramref name="screen"/>; empty on failure.</summary>
    public static List<Finding> Find(Int32Rect screen, TimeSpan budget)
    {
        var sw = Stopwatch.StartNew();
        var findings = new List<Finding>();
        var area = new Rect(screen.X, screen.Y, screen.Width, screen.Height);
        try
        {
            var windows = ScreenCapture.GetWindows();
            int used = 0;
            foreach (var w in windows)
            {
                if (ScreenCapture.Intersect(w.Bounds, screen) == null) continue;
                if (SkipClasses.Any(c => w.ClassName.StartsWith(c, StringComparison.Ordinal))) continue;
                if (used++ >= MaxWindows || sw.Elapsed > budget) break;

                AutomationElementCollection elements;
                try
                {
                    elements = AutomationElement.FromHandle(w.Handle).FindAll(TreeScope.Subtree,
                        new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true));
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
                {
                    continue; // window closed or refused; try the next one
                }
                foreach (AutomationElement el in elements)
                {
                    if (sw.Elapsed > budget) break;
                    try
                    {
                        var bounds = el.Current.BoundingRectangle;
                        if (bounds.IsEmpty || !bounds.IntersectsWith(area)) continue;
                        var pattern = (TextPattern)el.GetCurrentPattern(TextPattern.Pattern);
                        foreach (var range in pattern.GetVisibleRanges())
                            Collect(range, w, windows, area, findings);
                    }
                    catch (Exception ex) when (ex is ElementNotAvailableException or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
                    {
                        // This element vanished or lacks FindText; the rest of the window still counts.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Apps die, hang or refuse; OCR still runs, so this source is best effort.
            Log.Write("uia: " + ex.GetType().Name + ": " + ex.Message);
        }
        Log.Write($"uia: {findings.Count} finding(s) in {sw.ElapsedMilliseconds} ms");
        return findings;
    }

    private static void Collect(TextPatternRange range, WindowInfo owner, List<WindowInfo> windows, Rect area, List<Finding> findings)
    {
        string text = range.GetText(50_000);
        var seen = new HashSet<string>();
        foreach (string line in text.Split('\r', '\n'))
        {
            foreach (var m in SecretDetector.Scan(line))
            {
                string value = line.Substring(m.Start, m.Length);
                if (!seen.Add(value)) continue;
                foreach (var r in Locate(range, value))
                {
                    // Only text that is really visible: inside the area and not under another window.
                    var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
                    if (!area.Contains(center)) continue;
                    if (windows.Find(w => Contains(w.Bounds, center))?.Handle != owner.Handle) continue;
                    findings.Add(new Finding(m.Kind, r, m.Certain));
                }
            }
        }
    }

    /// <summary>Screen rectangles of every occurrence of <paramref name="value"/> (several if it wraps).</summary>
    private static List<Rect> Locate(TextPatternRange range, string value)
    {
        var rects = new List<Rect>();
        var search = range.Clone();
        for (int i = 0; i < 20; i++)
        {
            var hit = search.FindText(value, backward: false, ignoreCase: false);
            if (hit == null) break;
            rects.AddRange(hit.GetBoundingRectangles());
            search.MoveEndpointByRange(TextPatternRangeEndpoint.Start, hit, TextPatternRangeEndpoint.End);
            if (search.CompareEndpoints(TextPatternRangeEndpoint.Start, search, TextPatternRangeEndpoint.End) >= 0) break;
        }
        return rects;
    }

    private static bool Contains(Int32Rect r, Point p) =>
        p.X >= r.X && p.Y >= r.Y && p.X < r.X + r.Width && p.Y < r.Y + r.Height;
}
