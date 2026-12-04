using System.IO.Compression;
using System.Text;
using Cabinet.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Cabinet.Documents.Tests;

public class DocumentReaderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cabinet-docs-" + Guid.NewGuid().ToString("N"));

    public DocumentReaderTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Pdf_ReadsTextPageByPage()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4).AddText("Rapport d'expertise du 3 fevrier 2025", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 750), font);
        builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4).AddText("Infiltrations constatees dans la cave", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 750), font);
        var path = Path.Combine(_folder, "expertise.pdf");
        File.WriteAllBytes(path, builder.Build());

        var pages = DocumentReader.Read(path);
        Assert.Equal(2, pages.Count);
        Assert.Contains("Rapport d'expertise", pages[0].Text);
        Assert.Equal(2, pages[1].Number);
        Assert.Contains("Infiltrations", pages[1].Text);
    }

    [Fact]
    public void Docx_ReadsParagraphs()
    {
        var path = Path.Combine(_folder, "note.docx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write("""<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Note de rendez-vous</w:t></w:r></w:p><w:p><w:r><w:t xml:space="preserve">Le client </w:t></w:r><w:r><w:t>conteste la vétusté.</w:t></w:r></w:p></w:body></w:document>""");
        }

        var pages = DocumentReader.Read(path);
        var text = string.Join("\n", pages.Select(p => p.Text));
        Assert.Contains("Note de rendez-vous", text);
        Assert.Contains("Le client conteste la vétusté.", text);
    }

    [Fact]
    public void Text_IsRead()
    {
        var path = Path.Combine(_folder, "notes.txt");
        File.WriteAllText(path, "Appel du client le 4 mars.");
        Assert.Contains("Appel du client", DocumentReader.Read(path).Single().Text);
    }

    [Fact]
    public void Eml_IsReadAsAPiece()
    {
        var path = Path.Combine(_folder, "mail.eml");
        File.WriteAllText(path, "From: Paul <p@exemple.fr>\r\nSubject: Observations\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nJe conteste la vétusté.\r\n", new UTF8Encoding(false));
        var text = DocumentReader.Read(path).Single().Text;
        Assert.Contains("Observations", text);
        Assert.Contains("Je conteste la vétusté.", text);
    }

    [Fact]
    public void Unsupported_Throws()
    {
        var path = Path.Combine(_folder, "tableau.xlsx");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        Assert.Throws<NotSupportedException>(() => DocumentReader.Read(path));
    }

    // ---- Scans et photos de documents -----------------------------------------------------------------

    /// <summary>Une image PNG grise de 8 × 8 pixels.</summary>
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAAAAADhZOFXAAAAEElEQVR4nGM8wQABTAwUMQA6AADYhMgK6QAAAABJRU5ErkJggg==");

    /// <summary>Un TIFF réduit à sa structure : l'en-tête et une chaîne de <paramref name="images"/> répertoires vides.</summary>
    private static byte[] Tiff(int images, bool bigEndian)
    {
        var bytes = new List<byte>();
        void U16(int v) => bytes.AddRange(bigEndian ? new[] { (byte)(v >> 8), (byte)v } : new[] { (byte)v, (byte)(v >> 8) });
        void U32(int v) => bytes.AddRange(bigEndian
            ? new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }
            : new[] { (byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24) });
        bytes.AddRange(bigEndian ? "MM"u8.ToArray() : "II"u8.ToArray());
        U16(42);
        U32(8);
        for (var i = 0; i < images; i++)
        {
            U16(0);
            U32(i == images - 1 ? 0 : 8 + (i + 1) * 6);
        }

        return bytes.ToArray();
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData("photo.png")]
    [InlineData("photo.jpg")]
    [InlineData("photo.JPEG")]
    public void Image_IsAPieceWithOneEmptyPage(string name)
    {
        var page = Assert.Single(DocumentReader.Read(Write(name, Png)));
        Assert.Equal(new PiecePage(1, ""), page);
    }

    [Theory]
    [InlineData(false, ".tif")]
    [InlineData(true, ".tiff")]
    public void Tiff_HasOnePagePerImage(bool bigEndian, string extension)
    {
        var pages = DocumentReader.Read(Write("telecopie" + extension, Tiff(3, bigEndian)));
        Assert.Equal(new[] { 1, 2, 3 }, pages.Select(p => p.Number));
        Assert.All(pages, p => Assert.Equal("", p.Text));
    }

    [Fact]
    public void DamagedTiff_CountsAsOnePage()
    {
        var bytes = Tiff(1, bigEndian: false);
        bytes[4] = 200; // premier répertoire hors du fichier
        Assert.Single(DocumentReader.Read(Write("abime.tif", bytes)));
    }

    [Fact]
    public void LoopingTiff_StopsAtTheFirstRepeat()
    {
        var bytes = Tiff(2, bigEndian: false);
        bytes[^4] = 8; // le second répertoire renvoie au premier
        Assert.Equal(2, DocumentReader.Read(Write("boucle.tif", bytes)).Count);
    }

    [Fact]
    public void ScanCandidates_Image_AllPages()
    {
        var path = Write("telecopie.tif", Tiff(3, bigEndian: false));
        Assert.Equal(new[] { 1, 2, 3 }, DocumentReader.ScanCandidates(path, DocumentReader.Read(path)));
    }

    private string Pdf(Action<PdfDocumentBuilder, UglyToad.PdfPig.Writer.PdfDocumentBuilder.AddedFont> build)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        build(builder, font);
        return Write("scan-" + Guid.NewGuid().ToString("N") + ".pdf", builder.Build());
    }

    private static readonly UglyToad.PdfPig.Content.PageSize A4 = UglyToad.PdfPig.Content.PageSize.A4;

    private static UglyToad.PdfPig.Core.PdfPoint At(double x, double y) => new(x, y);

    [Fact]
    public void ScanCandidates_Pdf_PageWithFullPageImageAndAScannerMention()
    {
        var path = Pdf((builder, font) =>
        {
            builder.AddPage(A4).AddText("Rapport d'expertise du 3 fevrier 2025", 12, At(50, 750), font);
            var scan = builder.AddPage(A4);
            scan.AddPng(Png, new UglyToad.PdfPig.Core.PdfRectangle(0, 30, 595, 842));
            scan.AddText("Numerise avec ScanApp", 8, At(50, 10), font);
        });

        Assert.Equal(new[] { 2 }, DocumentReader.ScanCandidates(path, DocumentReader.Read(path)));
    }

    [Fact]
    public void ScanCandidates_Pdf_PageWithoutText()
    {
        var path = Pdf((builder, font) =>
        {
            builder.AddPage(A4).AddText("Rapport d'expertise du 3 fevrier 2025", 12, At(50, 750), font);
            builder.AddPage(A4);
        });

        Assert.Equal(new[] { 2 }, DocumentReader.ScanCandidates(path, DocumentReader.Read(path)));
    }

    [Fact]
    public void ScanCandidates_Pdf_TextPageWithASmallLogo_IsNotRead()
    {
        var path = Pdf((builder, font) =>
        {
            var page = builder.AddPage(A4);
            page.AddPng(Png, new UglyToad.PdfPig.Core.PdfRectangle(450, 750, 550, 800));
            page.AddText("Rapport d'expertise du 3 fevrier 2025", 12, At(50, 750), font);
        });

        Assert.Empty(DocumentReader.ScanCandidates(path, DocumentReader.Read(path)));
    }

    [Fact]
    public void ScanCandidates_SkipsPagesAlreadyRecognized()
    {
        var path = Pdf((builder, _) => builder.AddPage(A4));
        Assert.Empty(DocumentReader.ScanCandidates(path, new[] { new PiecePage(1, "Constat dressé le 12 juin 2023", Recognized: true) }));
    }

    [Fact]
    public void ScanCandidates_OtherFormats_None()
    {
        var path = Path.Combine(_folder, "vide.txt");
        File.WriteAllText(path, "");
        Assert.Empty(DocumentReader.ScanCandidates(path, DocumentReader.Read(path)));
    }

    [Fact]
    public void Images_AreSupportedExtensions()
        => Assert.Superset(new HashSet<string> { ".jpg", ".jpeg", ".png", ".tif", ".tiff" }, DocumentReader.SupportedExtensions.ToHashSet());

    [Theory]
    [InlineData("Constat.pdf", true)]
    [InlineData("Photo.JPG", true)]
    [InlineData("fax.tiff", true)]
    [InlineData("scan.png", true)]
    [InlineData("Message du client.eml", false)]
    [InlineData("Conclusions.docx", false)]
    [InlineData("notes.txt", false)]
    public void MayHoldScans_OnlyPdfAndImages(string fileName, bool expected)
        => Assert.Equal(expected, DocumentReader.MayHoldScans(fileName));

    [Fact]
    public void LongWordDocument_IsSplitIntoSections()
    {
        var path = Path.Combine(_folder, "long.docx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            var paragraphs = string.Concat(Enumerable.Range(1, 200).Select(i => $"<w:p><w:r><w:t>Paragraphe {i} {new string('x', 100)}</w:t></w:r></w:p>"));
            writer.Write($"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>{paragraphs}</w:body></w:document>""");
        }

        var pages = DocumentReader.Read(path);
        Assert.True(pages.Count > 3);
        Assert.Equal(Enumerable.Range(1, pages.Count), pages.Select(p => p.Number));
    }

    [Fact]
    public void DocumentsAssembly_HasNoNetworkReferences()
        => Cabinet.Diagnostic.Core.Tests.NetworkGuard.AssertNoNetworkReferences(typeof(DocumentReader).Assembly);
}
