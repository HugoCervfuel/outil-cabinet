using System.IO.Compression;
using System.Text;
using System.Xml;
using Cabinet.Core;
using Cabinet.Mail;
using UglyToad.PdfPig;

namespace Cabinet.Documents;

/// <summary>
/// Lit le texte d'une pièce déposée par l'avocat, sur le poste, sans service extérieur :
/// PDF (page par page), Word (.docx, découpé en sections), texte, e-mails (.eml, .msg), et photos ou scans
/// (.jpg, .png, .tif : des pages sans texte, que le moteur de reconnaissance du système lira ensuite).
/// </summary>
public static class DocumentReader
{
    /// <summary>Taille d'une « page » pour les documents sans pagination (Word, texte).</summary>
    private const int SectionCharacters = 3000;

    /// <summary>
    /// Une page PDF presque couverte par une image et portant moins de caractères que cela est un scan, même si
    /// l'application de numérisation y a ajouté une mention (« Numérisé avec … »).
    /// </summary>
    public const int ScanTextCharacters = 200;

    private const double ScanImageCoverage = 0.5;

    private const int MaxImagePages = 1000;

    private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static IReadOnlyList<string> ImageExtensions { get; } = new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff" };

    public static IReadOnlyList<string> SupportedExtensions { get; } = new[] { ".pdf", ".docx", ".txt", ".md", ".eml", ".msg" }.Concat(ImageExtensions).ToList();

    public static long MaxFileBytes => 200L * 1024 * 1024;

    public static IReadOnlyList<PiecePage> Read(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!SupportedExtensions.Contains(extension))
        {
            throw new NotSupportedException("Format non pris en charge : seuls les PDF, Word (.docx), textes, e-mails et photos (.jpg, .png, .tif) sont acceptés.");
        }

        if (new FileInfo(path).Length > MaxFileBytes)
        {
            throw new NotSupportedException("Fichier trop volumineux.");
        }

