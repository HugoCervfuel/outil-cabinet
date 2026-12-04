using System.Globalization;
using System.Text.RegularExpressions;

namespace Cabinet.Core;

/// <summary>
/// Contrôle, sans IA, des citations « [pièce, p. N] » d'un texte rédigé par le modèle : la pièce existe-t-elle,
/// la page existe-t-elle, et cette page faisait-elle partie des extraits réellement transmis ?
/// </summary>
public static partial class CitationCheck
{
    /// <summary>Un avertissement « Citations à vérifier : … », ou null si toutes les citations sont confirmées.</summary>
    public static string? Warning(string text, IReadOnlyList<Piece> pieces, IReadOnlyList<Chunk> extracts)
    {
        var transmitted = extracts
            .SelectMany(c => PagesOf(c).Select(page => (c.PieceId, page)))
            .ToHashSet();
        var issues = new List<string>();
        foreach (Match bracket in Bracket().Matches(text))
        {
            foreach (var part in bracket.Groups[1].Value.Split(';').Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                if (Problem(part, pieces, transmitted) is { } problem && !issues.Contains(problem))
                {
                    issues.Add(problem);
                }
            }
        }

        return issues.Count == 0 ? null : "Citations à vérifier : " + string.Join(" ; ", issues) + ".";
    }

    /// <summary>
    /// Un avertissement quand le texte cite des pages lues automatiquement sur un scan (la reconnaissance de
    /// caractères peut se tromper), ou null.
    /// </summary>
    public static string? ScannedWarning(string text, IReadOnlyList<Piece> pieces)
    {
        var cited = new List<string>();
        foreach (Match bracket in Bracket().Matches(text))
        {
            foreach (var part in bracket.Groups[1].Value.Split(';').Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                var pageMatch = PageReference().Match(part);
                var name = (pageMatch.Success ? part[..pageMatch.Index] : part).Trim().TrimEnd(',').Trim();
                if (Resolve(name, pieces) is not { } piece || piece.RecognizedPages() is not { Count: > 0 } recognized)
                {
                    continue;
                }

                string? citation = null;
                if (!pageMatch.Success)
                {
                    // Une pièce citée sans page (synthèse, premier jet) : le passage a peut-être été lu sur le scan.
                    citation = $"[{part}] (pièce scannée, page non précisée)";
                }
                else
                {
                    var (first, last) = Range(pageMatch);
                    if (Enumerable.Range(first, Math.Max(1, last - first + 1)).Any(recognized.Contains))
                    {
                        citation = $"[{part}]";
                    }
                }

                if (citation is not null && !cited.Contains(citation))
                {
                    cited.Add(citation);
                }
            }
        }

        return cited.Count == 0
            ? null
            : "Passages cités lus automatiquement sur un scan : " + string.Join(" ; ", cited)
                + ". La lecture automatique peut se tromper sur un chiffre, un nom ou une date : vérifiez sur l'original.";
    }

