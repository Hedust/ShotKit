using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace ShotKit;

internal sealed record Finding(string Kind, Rect Box, bool Certain);

/// <summary>
/// Finds secrets and personal data in OCR output. Patterns are anchored on well-known prefixes and
/// tolerate typical OCR confusions (O/0, l/1/I). A match is mapped back to the boxes of the words it covers.
///
/// Assistant level, not a guarantee: Windows OCR drops some lines entirely (notably KEY=value with a
/// long random value glued to the key), so "no findings" never means "safe". The UI says
/// "lehetséges titok" and the solid-box tool stays the reliable way to hide things.
/// </summary>
internal static class SecretDetector
{
    private sealed record Rule(string Kind, Regex Pattern, bool Certain = true, Func<string, bool>? Validate = null);

    private const RegexOptions Opt = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Rule[] Rules =
    {
        new("GitHub token", new Regex(@"\bgh[pousr]_[A-Za-z0-9]{20,}", Opt)),
        new("GitHub token", new Regex(@"\bgithub_pat_[A-Za-z0-9_]{20,}", Opt)),
        new("API-kulcs", new Regex(@"\bsk-(?:ant-|proj-|svcacct-|live-)?[A-Za-z0-9_\-]{20,}", Opt)),
        new("Stripe-kulcs", new Regex(@"\b[sr]k[_ ](?:[l1I|]ive|test)[_ ][A-Za-z0-9]{6,}", Opt)),
        new("Stripe webhook", new Regex(@"\bwhsec_[A-Za-z0-9]{20,}", Opt)),
        new("AWS-kulcs", new Regex(@"\b(?:AK|AS)[I1l|]A[A-Z0-9]{12,}", Opt)),
        new("Slack token", new Regex(@"\bx[o0]x[abporse]-[A-Za-z0-9\-]{10,}", Opt)),
        new("Google API-kulcs", new Regex(@"\bA[I1l]za[0-9A-Za-z_\-]{30,}", Opt)),
        new("JWT", new Regex(@"\beyJ[A-Za-z0-9_\-]{10,}(?:\.[A-Za-z0-9_\-]{4,}){0,2}", Opt)),
        new("Privát kulcs", new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", Opt)),
        new("Jelszó a kapcsolatban", new Regex(@"://[^\s:/@]+:([^\s@/]{3,})@", Opt)),
        // KEY=value assignments whose key name says "secret"; only the value is hidden.
        // "author" and "tokenizer" are not secrets, and after "Authorization:" the scheme word is not the value.
        // The {0,80} and {1,64} limits here and in the e-mail rule keep a minified line of 50,000 characters linear.
        new("Titkos érték", new Regex(@"(?i)\b[\w.\-]{0,80}(?:secret|token(?!iz)|passw(?:or)?d|pwd|api[_\-]?key|apikey|access[_\-]?key|private[_\-]?key|auth(?!or(?!iz))|credential)[\w.\-]{0,80}\s*[:=]\s*[""']?(?:(?:bearer|basic|digest)\s+)?([^\s""']{6,})", Opt)),
        // OCR often reads "-" as an en/em dash; without them the box would start mid-address.
        new("E-mail", new Regex(@"\b[A-Za-z0-9._%+\-‐-―]{1,64}@[A-Za-z0-9.\-]{1,255}\.[A-Za-z]{2,}\b", Opt)),
        new("IP-cím", new Regex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", Opt), Validate: IsPublicIPv4),
        new("Kártyaszám", new Regex(@"\b(?:\d[ \-]?){12,18}\d\b", Opt), Validate: IsLuhn),
    };

    private static readonly Regex HexOnly = new(@"^[0-9a-fA-F]+$", Opt);
    private static readonly Regex Guid = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", Opt);
    private static readonly Regex Integrity = new(@"^sha(?:256|384|512)-", Opt);

    public static List<Finding> Detect(WinOcr.Result ocr)
    {
        var findings = new List<Finding>();
        foreach (var line in ocr.Lines)
        {
            // Build the line text and remember which characters belong to which word.
            var sb = new StringBuilder();
            var spans = new List<(int Start, int End, WinOcr.Word Word)>();
            foreach (var w in line.Words)
            {
                if (sb.Length > 0) sb.Append(' ');
                int start = sb.Length;
                sb.Append(w.Text);
                spans.Add((start, sb.Length, w));
            }
            foreach (var m in Scan(sb.ToString()))
            {
                var box = BoxFor(spans, m.Start, m.Start + m.Length);
                if (!box.IsEmpty) findings.Add(new Finding(m.Kind, box, m.Certain));
            }
        }
        return Merge(findings);
    }

    /// <summary>A secret-looking span in plain text (character offsets).</summary>
    internal readonly record struct TextMatch(string Kind, int Start, int Length, bool Certain);

    /// <summary>Rule matches plus unclaimed high-entropy words in one line of text.</summary>
    internal static List<TextMatch> Scan(string text)
    {
        var result = new List<TextMatch>();
        var covered = new List<(int, int)>();
        foreach (var rule in Rules)
        {
            foreach (Match m in rule.Pattern.Matches(text))
            {
                var g = m.Groups.Count > 1 && m.Groups[1].Success ? m.Groups[1] : m.Groups[0];
                if (rule.Validate != null && !rule.Validate(g.Value)) continue;
                if (covered.Any(c => g.Index < c.Item2 && c.Item1 < g.Index + g.Length)) continue;
                covered.Add((g.Index, g.Index + g.Length));
                result.Add(new TextMatch(rule.Kind, g.Index, g.Length, rule.Certain));
            }
        }

        // Suspicious high-entropy words that no rule claimed (possible unknown tokens).
        foreach (Match word in Word.Matches(text))
        {
            int start = word.Index, end = word.Index + word.Length;
            if (covered.Any(c => start < c.Item2 && c.Item1 < end)) continue;
            string t = word.Value.Trim('"', '\'', ',', ';', '(', ')');
            int eq = t.IndexOf('=');
            if (eq >= 0) t = t[(eq + 1)..];
            if (LooksLikeSecret(t)) result.Add(new TextMatch("Gyanús karaktersor", start, end - start, false));
        }
        return result;
    }

    private static readonly Regex Word = new(@"\S+", Opt);

    private static bool LooksLikeSecret(string t)
    {
        if (t.Length < 24) return false;
        if (Guid.IsMatch(t) || Integrity.IsMatch(t)) return false;
        if (HexOnly.IsMatch(t) && t.Length is 40 or 64) return false; // git / sha hashes are not secrets
        if (t.Contains("://") || t.Contains('/') && t.Count(c => c == '/') > 2) return false; // URLs and paths
        bool letters = t.Any(char.IsLetter), digits = t.Any(char.IsDigit);
        if (!letters || !digits) return false;
        return Entropy(t) >= 4.0;
    }

    private static double Entropy(string s)
    {
        var counts = new Dictionary<char, int>();
        foreach (char c in s) counts[c] = counts.TryGetValue(c, out int n) ? n + 1 : 1;
        double e = 0;
        foreach (int n in counts.Values)
        {
            double p = n / (double)s.Length;
            e -= p * Math.Log2(p);
        }
        return e;
    }

    /// <summary>Union of the word boxes overlapped by [start, end). Partial words are fully covered.</summary>
    private static Rect BoxFor(List<(int Start, int End, WinOcr.Word Word)> spans, int start, int end)
    {
        Rect box = Rect.Empty;
        foreach (var s in spans)
        {
            if (s.Start >= end || s.End <= start) continue;
            var r = s.Word.Box;
            // Only part of the word matched (e.g. "TOKEN=value"): cover the value proportionally.
            int from = Math.Max(start, s.Start), to = Math.Min(end, s.End);
            int len = Math.Max(1, s.End - s.Start);
            if (from > s.Start || to < s.End)
            {
                double x1 = r.X + r.Width * (from - s.Start) / len;
                double x2 = r.X + r.Width * (to - s.Start) / len;
                r = new Rect(x1, r.Y, Math.Max(1, x2 - x1), r.Height);
            }
            box = box.IsEmpty ? r : Rect.Union(box, r);
        }
        if (!box.IsEmpty)
        {
            // Generous padding: proportional cuts are estimates and OCR boxes are tight.
            double pad = Math.Max(3, box.Height * 0.2);
            box.Inflate(pad, pad);
        }
        return box;
    }

    internal static List<Finding> Merge(List<Finding> list)
    {
        var result = new List<Finding>();
        foreach (var f in list.OrderByDescending(f => f.Certain))
        {
            int i = result.FindIndex(r => IoU(r.Box, f.Box) > 0.4 || r.Box.Contains(f.Box));
            if (i < 0) result.Add(f);
        }
        return result;
    }

    private static double IoU(Rect a, Rect b)
    {
        var i = Rect.Intersect(a, b);
        if (i.IsEmpty) return 0;
        double inter = i.Width * i.Height;
        return inter / (a.Width * a.Height + b.Width * b.Height - inter);
    }

    private static bool IsPublicIPv4(string s)
    {
        if (!IPAddress.TryParse(s, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        if (s.Split('.').Any(p => p.Length > 1 && p[0] == '0')) return false; // version numbers like 1.02.3.4
        return !(b[0] == 10 || b[0] == 127 || b[0] == 0 || b[0] >= 224
                 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                 || (b[0] == 192 && b[1] == 168)
                 || (b[0] == 169 && b[1] == 254)
                 || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                 || (b[0] == 192 && b[1] == 0 && b[2] == 2)
                 || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                 || (b[0] == 203 && b[1] == 0 && b[2] == 113));
    }

    private static bool IsLuhn(string s)
    {
        var digits = s.Where(char.IsDigit).Select(c => c - '0').ToArray();
        if (digits.Length < 13 || digits.Length > 19) return false;
        int sum = 0;
        bool dbl = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i];
            if (dbl) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            dbl = !dbl;
        }
        return sum % 10 == 0;
    }
}
