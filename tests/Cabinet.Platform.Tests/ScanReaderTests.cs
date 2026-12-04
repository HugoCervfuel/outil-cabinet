namespace Cabinet.Platform.Tests;

/// <summary>
/// Lecture des scans par le moteur du système. Les essais de lecture ne s'exécutent que sur Mac (machine macOS de
/// l'intégration continue) ; sous Windows, ils sont dans Cabinet.Platform.Windows.Tests.
/// </summary>
public class ScanReaderTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "scans", name);

    private static async Task<string> ReadAsync(string name, int page)
        => TextNormalizer.Normalize(await PlatformServices.CreateScanReader().ReadPageAsync(Fixture(name), page, CancellationToken.None));

    private static void AssertConstat(string text)
    {
        foreach (var word in new[] { "proces-verbal", "constat", "roussel", "commissaire", "infiltrations", "2023", "baignoire" })
        {
            Assert.True(text.Contains(word, StringComparison.Ordinal), $"« {word} » absent du texte lu :\n{text}");
        }
    }

    [Fact]
    public void Factory_ReturnsTheReaderOfThisSystem()
    {
        var reader = PlatformServices.CreateScanReader();
        if (OperatingSystem.IsMacOS())
        {
            Assert.IsType<MacScanReader>(reader);
            Assert.True(reader.CanRead, reader.Notice);
            Assert.Null(reader.Notice);
        }
        else
        {
            Assert.IsType<UnavailableScanReader>(reader);
            Assert.False(reader.CanRead);
            Assert.False(string.IsNullOrWhiteSpace(reader.Notice));
        }
    }

    [Fact]
    public async Task UnavailableReader_Refuses()
    {
        var reader = new UnavailableScanReader("Lecture impossible ici.");
        Assert.Equal("Lecture impossible ici.", reader.Notice);
        await Assert.ThrowsAsync<NotSupportedException>(() => reader.ReadPageAsync(Fixture("scan.pdf"), 1, CancellationToken.None));
    }

    [Fact]
    public async Task ScannedPdfPage_IsRead()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        AssertConstat(await ReadAsync("scan.pdf", 1));
    }

    [Fact]
    public async Task ScannedPdfPage_LinesAreInReadingOrder()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var text = await ReadAsync("scan.pdf", 1);
        var title = text.IndexOf("proces-verbal", StringComparison.Ordinal);
        var name = text.IndexOf("roussel", StringComparison.Ordinal);
        var last = text.IndexOf("baignoire", StringComparison.Ordinal);
        Assert.True(title >= 0 && title < name && name < last, text);
    }

    [Fact]
    public async Task RotatedPdfPage_IsReadUpright()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        AssertConstat(await ReadAsync("scan.pdf", 2));
    }

    [Fact]
    public async Task PngImage_IsRead()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        AssertConstat(await ReadAsync("constat.png", 1));
    }

    [Fact]
    public async Task PhotoWithExifOrientation_IsReadUpright()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        AssertConstat(await ReadAsync("photo.jpg", 1));
    }

    [Fact]
    public async Task TiffSecondPage_IsRead()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var text = await ReadAsync("pages.tif", 2);
        Assert.Contains("seconde", text);
        Assert.Contains("abandonne", text);
    }

    [Theory]
    [InlineData("scan.pdf", 3)]
    [InlineData("scan.pdf", 0)]
    [InlineData("pages.tif", 3)]
    public async Task PageOutOfRange_Throws(string name, int page)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PlatformServices.CreateScanReader().ReadPageAsync(Fixture(name), page, CancellationToken.None));
    }

    [Fact]
    public async Task MissingFile_Throws()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        await Assert.ThrowsAsync<FileNotFoundException>(() => PlatformServices.CreateScanReader().ReadPageAsync(Fixture("absent.pdf"), 1, CancellationToken.None));
    }

    [Fact]
    public void ReaderThatFailsToStart_BecomesUnavailable_InsteadOfStoppingTheApp()
    {
        var reader = PlatformServices.Guarded(() => throw new InvalidCastException("interface absente"));

        Assert.False(reader.CanRead);
        Assert.Equal("La lecture des scans n'a pas pu démarrer sur ce poste : les pages scannées restent signalées comme non lues.", reader.Notice);
    }

    [Fact]
    public void ReaderThatStarts_IsKept()
    {
        var unavailable = new UnavailableScanReader("indisponible");

        Assert.Same(unavailable, PlatformServices.Guarded(() => unavailable));
    }
}
