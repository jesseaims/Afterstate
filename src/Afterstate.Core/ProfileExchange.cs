using System.Text.Json;

namespace Afterstate.Core;

public sealed class ImportException(string message) : Exception(message);

public sealed record ImportResult(List<Profile> Profiles, List<string> Warnings);

/// <summary>Importazione ed esportazione. Ciò che arriva da fuori non è mai attivo né considerato già esaminato.</summary>
public sealed class ProfileExchange(ActionRegistry registry)
{
    // Resta quello del vecchio nome dell'app (JConfiguration): così i file già esportati si importano ancora.
    public const string FormatId = "jconfiguration-profiles";
    public const int CurrentVersion = 1;
    public const long MaxBytes = 2 * 1024 * 1024;

    private sealed class Envelope
    {
        public string Format { get; set; } = "";
        public int Version { get; set; }
        public List<Profile> Profiles { get; set; } = [];
    }

    public static string Export(IEnumerable<Profile> profiles) =>
        JsonSerializer.Serialize(new Envelope { Format = FormatId, Version = CurrentVersion, Profiles = [.. profiles] }, Json.Options);

    public ImportResult ImportFile(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new ImportException(L.T("Il file supera 2 MB: non sembra un'esportazione di Afterstate."));
        return Import(File.ReadAllText(path));
    }

    public ImportResult Import(string json)
    {
        Envelope env;
        try { env = JsonSerializer.Deserialize<Envelope>(json, Json.Options) ?? throw new ImportException(L.T("Il file è vuoto.")); }
        catch (JsonException ex) { throw new ImportException(L.F($"Il file non è una configurazione valida (riga {ex.LineNumber + 1}).")); }
        catch (ArgumentException) { throw new ImportException(L.T("Il file non è valido: un'azione ripete più volte lo stesso parametro.")); }
        if (env.Format != FormatId) throw new ImportException(L.T("Il file non è un'esportazione di Afterstate."));
        if (env.Version is < 1 or > CurrentVersion) throw new ImportException(L.F($"Versione {env.Version} non supportata: aggiorna Afterstate."));
        env.Profiles = [.. (env.Profiles ?? []).Where(p => p is not null)];
        if (env.Profiles.Count == 0) throw new ImportException(L.T("Il file non contiene profili."));
        if (env.Profiles.Count > 200) throw new ImportException(L.T("Troppi profili in un solo file."));

        var warnings = new List<string>();
        foreach (var p in env.Profiles)
        {
            Normalize(p);
            var unknown = p.AllActions().Where(a => registry.Find(a.Type) is null).Select(a => a.Type).Distinct().ToList();
            if (unknown.Count > 0) throw new ImportException(L.F($"«{p.Name}» usa azioni non supportate: {string.Join(", ", unknown)}."));
            p.Id = Guid.NewGuid();
            foreach (var a in p.AllActions()) a.Id = Guid.NewGuid();
            p.Enabled = p.MonitorAtLogin = false;
            p.IconPath = "";
            p.NeedsReview = registry.RequiresReview(p);
            warnings.AddRange(registry.Validate(p).Select(e => $"{p.Name}: {e}"));
        }
        return new ImportResult(env.Profiles, warnings);
    }

    public static Profile Duplicate(Profile source, string name)
    {
        var copy = Json.Clone(source);
        copy.Id = Guid.NewGuid();
        copy.Name = name;
        copy.Enabled = copy.MonitorAtLogin = false;
        foreach (var a in copy.AllActions()) a.Id = Guid.NewGuid();
        return copy;
    }

    /// <summary>Un JSON valido può contenere null espliciti o numeri fuori scala: li riporta a valori sicuri.</summary>
    public static void Normalize(Profile p)
    {
        p.Name = string.IsNullOrWhiteSpace(p.Name) ? L.T("Profilo senza nome") : p.Name.Trim();
        if (p.Name.Length > 100) p.Name = p.Name[..100];
        p.Notes ??= "";
        p.IconPath ??= "";
        if (!ProfileLogo.IsValid(p.Logo)) p.Logo = "";
        p.Priority = Math.Clamp(p.Priority, 0, 100);
        p.ExitGraceMs = Math.Clamp(p.ExitGraceMs, 0, 60_000);
        p.Matchers = [.. (p.Matchers ?? []).Where(m => m is not null)];
        foreach (var m in p.Matchers) { m.Value = (m.Value ?? "").Trim(); m.ChildName = (m.ChildName ?? "").Trim(); }
        p.OnStart = Fix(p.OnStart); p.OnExit = Fix(p.OnExit); p.OnFocus = Fix(p.OnFocus); p.OnBlur = Fix(p.OnBlur);

        static List<ActionItem> Fix(List<ActionItem>? list)
        {
            var result = (list ?? []).Where(a => a is not null).Take(200).ToList();
            foreach (var a in result)
            {
                a.Type ??= "";
                if (a.Priority is { } n) a.Priority = Math.Clamp(n, 0, 100);
                a.Params ??= [];
                a.Conditions = [.. (a.Conditions ?? []).Where(c => c is not null)];
                foreach (var c in a.Conditions) { c.Target ??= ""; c.Label ??= ""; }
            }
            return result;
        }
    }
}
