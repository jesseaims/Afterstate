using System.Globalization;
using System.Text.Json.Nodes;

namespace Afterstate.Core;

public enum ParamKind { Text, File, Folder, Integer, Percent, Toggle, OptionalToggle, Choice, Monitor, DisplayMode, RenderDevice, CaptureDevice, Process }

public sealed record ParamChoice(string Value, string Label);

/// <summary>Descrive un parametro: serve sia a validarlo sia a generare il campo nell'editor.</summary>
public sealed record ParamSpec(string Key, string Label, ParamKind Kind)
{
    public bool Required { get; init; }
    /// <summary>Vero se identifica il dispositivo/bersaglio e non il valore (resta fisso nel ripristino esplicito).</summary>
    public bool IsTarget { get; init; }
    public JsonNode? Default { get; init; }
    public int Min { get; init; } = int.MinValue;
    public int Max { get; init; } = int.MaxValue;
    public string Help { get; init; } = "";
    public IReadOnlyList<ParamChoice> Choices { get; init; } = [];
}

public sealed record ActionSummary(string Device, string Value);

/// <summary>Contesto passato alle azioni: profilo, processi che l'hanno attivato e servizi comuni.</summary>
public sealed class ActionContext
{
    public required Profile Profile { get; init; }
    public required ActionItem Action { get; init; }
    public IReadOnlyList<ProcessInfo> Triggers { get; init; } = [];
    /// <summary>Vero durante la cattura preventiva e l'anteprima: non bisogna attendere né causare effetti.</summary>
    public bool Probe { get; init; }
    /// <summary>Valore originale già catturato per una risorsa, se un profilo la sta usando.</summary>
    public required Func<ResourceKey, JsonNode?> Baseline { get; init; }
    public required LaunchedProcesses Launched { get; init; }
}

/// <summary>Azione registrata nel catalogo. Un nuovo tipo implementa ISettingHandler oppure ICommandHandler.</summary>
public interface IActionHandler
{
    string Type { get; }
    string Category { get; }
    string Title { get; }
    string Help { get; }
    /// <summary>Vero se può avviare/chiudere programmi: i profili importati vanno esaminati prima.</summary>
    bool RequiresReview { get; }
    bool Experimental { get; }
    IReadOnlyList<ParamSpec> Specs { get; }
    IEnumerable<string> ValidateExtra(JsonObject p);
    ActionSummary Describe(JsonObject p);
    /// <summary>Nome breve per le righe compatte.</summary>
    string ShortTitle => Title;
    /// <summary>Vero solo per le impostazioni native di Windows su schermo, audio e puntatore: le uniche ammesse da «Solo impostazioni di Windows».</summary>
    bool WindowsNative => false;
    /// <summary>Perché l'azione non è un'impostazione nativa, per spiegarlo nell'editor.</summary>
    string NotNativeReason => Experimental ? L.T("usa un'integrazione sperimentale") : L.T("avvia, apre o chiude altri programmi");
    /// <summary>Risorse che l'azione può cambiare, senza attendere dispositivi o app. Serve a mostrare i conflitti tra profili.</summary>
    IEnumerable<string> Touches(JsonObject p, Profile profile) => [];
}

/// <summary>Identifica una risorsa concreta, es. display.mode di un monitor specifico.</summary>
public readonly record struct ResourceKey(string Kind, string Id)
{
    public override string ToString() => $"{Kind}:{Id}";
}

public sealed record ResourceTarget(ResourceKey Key, JsonNode Value);

/// <summary>Impostazione reversibile: traduce i parametri in valori su risorse concrete.</summary>
public interface ISettingHandler : IActionHandler
{
    Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct);
}

/// <summary>Azione una tantum (programmi, notifiche, attese). Restituisce il messaggio da registrare.</summary>
public interface ICommandHandler : IActionHandler
{
    Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct);
}

/// <summary>Legge e scrive un tipo di risorsa. Non conosce profili né priorità.</summary>
public interface IResourceAdapter
{
    string Kind { get; }
    /// <summary>Ordine di ripristino: prima la risoluzione, poi ciò che ne dipende (scala).</summary>
    int RestoreOrder => 100;
    Task<JsonNode> ReadAsync(string id, CancellationToken ct);
    Task ApplyAsync(string id, JsonNode value, CancellationToken ct);
    /// <summary>
    /// Lettura leggera e ripetuta mentre un profilo è attivo, solo per i dispositivi che perdono da soli il valore.
    /// Null = niente da controllare, oppure il dispositivo adesso non risponde.
    /// </summary>
    JsonNode? Probe(string id) => null;
    bool AreEqual(JsonNode a, JsonNode b) => JsonNode.DeepEquals(a, b);
    string Format(JsonNode value);
    string DescribeResource(string id);
    /// <summary>Risorse che Windows può alterare quando questa cambia.</summary>
    IEnumerable<ResourceKey> Dependents(string id) => [];
}

public interface IConditionEvaluator
{
    bool Evaluate(ActionCondition c);
}

/// <summary>Il dispositivo non c'è adesso: il ripristino verrà ritentato.</summary>
public sealed class ResourceUnavailableException(string message) : Exception(message);

