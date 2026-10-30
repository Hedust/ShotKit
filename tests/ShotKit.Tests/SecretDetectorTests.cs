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
    public void Ignores_harmless_text(string text)
    {
        Assert.Empty(Detect(text));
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
    public void Password_in_connection_string_is_found()
    {
        Assert.Contains(Detect("postgres://admin:S3cretPass@db:5432/app"), f => f.Kind == "Jelszó a kapcsolatban");
    }
}
