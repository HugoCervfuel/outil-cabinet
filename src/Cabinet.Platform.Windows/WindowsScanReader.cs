using System.Runtime.Versioning;
using Cabinet.Core;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Cabinet.Platform;

/// <summary>
/// Windows 10 et 11 : lecture des scans par Windows.Media.Ocr, le moteur de reconnaissance de caractères du système.
/// Les pages PDF sont rendues en image par Windows.Data.Pdf ; tout se passe sur le poste.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WindowsScanReader : IScanReader
{
    public const string NoFrench =
        "La reconnaissance du français n'est pas installée sur ce Windows : les accents peuvent être mal lus. " +
        "Ajoutez la langue Français dans Paramètres > Heure et langue > Langue et région.";

    public const string NoEngine =
        "Aucune langue de reconnaissance de caractères n'est installée sur ce Windows : " +
        "ajoutez la langue Français dans Paramètres > Heure et langue > Langue et région.";

    /// <summary>Résolution du rendu des pages PDF (Windows compte les tailles de page en 1/96 de pouce).</summary>
    private const double RenderDpi = 300;

    private readonly OcrEngine _engine;

    private WindowsScanReader(OcrEngine engine, string? notice)
    {
        _engine = engine;
        Notice = notice;
    }

    public bool CanRead => true;

    public string? Notice { get; }

    /// <summary>
    /// Le lecteur, en français si cette langue de reconnaissance est installée, sinon dans une langue du profil ;
    /// à défaut, un lecteur indisponible qui dit pourquoi.
    /// </summary>
    public static IScanReader Create()
    {
        try
        {
            var french = OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith("fr", StringComparison.OrdinalIgnoreCase));
            var engine = french is not null ? OcrEngine.TryCreateFromLanguage(french) : OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null)
            {
                return new UnavailableScanReader(NoEngine);
            }

            return new WindowsScanReader(engine, french is null ? NoFrench : null);
        }
        catch (Exception ex) when (ex is TypeLoadException or System.Runtime.InteropServices.COMException or PlatformNotSupportedException)
        {
            return new UnavailableScanReader("La lecture des scans n'est pas disponible sur cette édition de Windows.");
        }
    }

    /// <summary>Les langues de reconnaissance installées (« fr-FR », « en-US »…), pour le diagnostic.</summary>
    public static IReadOnlyList<string> AvailableLanguages()
        => OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToList();

    public async Task<string> ReadPageAsync(string path, int pageNumber, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Fichier introuvable.", path);
        }

        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(cancellationToken);
        using var bitmap = Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            ? await RenderPdfPageAsync(file, pageNumber, cancellationToken)
            : await LoadImageAsync(file, pageNumber, cancellationToken);
        var result = await _engine.RecognizeAsync(bitmap).AsTask(cancellationToken);
        return string.Join('\n', result.Lines.Select(line => line.Text));
    }

    private static async Task<SoftwareBitmap> RenderPdfPageAsync(StorageFile file, int pageNumber, CancellationToken cancellationToken)
    {
        var document = await PdfDocument.LoadFromFileAsync(file).AsTask(cancellationToken);
        if (pageNumber < 1 || pageNumber > document.PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber), $"Le PDF a {document.PageCount} page(s).");
        }

        // La taille tient compte de la rotation de la page : le rendu est à l'endroit.
        using var page = document.GetPage((uint)(pageNumber - 1));
        var scale = Math.Min(RenderDpi / 96, OcrEngine.MaxImageDimension / Math.Max(1, Math.Max(page.Size.Width, page.Size.Height)));
        using var stream = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
            DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale)),
        }).AsTask(cancellationToken);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(cancellationToken);
    }

    private static async Task<SoftwareBitmap> LoadImageAsync(StorageFile file, int pageNumber, CancellationToken cancellationToken)
    {
        using var stream = await file.OpenAsync(FileAccessMode.Read).AsTask(cancellationToken);
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
        if (pageNumber < 1 || pageNumber > decoder.FrameCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageNumber), $"Le fichier a {decoder.FrameCount} image(s).");
        }

        var frame = await decoder.GetFrameAsync((uint)(pageNumber - 1)).AsTask(cancellationToken);
        var transform = new BitmapTransform();
        var largest = Math.Max(frame.PixelWidth, frame.PixelHeight);
        if (largest > OcrEngine.MaxImageDimension)
        {
            // La réduction s'applique avant le redressement (EXIF) : même facteur sur les deux côtés.
            var factor = (double)OcrEngine.MaxImageDimension / largest;
            transform.ScaledWidth = (uint)Math.Max(1, Math.Floor(frame.PixelWidth * factor));
            transform.ScaledHeight = (uint)Math.Max(1, Math.Floor(frame.PixelHeight * factor));
        }

        return await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(cancellationToken);
    }
}
