using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Cabinet.Core;

namespace Cabinet.Platform;

/// <summary>
/// macOS : lecture des scans par Vision, le moteur de reconnaissance de caractères du système (celui qui permet de
/// copier le texte d'une photo). Les pages PDF sont rendues en image par CoreGraphics, les photos décodées par ImageIO ;
/// tout se passe sur le poste.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacScanReader : IScanReader
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const string Vision = "/System/Library/Frameworks/Vision.framework/Vision";

    /// <summary>Résolution du rendu des pages PDF, et plus grand côté de l'image rendue.</summary>
    private const double RenderDpi = 300;
    private const double MaxRenderSide = 4000;

    private const int CropBox = 1;
    private const uint AlphaNone = 0;
    private const nint CFNumberIntType = 9;

    /// <summary>Orientation d'image (valeurs EXIF) : 1 droite, 3 à l'envers, 6 à redresser d'un quart de tour à droite, 8 à gauche.</summary>
    private const uint Upright = 1;

    private static readonly Lazy<bool> VisionLoaded = new(() =>
        NativeLibrary.TryLoad(Vision, out _) && objc_getClass("VNRecognizeTextRequest") != IntPtr.Zero);

    public bool CanRead => VisionLoaded.Value;

    public string? Notice => CanRead ? null : "La lecture des scans demande macOS 12 ou une version plus récente.";

    public Task<string> ReadPageAsync(string path, int pageNumber, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Fichier introuvable.", path);
        }

        if (!CanRead)
        {
            throw new NotSupportedException(Notice);
        }

        return Task.Run(() => Read(path, pageNumber), cancellationToken);
    }

    private static string Read(string path, int pageNumber)
    {
        var pool = objc_autoreleasePoolPush();
        try
        {
            var (image, orientation) = Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                ? RenderPdfPage(path, pageNumber)
                : LoadImage(path, pageNumber);
            try
            {
                return Recognize(image, orientation);
            }
            finally
            {
                CGImageRelease(image);
            }
        }
        finally
        {
            objc_autoreleasePoolPop(pool);
        }
    }

    // ---- Image de la page -------------------------------------------------------------------------------

    private static (IntPtr Image, uint Orientation) RenderPdfPage(string path, int pageNumber)
    {
        var url = FileUrl(path);
        try
        {
            var document = CGPDFDocumentCreateWithURL(url);
            if (document == IntPtr.Zero)
            {
                throw new InvalidDataException("PDF illisible.");
            }

            try
            {
                var count = (int)CGPDFDocumentGetNumberOfPages(document);
                if (pageNumber < 1 || pageNumber > count)
                {
                    throw new ArgumentOutOfRangeException(nameof(pageNumber), $"Le PDF a {count} page(s).");
                }

                var page = CGPDFDocumentGetPage(document, (nuint)pageNumber);
                var box = CGPDFPageGetBoxRect(page, CropBox);
                var scale = Math.Min(RenderDpi / 72, MaxRenderSide / Math.Max(1, Math.Max(box.Width, box.Height)));
                var width = Math.Max(1, Math.Round(box.Width * scale));
                var height = Math.Max(1, Math.Round(box.Height * scale));
                var space = CGColorSpaceCreateDeviceGray();
                var context = CGBitmapContextCreate(IntPtr.Zero, (nuint)width, (nuint)height, 8, 0, space, AlphaNone);
                CGColorSpaceRelease(space);
                if (context == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Rendu de la page impossible.");
                }

                try
                {
                    CGContextSetGrayFillColor(context, 1, 1);
                    CGContextFillRect(context, new CGRect(0, 0, width, height));
                    CGContextScaleCTM(context, scale, scale);
                    CGContextTranslateCTM(context, -box.X, -box.Y);
                    CGContextDrawPDFPage(context, page);
                    var image = CGBitmapContextCreateImage(context);
                    if (image == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("Rendu de la page impossible.");
                    }

                    // La page est rendue telle qu'enregistrée ; sa rotation d'affichage est confiée à Vision.
                    return (image, OrientationOfRotation(CGPDFPageGetRotationAngle(page)));
                }
                finally
                {
                    CGContextRelease(context);
                }
            }
            finally
            {
                CGPDFDocumentRelease(document);
            }
        }
        finally
        {
            CFRelease(url);
        }
    }

    /// <summary>Rotation d'affichage d'une page PDF (degrés, sens horaire) → orientation de l'image pour Vision.</summary>
    private static uint OrientationOfRotation(int degrees) => (((degrees % 360) + 360) % 360) switch
    {
        90 => 6,
        180 => 3,
        270 => 8,
        _ => Upright,
    };

    private static (IntPtr Image, uint Orientation) LoadImage(string path, int pageNumber)
    {
        var url = FileUrl(path);
        var source = CGImageSourceCreateWithURL(url, IntPtr.Zero);
        CFRelease(url);
        if (source == IntPtr.Zero)
        {
            throw new InvalidDataException("Image illisible.");
        }

        try
        {
            var count = (int)CGImageSourceGetCount(source);
            if (pageNumber < 1 || pageNumber > count)
            {
                throw new ArgumentOutOfRangeException(nameof(pageNumber), $"Le fichier a {count} image(s).");
            }

            var index = (nuint)(pageNumber - 1);
            var image = CGImageSourceCreateImageAtIndex(source, index, IntPtr.Zero);
            if (image == IntPtr.Zero)
            {
                throw new InvalidDataException("Image illisible.");
            }

            return (image, ExifOrientation(source, index));
        }
        finally
        {
            CFRelease(source);
        }
    }

    /// <summary>L'orientation EXIF d'une photo (prise téléphone tourné), 1 si elle n'en a pas.</summary>
    private static uint ExifOrientation(IntPtr source, nuint index)
    {
        var properties = CGImageSourceCopyPropertiesAtIndex(source, index, IntPtr.Zero);
        if (properties == IntPtr.Zero)
        {
            return Upright;
        }

        try
        {
            var key = Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(ImageIO), "kCGImagePropertyOrientation"));
            var value = CFDictionaryGetValue(properties, key);
            return value != IntPtr.Zero && CFNumberGetValue(value, CFNumberIntType, out var orientation) && orientation is >= 1 and <= 8
                ? (uint)orientation
                : Upright;
        }
        finally
        {
            CFRelease(properties);
        }
    }

    private static IntPtr FileUrl(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(path));
        var url = CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, bytes, bytes.Length, 0);
        return url != IntPtr.Zero ? url : throw new InvalidDataException("Chemin de fichier illisible.");
    }

    // ---- Vision ----------------------------------------------------------------------------------------

    private static string Recognize(IntPtr image, uint orientation)
    {
        var request = Send(Send(objc_getClass("VNRecognizeTextRequest"), Sel("alloc")), Sel("init"));
        try
        {
            SendNInt(request, Sel("setRecognitionLevel:"), 0); // VNRequestTextRecognitionLevelAccurate
            SendByte(request, Sel("setUsesLanguageCorrection:"), 1);
            SendPtr(request, Sel("setRecognitionLanguages:"), NSArray(NSString("fr-FR"), NSString("en-US")));

            var options = Send(objc_getClass("NSDictionary"), Sel("dictionary"));
            var handler = SendInit(Send(objc_getClass("VNImageRequestHandler"), Sel("alloc")), Sel("initWithCGImage:orientation:options:"), image, orientation, options);
            if (handler == IntPtr.Zero)
            {
                throw new InvalidOperationException("Vision n'a pas accepté l'image.");
            }

            try
            {
                if (SendPerform(handler, Sel("performRequests:error:"), NSArray(request), out var error) == 0)
                {
                    var reason = error == IntPtr.Zero ? "" : NSStringToString(Send(error, Sel("localizedDescription")));
                    throw new InvalidOperationException("Vision n'a pas pu lire la page : " + reason);
                }

                return Layout(Observations(Send(request, Sel("results"))));
            }
            finally
            {
                Send(handler, Sel("release"));
            }
        }
        finally
        {
            Send(request, Sel("release"));
        }
    }

    private static List<(CGRect Box, string Text)> Observations(IntPtr results)
    {
        var lines = new List<(CGRect, string)>();
        if (results == IntPtr.Zero)
        {
            return lines;
        }

        var count = SendNUInt(results, Sel("count"));
        for (nuint i = 0; i < count; i++)
        {
            var observation = SendIndex(results, Sel("objectAtIndex:"), i);
            var candidates = SendIndex(observation, Sel("topCandidates:"), 1);
            if (candidates == IntPtr.Zero || SendNUInt(candidates, Sel("count")) == 0)
            {
                continue;
            }

            var text = NSStringToString(Send(SendIndex(candidates, Sel("objectAtIndex:"), 0), Sel("string")));
            if (text.Length > 0)
            {
                lines.Add((BoundingBox(observation), text));
            }
        }

        return lines;
    }

    /// <summary>
    /// Remet les morceaux lus dans l'ordre de lecture : de haut en bas (Vision compte depuis le bas), puis de gauche à
    /// droite sur une même ligne, deux morceaux étant sur la même ligne si leurs milieux sont à moins d'une demi-hauteur.
    /// </summary>
    private static string Layout(List<(CGRect Box, string Text)> pieces)
    {
        var rows = new List<List<(CGRect Box, string Text)>>();
        foreach (var piece in pieces.OrderByDescending(p => p.Box.Y + p.Box.Height / 2))
        {
            var row = rows.LastOrDefault();
            if (row is not null && Math.Abs(Middle(row[0].Box) - Middle(piece.Box)) < Math.Min(row[0].Box.Height, piece.Box.Height) / 2)
            {
                row.Add(piece);
            }
            else
            {
                rows.Add(new List<(CGRect, string)> { piece });
            }
        }

        return string.Join('\n', rows.Select(row => string.Join(' ', row.OrderBy(p => p.Box.X).Select(p => p.Text))));

        static double Middle(CGRect box) => box.Y + box.Height / 2;
    }

    private static CGRect BoundingBox(IntPtr observation)
    {
        // Sur Intel, une structure de 32 octets est renvoyée par objc_msgSend_stret.
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            SendRectStret(out var box, observation, Sel("boundingBox"));
            return box;
        }

        return SendRect(observation, Sel("boundingBox"));
    }

    private static unsafe IntPtr NSArray(params IntPtr[] items)
    {
        fixed (IntPtr* pointer = items)
        {
            return SendArray(objc_getClass("NSArray"), Sel("arrayWithObjects:count:"), (IntPtr)pointer, (nuint)items.Length);
        }
    }

    private static IntPtr NSString(string text)
    {
        var utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return SendPtr2(objc_getClass("NSString"), Sel("stringWithUTF8String:"), utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }

    private static string NSStringToString(IntPtr nsString)
        => nsString == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(Send(nsString, Sel("UTF8String"))) ?? "";

    private static IntPtr Sel(string name) => sel_registerName(name);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CGRect(double x, double y, double width, double height)
    {
        public readonly double X = x;
        public readonly double Y = y;
        public readonly double Width = width;
        public readonly double Height = height;
    }

    // ---- Objective-C ------------------------------------------------------------------------------------

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr sel_registerName(string name);

    [LibraryImport(ObjC)]
    private static partial IntPtr objc_autoreleasePoolPush();

    [LibraryImport(ObjC)]
    private static partial void objc_autoreleasePoolPop(IntPtr pool);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr Send(IntPtr receiver, IntPtr selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendPtr2(IntPtr receiver, IntPtr selector, IntPtr argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendPtr(IntPtr receiver, IntPtr selector, IntPtr argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendNInt(IntPtr receiver, IntPtr selector, nint argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendByte(IntPtr receiver, IntPtr selector, byte argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendIndex(IntPtr receiver, IntPtr selector, nuint index);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nuint SendNUInt(IntPtr receiver, IntPtr selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendArray(IntPtr receiver, IntPtr selector, IntPtr objects, nuint count);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial IntPtr SendInit(IntPtr receiver, IntPtr selector, IntPtr image, uint orientation, IntPtr options);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial byte SendPerform(IntPtr receiver, IntPtr selector, IntPtr requests, out IntPtr error);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial CGRect SendRect(IntPtr receiver, IntPtr selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend_stret")]
    private static partial void SendRectStret(out CGRect result, IntPtr receiver, IntPtr selector);

    // ---- CoreFoundation, CoreGraphics, ImageIO ----------------------------------------------------------

    [LibraryImport(CoreFoundation)]
    private static partial IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] buffer, nint length, byte isDirectory);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(IntPtr value);

    [LibraryImport(CoreFoundation)]
    private static partial IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);

    [LibraryImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool CFNumberGetValue(IntPtr number, nint type, out int value);

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGPDFDocumentCreateWithURL(IntPtr url);

    [LibraryImport(CoreGraphics)]
    private static partial nuint CGPDFDocumentGetNumberOfPages(IntPtr document);

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGPDFDocumentGetPage(IntPtr document, nuint pageNumber);

    [LibraryImport(CoreGraphics)]
    private static partial void CGPDFDocumentRelease(IntPtr document);

    [LibraryImport(CoreGraphics)]
    private static partial CGRect CGPDFPageGetBoxRect(IntPtr page, int box);

    [LibraryImport(CoreGraphics)]
    private static partial int CGPDFPageGetRotationAngle(IntPtr page);

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGColorSpaceCreateDeviceGray();

    [LibraryImport(CoreGraphics)]
    private static partial void CGColorSpaceRelease(IntPtr space);

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGBitmapContextCreate(IntPtr data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, IntPtr space, uint bitmapInfo);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextSetGrayFillColor(IntPtr context, double gray, double alpha);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextFillRect(IntPtr context, CGRect rect);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextScaleCTM(IntPtr context, double sx, double sy);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextTranslateCTM(IntPtr context, double tx, double ty);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextDrawPDFPage(IntPtr context, IntPtr page);

    [LibraryImport(CoreGraphics)]
    private static partial IntPtr CGBitmapContextCreateImage(IntPtr context);

    [LibraryImport(CoreGraphics)]
    private static partial void CGContextRelease(IntPtr context);

    [LibraryImport(CoreGraphics)]
    private static partial void CGImageRelease(IntPtr image);

    [LibraryImport(ImageIO)]
    private static partial IntPtr CGImageSourceCreateWithURL(IntPtr url, IntPtr options);

    [LibraryImport(ImageIO)]
    private static partial nuint CGImageSourceGetCount(IntPtr source);

    [LibraryImport(ImageIO)]
    private static partial IntPtr CGImageSourceCreateImageAtIndex(IntPtr source, nuint index, IntPtr options);

    [LibraryImport(ImageIO)]
    private static partial IntPtr CGImageSourceCopyPropertiesAtIndex(IntPtr source, nuint index, IntPtr options);
}
