using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShotKit;

/// <summary>
/// Windows' built-in offline OCR (Windows.Media.Ocr) called through raw WinRT vtables.
/// This avoids the ~25 MB Windows SDK projection, keeping ShotKit a sub-1 MB executable.
/// Interface IDs and method order come from the system WinMD metadata.
/// Call from a background thread.
/// </summary>
internal static unsafe class WinOcr
{
    public sealed record Word(string Text, Rect Box);

    public sealed record Line(IReadOnlyList<Word> Words)
    {
        public string Text => string.Join(" ", Words.Select(w => w.Text));
    }

    public sealed record Result(IReadOnlyList<Line> Lines, string Language)
    {
        public string Text => string.Join(Environment.NewLine, Lines.Select(l => l.Text));
    }

    private static readonly Guid IID_IOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IID_ILanguageFactory = new("9b0252ac-0c27-44f8-b792-9793fb66c63e");
    private static readonly Guid IID_ISoftwareBitmapFactory = new("c99feb69-2d62-4d47-a6b3-4fdb6a07fdf8");
    private static readonly Guid IID_IMemoryBuffer = new("fbc4dd2a-245b-11e4-af98-689423260cf8");
    private static readonly Guid IID_IMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");
    private static readonly Guid IID_IClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");

    private const int BitmapPixelFormatBgra8 = 87;
    private const int BitmapBufferAccessWrite = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public float X, Y, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlaneDescription { public int StartIndex, Width, Height, Stride; }

    [DllImport("combase.dll")]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    /// <param name="preferEnglish">Secret detection prefers en-US (tokens are ASCII); text capture prefers the user's language.</param>
    public static Result? Recognize(BitmapSource image, bool preferEnglish)
    {
        RoInitialize(1); // MTA; harmless if already initialized
        IntPtr statics = IntPtr.Zero, engine = IntPtr.Zero;
        try
        {
            statics = Factory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
            (engine, string language) = CreateEngine(statics, preferEnglish);
            if (engine == IntPtr.Zero) return null;

            uint maxDim;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(statics, 6))(statics, &maxDim));

            int w = image.PixelWidth, h = image.PixelHeight;

            // Upscaling helps small captures a lot; large ones already have big enough text, and 2x of a
            // 4K capture would cost ~130 MB of pixels. Always stay within the engine's size limit.
            int longSide = Math.Max(w, h);
            double scale = Math.Min(longSide <= 1400 ? 2.0 : 1.0, maxDim / (double)longSide);
            if (scale >= 1)
                return new Result(RecognizeOne(engine, image, scale, 0, 0), language);

