namespace Afterstate.Core;

/// <summary>Spiega gli errori di file più comuni nella lingua scelta: quelli di .NET sono solo in inglese e parlano al programmatore.</summary>
public static class Errors
{
    public static string Text(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => L.T("Il file o la cartella non esiste più."),
        UnauthorizedAccessException => L.T("Accesso negato: controlla che il file non sia di sola lettura e che la cartella sia tua."),
        IOException => (ex.HResult & 0xFFFF) switch
        {
            32 or 33 => L.T("Il file è in uso da un altro programma."),
            39 or 112 => L.T("Il disco è pieno."),
            _ => ex.Message,
        },
        _ => ex.Message,
    };
}
