namespace Cabinet.Core.Tests;

/// <summary>Lecture des scans : seules les pages à lire sont lues, le texte lu est marqué, un échec n'arrête rien.</summary>
public class ScanReadingTests : IDisposable
{
    private sealed class FixedKey : IKeyStore
    {
        public byte[] GetOrCreateKey() => Enumerable.Repeat((byte)7, 32).ToArray();
    }

    /// <summary>Un moteur simulé : un texte (ou une erreur) par numéro de page.</summary>
    private sealed class FakeScanReader(Dictionary<int, Func<string>> pages) : IScanReader
    {
        public List<int> Calls { get; } = new();

        public bool CanRead => true;

        public string? Notice => null;

        public Task<string> ReadPageAsync(string path, int pageNumber, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(pageNumber);
            return Task.FromResult(pages.TryGetValue(pageNumber, out var read) ? read() : "");
        }
    }

    private sealed class SynchronousProgress(List<string> messages) : IProgress<string>
    {
        public void Report(string value) => messages.Add(value);
    }

    private sealed class DigestModel : ITextModel
    {
        public Task<string> GenerateAsync(string system, string user, bool json, CancellationToken cancellationToken)
            => Task.FromResult(json ? """{"resume":"Constat des infiltrations.","evenements":[]}""" : "Réponse.");
    }

    private const string Constat = "Constat dressé le 12 juin 2023";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cabinet-scans-" + Guid.NewGuid().ToString("N"));
    private readonly Dossier _dossier = Dossier.Create("LEROY c/ Durand", new[] { "leroy" }, null);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static IReadOnlyList<PiecePage> Pages(params string[] texts) => texts.Select((t, i) => new PiecePage(i + 1, t)).ToList();