/// <summary>Errore atteso, con un messaggio già pronto per l'utente.</summary>
public sealed class ActionException(string message) : Exception(message);

public static class ParamExtensions
{
    public static string Str(this JsonObject p, string key, string fallback = "") =>
        p[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : fallback;

    public static int Int(this JsonObject p, string key, int fallback = 0)
    {
        if (p[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<int>(out var i)) return i;
        return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)Math.Round(d) : fallback;
    }

    public static int? OptInt(this JsonObject p, string key) => p.Str(key) == "" ? null : p.Int(key);

    public static bool? OptBool(this JsonObject p, string key) =>
        p[key] is not JsonValue v ? null : v.TryGetValue<bool>(out var b) ? b : bool.TryParse(v.ToString(), out b) ? b : null;

    public static bool Bool(this JsonObject p, string key, bool fallback = false) => p.OptBool(key) ?? fallback;

    public static JsonObject Copy(this JsonObject o) => (JsonObject)o.DeepClone();
}

public sealed class ActionRegistry
{
    private readonly Dictionary<string, IActionHandler> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IResourceAdapter> _adapters = new(StringComparer.Ordinal);

    public IReadOnlyCollection<IActionHandler> Handlers => _handlers.Values;

    public ActionRegistry Add(IActionHandler h) { _handlers.Add(h.Type, h); return this; }
    public ActionRegistry Add(IResourceAdapter a) { _adapters.Add(a.Kind, a); return this; }

    public IActionHandler? Find(string type) => _handlers.GetValueOrDefault(type);

    public bool HasAdapter(string kind) => _adapters.ContainsKey(kind);

    public IResourceAdapter Adapter(string kind) =>
        _adapters.GetValueOrDefault(kind) ?? throw new ActionException(L.F($"Tipo di risorsa non supportato: {kind}"));

    public string Title(ActionItem a) => Find(a.Type)?.Title ?? a.Type;

    public bool RequiresReview(Profile p) => p.AllActions().Any(a => Find(a.Type)?.RequiresReview ?? true);

    /// <summary>
    /// Motivo per cui il profilo non può eseguire l'azione, oppure null. È un elenco di ammessi: un tipo nuovo
    /// o sconosciuto resta escluso finché non si dichiara nativo.
    /// </summary>
    public string? Blocked(Profile p, ActionItem a)
    {
        if (!p.WindowsOnly) return null;
        var h = Find(a.Type);
        return h is { WindowsNative: true, Experimental: false } and ISettingHandler ? null : BlockedText(h);
    }

    public static string BlockedText(IActionHandler? h) => L.F($"Non disponibile con «Solo impostazioni di Windows»: {h?.NotNativeReason ?? L.T("tipo di azione sconosciuto")}");

    public sealed record Conflict(Profile Other, int Priority, bool OtherWins);

    /// <summary>Altri profili abilitati che possono agire sulla stessa risorsa, dal più forte.</summary>
    public List<Conflict> Conflicts(IReadOnlyList<Profile> all, Profile p, ActionItem a)
    {
        if (!a.Enabled || Blocked(p, a) is not null || Find(a.Type) is not { } h) return [];
        var mine = h.Touches(a.Params, p).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (mine.Count == 0) return [];
        int priority = a.Priority ?? p.Priority, order = IndexOf(p.Id);
        var found = new List<Conflict>();
        foreach (var o in all)
        {
            if (o.Id == p.Id || !o.Enabled || o.NeedsReview) continue;
            var rivals = o.AllActions().Where(x => x.Enabled && Blocked(o, x) is null && Find(x.Type) is { } t && t.Touches(x.Params, o).Any(mine.Contains)).ToList();
            if (rivals.Count == 0) continue;
            int theirs = rivals.Max(x => x.Priority ?? o.Priority);
            found.Add(new(o, theirs, theirs > priority || (theirs == priority && IndexOf(o.Id) < order)));
        }
        return [.. found.OrderByDescending(c => c.Priority).ThenBy(c => IndexOf(c.Other.Id))];

        int IndexOf(Guid id) { for (int i = 0; i < all.Count; i++) if (all[i].Id == id) return i; return int.MaxValue; }
    }

    public IReadOnlyList<string> Validate(ActionItem a)
    {
        var h = Find(a.Type);
        if (h is null) return [L.F($"Tipo di azione sconosciuto: «{a.Type}»")];
        var errors = new List<string>();
        if (a.Priority is < 0 or > 100) errors.Add(L.T("La priorità deve essere tra 0 e 100"));
        if (a.DelayMs is < 0 or > 600_000) errors.Add(L.T("Il ritardo deve essere tra 0 e 600 secondi"));
        errors.AddRange(ValidateParams(h, a.Params));
        if (h is ISettingHandler && a.Restore == RestoreMode.Explicit)
        {
            if (a.RestoreParams is null) errors.Add(L.T("Manca il valore da applicare all'uscita"));
            else errors.AddRange(ValidateParams(h, MergeRestore(h, a)).Select(e => L.T("All'uscita: ") + e));
        }
        return errors;
    }

