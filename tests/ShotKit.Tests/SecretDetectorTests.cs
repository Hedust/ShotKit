using System.Linq;
using System.Windows;
using Xunit;

namespace ShotKit.Tests;

public class SecretDetectorTests
{
    /// <summary>Builds an OCR line where every character is 10 px wide and words are separated by one space.</summary>
    private static WinOcr.Result Line(string text, double y = 0)
    {
        var words = new System.Collections.Generic.List<WinOcr.Word>();
        double x = 0;
        foreach (var w in text.Split(' '))
        {
            words.Add(new WinOcr.Word(w, new Rect(x, y, w.Length * 10, 20)));
            x += (w.Length + 1) * 10;
        }
        return new WinOcr.Result(new[] { new WinOcr.Line(words) }, "test");
    }

    private static System.Collections.Generic.List<Finding> Detect(string text) => SecretDetector.Detect(Line(text));

    [Theory]
    [InlineData("token: ghp_8fK2xQ9vLmN4pR7sT1uW3yZ6aB0cD5eF2gH8", "GitHub token")]
    [InlineData("key sk_1ive_51Hx9mQ2eZvKYlo2C8Wn4Tq7Rb end", "Stripe-kulcs")] // OCR read "live" as "1ive"
    [InlineData("AWS AKIAIOSFODNN7EXAMPLE here", "AWS-kulcs")]
    [InlineData("export OPENAI=sk-proj-abcdefghijklmnopqrstuvwxyz012345", "API-kulcs")]
    [InlineData("bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N", "JWT")]
    [InlineData("contact ops-team@example.com today", "E-mail")]
    [InlineData("server 8.8.8.8 is up", "IP-cím")]
    [InlineData("card 4111 1111 1111 1111 exp", "Kártyaszám")]
    public void Finds_known_secret_shapes(string text, string kind)
    {
        Assert.Contains(Detect(text), f => f.Kind == kind && f.Certain);
    }

    [Theory]
    [InlineData("commit 3f786850e387550fdab836ed7c6dc1beca6b1f3e merged")] // git SHA
    [InlineData("id 123e4567-e89b-12d3-a456-426614174000 ok")]           // GUID
    [InlineData("router 192.168.1.10 and 10.0.0.1 and 127.0.0.1")]      // private / loopback
    [InlineData("card 4111 1111 1111 1112 fails Luhn")]
    [InlineData("plain words in a normal sentence")]
    [InlineData("version 1.02.3.4 released")]
    [InlineData("Author: Stephen King wrote it")]   // "auth" inside "author"
    [InlineData("tokenizer: sentencepiece")]        // "token" inside "tokenizer"
    public void Ignores_harmless_text(string text)
    {
        Assert.Empty(Detect(text));
    }

    [Fact]
    public void Authorization_header_hides_the_token_not_the_scheme()
    {
        // "Authorization: Bearer " is 22 characters, so the token starts at x = 220.
        var f = Assert.Single(Detect("Authorization: Bearer 9f8a7b6c5d4e3f2a1b0c"));
        Assert.True(f.Box.Left > 200, $"box should cover the token, not 'Bearer', was {f.Box}");
    }

    [Fact]
    public void Hides_only_the_value_of_a_secret_assignment()
    {
        // "password=hunter2xyz" is one OCR word; only the value part (after '=') must be covered.
        var f = Assert.Single(Detect("password=hunter2xyz"));
        Assert.True(f.Box.Left > 60, $"box should start near the value, was {f.Box}");
        Assert.True(f.Box.Right >= 190, $"box should reach the end of the value, was {f.Box}");
    }

    [Fact]
    public void Flags_unknown_high_entropy_tokens_as_uncertain()
    {
        var f = Assert.Single(Detect("value Zq8xV2mN7pL4kR9sT3wY6bC1dF5gH0jK"));
        Assert.False(f.Certain);
    }

    [Fact]
    public void Email_box_covers_the_whole_address_when_OCR_reads_a_dash_as_em_dash()
    {
        // "contact " is 8 characters, so the address starts at x = 80.
        var f = Assert.Single(Detect("contact ops—team@example.com"));
        Assert.Equal("E-mail", f.Kind);
        Assert.True(f.Box.Left <= 80, $"box should start at 'ops', was {f.Box}");
    }

