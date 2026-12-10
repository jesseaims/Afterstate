using System.Text.Json;
using System.Text.Json.Nodes;

namespace Afterstate.Core;

/// <summary>Richiesta di un profilo su una risorsa. Resta valida finché l'evento che l'ha creata non termina.</summary>
public sealed class Claim
{
    public Guid ProfileId { get; set; }
    public string ProfileName { get; set; } = "";
    public Guid SequenceId { get; set; }
    public ProfileEvent Event { get; set; }
    public bool IsTest { get; set; }
    public int Priority { get; set; }
    /// <summary>Priorità scelta per la singola azione: non segue quella del profilo.</summary>
    public bool OwnPriority { get; set; }
    public int Order { get; set; }
    public long Number { get; set; }
    public JsonNode Value { get; set; } = null!;
    public RestoreMode Restore { get; set; }
    public JsonNode? ExplicitValue { get; set; }
}

public sealed record ClaimOutcome(bool Winning, string WinnerName, string Value);

public sealed record ResourceStatus(string Kind, string Description, string Value, string Original, string Winner, IReadOnlyList<string> Waiting, bool PendingRestore, string? Error);

/// <summary>
/// Unico punto che modifica le impostazioni di Windows. Per ogni risorsa conserva il valore originale
/// e le richieste attive, applica quella vincente e ripristina quando non ne resta nessuna.
/// Tutte le modifiche passano da un solo lock e vengono annotate su disco prima di essere eseguite.
/// </summary>
public sealed class ResourceArbiter
{
    private sealed class Entry
    {
        public string Kind { get; set; } = "";
        public string Id { get; set; } = "";
        public JsonNode Original { get; set; } = null!;
        /// <summary>Valori che Afterstate può aver lasciato sulla risorsa: distinguono le nostre modifiche da quelle dell'utente.</summary>
        public List<JsonNode> Written { get; set; } = [];
        public List<Claim> Claims { get; set; } = [];
        public bool PendingRestore { get; set; }
        public JsonNode? RestoreTarget { get; set; }

