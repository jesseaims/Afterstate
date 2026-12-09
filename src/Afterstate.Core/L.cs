using System.Globalization;
using System.Text.Json;

namespace Afterstate.Core;

/// <summary>
/// Testi dell'interfaccia. Nel codice si scrive l'italiano, che fa anche da chiave; l'inglese sta in English.json.
/// I dati salvati (nomi, note, percorsi, identificatori) non passano mai da qui dopo essere stati scritti.
/// </summary>
public static class L
{
    public const string Italian = "it", English = "en";
    private static readonly Lazy<Dictionary<string, string>> Catalog = new(Load);
    private static volatile string _language = Italian;

    /// <summary>Lingua in uso. Un valore sconosciuto vale come italiano, la lingua di chi usava l'app prima che si potesse scegliere.</summary>
    public static string Language { get => _language; set => _language = value == English ? English : Italian; }

    /// <summary>Lingua di Windows, usata solo al primissimo avvio.</summary>
    public static string System => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == Italian ? Italian : English;

    public static IReadOnlyDictionary<string, string> Entries => Catalog.Value;

    public static string T(string text) => _language == English && Catalog.Value.TryGetValue(text, out var en) ? en : text;

    /// <summary>Come <see cref="T"/> per i testi con valori: la chiave è «Monitora «{0}»», quindi la traduzione può spostarli.</summary>
    public static string F(FormattableString text) => string.Format(CultureInfo.CurrentCulture, T(text.Format), text.GetArguments());

    private static Dictionary<string, string> Load()
    {
        using var s = typeof(L).Assembly.GetManifestResourceStream("English.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(s)!;
    }
}
