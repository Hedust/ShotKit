using System.Collections.Generic;
using System.Linq;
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
        var uia = record.UiaTask;
        record.FindingsTask = Task.Run(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ocr = WinOcr.Recognize(bitmap, preferEnglish: true);
            var findings = ocr == null ? new List<Finding>() : SecretDetector.Detect(ocr);
            int fromOcr = findings.Count;
            // UI Automation sees lines OCR drops; a hung app must not hold the result back.
            if (uia != null && await Task.WhenAny(uia, Task.Delay(2500)) == uia && uia.Status == TaskStatus.RanToCompletion)
                findings = SecretDetector.Merge(findings.Concat(uia.Result).ToList());
            Log.Write($"detect: {findings.Count} finding(s) ({fromOcr} from OCR) in {sw.ElapsedMilliseconds} ms ({(ocr == null ? "ocr unavailable" : ocr.Language)})");
            return findings;
        });
        return record.FindingsTask;
    }

    /// <summary>Plain text of an image in the user's language (accents intact), or null if OCR is unavailable.</summary>
    public static Task<string?> ReadTextAsync(BitmapSource bitmap) =>
        Task.Run(() => WinOcr.Recognize(bitmap, preferEnglish: false)?.Text);
}