    private static (int First, int Last) Range(Match pageMatch)
    {
        var first = int.Parse(pageMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        var last = pageMatch.Groups[2].Success ? int.Parse(pageMatch.Groups[2].Value, CultureInfo.InvariantCulture) : first;
        return (first, last);
    }

    private static string? Problem(string part, IReadOnlyList<Piece> pieces, HashSet<(Guid PieceId, int Page)> transmitted)
    {
        var pageMatch = PageReference().Match(part);
        var name = (pageMatch.Success ? part[..pageMatch.Index] : part).Trim().TrimEnd(',').Trim();
        var piece = Resolve(name, pieces);
        var looksLikeCitation = pageMatch.Success || FileExtension().IsMatch(name) || piece is not null;
        if (!looksLikeCitation)
        {
            // Une information manquante laissée par le modèle, par exemple « [montant exact] ».
            return null;
        }

        if (piece is null)
        {
            return $"[{part}] : aucune pièce du dossier ne porte ce nom";
        }

        if (!pageMatch.Success)
        {
            return null;
        }

        var (first, last) = Range(pageMatch);
        var count = piece.Pages.Count;
        if (last > count || first < 1)
        {
            return count == 1 ? $"[{part}] : la pièce n'a qu'une page" : $"[{part}] : la pièce n'a que {count} pages";
        }

        return Enumerable.Range(first, Math.Max(1, last - first + 1)).All(p => transmitted.Contains((piece.Id, p)))
            ? null
            : $"[{part}] : cette page n'a pas été transmise à l'IA, la citation vient sans doute d'un résumé";
    }

    /// <summary>La pièce citée : même nom (avec ou sans extension), ou à défaut une seule pièce dont le nom le contient.</summary>
    private static Piece? Resolve(string name, IReadOnlyList<Piece> pieces)
    {
        var key = Key(name);
        if (key.Length == 0)
        {
            return null;
        }

        var exact = pieces.Where(p => Key(p.FileName) == key).ToList();
        if (exact.Count > 0)
        {
            return exact[0];
        }

        if (key.Length < 5)
        {
            return null;
        }

        var close = pieces.Where(p => Key(p.FileName).Contains(key, StringComparison.Ordinal)).ToList();
        return close.Count == 1 ? close[0] : null;
    }

    /// <summary>Le nom comparable : sans extension, casse, accents, ni ponctuation (« 05_Rapport_expertise » ~ « rapport expertise »).</summary>
    private static string Key(string fileName)
        => string.Join(' ', TextNormalizer.Tokens(FileExtension().Replace(fileName.Trim(), "")));

    /// <summary>Les pages couvertes par un extrait (« [page N] » au début de chaque page).</summary>
    public static IReadOnlyList<int> PagesOf(Chunk chunk)
    {
        var pages = PageHeader().Matches(chunk.Text).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        return pages.Count > 0 ? pages : new[] { chunk.Page };
    }

    [GeneratedRegex(@"\[([^\[\]\n]{1,200})\]")]
    private static partial Regex Bracket();

    [GeneratedRegex(@"(?:,\s*|\s+)(?:p\.|pp\.|p|pages?)\s*(\d+)(?:\s*(?:-|–|à)\s*(\d+))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PageReference();

    [GeneratedRegex(@"\.(pdf|docx?|eml|msg|txt|md)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileExtension();

    [GeneratedRegex(@"^\[page (\d+)\]", RegexOptions.Multiline)]
    private static partial Regex PageHeader();
}

/// <summary>
/// Contrôle, sans IA, des faits de la chronologie : la date donnée par le modèle figure-t-elle dans la pièce, à la
/// page citée ? Si elle figure sur une seule autre page, la page est corrigée ; si elle est introuvable, le fait est signalé.
/// </summary>
public static partial class DateCheck
{
    public const string NotFound = "date non retrouvée dans la pièce";

    public const string FromScan = "lue sur une page scannée";

    public static DatedEvent Verify(Piece piece, DatedEvent e)
    {
        if (Chronology.Parse(e.Date) is not { } date)
        {
            return e;
        }

        var cited = CitedPage().Match(e.Source) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : (int?)null;
        var pages = piece.Pages.Where(p => Mentions(p.Text, date)).Select(p => p.Number).ToList();
        var recognized = piece.RecognizedPages();
        string? Scanned(params int[] found) => found.All(recognized.Contains) ? FromScan : null;
        if (cited is { } page && pages.Contains(page))
        {
            return e with { Check = Scanned(page) };
        }

        return pages.Count switch
        {
            0 => e with { Check = NotFound },
            1 => e with { Source = $"{piece.FileName}, p. {pages[0]}", Check = Scanned(pages[0]) },
            _ when cited is null => e with { Check = Scanned(pages.ToArray()) },
            _ => e with { Check = $"page non confirmée (date présente en {PageList.Describe(pages)})" },
        };
    }

    /// <summary>La page mentionne-t-elle cette date, sous une forme courante (« 2 juin 2023 », « 02/06/2023 », « 2023-06-02 »…) ?</summary>
    public static bool Mentions(string pageText, FuzzyDate date)
    {
        var text = TextNormalizer.Normalize(pageText);
        var d = date.Date.Day;
        var m = date.Date.Month;
        var y = date.Date.Year.ToString(CultureInfo.InvariantCulture);
        var yy = (date.Date.Year % 100).ToString("00", CultureInfo.InvariantCulture);
        var month = Chronology.MonthName(m);
        var years = $"(?:{y}|{yy})";
        string[] patterns = date.Precision switch
        {
            DatePrecision.Day =>
            [
                $@"(?<!\d)0?{d}\s*[/.\-]\s*0?{m}\s*[/.\-]\s*{years}(?!\d)",
                $@"(?<!\d){y}-0?{m}-0?{d}(?!\d)",
                $@"(?<!\d){(d == 1 ? "(?:0?1|1er)" : "0?" + d)}\s+{month}(?![a-z])",
            ],
            DatePrecision.Month =>
            [
                $@"{month}\s+{y}(?!\d)",
                $@"(?<!\d)(?:\d{{1,2}}\s*[/.\-]\s*)?0?{m}\s*[/.\-]\s*{years}(?!\d)",
                $@"(?<!\d){y}-0?{m}(?!\d)",
            ],
            _ => [$@"(?<!\d){y}(?!\d)"],
        };
        return patterns.Any(p => Regex.IsMatch(text, p, RegexOptions.CultureInvariant));
    }

    [GeneratedRegex(@", p\. (\d+)$")]
    private static partial Regex CitedPage();
}