            // Very large captures: overlapping tiles at 1x.
            var lines = new List<Line>();
            int tile = (int)maxDim, step = Math.Max(1, tile - 240);
            for (int y = 0; y < h; y += step)
            for (int x = 0; x < w; x += step)
            {
                var r = new Int32Rect(x, y, Math.Min(tile, w - x), Math.Min(tile, h - y));
                lines.AddRange(RecognizeOne(engine, new CroppedBitmap(image, r), 1, x, y));
                if (x + tile >= w) break;
            }
            return new Result(lines, language);
        }
        catch (Exception ex)
        {
            Log.Write("ocr failed: " + ex.Message);
            return null;
        }
        finally
        {
            Release(engine);
            Release(statics);
        }
    }

    /// <summary>Installed recognizer languages, e.g. "hu", "en-US".</summary>
    public static bool IsAvailable()
    {
        RoInitialize(1);
        IntPtr statics = IntPtr.Zero, engine = IntPtr.Zero;
        try
        {
            statics = Factory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
            (engine, _) = CreateEngine(statics, preferEnglish: false);
            return engine != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
        finally
        {
            Release(engine);
            Release(statics);
        }
    }

    private static (IntPtr Engine, string Language) CreateEngine(IntPtr statics, bool preferEnglish)
    {
        IntPtr engine = IntPtr.Zero;
        if (preferEnglish)
        {
            engine = FromLanguage(statics, "en-US");
            if (engine != IntPtr.Zero) return (engine, "en-US");
        }
        // TryCreateFromUserProfileLanguages
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(statics, 10))(statics, &engine));
        if (engine != IntPtr.Zero) return (engine, "profile");
        if (!preferEnglish)
        {
            engine = FromLanguage(statics, "en-US");
            if (engine != IntPtr.Zero) return (engine, "en-US");
        }
        return (IntPtr.Zero, "");
    }

    private static IntPtr FromLanguage(IntPtr statics, string tag)
    {
        IntPtr langFactory = IntPtr.Zero, lang = IntPtr.Zero, engine = IntPtr.Zero, htag = IntPtr.Zero;
        try
        {
            langFactory = Factory("Windows.Globalization.Language", IID_ILanguageFactory);
            Check(WindowsCreateString(tag, tag.Length, out htag));
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(langFactory, 6))(langFactory, htag, &lang));
            // TryCreateFromLanguage returns null (not an error) when the language pack is missing.
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(statics, 9))(statics, lang, &engine));
            return engine;
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            if (htag != IntPtr.Zero) WindowsDeleteString(htag);
            Release(lang);
            Release(langFactory);
        }
    }

    /// <summary>
    /// Light-on-dark text (terminals, dark IDEs) is often dropped by the recognizer, especially
    /// random-looking tokens. So we read the image as-is and inverted, and merge both passes.
    /// </summary>
    private static List<Line> RecognizeOne(IntPtr engine, BitmapSource source, double scale, int offsetX, int offsetY)
    {
        BitmapSource scaled = Math.Abs(scale - 1) < 0.01 ? source : new TransformedBitmap(source, new ScaleTransform(scale, scale));
        var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        var pixels = new byte[stride * h];
        bgra.CopyPixels(pixels, stride, 0);

        var normal = RecognizePixels(engine, pixels, w, h, scale, offsetX, offsetY);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(255 - pixels[i]);
            pixels[i + 1] = (byte)(255 - pixels[i + 1]);
            pixels[i + 2] = (byte)(255 - pixels[i + 2]);
        }
        var inverted = RecognizePixels(engine, pixels, w, h, scale, offsetX, offsetY);
        return MergePasses(normal, inverted);
    }

    /// <summary>Keeps every line from the richer pass, plus lines from the other pass that it missed.</summary>
    private static List<Line> MergePasses(List<Line> a, List<Line> b)
    {
        var (primary, secondary) = a.Sum(l => l.Text.Length) >= b.Sum(l => l.Text.Length) ? (a, b) : (b, a);
        var result = new List<Line>(primary);
        foreach (var line in secondary)
        {
            var box = Bounds(line);
            bool known = primary.Any(p =>
            {
                var i = Rect.Intersect(Bounds(p), box);
                return !i.IsEmpty && i.Width * i.Height > 0.5 * box.Width * box.Height;
            });
            if (!known) result.Add(line);
        }
        return result.OrderBy(l => Bounds(l).Top).ThenBy(l => Bounds(l).Left).ToList();
    }

    private static Rect Bounds(Line line)
    {
        var r = Rect.Empty;
        foreach (var w in line.Words) r = r.IsEmpty ? w.Box : Rect.Union(r, w.Box);
        return r;
    }

    private static List<Line> RecognizePixels(IntPtr engine, byte[] pixels, int w, int h, double scale, int offsetX, int offsetY)
    {
        IntPtr bitmap = IntPtr.Zero, op = IntPtr.Zero, result = IntPtr.Zero, lines = IntPtr.Zero;
        try
        {
            bitmap = CreateSoftwareBitmap(pixels, w, h);

            // engine.RecognizeAsync(bitmap)
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(engine, 6))(engine, bitmap, &op));
            Await(op);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(op, 8))(op, &result));

            // result.Lines -> IVectorView<OcrLine>
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(result, 6))(result, &lines));
            var output = new List<Line>();
            foreach (var line in Items(lines))
            {
                IntPtr words = IntPtr.Zero;
                try
                {
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(line, 6))(line, &words));
                    var list = new List<Word>();
                    foreach (var word in Items(words))
                    {
                        try
                        {
                            WinRect r;
                            Check(((delegate* unmanaged[Stdcall]<IntPtr, WinRect*, int>)Slot(word, 6))(word, &r));
                            IntPtr htext;
                            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(word, 7))(word, &htext));
                            var box = new Rect(r.X / scale + offsetX, r.Y / scale + offsetY, r.Width / scale, r.Height / scale);
                            list.Add(new Word(TakeString(htext), box));
                        }
                        finally
                        {
                            Release(word);
                        }
                    }
                    if (list.Count > 0) output.Add(new Line(list));
                }
                finally
                {
                    Release(words);
                    Release(line);
                }
            }
            return output;
        }
        finally
        {
            Release(lines);
            Release(result);
            Release(op);
            Release(bitmap);
        }
    }

    private static IntPtr CreateSoftwareBitmap(byte[] pixels, int w, int h)
    {
        IntPtr factory = IntPtr.Zero, bitmap = IntPtr.Zero, buffer = IntPtr.Zero, memBuffer = IntPtr.Zero, reference = IntPtr.Zero, access = IntPtr.Zero;
        try
        {
            factory = Factory("Windows.Graphics.Imaging.SoftwareBitmap", IID_ISoftwareBitmapFactory);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int, int, IntPtr*, int>)Slot(factory, 6))(factory, BitmapPixelFormatBgra8, w, h, &bitmap));

            // bitmap.LockBuffer(Write) -> IBitmapBuffer; plane 0 description; raw bytes via IMemoryBufferByteAccess.
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Slot(bitmap, 15))(bitmap, BitmapBufferAccessWrite, &buffer));
            PlaneDescription plane;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, PlaneDescription*, int>)Slot(buffer, 7))(buffer, 0, &plane));
            memBuffer = QueryInterface(buffer, IID_IMemoryBuffer);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(memBuffer, 6))(memBuffer, &reference));
            access = QueryInterface(reference, IID_IMemoryBufferByteAccess);
            byte* data;
            uint capacity;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, int>)Slot(access, 3))(access, &data, &capacity));
            int srcStride = w * 4;
            fixed (byte* src = pixels)
            {
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy(src + y * srcStride, data + plane.StartIndex + y * plane.Stride,
                        capacity - plane.StartIndex - y * plane.Stride, srcStride);
            }

            var result = bitmap;
            bitmap = IntPtr.Zero; // ownership moves to the caller
            return result;
        }
        finally
        {
            Release(access);
            Close(reference);
            Release(reference);
            Release(memBuffer);
            Close(buffer); // unlock before the recognizer reads the bitmap
            Release(buffer);
            Release(bitmap);
            Release(factory);
        }
    }

    private static void Await(IntPtr operation)
    {
        IntPtr info = QueryInterface(operation, IID_IAsyncInfo);
        try
        {
            var deadline = Environment.TickCount64 + 15000;
            while (true)
            {
                int status;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 7))(info, &status));
                if (status == 1) return; // Completed
                if (status == 2) throw new OperationCanceledException();
                if (status == 3)
                {
                    int hr;
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info, 8))(info, &hr);
                    throw new COMException("OCR failed", hr);
                }
                if (Environment.TickCount64 > deadline) throw new TimeoutException("OCR timed out");
                System.Threading.Thread.Sleep(4);
            }
        }
        finally
        {
            Release(info);
        }
    }

    /// <summary>Iterates an IVectorView&lt;T&gt; (GetAt = slot 6, Size = slot 7). Caller releases each item.</summary>
    private static List<IntPtr> Items(IntPtr vector)
    {
        uint size;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(vector, 7))(vector, &size));
        var items = new List<IntPtr>((int)size);
        for (uint i = 0; i < size; i++)
        {
            IntPtr item;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(vector, 6))(vector, i, &item));
            items.Add(item);
        }
        return items;
    }

    private static IntPtr Factory(string className, Guid iid)
    {
        Check(WindowsCreateString(className, className.Length, out var hclass));
        try
        {
            Check(RoGetActivationFactory(hclass, ref iid, out var factory));
            return factory;
        }
        finally
        {
            WindowsDeleteString(hclass);
        }
    }

    private static string TakeString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero) return "";
        try
        {
            char* raw = WindowsGetStringRawBuffer(hstring, out uint len);
            return new string(raw, 0, (int)len);
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static void* Slot(IntPtr obj, int index) => (*(void***)obj)[index];

    private static IntPtr QueryInterface(IntPtr obj, Guid iid)
    {
        Check(Marshal.QueryInterface(obj, in iid, out var ppv));
        return ppv;
    }

    private static void Close(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        if (Marshal.QueryInterface(obj, in IID_IClosable, out var closable) != 0) return;
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(closable, 6))(closable);
        Marshal.Release(closable);
    }

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) Marshal.Release(obj);
    }

    private static void Check(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }
}
