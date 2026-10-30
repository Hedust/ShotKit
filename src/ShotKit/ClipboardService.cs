using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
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
        data.SetImage(bitmap);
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
}
