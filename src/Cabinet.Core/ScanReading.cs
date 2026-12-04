namespace Cabinet.Core;

/// <summary>
/// Le moteur de reconnaissance de caractères du système (Vision sur Mac, Windows.Media.Ocr sur Windows) : il lit le
/// texte d'une page scannée, sur le poste. Ce n'est pas une IA générative : il n'invente pas de texte.
/// </summary>
public interface IScanReader
{
    /// <summary>Faux quand les scans ne peuvent pas être lus sur ce poste.</summary>
    bool CanRead { get; }

    /// <summary>Null si tout va bien ; sinon ce que l'avocat doit savoir (lecture impossible ou dégradée), en français.</summary>
    string? Notice { get; }

    /// <summary>
    /// Le texte lu sur une page (numérotée à partir de 1) d'un PDF ou d'une image, ligne par ligne ; "" si rien n'est lisible.
    /// </summary>
    Task<string> ReadPageAsync(string path, int pageNumber, CancellationToken cancellationToken);
}

/// <summary>Lecture des pages scannées d'une pièce, une par une, avant son ajout au dossier.</summary>
public static class ScanReading
{
    /// <summary>
    /// Lit les pages demandées et renvoie toutes les pages de la pièce. Le texte lu remplace celui de la page s'il est
    /// lisible et nettement plus long (une page scannée porte parfois une courte mention ajoutée par l'application de
    /// numérisation) ; il est alors marqué « lu automatiquement ». Une page que le moteur n'arrive pas à lire reste
    /// telle quelle, sans arrêter les autres. Si la lecture est interrompue (fenêtre fermée), les pages déjà lues sont
    /// gardées et les autres restent non lues : la pièce peut être ajoutée, puis relue plus tard.
    /// </summary>
    public static async Task<IReadOnlyList<PiecePage>> RecognizeAsync(string path, string fileName, IReadOnlyList<PiecePage> pages,
        IReadOnlyList<int> toRead, IScanReader reader, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var result = pages.ToList();
        var wanted = toRead.Distinct().Where(n => result.Any(p => p.Number == n)).Order().ToList();
        for (var i = 0; i < wanted.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            progress?.Report($"Lecture du scan « {fileName} » : page {i + 1} sur {wanted.Count}…");
            string text;
            try
            {
                text = (await reader.ReadPageAsync(path, wanted[i], cancellationToken)).Trim();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Une page que le moteur n'arrive pas à lire (ou qu'il abandonne de lui-même) : on passe à la suivante.
                continue;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var index = result.FindIndex(p => p.Number == wanted[i]);
            var read = Piece.VisibleCharacters(text);
            if (read >= Piece.MinReadableCharacters && read >= Piece.VisibleCharacters(result[index].Text) + Piece.MinReadableCharacters)
            {
                result[index] = new PiecePage(wanted[i], text, Recognized: true);
            }
        }

        return result;
    }
}
