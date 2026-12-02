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
}
