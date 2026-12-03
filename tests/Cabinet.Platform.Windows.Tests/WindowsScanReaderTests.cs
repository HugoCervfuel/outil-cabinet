using System.Runtime.Versioning;

namespace Cabinet.Platform.Windows.Tests;

/// <summary>Lecture des scans par Windows.Media.Ocr (machine Windows de l'intégration continue ; sans effet ailleurs).</summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public class WindowsScanReaderTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "scans", name);

    private static IScanReader Reader()
    {
        var reader = WindowsScanReader.Create();
        Assert.True(reader.CanRead, $"{reader.Notice} Langues de reconnaissance installées : {string.Join(", ", WindowsScanReader.AvailableLanguages())}.");
        return reader;
    }

    private static async Task<string> ReadAsync(string name, int page)
        => TextNormalizer.Normalize(await Reader().ReadPageAsync(Fixture(name), page, CancellationToken.None));

    private static void AssertConstat(string text)
    {
        foreach (var word in new[] { "proces-verbal", "constat", "roussel", "commissaire", "infiltrations", "2023", "baignoire" })
        {
            Assert.True(text.Contains(word, StringComparison.Ordinal), $"« {word} » absent du texte lu :\n{text}");
        }
    }

    [Fact]
    public void FrenchIsUsedWhenInstalled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var reader = WindowsScanReader.Create();
        var french = WindowsScanReader.AvailableLanguages().Any(l => l.StartsWith("fr", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(french, reader.Notice is null);
    }

    [Fact]
    public async Task ScannedPdfPage_IsRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AssertConstat(await ReadAsync("scan.pdf", 1));
    }

    [Fact]
    public async Task RotatedPdfPage_IsReadUpright()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AssertConstat(await ReadAsync("scan.pdf", 2));
    }

    [Fact]
    public async Task PngImage_IsRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AssertConstat(await ReadAsync("constat.png", 1));
    }

    [Fact]
    public async Task PhotoWithExifOrientation_IsReadUpright()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        AssertConstat(await ReadAsync("photo.jpg", 1));
    }

    [Fact]
    public async Task TiffSecondPage_IsRead()
    {
        if (!OperatingSystem.IsWindows())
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
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Reader().ReadPageAsync(Fixture(name), page, CancellationToken.None));
    }

    [Fact]
    public async Task MissingFile_Throws()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await Assert.ThrowsAsync<FileNotFoundException>(() => Reader().ReadPageAsync(Fixture("absent.pdf"), 1, CancellationToken.None));
    }
}
