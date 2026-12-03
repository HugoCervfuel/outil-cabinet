using Avalonia;
using Cabinet.Core;

namespace Cabinet.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Vérification de l'application publiée (intégration continue) : OutilCabinet --lire-scan <fichier> <résultat.txt>
        if (args is ["--lire-scan", var scan, var output])
        {
            return ReadScan(scan, output);
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    /// <summary>Lit la première page d'un scan avec le moteur du système et écrit le texte lu (code 0 si du texte a été lu).</summary>
    private static int ReadScan(string scan, string output)
    {
        IScanReader reader = AppServices.CreateScanReader();
        if (!reader.CanRead)
        {
            File.WriteAllText(output, reader.Notice ?? "Lecture des scans indisponible.");
            return 2;
        }

        try
        {
            var text = Task.Run(() => reader.ReadPageAsync(scan, 1, CancellationToken.None)).GetAwaiter().GetResult();
            File.WriteAllText(output, (reader.Notice is { } notice ? notice + "\n\n" : "") + text);
            return text.Trim().Length > 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            File.WriteAllText(output, ex.ToString());
            return 3;
        }
    }
}