        return extension switch
        {
            ".pdf" => ReadPdf(path),
            ".docx" => Sections(ReadDocxParagraphs(path)),
            ".eml" or ".msg" => Sections(MailParagraphs(MailReader.FromFile(path))),
            ".jpg" or ".jpeg" or ".png" => new[] { new PiecePage(1, "") },
            ".tif" or ".tiff" => Enumerable.Range(1, TiffImageCount(path)).Select(n => new PiecePage(n, "")).ToList(),
            _ => Sections(File.ReadAllText(path).Replace("\r\n", "\n").Split('\n')),
        };
    }

    /// <summary>Vrai pour les fichiers qui peuvent contenir des pages scannées : PDF et photos.</summary>
    public static bool MayHoldScans(string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension == ".pdf" || ImageExtensions.Contains(extension);
    }

    /// <summary>
    /// Les pages à faire lire par le moteur de reconnaissance de caractères : pour une photo, toutes ; pour un PDF, les
    /// pages sans texte et celles presque couvertes par une image avec peu de texte ; jamais une page déjà lue ainsi.
    /// </summary>
    public static IReadOnlyList<int> ScanCandidates(string path, IReadOnlyList<PiecePage> pages)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var notRecognized = pages.Where(p => !p.Recognized).ToList();
        if (ImageExtensions.Contains(extension))
        {
            return notRecognized.Select(p => p.Number).ToList();
        }

        if (extension != ".pdf")
        {
            return Array.Empty<int>();
        }

        var candidates = notRecognized.Where(p => Piece.VisibleCharacters(p.Text) < Piece.MinReadableCharacters).Select(p => p.Number).ToHashSet();
        var mostlyImage = notRecognized.Where(p => Piece.VisibleCharacters(p.Text) < ScanTextCharacters).Select(p => p.Number).Except(candidates).ToList();
        if (mostlyImage.Count > 0)
        {
            using var document = PdfDocument.Open(path);
            foreach (var number in mostlyImage.Where(n => n <= document.NumberOfPages))
            {
                var page = document.GetPage(number);
                var area = page.Width * page.Height;
                var covered = page.GetImages().Sum(image => image.BoundingBox.Width * image.BoundingBox.Height);
                if (area > 0 && covered / area >= ScanImageCoverage)
                {
                    candidates.Add(number);
                }
            }
        }

        return candidates.Order().ToList();
    }

    /// <summary>
    /// Le nombre d'images d'un TIFF (une télécopie ou un scan de plusieurs pages), en suivant la chaîne de ses
    /// répertoires. Un fichier abîmé, ou au format BigTIFF, compte pour une page.
    /// </summary>
    private static int TiffImageCount(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 8)
        {
            return 1;
        }

        bool bigEndian;
        if (bytes[0] == 'I' && bytes[1] == 'I')
        {
            bigEndian = false;
        }
        else if (bytes[0] == 'M' && bytes[1] == 'M')
        {
            bigEndian = true;
        }
        else
        {
            return 1;
        }

        int U16(long at) => bigEndian ? bytes[at] << 8 | bytes[at + 1] : bytes[at] | bytes[at + 1] << 8;
        long U32(long at) => bigEndian
            ? (uint)(bytes[at] << 24 | bytes[at + 1] << 16 | bytes[at + 2] << 8 | bytes[at + 3])
            : (uint)(bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16 | bytes[at + 3] << 24);

        if (U16(2) != 42)
        {
            return 1;
        }

        var seen = new HashSet<long>();
        var offset = U32(4);
        while (offset != 0 && seen.Count < MaxImagePages && offset + 2 <= bytes.Length && seen.Add(offset))
        {
            var next = offset + 2 + U16(offset) * 12L;
            if (next + 4 > bytes.Length)
            {
                break;
            }

            offset = U32(next);
        }

        return Math.Max(1, seen.Count);
    }

    private static IReadOnlyList<PiecePage> ReadPdf(string path)
    {
        using var document = PdfDocument.Open(path);
        return document.GetPages()
            .Select(page => new PiecePage(page.Number, ReadPdfPage(page)))
            .ToList();
    }

    private static string ReadPdfPage(UglyToad.PdfPig.Content.Page page)
    {
        // Les mots dans l'ordre de lecture, ligne par ligne.
        var lines = page.GetWords()
            .GroupBy(w => Math.Round(w.BoundingBox.Bottom / 3))
            .OrderByDescending(g => g.Key)
            .Select(g => string.Join(' ', g.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)));
        return string.Join('\n', lines);
    }

    private static IEnumerable<string> ReadDocxParagraphs(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml") ?? throw new NotSupportedException("Document Word illisible.");
        using var stream = entry.Open();
        var xml = new XmlDocument { XmlResolver = null };
        using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
        {
            xml.Load(reader);
        }

        var names = new XmlNamespaceManager(xml.NameTable);
        names.AddNamespace("w", WordNamespace);
        var paragraphs = new List<string>();
        foreach (XmlNode paragraph in xml.SelectNodes("//w:p", names)!)
        {
            var text = new StringBuilder();
            foreach (XmlNode node in paragraph.SelectNodes(".//w:t | .//w:tab | .//w:br", names)!)
            {
                text.Append(node.LocalName switch
                {
                    "t" => node.InnerText,
                    "tab" => "\t",
                    _ => "\n",
                });
            }

            paragraphs.Add(text.ToString());
        }

        return paragraphs;
    }

    private static IEnumerable<string> MailParagraphs(MailMessage mail)
    {
        yield return $"De : {mail.FromName} <{mail.FromAddress}>";
        if (mail.Date is { } date)
        {
            yield return $"Date : {date:dd/MM/yyyy HH:mm}";
        }

        yield return $"Objet : {mail.Subject}";
        if (mail.Attachments.Count > 0)
        {
            yield return "Pièces jointes : " + string.Join(", ", mail.Attachments);
        }

        yield return "";
        foreach (var line in mail.Body.Replace("\r\n", "\n").Split('\n'))
        {
            yield return line;
        }
    }

    /// <summary>Regroupe des paragraphes en sections numérotées d'environ 3 000 caractères.</summary>
    private static IReadOnlyList<PiecePage> Sections(IEnumerable<string> paragraphs)
    {
        var pages = new List<PiecePage>();
        var current = new StringBuilder();
        foreach (var paragraph in paragraphs)
        {
            if (current.Length > 0 && current.Length + paragraph.Length > SectionCharacters)
            {
                pages.Add(new PiecePage(pages.Count + 1, current.ToString().TrimEnd()));
                current.Clear();
            }

            current.AppendLine(paragraph);
        }

        if (current.Length > 0 || pages.Count == 0)
        {
            pages.Add(new PiecePage(pages.Count + 1, current.ToString().TrimEnd()));
        }

        return pages;
    }
}