    [Theory]
    [InlineData("20260901-120000-000.raw.png", 30, true)]
    [InlineData("20260901-120000-000-2.png", 30, true)]
    [InlineData("20260901-120000-000.json", 30, true)]
    [InlineData("20261025-120000-000.raw.png", 30, false)] // younger than the retention
    [InlineData("20261001-120000-000.raw.png", 0, false)]  // 0 = keep forever
    [InlineData("vacation.png", 30, false)]                // the user's own file in a custom folder
    [InlineData("20260901-120000-000.raw.png.bak", 30, false)] // not our exact name pattern
    public void Retention_deletes_only_old_ShotKit_files(string name, int days, bool expired)
    {
        Assert.Equal(expired, Storage.IsExpired(name, new System.DateTime(2026, 10, 30), days));
    }

    [Fact]
    public void Cleanup_removes_old_captures_and_keeps_everything_else()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shotkit-test-" + System.Guid.NewGuid().ToString("N"));
        string old = System.IO.Path.Combine(root, "2020-01"), fresh = System.IO.Path.Combine(root, System.DateTime.Now.ToString("yyyy-MM"));
        System.IO.Directory.CreateDirectory(old);
        System.IO.Directory.CreateDirectory(fresh);
        string now = System.DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        foreach (var f in new[] { "20200101-120000-000.raw.png", "20200101-120000-000.png", "20200101-120000-000.json" })
            System.IO.File.WriteAllText(System.IO.Path.Combine(old, f), "x");
        System.IO.File.WriteAllText(System.IO.Path.Combine(old, "notes.txt"), "user file");
        System.IO.File.WriteAllText(System.IO.Path.Combine(fresh, now + ".raw.png"), "x");
        try
        {
            int deleted = Storage.Cleanup(30, new[] { root });
            Assert.Equal(1, deleted);
            Assert.Equal(new[] { "notes.txt" }, System.IO.Directory.GetFiles(old).Select(System.IO.Path.GetFileName));
            Assert.True(System.IO.File.Exists(System.IO.Path.Combine(fresh, now + ".raw.png")));
        }
        finally
        {
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Save_folder_inside_OneDrive_is_refused_even_through_a_junction()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shotkit-test-" + System.Guid.NewGuid().ToString("N"));
        string synced = System.IO.Path.Combine(root, "FakeOneDrive"), link = System.IO.Path.Combine(root, "Shots");
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(synced, "Pictures"));
        string? saved = System.Environment.GetEnvironmentVariable("OneDrive");
        System.Environment.SetEnvironmentVariable("OneDrive", synced);
        try
        {
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{synced}\"") { CreateNoWindow = true, UseShellExecute = false }))
                p!.WaitForExit();
            Assert.NotNull(Settings.FolderProblem(System.IO.Path.Combine(synced, "Pictures")));
            Assert.NotNull(Settings.FolderProblem(System.IO.Path.Combine(link, "Pictures")));
            Assert.Null(Settings.FolderProblem(root));
            Assert.NotNull(Settings.FolderProblem(@"\\server\share\shots"));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("OneDrive", saved);
            if (System.IO.Directory.Exists(link)) System.IO.Directory.Delete(link); // removes the junction only
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void A_long_minified_line_is_scanned_quickly()
    {
        // UI Automation hands over lines of up to 50,000 characters; this one took about 9 seconds.
        string line = string.Concat(Enumerable.Repeat("ab-", 50_000 / 3));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        SecretDetector.Scan(line);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Pixelation_over_a_solid_box_does_not_bring_the_hidden_text_back()
    {
        var white = new byte[100 * 100 * 4];
        System.Array.Fill(white, (byte)255);
        var image = System.Windows.Media.Imaging.BitmapSource.Create(100, 100, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, white, 400);
        var result = AnnotationSurface.Export(image, new Annotation[]
        {
            new RedactAnnotation { R = new Rect(20, 20, 40, 40) },
            new PixelateAnnotation { R = new Rect(0, 0, 100, 100) },
        }, null);
        var pixel = new byte[4];
        result.CopyPixels(new Int32Rect(40, 40, 1, 1), pixel, 4, 0);
        Assert.True(pixel[0] < 32, $"the box must stay black, was {pixel[0]}");
    }

    [Fact]
    public void Password_in_connection_string_is_found()
    {
        Assert.Contains(Detect("postgres://admin:S3cretPass@db:5432/app"), f => f.Kind == "Jelszó a kapcsolatban");
    }
}