    /// <summary>Parametri per il ripristino esplicito: stesso dispositivo, valori alternativi.</summary>
    public static JsonObject MergeRestore(IActionHandler h, ActionItem a)
    {
        var merged = a.RestoreParams?.Copy() ?? [];
        foreach (var s in h.Specs.Where(s => s.IsTarget)) merged[s.Key] = a.Params[s.Key]?.DeepClone();
        return merged;
    }

    private static List<string> ValidateParams(IActionHandler h, JsonObject p)
    {
        var errors = new List<string>();
        foreach (var s in h.Specs)
        {
            var node = p[s.Key];
            if (node is null || (node is JsonValue v && v.ToString().Length == 0))
            {
                if (s.Required) errors.Add(L.F($"«{s.Label}» è obbligatorio"));
                continue;
            }
            if (node is not JsonValue value) { errors.Add(L.F($"«{s.Label}» ha un formato non valido")); continue; }
            switch (s.Kind)
            {
                case ParamKind.Integer or ParamKind.Percent:
                    int min = s.Kind == ParamKind.Percent ? 0 : s.Min, max = s.Kind == ParamKind.Percent ? 100 : s.Max;
                    if (!double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || d != Math.Floor(d) || d < min || d > max)
                        errors.Add(L.F($"«{s.Label}» deve essere un numero intero tra {min} e {max}"));
                    break;
                case ParamKind.Toggle or ParamKind.OptionalToggle:
                    if (p.OptBool(s.Key) is null) errors.Add(L.F($"«{s.Label}» deve essere vero o falso"));
                    break;
                case ParamKind.Choice:
                    if (s.Choices.All(c => c.Value != value.ToString())) errors.Add(L.F($"«{s.Label}»: valore «{value}» non previsto"));
                    break;
                default:
                    if (value.ToString().Length > 4096) errors.Add(L.F($"«{s.Label}» è troppo lungo"));
                    break;
            }
        }
        if (errors.Count == 0) errors.AddRange(h.ValidateExtra(p));
        return errors;
    }

    public IReadOnlyList<string> Validate(Profile p)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Name)) errors.Add(L.T("Il profilo non ha un nome"));
        if (p.Matchers.Count == 0) errors.Add(L.T("Nessuna applicazione associata"));
        foreach (var m in p.Matchers)
        {
            if (string.IsNullOrWhiteSpace(m.Value)) errors.Add(L.T("Un'applicazione associata è vuota"));
            else if (m.Kind == MatchKind.FullPath && !Path.IsPathFullyQualified(m.Value)) errors.Add(L.F($"Percorso non completo: {m.Value}"));
            else if (m.Kind == MatchKind.Name && m.Value.IndexOfAny(['\\', '/', '*', '?']) >= 0) errors.Add(L.F($"Nome di processo non valido: {m.Value}"));
        }
        foreach (var e in Enum.GetValues<ProfileEvent>())
        {
            int i = 0;
            foreach (var a in p.ActionsFor(e))
            {
                i++;
                if (Blocked(p, a) is not null) continue; // non verrà eseguita
                errors.AddRange(Validate(a).Select(x => L.F($"{EventName(e)}, azione {i} ({Title(a)}): {x}")));
            }
        }
        return errors;
    }

    /// <summary>
    /// Parametri da mostrare a chi approva un'azione importata, uno per riga. Gli a capo e i caratteri invisibili
    /// diventano visibili: un valore non può fingersi un'altra voce né nascondere una parte di sé.
    /// </summary>
    public IEnumerable<string> ReviewLines(ActionItem a)
    {
        var specs = Find(a.Type)?.Specs ?? [];
        foreach (var (key, value) in a.Params)
        {
            if (value?.ToString() is not { Length: > 0 } text) continue;
            text = text switch { "true" => L.T("Sì"), "false" => "No", _ => text };
            var plain = string.Concat(text.ReplaceLineEndings("⏎").Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '□' : c));
            yield return $"{specs.FirstOrDefault(s => s.Key == key)?.Label ?? key}: {plain}";
        }
    }

    public static string EventName(ProfileEvent e) => e switch
    {
        ProfileEvent.Start => L.T("All'avvio"),
        ProfileEvent.Exit => L.T("Alla chiusura"),
        ProfileEvent.Focus => L.T("Entrata in primo piano"),
        _ => L.T("Uscita dal primo piano"),
    };
}

/// <summary>Programmi avviati da Afterstate, per poter chiudere solo quelli.</summary>
public sealed class LaunchedProcesses
{
    public sealed record Item(Guid ProfileId, int Pid, long StartTime, string Path);

    private readonly object _gate = new();
    private readonly List<Item> _items = [];
    public event Action? Changed;

    public void Add(Item item)
    {
        lock (_gate)
        {
            _items.Add(item);
            if (_items.Count > 100) _items.RemoveAt(0);
        }
        Changed?.Invoke();
    }

    public void Remove(Item item)
    {
        lock (_gate) _items.Remove(item);
        Changed?.Invoke();
    }

    public List<Item> Snapshot() { lock (_gate) return [.. _items]; }
    internal void Load(IEnumerable<Item> items) { lock (_gate) { _items.Clear(); _items.AddRange(items); } }
}
