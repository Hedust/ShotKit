using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>Background OCR jobs. Results are cached per capture so thumbnail and editor share one run.</summary>
internal static class OcrService
{
    public static Task<List<Finding>> FindSecretsAsync(CaptureRecord record)
    {
        if (record.FindingsTask != null) return record.FindingsTask;
        var bitmap = record.LoadBitmap();
        record.FindingsTask = Task.Run(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ocr = WinOcr.Recognize(bitmap, preferEnglish: true);
            var findings = ocr == null ? new List<Finding>() : SecretDetector.Detect(ocr);
            Log.Write($"detect: {findings.Count} finding(s) in {sw.ElapsedMilliseconds} ms ({(ocr == null ? "ocr unavailable" : ocr.Language)})");
            return findings;
        });
        return record.FindingsTask;
    }

    /// <summary>Plain text of an image in the user's language (accents intact), or null if OCR is unavailable.</summary>
    public static Task<string?> ReadTextAsync(BitmapSource bitmap) =>
        Task.Run(() => WinOcr.Recognize(bitmap, preferEnglish: false)?.Text);
}
