using Cabinet.Core;

namespace Cabinet.Platform;

/// <summary>Aucun moteur de lecture des scans sur ce poste : les pièces sont ajoutées sans lire leurs scans.</summary>
public sealed class UnavailableScanReader(string notice) : IScanReader
{
    public bool CanRead => false;

    public string? Notice => notice;

    public Task<string> ReadPageAsync(string path, int pageNumber, CancellationToken cancellationToken)
        => throw new NotSupportedException(notice);
}