        [System.Text.Json.Serialization.JsonIgnore] public JsonNode? Current { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public string? Error { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public bool Lost { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public ResourceKey Key => new(Kind, Id);
        [System.Text.Json.Serialization.JsonIgnore] public Claim? Winner => Best(Claims);
    }

    private sealed class JournalFile
    {
        public int Version { get; set; } = 1;
        public List<Entry> Entries { get; set; } = [];
        public List<LaunchedProcesses.Item> Launched { get; set; } = [];
    }

    private readonly ActionRegistry _registry;
    private readonly ActivityLog _log;
    private readonly string? _journalPath;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<ResourceKey, Entry> _entries = [];
    private readonly object _viewGate = new();
    private IReadOnlyList<ResourceStatus> _view = [];
    private Dictionary<ResourceKey, JsonNode> _baselines = [];
    private long _counter;

    public LaunchedProcesses Launched { get; } = new();
    public event Action? Changed;

    public ResourceArbiter(ActionRegistry registry, ActivityLog log, string? journalPath)
    {
        _registry = registry;
        _log = log;
        _journalPath = journalPath;
        LoadJournal();
        Launched.Changed += () => _ = WithLock(() => { TrySaveJournal(); return Task.FromResult(0); });
    }

    // ---- Ordinamento ---------------------------------------------------------------

    /// <summary>Prova manuale, poi priorità, poi posizione nell'elenco, poi id; nello stesso profilo vince il primo piano, poi l'azione più recente.</summary>
    private static Claim? Best(IEnumerable<Claim> claims) => claims
        .OrderByDescending(c => c.IsTest)
        .ThenByDescending(c => c.Priority)
        .ThenBy(c => c.Order)
        .ThenBy(c => c.ProfileId)
        .ThenByDescending(c => c.Event == ProfileEvent.Focus)
        .ThenByDescending(c => c.Number)
        .FirstOrDefault();

    // ---- Lettura dello stato -------------------------------------------------------

    public IReadOnlyList<ResourceStatus> Status { get { lock (_viewGate) return _view; } }
    public bool HasPending => Status.Any(s => s.PendingRestore || s.Error is not null);
    public JsonNode? Baseline(ResourceKey key) { lock (_viewGate) return _baselines.GetValueOrDefault(key)?.DeepClone(); }

    /// <summary>Profilo che oggi controlla la risorsa e sua priorità, per l'anteprima dei conflitti.</summary>
    public async Task<(string Name, int Priority)?> OwnerAsync(ResourceKey key) => await WithLock(() =>
        Task.FromResult(_entries.GetValueOrDefault(key)?.Winner is { } w ? (w.ProfileName, w.Priority) : ((string, int)?)null));

    // ---- Operazioni ----------------------------------------------------------------

    /// <summary>Legge i valori originali di tutte le risorse di una sequenza prima che la prima azione ne alteri altre.</summary>
    public Task<Dictionary<ResourceKey, JsonNode>> CaptureAsync(IEnumerable<ResourceKey> keys) => WithLock(async () =>
    {
        var result = new Dictionary<ResourceKey, JsonNode>();
        foreach (var key in keys.Distinct())
        {
            if (_entries.ContainsKey(key)) continue;
            try { result[key] = await _registry.Adapter(key.Kind).ReadAsync(key.Id, CancellationToken.None); }
            catch (Exception ex) { _log.Info(L.T("Cattura"), $"{key.Kind}: {Errors.Text(ex)}"); }
        }
        return result;
    });

    public Task<ClaimOutcome> ClaimAsync(ResourceTarget target, Claim claim, JsonNode? captured, CancellationToken ct) => WithLock(async () =>
    {
        ct.ThrowIfCancellationRequested();
        var adapter = _registry.Adapter(target.Key.Kind);
        claim.Value = target.Value;
        claim.Number = ++_counter;

        if (!_entries.TryGetValue(target.Key, out var e))
        {
            var now = await adapter.ReadAsync(target.Key.Id, ct);
            e = new Entry { Kind = target.Key.Kind, Id = target.Key.Id, Original = captured ?? now, Current = now };
            _entries[target.Key] = e;
        }
        else if (e.Claims.Count == 0)
        {
            // Voce rimasta da un arresto imprevisto o da un ripristino rinviato: l'originale resta valido
            // solo se sulla risorsa c'è ancora un valore scritto da noi.
            var now = await adapter.ReadAsync(target.Key.Id, ct);
            e.Original = e.Written.Any(w => adapter.AreEqual(w, now)) ? e.RestoreTarget ?? e.Original : now;
            e.Current = now;
            e.PendingRestore = false;
            e.RestoreTarget = null;
        }

        e.Claims.Add(claim);
        try
        {
            await ApplyWinnerAsync(e, adapter);
        }
        catch (Exception failure)
        {
            e.Claims.Remove(claim);
            await SettleAsync(e, adapter, e.Original, failure);
            throw;
        }
        var winner = e.Winner!;
        return new ClaimOutcome(ReferenceEquals(winner, claim), winner.ProfileName, adapter.Format(winner.Value));
    });

    /// <summary>Rilascia le richieste indicate: subentra il profilo ancora attivo oppure si ripristina.</summary>
    public Task ReleaseAsync(Func<Claim, bool> which, bool forceOriginal = false) => WithLock(async () =>
    {
        foreach (var e in InRestoreOrder())
        {
            var removed = e.Claims.Where(which).ToList();
            if (removed.Count == 0) continue;
            var lead = Best(removed)!;
            e.Claims.RemoveAll(c => removed.Contains(c));
            var adapter = _registry.Adapter(e.Kind);
            if (e.Claims.Count > 0)
            {
                await SettleAsync(e, adapter, e.Original, null);
                _log.Info(L.T("Ripristino"), L.F($"{adapter.DescribeResource(e.Id)}: subentra «{e.Winner!.ProfileName}» con {adapter.Format(e.Winner.Value)}"));
                continue;
            }
            if (!forceOriginal && lead.Restore == RestoreMode.Keep)
            {
                _entries.Remove(e.Key);
                TrySaveJournal();
                _log.Info(L.T("Ripristino"), L.F($"{adapter.DescribeResource(e.Id)}: valore conservato come richiesto"));
                continue;
            }
            var target = !forceOriginal && lead is { Restore: RestoreMode.Explicit, ExplicitValue: not null } ? lead.ExplicitValue : e.Original;
            await SettleAsync(e, adapter, target, null);
        }
        return 0;
    });

    /// <summary>
    /// Imposta un valore finale (azioni "alla chiusura"). Se un altro profilo sta usando la risorsa non lo disturba:
    /// il valore diventa quello a cui tornare quando avrà finito. Restituisce come annullare l'operazione.
    /// </summary>
    public Task<(string Message, Func<Task> Undo)> SetAsync(ResourceTarget target) => WithLock(async () =>
    {
        var adapter = _registry.Adapter(target.Key.Kind);
        var text = $"{adapter.DescribeResource(target.Key.Id)} → {adapter.Format(target.Value)}";
        if (_entries.TryGetValue(target.Key, out var e) && e.Claims.Count > 0)
        {
            var before = e.Original;
            e.Original = target.Value;
            SaveJournal();
            return (L.F($"{text} (quando «{e.Winner!.ProfileName}» avrà finito)"), Undo(before));
        }
        var previous = e is not null ? e.RestoreTarget ?? e.Original : await adapter.ReadAsync(target.Key.Id, CancellationToken.None);
        if (e is null)
        {
            e = new Entry { Kind = target.Key.Kind, Id = target.Key.Id, Original = previous };
            _entries[target.Key] = e;
        }
        e.Written.Add(target.Value);
        try { await ApplyVerifiedAsync(e, adapter, target.Value); }
        catch (Exception ex) { await SettleAsync(e, adapter, previous, ex); throw; }
        _entries.Remove(e.Key);
        TrySaveJournal();
        return (text, Undo(previous));

        Func<Task> Undo(JsonNode value) => () => WithLock(async () =>
        {
            if (_entries.TryGetValue(target.Key, out var now) && now.Claims.Count > 0) { now.Original = value; TrySaveJournal(); return 0; }
            var entry = new Entry { Kind = target.Key.Kind, Id = target.Key.Id, Original = value, Written = [target.Value] };
            _entries[target.Key] = entry;
            await SettleAsync(entry, adapter, value, null);
            return 0;
        });
    });

    /// <summary>Riporta tutto ai valori originali, qualunque sia la modalità scelta dai profili.</summary>
    public Task<int> RestoreAllAsync() => WithLock(async () =>
    {
        int n = 0;
        foreach (var e in InRestoreOrder())
        {
            e.Claims.Clear();
            await SettleAsync(e, _registry.Adapter(e.Kind), e.Original, null);
            n++;
        }
        return n;
    });

    /// <summary>Conclude i ripristini rimasti in sospeso (arresto imprevisto, dispositivo scollegato).</summary>
    public Task RetryPendingAsync() => WithLock(async () =>
    {
        foreach (var e in InRestoreOrder())
        {
            var adapter = _registry.Adapter(e.Kind);
            if (e.Claims.Count > 0)
            {
                if (e.Error is not null) await SettleAsync(e, adapter, e.Original, null);
                continue;
            }
            if (e.RestoreTarget is null) { _entries.Remove(e.Key); TrySaveJournal(); continue; }
            JsonNode now;
            try { now = await adapter.ReadAsync(e.Id, CancellationToken.None); }
            catch (Exception ex) { e.PendingRestore = true; e.Error = Errors.Text(ex); continue; }
            if (!adapter.AreEqual(now, e.RestoreTarget) && !e.Written.Any(w => adapter.AreEqual(w, now)))
            {
                _log.Info(L.T("Recupero"), L.F($"{adapter.DescribeResource(e.Id)}: modificato nel frattempo ({adapter.Format(now)}), lo lascio com'è"));
                _entries.Remove(e.Key);
                TrySaveJournal();
                continue;
            }
            await SettleAsync(e, adapter, e.RestoreTarget, null);
            if (!_entries.ContainsKey(e.Key)) _log.Success(L.T("Recupero"), L.F($"{adapter.DescribeResource(e.Id)}: ripristinato {adapter.Format(e.RestoreTarget ?? e.Original)}"));
        }
        return 0;
    });

    /// <summary>
    /// Ricontrolla le risorse in uso. Dopo una sospensione (all = true) riapplica tutto ciò che Windows ha cambiato;
    /// quando cambiano i dispositivi tocca solo quelli che erano spariti, per non contrastare il gioco.
    /// </summary>
    public Task ReassertAsync(bool all) => WithLock(async () =>
    {
        foreach (var e in InRestoreOrder().Where(e => e.Claims.Count > 0))
        {
            var adapter = _registry.Adapter(e.Kind);
            JsonNode now;
            try { now = await adapter.ReadAsync(e.Id, CancellationToken.None); }
            catch (Exception ex)
            {
                if (!e.Lost) _log.Warn(L.T("Dispositivi"), L.F($"{adapter.DescribeResource(e.Id)} non disponibile: {Errors.Text(ex)}"));
                e.Lost = true;
                continue;
            }
            if (!all && !e.Lost) continue;
            e.Lost = false;
            e.Current = now;
            if (adapter.AreEqual(now, e.Winner!.Value)) continue;
            await SettleAsync(e, adapter, e.Original, null);
            _log.Info(L.T("Dispositivi"), L.F($"{adapter.DescribeResource(e.Id)}: riapplicato {adapter.Format(e.Winner!.Value)}"));
        }
        return 0;
    });

    /// <summary>
    /// Riapplica i valori che un dispositivo ha perso da solo, come i DPI di un mouse wireless che si risveglia.
    /// Interviene solo se è tornato il valore originale: qualunque altro l'ha scelto l'utente.
    /// </summary>
    public Task ReassertLostAsync() => WithLock(async () =>
    {
        foreach (var e in InRestoreOrder().Where(e => e.Claims.Count > 0 && e.Error is null))
        {
            var adapter = _registry.Adapter(e.Kind);
            if (adapter.Probe(e.Id) is not { } now || adapter.AreEqual(now, e.Winner!.Value) || !adapter.AreEqual(now, e.Original)) continue;
            e.Current = now;
            await SettleAsync(e, adapter, e.Original, null);
            if (e.Error is null) _log.Info(L.T("Dispositivi"), L.F($"{adapter.DescribeResource(e.Id)}: riapplicato {adapter.Format(e.Winner!.Value)}"));
        }
        return 0;
    });

    /// <summary>Ricalcola i testi mostrati, senza toccare le risorse.</summary>
    public Task RefreshViewAsync() => WithLock(() => Task.FromResult(0));

    public Task UpdateRankingAsync(IReadOnlyDictionary<Guid, (int Priority, int Order)> ranking) => WithLock(async () =>
    {
        foreach (var e in InRestoreOrder().Where(e => e.Claims.Count > 0))
        {
            foreach (var c in e.Claims)
                if (!c.IsTest && ranking.TryGetValue(c.ProfileId, out var r)) (c.Priority, c.Order) = (c.OwnPriority ? c.Priority : r.Priority, r.Order);
            await SettleAsync(e, _registry.Adapter(e.Kind), e.Original, null);
        }
        return 0;
    });

    // ---- Meccanica interna (sempre dentro il lock) ----------------------------------

    private List<Entry> InRestoreOrder() =>
        [.. _entries.Values.Where(e => _registry.HasAdapter(e.Kind)).OrderBy(e => _registry.Adapter(e.Kind).RestoreOrder).ThenBy(e => e.Kind, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)];

    private async Task ApplyWinnerAsync(Entry e, IResourceAdapter adapter)
    {
        var value = e.Winner!.Value;
        if (e.Current is not null && adapter.AreEqual(e.Current, value))
        {
            if (!e.Written.Any(w => adapter.AreEqual(w, value))) e.Written.Add(value);
            SaveJournal();
            e.Error = null;
            return;
        }
        if (!e.Written.Any(w => adapter.AreEqual(w, value))) e.Written.Add(value);
        await ApplyVerifiedAsync(e, adapter, value);
        e.Error = null;
    }

    /// <summary>Annota su disco, applica e rilegge. Se il registro non è scrivibile la modifica non parte.</summary>
    private async Task ApplyVerifiedAsync(Entry e, IResourceAdapter adapter, JsonNode value)
    {
        SaveJournal();
        e.Current = null;
        await adapter.ApplyAsync(e.Id, value, CancellationToken.None);
        for (int attempt = 0; ; attempt++)
        {
            var now = await adapter.ReadAsync(e.Id, CancellationToken.None);
            if (adapter.AreEqual(now, value)) break;
            if (attempt == 4) throw new ActionException(L.F($"Windows non ha confermato il valore {adapter.Format(value)} (letto {adapter.Format(now)})"));
            await Task.Delay(120);
        }
        e.Current = value;
        foreach (var key in adapter.Dependents(e.Id))
            if (_entries.TryGetValue(key, out var d) && d.Claims.Count > 0)
            {
                var da = _registry.Adapter(key.Kind);
                try
                {
                    d.Current = await da.ReadAsync(key.Id, CancellationToken.None);
                    await ApplyWinnerAsync(d, da);
                }
                catch (Exception ex) { d.Error = Errors.Text(ex); _log.Error(L.T("Motore"), $"{da.DescribeResource(key.Id)}: {Errors.Text(ex)}"); }
            }
    }

    /// <summary>Porta la risorsa dove deve stare: al profilo vincente rimasto oppure a restoreTo. Non lancia eccezioni.</summary>
    private async Task SettleAsync(Entry e, IResourceAdapter adapter, JsonNode restoreTo, Exception? cause)
    {
        try
        {
            if (cause is not null || e.Error is not null) e.Current = null;
            if (e.Claims.Count > 0) { await ApplyWinnerAsync(e, adapter); return; }

            e.PendingRestore = true;
            e.RestoreTarget = restoreTo;
            TrySaveJournal();
            var now = await adapter.ReadAsync(e.Id, CancellationToken.None);
            if (!adapter.AreEqual(now, restoreTo)) await ApplyVerifiedAsync(e, adapter, restoreTo);
            _entries.Remove(e.Key);
            TrySaveJournal();
            if (cause is null) _log.Info(L.T("Ripristino"), $"{adapter.DescribeResource(e.Id)} → {adapter.Format(restoreTo)}");
        }
        catch (Exception ex)
        {
            e.Error = Errors.Text(ex);
            var what = e.Claims.Count > 0 ? L.T("non applicato") : L.T("ripristino in sospeso, verrà ritentato");
            _log.Write(ex is ResourceUnavailableException ? LogLevel.Info : LogLevel.Error, L.T("Ripristino"), $"{adapter.DescribeResource(e.Id)}: {what} ({Errors.Text(ex)})");
        }
    }

    private async Task<T> WithLock<T>(Func<Task<T>> body)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try { return await body().ConfigureAwait(false); }
        finally
        {
            UpdateView();
            _lock.Release();
            Changed?.Invoke();
        }
    }

    private void UpdateView()
    {
        var view = new List<ResourceStatus>();
        foreach (var e in InRestoreOrder())
        {
            var a = _registry.Adapter(e.Kind);
            var w = e.Winner;
            var shown = w?.Value ?? e.RestoreTarget;
            view.Add(new ResourceStatus(e.Kind, a.DescribeResource(e.Id), shown is null ? "—" : a.Format(shown), a.Format(e.Original), w?.ProfileName ?? "",
                [.. e.Claims.Where(c => !ReferenceEquals(c, w)).Select(c => $"{c.ProfileName}: {a.Format(c.Value)}")], w is null, e.Error));
        }
        var baselines = _entries.ToDictionary(p => p.Key, p => p.Value.Original);
        lock (_viewGate) { _view = view; _baselines = baselines; }
    }

    // ---- Registro di ripristino ----------------------------------------------------

    private void SaveJournal()
    {
        if (_journalPath is null) return;
        var file = new JournalFile { Entries = [.. _entries.Values], Launched = Launched.Snapshot() };
        AtomicFile.Write(_journalPath, JsonSerializer.Serialize(file, Json.Options), backup: false);
    }

    private void TrySaveJournal()
    {
        try { SaveJournal(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Error(L.T("Registro"), L.F($"Registro di ripristino non aggiornato: {Errors.Text(ex)}")); }
    }

    private void LoadJournal()
    {
        if (_journalPath is null) return;
        var file = AtomicFile.Read<JournalFile>(_journalPath, m => _log.Warn(L.T("Recupero"), m), backup: false);
        if (file is null) return;
        Launched.Load(file.Launched ?? []);
        foreach (var e in file.Entries ?? [])
        {
            if (e?.Original is null || !_registry.HasAdapter(e.Kind)) continue;
            if (!e.PendingRestore)
            {
                var w = e.Winner;
                e.RestoreTarget = w is null || w.IsTest ? e.Original : w.Restore switch
                {
                    RestoreMode.Keep => null,
                    RestoreMode.Explicit => w.ExplicitValue ?? e.Original,
                    _ => e.Original,
                };
            }
            e.Claims.Clear();
            _entries[e.Key] = e;
        }
        if (_entries.Count > 0) _log.Warn(L.T("Recupero"), L.F($"Trovate {_entries.Count} impostazioni da verificare dopo l'ultima chiusura"));
        UpdateView();
    }
}