    private static Task<IReadOnlyList<PiecePage>> Recognize(IReadOnlyList<PiecePage> pages, IReadOnlyList<int> toRead, IScanReader reader,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => ScanReading.RecognizeAsync("/dossier/Constat.pdf", "Constat.pdf", pages, toRead, reader, progress, cancellationToken);

    [Fact]
    public async Task OnlyRequestedPagesAreRead()
    {
        var reader = new FakeScanReader(new() { [1] = () => Constat, [2] = () => Constat });
        await Recognize(Pages("Page de garde avec assez de texte pour être lue.", ""), new[] { 2 }, reader);
        Assert.Equal(new[] { 2 }, reader.Calls);
    }

    [Fact]
    public async Task RecognizedText_ReplacesThePageAndIsFlagged()
    {
        var first = "Page de garde avec assez de texte pour être lue.";
        var pages = await Recognize(Pages(first, ""), new[] { 2 }, new FakeScanReader(new() { [2] = () => "  " + Constat + "\n" }));

        Assert.Equal(new PiecePage(1, first), pages[0]);
        Assert.Equal(Constat, pages[1].Text);
        Assert.True(pages[1].Recognized);
        Assert.Equal(2, pages[1].Number);
    }

    [Fact]
    public async Task TooLittleText_KeepsThePageUnread()
    {
        var pages = await Recognize(Pages(""), new[] { 1 }, new FakeScanReader(new() { [1] = () => "ab" }));
        Assert.Equal(new PiecePage(1, ""), pages[0]);
    }

    [Fact]
    public async Task ShorterThanExistingText_KeepsTheOriginal()
    {
        var existing = new string('a', 60);
        var pages = await Recognize(Pages(existing), new[] { 1 }, new FakeScanReader(new() { [1] = () => new string('b', 70) }));
        Assert.Equal(new PiecePage(1, existing), pages[0]);
    }

    [Fact]
    public async Task MuchLongerThanAScannerMention_ReplacesIt()
    {
        var pages = await Recognize(Pages("Numérisé avec ScanApp"), new[] { 1 },
            new FakeScanReader(new() { [1] = () => Constat + " par Maître Hélène Roussel, commissaire de justice. Numérisé avec ScanApp" }));
        Assert.True(pages[0].Recognized);
        Assert.Contains("Roussel", pages[0].Text);
    }

    [Fact]
    public async Task AFailingPage_DoesNotStopTheOthers()
    {
        var reader = new FakeScanReader(new() { [1] = () => throw new InvalidOperationException("moteur"), [2] = () => Constat });
        var pages = await Recognize(Pages("", ""), new[] { 1, 2 }, reader);

        Assert.Equal(new PiecePage(1, ""), pages[0]);
        Assert.True(pages[1].Recognized);
    }

    [Fact]
    public async Task Cancellation_BeforeAnyRead_KeepsThePagesUnchanged()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var reader = new FakeScanReader(new() { [1] = () => Constat });

        var pages = await Recognize(Pages(""), new[] { 1 }, reader, cancellationToken: cancelled.Token);

        Assert.Equal(new PiecePage(1, ""), Assert.Single(pages));
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task Cancellation_DuringTheRead_KeepsThePagesAlreadyRead()
    {
        using var closing = new CancellationTokenSource();
        var reader = new FakeScanReader(new() { [1] = () => { closing.Cancel(); return Constat; }, [2] = () => Constat });

        var pages = await Recognize(Pages("", ""), new[] { 1, 2 }, reader, cancellationToken: closing.Token);

        Assert.True(pages[0].Recognized);
        Assert.Equal(new PiecePage(2, ""), pages[1]);
        Assert.Equal(new[] { 1 }, reader.Calls);
    }

    [Fact]
    public async Task AnEngineCancellation_WithoutClosing_OnlySkipsThatPage()
    {
        var reader = new FakeScanReader(new() { [1] = () => throw new TaskCanceledException("moteur"), [2] = () => Constat });

        var pages = await Recognize(Pages("", ""), new[] { 1, 2 }, reader);

        Assert.Equal(new PiecePage(1, ""), pages[0]);
        Assert.True(pages[1].Recognized);
    }

    [Fact]
    public async Task Progress_NamesThePieceAndCountsPages()
    {
        var messages = new List<string>();
        await Recognize(Pages("", "", ""), new[] { 1, 3 }, new FakeScanReader(new()), new SynchronousProgress(messages));
        Assert.Equal(new[] { "Lecture du scan « Constat.pdf » : page 1 sur 2…", "Lecture du scan « Constat.pdf » : page 2 sur 2…" }, messages);
    }

    [Fact]
    public void RecognizedPages_AreListed()
    {
        var piece = new Piece(Guid.NewGuid(), _dossier.Id, "Constat.pdf", DateTimeOffset.Now,
            new[] { new PiecePage(1, "Texte", false), new PiecePage(2, Constat, true), new PiecePage(3, Constat, true) }, false);
        Assert.Equal(new[] { 2, 3 }, piece.RecognizedPages());
    }

    [Fact]
    public void VisibleCharacters_IgnoresSpaces()
        => Assert.Equal(6, Piece.VisibleCharacters(" ab\n c d\tef "));

    [Fact]
    public async Task ReplacePages_UpdatesThePieceAndForgetsTheDigest()
    {
        var desk = new InstructionDesk(new EncryptedStore(_folder, new FixedKey()), () => new[] { _dossier }, new DigestModel(), () => DateTimeOffset.Now);
        var other = desk.AddPiece(_dossier.Id, "Courrier.pdf", Pages("Courrier de contestation de la facture du 15 juin."));
        await desk.DigestAsync(other.Id, CancellationToken.None);
        var scan = desk.AddPiece(_dossier.Id, "Constat.pdf", Pages(""));
        Assert.True(scan.LooksScanned);

        var replaced = desk.ReplacePages(_dossier.Id, scan.Id, new[] { new PiecePage(1, Constat, true) });

        Assert.NotNull(replaced);
        Assert.False(replaced.LooksScanned);
        var stored = desk.Pieces(_dossier.Id).Single(p => p.Id == scan.Id);
        Assert.True(stored.Pages[0].Recognized);
        Assert.True(desk.NeedsDigest(stored));
        Assert.NotNull(desk.Digest(_dossier.Id, other.Id));
    }

    [Fact]
    public async Task ReplacePages_ForgetsTheOldDigestOfThatPiece()
    {
        var desk = new InstructionDesk(new EncryptedStore(_folder, new FixedKey()), () => new[] { _dossier }, new DigestModel(), () => DateTimeOffset.Now);
        var piece = desk.AddPiece(_dossier.Id, "Constat.pdf", Pages("Première lecture du constat, partielle mais lisible."));
        await desk.DigestAsync(piece.Id, CancellationToken.None);
        Assert.NotNull(desk.Digest(_dossier.Id, piece.Id));

        desk.ReplacePages(_dossier.Id, piece.Id, new[] { new PiecePage(1, Constat + " par Maître Roussel.", true) });

        Assert.Null(desk.Digest(_dossier.Id, piece.Id));
    }

    [Fact]
    public void ReplacePages_UnknownPiece_ReturnsNull()
    {
        var desk = new InstructionDesk(new EncryptedStore(_folder, new FixedKey()), () => new[] { _dossier }, new DigestModel(), () => DateTimeOffset.Now);
        Assert.Null(desk.ReplacePages(_dossier.Id, Guid.NewGuid(), Pages(Constat)));
    }

    // ---- Ce qui a été lu sur un scan reste signalé -------------------------------------------------------

    private sealed class AnswerModel(string answer, string digest = """{"resume":"Constat.","evenements":[]}""") : ITextModel
    {
        public Task<string> GenerateAsync(string system, string user, bool json, CancellationToken cancellationToken)
            => Task.FromResult(json ? digest : answer);
    }

    private const string ConstatPage = "Procès-verbal de constat dressé le 12 juin 2023 par Maître Hélène Roussel : infiltrations au plafond de la salle de bains.";

    private const string Question = "Quand les infiltrations ont-elles été constatées ?";

    private InstructionDesk DeskWith(ITextModel model)
        => new(new EncryptedStore(_folder, new FixedKey()), () => new[] { _dossier }, model, () => DateTimeOffset.Now);

    [Fact]
    public async Task Answer_CitingARecognizedPage_IsFlagged()
    {
        var desk = DeskWith(new AnswerModel("Des infiltrations ont été constatées [Constat.pdf, p. 1] puis [Constat, page 1]."));
        desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage, Recognized: true) });

        var result = await desk.AskAsync(_dossier.Id, Question, CancellationToken.None);

        Assert.Contains("Passages cités lus automatiquement sur un scan : [Constat.pdf, p. 1] ; [Constat, page 1]. "
            + "La lecture automatique peut se tromper sur un chiffre, un nom ou une date : vérifiez sur l'original.", result.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Summary_CitingAScannedPieceWithoutPage_IsFlagged()
    {
        var desk = DeskWith(new AnswerModel("Le constat relève des infiltrations le 12 juin 2023 [Constat.pdf]."));
        desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage, Recognized: true) });

        var result = await desk.SummarizeAsync(_dossier.Id, CancellationToken.None);

        Assert.Contains("Passages cités lus automatiquement sur un scan : [Constat.pdf] (pièce scannée, page non précisée). "
            + "La lecture automatique peut se tromper sur un chiffre, un nom ou une date : vérifiez sur l'original.", result.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Summary_CitingAPieceWithoutScanWithoutPage_IsNotFlaggedAsScanned()
    {
        var desk = DeskWith(new AnswerModel("Le constat relève des infiltrations le 12 juin 2023 [Constat.pdf]."));
        desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage) });

        var result = await desk.SummarizeAsync(_dossier.Id, CancellationToken.None);

        Assert.DoesNotContain(result.Warnings ?? Array.Empty<string>(), w => w.Contains("lus automatiquement", StringComparison.Ordinal));
    }

    // ---- « Lire le scan » ne lit que le fichier d'origine ------------------------------------------------

    private string WriteFile(string name, string content)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void SameOriginal_UnchangedFile_IsRecognized()
    {
        var desk = DeskWith(new DigestModel());
        var path = WriteFile("Scan.pdf", "contenu du scan d'origine");
        var piece = desk.AddPiece(_dossier.Id, "Scan.pdf", Pages(""), path);

        Assert.True(InstructionDesk.IsSameOriginal(piece, path, pagesInFile: 1));
    }

    [Fact]
    public void SameOriginal_AnotherDocumentSavedUnderTheSameName_IsRefused()
    {
        var desk = DeskWith(new DigestModel());
        var path = WriteFile("Scan.pdf", "contenu du scan d'origine");
        var piece = desk.AddPiece(_dossier.Id, "Scan.pdf", Pages(""), path);
        File.WriteAllText(path, "un autre document numérisé plus tard sous le même nom");

        Assert.False(InstructionDesk.IsSameOriginal(piece, path, pagesInFile: 1));
    }

    [Fact]
    public void SameOriginal_WithoutFingerprint_ComparesThePageCount()
    {
        var desk = DeskWith(new DigestModel());
        var piece = desk.AddPiece(_dossier.Id, "Scan.pdf", Pages("", ""));
        var path = WriteFile("Scan.pdf", "fichier quelconque");

        Assert.True(InstructionDesk.IsSameOriginal(piece, path, pagesInFile: 2));
        Assert.False(InstructionDesk.IsSameOriginal(piece, path, pagesInFile: 3));
    }

    [Fact]
    public async Task Answer_CitingAPageWithRealText_IsNotFlaggedAsScanned()
    {
        var desk = DeskWith(new AnswerModel("Des infiltrations ont été constatées [Constat.pdf, p. 1]."));
        desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage) });

        var result = await desk.AskAsync(_dossier.Id, Question, CancellationToken.None);

        Assert.DoesNotContain(result.Warnings ?? Array.Empty<string>(), w => w.Contains("lus automatiquement", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sources_KnowWhichPagesWereRecognized()
    {
        var desk = DeskWith(new AnswerModel("Réponse."));
        desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage, Recognized: true) });

        var result = await desk.AskAsync(_dossier.Id, Question, CancellationToken.None);

        Assert.True(Assert.Single(result.Sources ?? Array.Empty<ResultSource>()).Recognized);
    }

    private const string ConstatDigest = """{"resume":"Constat.","evenements":[{"date":"2023-06-12","fait":"Constat des infiltrations","page":1}]}""";

    [Fact]
    public async Task Chronology_DateReadOnAScan_IsToBeChecked()
    {
        var desk = DeskWith(new AnswerModel("", ConstatDigest));
        var piece = desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage, Recognized: true) });
        await desk.DigestAsync(piece.Id, CancellationToken.None);

        var e = Assert.Single(desk.Chronology(_dossier.Id));

        Assert.Equal(("Constat.pdf, p. 1", DateCheck.FromScan), (e.Source, e.Check));
        Assert.EndsWith("⚠ à vérifier : lue sur une page scannée", Chronology.ToText(new[] { e }));
    }

    [Fact]
    public async Task Chronology_DateOnARealTextPage_IsNotFlaggedAsScan()
    {
        var desk = DeskWith(new AnswerModel("", ConstatDigest));
        var piece = desk.AddPiece(_dossier.Id, "Constat.pdf", new[] { new PiecePage(1, ConstatPage) });
        await desk.DigestAsync(piece.Id, CancellationToken.None);

        Assert.Null(Assert.Single(desk.Chronology(_dossier.Id)).Check);
    }

    private sealed record OldPage(int Number, string Text);

    [Fact]
    public void OldPagesWithoutTheFlag_StillLoad()
    {
        var store = new EncryptedStore(_folder, new FixedKey());
        store.Save("pages", new List<OldPage> { new(1, Constat) });
        var page = Assert.Single(store.Load<List<PiecePage>>("pages")!);
        Assert.Equal(Constat, page.Text);
        Assert.False(page.Recognized);
    }
}
