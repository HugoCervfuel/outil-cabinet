using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Cabinet.Core;
using Cabinet.Documents;

namespace Cabinet.App;

/// <summary>
/// « Instruction des dossiers » : les pièces d'un dossier, lues par l'IA locale, pour en tirer une synthèse,
/// une chronologie, des réponses citant leurs sources et des premiers jets. Rien ne quitte l'ordinateur.
/// </summary>
internal sealed class InstructionWindow : Window
{
    private static readonly (DraftKind Kind, string Label)[] DraftKinds =
    {
        (DraftKind.CourrierClient, "Courrier au client"),
        (DraftKind.NoteSynthese, "Note de synthèse"),
        (DraftKind.TrameConclusions, "Trame de conclusions"),
        (DraftKind.MiseEnDemeure, "Mise en demeure"),
        (DraftKind.Libre, "Autre (précisez dans les consignes)"),
    };

    private readonly Shell _shell;
    private readonly CancellationTokenSource _closing = new();
    private readonly ComboBox _dossierChoice = new() { MinWidth = 320 };
    private readonly StackPanel _pieces = new() { Spacing = 6 };
    private readonly TextBlock _progress = Ui.Text("", 12, brush: "Ink2");
    private readonly ContentControl _summary = new();
    private readonly ContentControl _chronology = new();
    private readonly TextBox _question = new() { PlaceholderText = "Ex. : Quel montant l'expert retient-il pour les travaux ?", AcceptsReturn = false };
    private readonly StackPanel _answers = new() { Spacing = 12 };
    private readonly ComboBox _draftKind = new() { MinWidth = 260 };
    private readonly TextBox _draftInstructions = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 70, PlaceholderText = "Consignes : à qui, dans quel but, quel ton, points à aborder…" };
    private readonly TextBox _draft = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 280 };
    private readonly ContentControl _draftDetails = new();
    private readonly List<Button> _actions = new();
    private readonly List<Button> _pieceActions = new();
    private IReadOnlyList<Dossier> _dossiers = Array.Empty<Dossier>();
    private bool _busy;

    public InstructionWindow(Shell shell)
    {
        _shell = shell;
        Title = "Instruction des dossiers — Outil de cabinet";
        Width = 1180;
        Height = 780;
        MinWidth = 900;
        MinHeight = 520;
        Background = Ui.Brush("Paper");
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _dossiers = shell.Session.ActiveDossiers;
        _dossierChoice.ItemsSource = _dossiers.Select(d => d.Name).ToList();
        // Par défaut, le premier dossier qui a déjà des pièces.
        var withPieces = _dossiers.ToList().FindIndex(d => shell.Instruction.Pieces(d.Id).Count > 0);
        _dossierChoice.SelectedIndex = withPieces >= 0 ? withPieces : _dossiers.Count > 0 ? 0 : -1;
        _dossierChoice.SelectionChanged += (_, _) => RefreshAll();
        _draftKind.ItemsSource = DraftKinds.Select(k => k.Label).ToList();
        _draftKind.SelectedIndex = 0;
        _question.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _ = AskAsync();
            }
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(20, 18, 20, 12) };
        var titles = Ui.Column(4,
            new TextBlock { Text = "Instruction des dossiers", Classes = { "title" } },
            Ui.Text("Déposez les pièces d'un dossier : l'IA locale les lit, puis vous aide à les résumer, à dater les faits, à répondre à vos questions et à préparer un premier jet. Tout reste sur cet ordinateur.", 13, brush: "Ink2"));
        var choice = Ui.Row(8, Ui.Text("Dossier", 13, brush: "Ink2"), _dossierChoice);
        choice.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(choice, 1);
        header.Children.Add(titles);
        header.Children.Add(choice);

        var addButton = Action(Ui.Primary("Ajouter des pièces…", () => _ = PickPiecesAsync()));
        var piecesCard = Ui.Card(new DockPanel
        {
            Children =
            {
                Top(Ui.Column(8,
                    Ui.Text("Pièces", 15, bold: true),
                    addButton,
                    Ui.Text("PDF, Word (.docx), textes, e-mails, photos et scans (.jpg, .png, .tif). Vous pouvez aussi les glisser dans cette fenêtre.", 12, brush: "Ink3"))),
                new ScrollViewer { Content = _pieces, Margin = new Thickness(0, 12, 0, 0) },
            },
        }, new Thickness(0, 0, 12, 0));

        var tabs = new TabControl
        {
            Items =
            {
                Tab("Synthèse", SummaryTab()),
                Tab("Chronologie", ChronologyTab()),
                Tab("Questions", QuestionTab()),
                Tab("Premier jet", DraftTab()),
            },
        };
        if (int.TryParse(Environment.GetEnvironmentVariable("CABINET_DEMO_TAB"), out var demoTab) && shell.IsDemo)
        {
            tabs.SelectedIndex = demoTab;
        }
        var workCard = Ui.Card(new DockPanel { Children = { Top(_progress), tabs } }, new Thickness(0));

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("330,*"), Margin = new Thickness(20, 0, 20, 20) };
        Grid.SetColumn(workCard, 1);
        body.Children.Add(piecesCard);
        body.Children.Add(workCard);

        Content = new DockPanel { Children = { Top(header), body } };

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = (e.DataTransfer.TryGetFiles() ?? Array.Empty<IStorageItem>()).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            _ = AddPiecesAsync(paths);
        });
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        Closed += (_, _) => _closing.Cancel();
        Opened += (_, _) => _ = ReadPendingPiecesAsync();

        RefreshAll();
    }

    private Dossier? Current => _dossierChoice.SelectedIndex >= 0 && _dossierChoice.SelectedIndex < _dossiers.Count ? _dossiers[_dossierChoice.SelectedIndex] : null;

    private InstructionDesk Desk => _shell.Instruction;

    private static Control Top(Control control)
    {
        DockPanel.SetDock(control, Dock.Top);
        return control;
    }

    private static TabItem Tab(string header, Control content)
        => new() { Header = new TextBlock { Text = header, FontSize = 15, FontWeight = FontWeight.SemiBold }, Content = content };

    private Button Action(Button button)
    {
        _actions.Add(button);
        return button;
    }

    // ---- Onglets -------------------------------------------------------------------------------------

    private Control SummaryTab() => Scroll(Ui.Column(12,
        Ui.Text("Une synthèse du dossier : faits, positions des parties, points en litige, pièces importantes, points à vérifier. Les pièces sont citées entre crochets.", 12, brush: "Ink2"),
        Ui.Row(8, Action(Ui.Primary("Rédiger la synthèse", () => _ = SummarizeAsync()))),
        _summary));

    private Control ChronologyTab() => Scroll(Ui.Column(12,
        Ui.Text("Les faits datés repérés dans les pièces, du plus ancien au plus récent, chacun avec sa pièce et sa page. À vérifier sur les pièces avant usage.", 12, brush: "Ink2"),
        Ui.Row(8, Action(Ui.Secondary("Actualiser", () => _ = ReadPendingPiecesAsync()))),
        _chronology));

    private Control QuestionTab() => Scroll(Ui.Column(12,
        Ui.Text("Posez une question sur le dossier : la réponse s'appuie uniquement sur les pièces, avec la pièce et la page.", 12, brush: "Ink2"),
        _question,
        Ui.Row(8, Action(Ui.Primary("Poser la question", () => _ = AskAsync()))),
        _answers));

    private Control DraftTab() => Scroll(Ui.Column(12,
        Ui.Text("Un premier jet à partir des notes du dossier et des pièces. Les informations manquantes apparaissent entre crochets [ ].", 12, brush: "Ink2"),
        Ui.Row(8, Ui.Text("Document", 13, brush: "Ink2"), _draftKind),
        _draftInstructions,
        Ui.Row(8,
            Action(Ui.Primary("Rédiger le premier jet", () => _ = DraftAsync())),
            Ui.Secondary("Copier", () => _ = CopyAsync(_draft.Text ?? ""))),
        _draftDetails,
        _draft));

    private static Control Scroll(Control content) => new ScrollViewer { Content = content, Padding = new Thickness(0, 8, 8, 0) };

    // ---- Pièces --------------------------------------------------------------------------------------

    private async Task PickPiecesAsync()
    {
        if (Current is null)
        {
            ShowProgress("Choisissez d'abord un dossier (ou créez-le dans « Mes dossiers »).");
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Ajouter des pièces au dossier",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Pièces") { Patterns = DocumentReader.SupportedExtensions.Select(e => "*" + e).ToList() },
            },
        });
        await AddPiecesAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList());
    }

    private async Task AddPiecesAsync(IReadOnlyList<string> paths)
    {
        if (Current is not { } dossier || paths.Count == 0)
        {
            return;
        }

        ShowProgress("Lecture des fichiers…");
        var read = await Task.Run(() => paths.Select(path =>
        {
            try
            {
                return (Name: Path.GetFileName(path), Path: path, Pages: DocumentReader.Read(path), Error: (string?)null);
            }
            catch (Exception ex) when (ex is NotSupportedException)
            {
                return (Name: Path.GetFileName(path), Path: path, Pages: (IReadOnlyList<PiecePage>)Array.Empty<PiecePage>(), Error: ex.Message);
            }
            catch (Exception)
            {
                return (Name: Path.GetFileName(path), Path: path, Pages: (IReadOnlyList<PiecePage>)Array.Empty<PiecePage>(), Error: "fichier illisible ou protégé par un mot de passe");
            }
        }).ToList());

        // Si la fenêtre est fermée pendant la lecture d'un scan, toutes les pièces sont quand même ajoutées :
        // les pages pas encore lues restent signalées, et « Lire le scan » les lira plus tard.
        var refused = new List<string>();
        foreach (var (name, path, pages, error) in read)
        {
            if (error is not null)
            {
                refused.Add($"{name} ({error})");
            }
            else if (Desk.FindDuplicate(dossier.Id, pages, path) is { } existing)
            {
                refused.Add($"{name} (déjà dans le dossier : « {existing.FileName} »)");
            }
            else
            {
                Desk.AddPiece(dossier.Id, name, await ReadScansAsync(path, name, pages), path);
                if (!_closing.IsCancellationRequested)
                {
                    RefreshPieces();
                }
            }
        }

        if (_closing.IsCancellationRequested)
        {
            return;
        }

        ShowProgress(refused.Count > 0 ? "Non ajoutées : " + string.Join(" ; ", refused) : "");
        RefreshPieces();
        await ReadPendingPiecesAsync();
    }

    /// <summary>
    /// Les pages de la pièce, avec ses pages scannées lues par le moteur du système quand il est disponible.
    /// Une pièce que le moteur ne sait pas ouvrir est ajoutée telle quelle.
    /// </summary>
    private async Task<IReadOnlyList<PiecePage>> ReadScansAsync(string path, string name, IReadOnlyList<PiecePage> pages)
    {
        if (!_shell.Scans.CanRead || _closing.IsCancellationRequested)
        {
            return pages;
        }

        var toRead = await Task.Run(() =>
        {
            try
            {
                return DocumentReader.ScanCandidates(path, pages);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Array.Empty<int>();
            }
        });
        return toRead.Count == 0
            ? pages
            : await ScanReading.RecognizeAsync(path, name, pages, toRead, _shell.Scans, new Progress<string>(ShowProgress), _closing.Token);
    }

    /// <summary>Lit les pages scannées d'une pièce déjà dans le dossier, puis la fait relire par l'IA.</summary>
    private async Task ReadScanOfPieceAsync(Piece piece)
    {
        if (Current is not { } dossier || piece.OriginalPath is not { } path)
        {
            return;
        }

        if (!File.Exists(path))
        {
            ShowProgress($"Fichier introuvable : « {piece.FileName} » a été déplacé ou renommé depuis son ajout.");
            return;
        }

        await RunAsync(async _ =>
        {
            var same = await Task.Run(() =>
            {
                try
                {
                    // Le nombre de pages ne sert que pour une pièce ajoutée sans empreinte.
                    return InstructionDesk.IsSameOriginal(piece, path, piece.FileHash is null ? DocumentReader.Read(path).Count : 0);
                }
                catch (Exception)
                {
                    return false;
                }
            });
            if (!same)
            {
                return $"« {piece.FileName} » a changé depuis son ajout : ce n'est plus le même document. Ajoutez-le comme nouvelle pièce s'il doit figurer au dossier.";
            }

            var before = piece.RecognizedPages().Count;
            var pages = await ReadScansAsync(path, piece.FileName, piece.Pages);
            var read = pages.Count(p => p.Recognized) - before;
            if (read == 0)
            {
                return $"Aucun texte n'a pu être lu sur « {piece.FileName} » (écriture manuscrite, copie peu lisible ?) : consultez l'original.";
            }

            Desk.ReplacePages(dossier.Id, piece.Id, pages);
            RefreshPieces();
            return read == 1 ? $"« {piece.FileName} » : une page lue sur le scan." : $"« {piece.FileName} » : {read} pages lues sur le scan.";
        });
        RefreshPieces();
        await ReadPendingPiecesAsync();
    }

    /// <summary>Fait lire par l'IA les pièces pas encore lues, l'une après l'autre.</summary>
    private async Task ReadPendingPiecesAsync()
    {
        if (Current is not { } dossier || _busy)
        {
            RefreshChronology();
            return;
        }

        var pending = Desk.Pieces(dossier.Id).Where(Desk.NeedsDigest).ToList();
        if (pending.Count == 0)
        {
            RefreshChronology();
            return;
        }

        await RunAsync(async progress =>
        {
            var failed = 0;
            foreach (var piece in pending)
            {
                if (await Desk.DigestAsync(piece.Id, _closing.Token, progress) is null)
                {
                    failed++;
                }

                RefreshPieces();
            }

            return failed == 0 ? "" : $"{failed} pièce(s) n'ont pas pu être lues par l'IA. Vérifiez qu'Ollama est ouvert et que le modèle est téléchargé (fenêtre Courrier), puis cliquez sur « Actualiser ».";
        });
        RefreshChronology();
    }

    private void RefreshPieces()
    {
        _pieces.Children.Clear();
        _pieceActions.Clear();
        if (Current is not { } dossier)
        {
            _pieces.Children.Add(Ui.Text("Aucun dossier. Créez-en un dans « Mes dossiers ».", 13, brush: "Ink3"));
            return;
        }

        var pieces = Desk.Pieces(dossier.Id);
        if (pieces.Count == 0)
        {
            _pieces.Children.Add(Ui.Text("Aucune pièce pour l'instant.", 13, brush: "Ink3"));
        }

        var scans = _shell.Scans;
        foreach (var piece in pieces.OrderBy(p => p.FileName, StringComparer.CurrentCultureIgnoreCase))
        {
            var (state, brush) = piece.LooksScanned
                ? ("Scan : texte non lu", "Warn")
                : Desk.NeedsDigest(piece) ? ("À lire par l'IA", "Amber") : ("Lue", "Run");
            var info = Ui.Column(2,
                Ui.Text(piece.FileName, 13, bold: true),
                Ui.Text($"{piece.Pages.Count} page(s) · {state}", 12, brush: brush));
            var unread = piece.UnreadPages();
            if (!piece.LooksScanned && unread.Count > 0)
            {
                info.Children.Add(Ui.Text(Capitalize(PageList.Describe(unread)) + " sans texte (scans) : non lues par l'outil", 12, brush: "Warn"));
            }

            var recognized = piece.RecognizedPages();
            if (recognized.Count > 0)
            {
                var read = recognized.Count == 1 ? "lue" : "lues";
                info.Children.Add(Ui.Text($"{Capitalize(PageList.Describe(recognized))} {read} automatiquement (scan) : relire l'original avant de citer", 12, brush: "Amber"));
            }

            if (unread.Count > 0 && scans.CanRead && piece.OriginalPath is not null && DocumentReader.MayHoldScans(piece.FileName))
            {
                var readScan = Ui.Secondary("Lire le scan", () => _ = ReadScanOfPieceAsync(piece));
                readScan.IsEnabled = !_busy;
                _pieceActions.Add(readScan);
                readScan.HorizontalAlignment = HorizontalAlignment.Left;
                readScan.Margin = new Thickness(0, 4, 0, 0);
                info.Children.Add(readScan);
            }

            var remove = new Button { Content = "✕", Classes = { "flat" }, Foreground = Ui.Brush("Ink3"), VerticalAlignment = VerticalAlignment.Top };
            ToolTip.SetTip(remove, "Retirer la pièce de l'outil (le fichier d'origine n'est pas touché)");
            remove.Click += (_, _) =>
            {
                Desk.RemovePiece(dossier.Id, piece.Id);
                RefreshPieces();
                RefreshChronology();
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            Grid.SetColumn(remove, 2);
            row.Children.Add(info);
            if (piece.OriginalPath is not null)
            {
                var open = new Button { Content = "Ouvrir", Classes = { "flat" }, Foreground = Ui.Brush("Ink2"), VerticalAlignment = VerticalAlignment.Top };
                ToolTip.SetTip(open, "Ouvrir le fichier d'origine");
                open.Click += (_, _) => _ = OpenPieceAsync(piece, page: null);
                Grid.SetColumn(open, 1);
                row.Children.Add(open);
            }

            row.Children.Add(remove);
            _pieces.Children.Add(row);
        }

        if (scans.Notice is { } notice && pieces.Any(p => p.UnreadPages().Count > 0 || p.RecognizedPages().Count > 0))
        {
            _pieces.Children.Add(Ui.Text("Lecture des scans : " + notice, 12, brush: "Warn"));
        }
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // ---- Actions -------------------------------------------------------------------------------------

    private async Task SummarizeAsync()
    {
        if (Current is not { } dossier)
        {
            return;
        }

        await RunAsync(async progress =>
        {
            var result = await Desk.SummarizeAsync(dossier.Id, _closing.Token, progress);
            ShowResult(_summary, result);
            RefreshPieces();
            RefreshChronology();
            return result.IsError ? result.Text : "";
        });
    }

    private async Task AskAsync()
    {
        if (Current is not { } dossier || string.IsNullOrWhiteSpace(_question.Text) || _busy)
        {
            return;
        }

        var question = _question.Text.Trim();
        await RunAsync(async progress =>
        {
            progress.Report("Recherche dans les pièces et rédaction de la réponse…");
            var result = await Desk.AskAsync(dossier.Id, question, _closing.Token);
            if (!result.IsError)
            {
                _question.Text = "";
            }

            RefreshAnswers(result.IsError ? result : null);
            return result.IsError ? result.Text : "";
        });
    }

    private async Task DraftAsync()
    {
        if (Current is not { } dossier)
        {
            return;
        }

        var kind = DraftKinds[Math.Max(0, _draftKind.SelectedIndex)].Kind;
        var instructions = _draftInstructions.Text ?? "";
        await RunAsync(async progress =>
        {
            progress.Report("Rédaction du premier jet… (cela peut prendre une ou deux minutes)");
            var result = await Desk.DraftAsync(dossier.Id, kind, instructions, _closing.Token);
            if (!result.IsError)
            {
                _draft.Text = result.Text;
                _draftDetails.Content = Details(result);
            }

            return result.IsError ? result.Text : "";
        });
    }

    /// <summary>Une action à la fois ; les boutons sont désactivés pendant que l'IA travaille.</summary>
    private async Task RunAsync(Func<IProgress<string>, Task<string>> work)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        foreach (var button in _actions.Concat(_pieceActions))
        {
            button.IsEnabled = false;
        }

        try
        {
            var message = await work(new Progress<string>(ShowProgress));
            ShowProgress(message);
        }
        catch (OperationCanceledException)
        {
            // Fenêtre fermée pendant le travail.
        }
        finally
        {
            _busy = false;
            foreach (var button in _actions.Concat(_pieceActions))
            {
                button.IsEnabled = true;
            }
        }
    }

    private void ShowProgress(string text)
    {
        _progress.Text = text;
        _progress.Margin = text.Length > 0 ? new Thickness(0, 0, 0, 10) : new Thickness(0);
    }

    // ---- Affichage des résultats ---------------------------------------------------------------------

    private void RefreshAll()
    {
        RefreshPieces();
        RefreshChronology();
        RefreshAnswers();
        var summary = Current is { } dossier ? Desk.Results(dossier.Id).FirstOrDefault(r => r.Title == "Synthèse du dossier") : null;
        if (summary is null)
        {
            _summary.Content = null;
        }
        else
        {
            ShowResult(_summary, summary);
        }

        _draft.Text = "";
        _draftDetails.Content = null;
        ShowProgress("");
        _ = ReadPendingPiecesAsync();
    }

    private void RefreshChronology()
    {
        if (Current is not { } dossier)
        {
            _chronology.Content = null;
            return;
        }

        var events = Desk.Chronology(dossier.Id);
        if (events.Count == 0)
        {
            _chronology.Content = Ui.Text("Aucun fait daté pour l'instant. Ajoutez des pièces : elles sont lues automatiquement.", 13, brush: "Ink3");
            return;
        }

        var list = Ui.Column(6);
        foreach (var line in Chronology.ToText(events).Split('\n'))
        {
            var block = new SelectableTextBlock { Text = line, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            if (line.Contains("⚠ à vérifier", StringComparison.Ordinal))
            {
                block.Foreground = Ui.Brush("Warn");
            }

            list.Children.Add(block);
        }

        list.Children.Add(Ui.Secondary("Copier la chronologie", () => _ = CopyAsync(Chronology.ToText(events))));
        _chronology.Content = list;
    }

    private void RefreshAnswers(InstructionResult? error = null)
    {
        _answers.Children.Clear();
        if (error is not null)
        {
            _answers.Children.Add(Ui.Text(error.Text, 13, brush: "Warn"));
        }

        if (Current is not { } dossier)
        {
            return;
        }

        foreach (var result in Desk.Results(dossier.Id).Where(r => r.Title.StartsWith("Question : ", StringComparison.Ordinal)).Take(20))
        {
            var block = Ui.Column(4,
                Ui.Text(result.Title["Question : ".Length..], 13, bold: true),
                new SelectableTextBlock { Text = result.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                Details(result),
                Ui.Text(result.At.ToLocalTime().ToString("dd/MM/yyyy HH:mm", Format.French), 11, brush: "Ink3"));
            _answers.Children.Add(new Border
            {
                Background = Ui.Brush("Paper"),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10),
                Child = block,
            });
        }
    }

    private void ShowResult(ContentControl target, InstructionResult result)
    {
        if (result.IsError)
        {
            target.Content = Ui.Text(result.Text, 13, brush: "Warn");
            return;
        }

        target.Content = Ui.Column(8,
            new SelectableTextBlock { Text = result.Text, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
            Details(result),
            Ui.Row(8,
                Ui.Secondary("Copier", () => _ = CopyAsync(result.Text)),
                Ui.Text("Rédigé le " + result.At.ToLocalTime().ToString("dd/MM/yyyy à HH:mm", Format.French) + " · à relire", 11, brush: "Ink3")));
    }

    /// <summary>
    /// Ce qui accompagne un résultat : les avertissements (pages non lues, pièces écartées, citations à vérifier)
    /// et les passages des pièces réellement transmis à l'IA, chacun avec sa pièce, sa page et un bouton pour l'ouvrir.
    /// </summary>
    private Control Details(InstructionResult result)
    {
        var panel = Ui.Column(6);
        foreach (var warning in result.Warnings ?? Array.Empty<string>())
        {
            panel.Children.Add(Ui.Text("⚠ " + warning, 12, brush: "Warn"));
        }

        var sources = result.Sources ?? Array.Empty<ResultSource>();
        if (sources.Count > 0)
        {
            var list = Ui.Column(10);
            var pieces = Current is { } dossier ? Desk.Pieces(dossier.Id) : Array.Empty<Piece>();
            foreach (var source in sources)
            {
                var title = Ui.Row(8, Ui.Text($"{source.FileName}, p. {source.Page}", 12, bold: true));
                if (source.Recognized)
                {
                    title.Children.Add(Ui.Text("lue automatiquement (scan)", 12, brush: "Amber"));
                }

                if (pieces.FirstOrDefault(p => p.Id == source.PieceId) is { OriginalPath: not null } piece)
                {
                    title.Children.Add(Ui.Secondary("Ouvrir la pièce", () => _ = OpenPieceAsync(piece, source.Page)));
                }

                list.Children.Add(Ui.Column(4, title, new SelectableTextBlock { Text = source.Text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Ui.Brush("Ink2") }));
            }

            panel.Children.Add(new Expander
            {
                Header = sources.Count == 1 ? "Le passage transmis à l'IA" : $"Les {sources.Count} passages transmis à l'IA",
                Content = list,
                HorizontalAlignment = HorizontalAlignment.Stretch,
            });
        }

        return panel;
    }

    /// <summary>Ouvre le fichier d'origine avec l'application habituelle (lecteur PDF, Word, messagerie).</summary>
    private async Task OpenPieceAsync(Piece piece, int? page)
    {
        if (piece.OriginalPath is not { } path || !File.Exists(path))
        {
            ShowProgress($"Fichier introuvable : « {piece.FileName} » a été déplacé ou renommé depuis son ajout.");
            return;
        }

        var opened = await Launcher.LaunchFileInfoAsync(new FileInfo(path));
        ShowProgress(!opened ? $"Impossible d'ouvrir « {piece.FileName} »."
            : page is { } p ? $"« {piece.FileName} » est ouverte : le passage est à la page {p}."
            : "");
    }

    private async Task CopyAsync(string text)
    {
        if (Clipboard is { } clipboard && text.Length > 0)
        {
            await clipboard.SetTextAsync(text);
            ShowProgress("Copié.");
        }
    }
}
