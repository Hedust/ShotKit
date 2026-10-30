using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

internal static class ClipboardService
{
    /// <summary>
    /// Puts an image on the clipboard as bitmap + PNG. The extra formats keep it out of
    /// Win+V history and cloud clipboard sync, so a raw capture with secrets is not retained.
    /// </summary>
    public static bool CopyImage(BitmapSource bitmap)
    {
        var data = new DataObject();
        // CF_DIB readers (Paint, older apps) ignore alpha and would show a window shot's transparent
        // shadow as black, so they get a copy on white; the PNG format keeps the transparency.
        data.SetImage(HasAlpha(bitmap) ? Flatten(bitmap) : bitmap);
        data.SetData("PNG", new MemoryStream(Storage.EncodePng(bitmap)));
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));

        // Another app may hold the clipboard open for a moment; retry briefly.
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, copy: true);
                return true;
            }
            catch (COMException)
            {
                Thread.Sleep(25);
            }
            catch (ExternalException)
            {
                Thread.Sleep(25);
            }
        }
        Log.Write("clipboard busy, copy failed");
        return false;
    }

    private static bool HasAlpha(BitmapSource b) => b.Format == PixelFormats.Pbgra32 || b.Format == PixelFormats.Bgra32;

    private static BitmapSource Flatten(BitmapSource b)
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            var r = new Rect(0, 0, b.PixelWidth, b.PixelHeight);
            dc.DrawRectangle(Brushes.White, null, r);
            dc.DrawImage(b, r);
        }
        var rtb = new RenderTargetBitmap(b.PixelWidth, b.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(v);
        var opaque = new FormatConvertedBitmap(rtb, PixelFormats.Bgr32, null, 0);
        opaque.Freeze();
        return opaque;
    }
}
