namespace Cabinet.Core.Tests;

/// <summary>
/// Corrections issues de l'épreuve « avocat qui ouvre son dossier » : ce que l'IA reçoit vraiment,
/// les pages non lues, les sources vérifiées, les dates et les doublons.
/// </summary>
public class InstructionReviewTests : IDisposable
{
    private sealed class FixedKey : IKeyStore
    {
        public byte[] GetOrCreateKey() => Enumerable.Repeat((byte)9, 32).ToArray();
    }

    /// <summary>Un modèle simulé : résumé de la longueur voulue pour la lecture des pièces, réponse fixe sinon.</summary>
    private sealed class ScriptedModel : ITextModel
    {
        public int SummarySentences { get; init; } = 1;

        public string Digest { get; init; } = "";

        public string Answer { get; init; } = "Réponse.";

        public List<(string System, string User, bool Json)> Calls { get; } = new();

        public Task<string> GenerateAsync(string system, string user, bool json, CancellationToken cancellationToken)
        {
            Calls.Add((system, user, json));
            if (!json)
            {
                return Task.FromResult(Answer);
            }

            if (Digest.Length > 0)
            {
                return Task.FromResult(Digest);
            }

            // Phrases d'environ 150 caractères, comme un résumé de « 3 à 6 phrases ».
            var summary = string.Concat(Enumerable.Repeat(
                "Le maître d'ouvrage conteste la facture du 15 juin en soutenant que les travaux supplémentaires n'ont jamais fait l'objet d'un avenant écrit signé. ",
                SummarySentences)).Trim();
            return Task.FromResult($$"""{"resume":"{{summary}}","evenements":[]}""");
        }
    }

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cabinet-review-" + Guid.NewGuid().ToString("N"));
    private readonly Dossier _dossier = Dossier.Create("LEROY c/ Durand", new[] { "leroy" }, null);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private InstructionDesk Desk(ITextModel model)
        => new(new EncryptedStore(_folder, new FixedKey()), () => new[] { _dossier }, model, () => new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero));

    private static IReadOnlyList<PiecePage> Pages(params string[] texts) => texts.Select((t, i) => new PiecePage(i + 1, t)).ToList();

    private static string Filler(int piece)
        => $"Pièce {piece}. " + string.Concat(Enumerable.Repeat("Courrier relatif au chantier, aux délais et au paiement. ", 40));

    /// <summary>Un dossier de <paramref name="count"/> pièces déjà lues par l'IA, plus le courriel de contestation.</summary>
    private async Task<InstructionDesk> LargeDossierAsync(ScriptedModel model, int count)
    {
        var desk = Desk(model);
        for (var i = 1; i <= count; i++)
        {
            desk.AddPiece(_dossier.Id, $"Piece_{i:000}.pdf", Pages(Filler(i), Filler(i)));
        }

        desk.AddPiece(_dossier.Id, "Contestation.eml", Pages("Monsieur Durand, je conteste votre facture F-2023-112 : les travaux supplémentaires n'ont jamais été commandés."));
        foreach (var piece in desk.Pieces(_dossier.Id))
        {
            await desk.DigestAsync(piece.Id, CancellationToken.None);
        }

        return desk;
    }

    // ---- 1. Ce que l'IA reçoit vraiment ---------------------------------------------------------------

    [Fact]
    public async Task Ask_InALargeDossier_TheMatchingExtractStillReachesTheModel()
    {
        var model = new ScriptedModel { SummarySentences = 6 };
        var desk = await LargeDossierAsync(model, 30);

        await desk.AskAsync(_dossier.Id, "Où le client a-t-il contesté la facture F-2023-112 ?", CancellationToken.None);

        var user = model.Calls.Last().User;
        Assert.Contains("[Contestation.eml, p. 1]", user);
        Assert.Contains("je conteste votre facture F-2023-112", user);
    }

    [Fact]
    public async Task Summary_InALargeDossier_EveryPieceIsGivenToTheModel()
    {
        var model = new ScriptedModel { SummarySentences = 6 };
        var desk = await LargeDossierAsync(model, 50);

        var result = await desk.SummarizeAsync(_dossier.Id, CancellationToken.None);

        var user = model.Calls.Last().User;
        Assert.All(Enumerable.Range(1, 50), i => Assert.Contains($"- Piece_{i:000}.pdf :", user));
        Assert.Contains("- Contestation.eml :", user);
        Assert.Empty(result.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Summary_WhenPiecesCannotAllFit_TheLawyerIsToldWhichOnesWereLeftOut()
    {
        var model = new ScriptedModel { SummarySentences = 6 };
        var desk = await LargeDossierAsync(model, 149);

        var result = await desk.SummarizeAsync(_dossier.Id, CancellationToken.None);

        var user = model.Calls.Last().User;
        Assert.True(user.Length <= InstructionPrompts.MaxPromptCharacters);
        var given = System.Text.RegularExpressions.Regex.Matches(user, @"^- (Piece_\d{3}\.pdf|Contestation\.eml) :", System.Text.RegularExpressions.RegexOptions.Multiline).Count;
        Assert.InRange(given, 1, 149);
        var warning = Assert.Single(result.Warnings ?? Array.Empty<string>());
        Assert.Contains($"{150 - given} pièces sur 150", warning);
        // L'avertissement est conservé avec le résultat.
        Assert.Equal(warning, Desk(new ScriptedModel()).Results(_dossier.Id).Single().Warnings!.Single());
    }

    [Fact]
    public async Task Ask_WithVeryLongNotes_ThePromptStaysWithinTheBudget()
    {
        var model = new ScriptedModel { SummarySentences = 6 };
        var desk = Desk(model);
        var withNotes = _dossier with { Notes = string.Concat(Enumerable.Repeat("Note de l'avocat sur la stratégie. ", 2000)) };
        var deskWithNotes = new InstructionDesk(new EncryptedStore(_folder, new FixedKey()), () => new[] { withNotes }, model, () => DateTimeOffset.Now);
        desk.AddPiece(_dossier.Id, "Contestation.eml", Pages("Je conteste votre facture F-2023-112."));

        await deskWithNotes.DraftAsync(_dossier.Id, DraftKind.CourrierClient, "Répondre sur la facture F-2023-112.", CancellationToken.None);

        var user = model.Calls.Last().User;
        Assert.True(user.Length <= InstructionPrompts.MaxPromptCharacters);
        Assert.Contains("[Contestation.eml, p. 1]", user);
    }

    // ---- 2. Pages sans texte (scans) -----------------------------------------------------------------

    private const string Typed = "Vous êtes invité à comparaître à l'audience d'orientation du 15 mars 2024 à 9 h 30.";

    [Fact]
    public void UnreadPages_AreTheScannedPagesOfAMixedPdf()
    {
        var piece = Desk(new ScriptedModel()).AddPiece(_dossier.Id, "Assignation.pdf", Pages(Typed, Typed, Typed, "", " \n ", "", "12"));
        Assert.False(piece.LooksScanned);
        Assert.Equal(new[] { 4, 5, 6, 7 }, piece.UnreadPages());
    }

    [Theory]
    [InlineData(new[] { 3 }, "page 3")]
    [InlineData(new[] { 4, 5, 6, 7 }, "pages 4 à 7")]
    [InlineData(new[] { 2, 4, 5 }, "pages 2 et 4 à 5")]
    [InlineData(new[] { 1, 3, 5 }, "pages 1, 3 et 5")]
    public void PageList_IsWrittenAsALawyerWouldSayIt(int[] pages, string expected)
        => Assert.Equal(expected, PageList.Describe(pages));

    [Fact]
    public async Task Answers_WarnAboutPagesTheToolCouldNotRead()
    {
        var model = new ScriptedModel();
        var desk = Desk(model);
        desk.AddPiece(_dossier.Id, "Assignation.pdf", Pages(Typed, Typed, Typed, "", ""));
        desk.AddPiece(_dossier.Id, "Constat.pdf", Pages("", ""));
        desk.AddPiece(_dossier.Id, "Devis.pdf", Pages(Typed));

        var result = await desk.AskAsync(_dossier.Id, "Quand a lieu l'audience ?", CancellationToken.None);

        var warning = Assert.Single(result.Warnings ?? Array.Empty<string>());
        Assert.Contains("Assignation.pdf (pages 4 à 5)", warning);
        Assert.Contains("Constat.pdf (toutes les pages)", warning);
        Assert.DoesNotContain("Devis.pdf", warning);
    }

    // ---- 3. Sources vérifiées ------------------------------------------------------------------------

    private const string Contestation = "Monsieur Durand, je conteste votre facture F-2023-112 : les travaux supplémentaires n'ont jamais été commandés.";
    private const string DevisPage1 = "Devis n° 18 pour la rénovation de la salle de bains, signé le 10 février.";
    private const string DevisPage2 = "Délai d'exécution : huit semaines à compter du démarrage du chantier.";

    [Fact]
    public async Task Answer_CitationsOutsideTheTransmittedExtracts_AreFlagged()
    {
        var model = new ScriptedModel
        {
            Answer = "Le client a contesté la facture [Contestation.eml, p. 1] ; voir aussi [Facture_Durand.pdf, p. 9] et [Devis.pdf, p. 2]. Montant : [montant exact].",
        };
        var desk = Desk(model);
        desk.AddPiece(_dossier.Id, "Contestation.eml", Pages(Contestation));
        desk.AddPiece(_dossier.Id, "Devis.pdf", Pages(DevisPage1, DevisPage2));

        var result = await desk.AskAsync(_dossier.Id, "Où le client a-t-il contesté la facture F-2023-112 ?", CancellationToken.None);

        var warning = Assert.Single(result.Warnings ?? Array.Empty<string>(), w => w.StartsWith("Citations à vérifier", StringComparison.Ordinal));
        Assert.Contains("[Facture_Durand.pdf, p. 9] : aucune pièce du dossier ne porte ce nom", warning);
        Assert.Contains("[Devis.pdf, p. 2] : cette page n'a pas été transmise à l'IA", warning);
        Assert.DoesNotContain("Contestation.eml", warning);
        Assert.DoesNotContain("montant exact", warning);
    }

    [Fact]
    public async Task Answer_CitingAPageThatDoesNotExist_IsFlagged()
    {
        var desk = Desk(new ScriptedModel { Answer = "Voir [Devis.pdf, p. 7]." });
        desk.AddPiece(_dossier.Id, "Devis.pdf", Pages(DevisPage1, DevisPage2));

        var result = await desk.AskAsync(_dossier.Id, "Quel est le délai d'exécution du devis ?", CancellationToken.None);

        Assert.Contains(result.Warnings ?? Array.Empty<string>(), w => w.Contains("[Devis.pdf, p. 7] : la pièce n'a que 2 pages", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Answer_CitationsMatchingTheExtracts_RaiseNoWarning()
    {
        var desk = Desk(new ScriptedModel { Answer = "Par courriel [contestation.eml, page 1], le client conteste la facture." });
        desk.AddPiece(_dossier.Id, "Contestation.eml", Pages(Contestation));

        var result = await desk.AskAsync(_dossier.Id, "Où le client a-t-il contesté la facture F-2023-112 ?", CancellationToken.None);

        Assert.Empty(result.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Answer_CitingAPieceWithSpacesInsteadOfUnderscores_IsRecognised()
    {
        var desk = Desk(new ScriptedModel { Answer = "Le client conteste [Contestation Leroy, p. 1]." });
        desk.AddPiece(_dossier.Id, "03_Contestation_Leroy.eml", Pages(Contestation));

        var result = await desk.AskAsync(_dossier.Id, "Où le client a-t-il contesté la facture F-2023-112 ?", CancellationToken.None);

        Assert.Empty(result.Warnings ?? Array.Empty<string>());
    }

    [Fact]
    public async Task Answer_KeepsTheExtractsItWasGiven_WithPieceAndPage()
    {
        var desk = Desk(new ScriptedModel());
        var piece = desk.AddPiece(_dossier.Id, "Contestation.eml", Pages(Contestation));

        await desk.AskAsync(_dossier.Id, "Où le client a-t-il contesté la facture F-2023-112 ?", CancellationToken.None);

        var stored = Desk(new ScriptedModel()).Results(_dossier.Id).Single();
        var source = Assert.Single(stored.Sources ?? Array.Empty<ResultSource>());
        Assert.Equal(piece.Id, source.PieceId);
        Assert.Equal("Contestation.eml", source.FileName);
        Assert.Equal(1, source.Page);
        Assert.Contains("je conteste votre facture", source.Text);
    }

    [Fact]
    public void Piece_RemembersWhereTheOriginalFileIs()
    {
        var path = Path.Combine(_folder, "Contestation.eml");
        Desk(new ScriptedModel()).AddPiece(_dossier.Id, "Contestation.eml", Pages(Contestation), path);

        Assert.Equal(path, Desk(new ScriptedModel()).Pieces(_dossier.Id).Single().OriginalPath);
    }

    [Fact]
    public async Task Answer_WordsFoundInNoPiece_AreReported()
    {
        var desk = Desk(new ScriptedModel());
        desk.AddPiece(_dossier.Id, "Devis.pdf", Pages("Montant total du devis : 18 400 euros TTC."));

        var result = await desk.AskAsync(_dossier.Id, "Quel est le montant de l'astreinte ?", CancellationToken.None);

        var warning = Assert.Single(result.Warnings ?? Array.Empty<string>());
        Assert.Contains("« astreinte »", warning);
        Assert.DoesNotContain("montant", warning);
    }

    [Fact]
    public async Task Answer_WhenNoPassageMatches_TheLawyerIsTold()
    {
        var desk = Desk(new ScriptedModel());
        desk.AddPiece(_dossier.Id, "Devis.pdf", Pages(DevisPage1));

        var result = await desk.AskAsync(_dossier.Id, "Qu'a constaté le commissaire de justice ?", CancellationToken.None);

        Assert.Contains(result.Warnings ?? Array.Empty<string>(), w => w.StartsWith("Aucun passage des pièces", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Chronology_ChecksEachDateAgainstThePageItCites()
    {
        var model = new ScriptedModel
        {
            Digest = """
                {"resume":"Rapport d'expertise.","evenements":[
                  {"date":"2024-01-12","fait":"Réunion d'expertise","page":1},
                  {"date":"2023-06-02","fait":"Achèvement des travaux","page":1},
                  {"date":"2023-07-14","fait":"Réception des travaux","page":2}]}
                """,
        };
        var desk = Desk(model);
        var piece = desk.AddPiece(_dossier.Id, "Expertise.pdf", Pages(
            "Réunion d'expertise sur place le 12 janvier 2024, en présence de M. Leroy.",
            "Les travaux ont été achevés le 2 juin 2023 selon le cahier de chantier."));
        await desk.DigestAsync(piece.Id, CancellationToken.None);

        var events = desk.Chronology(_dossier.Id);

        Assert.Equal(new[] { "Achèvement des travaux", "Réception des travaux", "Réunion d'expertise" }, events.Select(e => e.Fact));
        // Date retrouvée sur une autre page que celle citée : la page est corrigée.
        Assert.Equal(("Expertise.pdf, p. 2", (string?)null), (events[0].Source, events[0].Check));
        // Date introuvable dans la pièce : signalée.
        Assert.Equal("date non retrouvée dans la pièce", events[1].Check);
        Assert.EndsWith("⚠ à vérifier : date non retrouvée dans la pièce", Chronology.ToText(events).Split('\n')[1]);
        // Date retrouvée à la page citée.
        Assert.Equal(("Expertise.pdf, p. 1", (string?)null), (events[2].Source, events[2].Check));
    }

    // ---- 4. Dates et doublons ------------------------------------------------------------------------

    [Theory]
    [InlineData("2023-03", "mars 2023")]
    [InlineData("2023-02", "février 2023")]
    [InlineData("mars 2023", "mars 2023")]
    [InlineData("2023", "2023")]
    [InlineData("2023-06-02", "02/06/2023")]
    [InlineData("1er mars 2023", "01/03/2023")]
    [InlineData("le 3 mars 2023", "03/03/2023")]
    [InlineData("15/03/98", "15/03/1998")]
    [InlineData("15/03/27", "15/03/2027")]
    [InlineData("début juin 2023", "début juin 2023")]
    [InlineData("", "Date inconnue")]
    public void ToText_ShowsADateNoMorePreciseThanTheSource(string date, string shown)
        => Assert.Equal($"{shown} — Fait (A.pdf, p. 1)", Chronology.ToText(new[] { new DatedEvent(date, "Fait", "A.pdf, p. 1") }));

    [Fact]
    public void Duplicate_SameTextUnderAnotherName_IsFound()
    {
        var desk = Desk(new ScriptedModel());
        var first = desk.AddPiece(_dossier.Id, "Contestation.eml", Pages(Contestation));

        var duplicate = desk.FindDuplicate(_dossier.Id, Pages("  " + Contestation.ToUpperInvariant() + "\n"), originalPath: null);

        Assert.Equal(first.Id, duplicate?.Id);
        Assert.Null(desk.FindDuplicate(_dossier.Id, Pages(DevisPage1), originalPath: null));
    }

    [Fact]
    public void Duplicate_InAnotherDossier_IsNotADuplicate()
    {
        var desk = Desk(new ScriptedModel());
        desk.AddPiece(Guid.NewGuid(), "Contestation.eml", Pages(Contestation));

        Assert.Null(desk.FindDuplicate(_dossier.Id, Pages(Contestation), originalPath: null));
    }

    [Fact]
    public void Duplicate_ScannedPieces_AreComparedByTheirFile()
    {
        Directory.CreateDirectory(_folder);
        var scanA = Path.Combine(_folder, "constat.pdf");
        var scanACopy = Path.Combine(_folder, "constat (copie).pdf");
        var scanB = Path.Combine(_folder, "photos.pdf");
        File.WriteAllBytes(scanA, new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(scanACopy, new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(scanB, new byte[] { 9, 9, 9, 9 });
        var desk = Desk(new ScriptedModel());
        var first = desk.AddPiece(_dossier.Id, "constat.pdf", Pages("", ""), scanA);

        Assert.Equal(first.Id, desk.FindDuplicate(_dossier.Id, Pages("", ""), scanACopy)?.Id);
        Assert.Null(desk.FindDuplicate(_dossier.Id, Pages("", ""), scanB));
    }
}
