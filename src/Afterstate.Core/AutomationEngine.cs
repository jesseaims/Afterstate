using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Afterstate.Core;

public interface IProcessSource
{
    IReadOnlyList<ProcessInfo> Snapshot();
    int ForegroundPid();
    /// <summary>Avvisa appena uno dei processi indicati termina, senza polling. Può non fare nulla.</summary>
    void WatchExit(IReadOnlyCollection<ProcessInfo> processes);
}

public enum ActionStatus { Applied, Shadowed, Skipped, Failed }
public sealed record ActionResult(ActionItem Action, ActionStatus Status, string Message);
public sealed record SequenceResult(Guid SequenceId, bool Success, IReadOnlyList<ActionResult> Actions);
public enum RunFilter { All, SettingsOnly, CommandsOnly }

public enum ProfileState { Disabled, NeedsReview, Paused, Idle, Waiting, Applying, Active, Failed, Held }
public sealed record ProfileStatus(Guid Id, string Name, ProfileState State, string Reason, DateTimeOffset? Since, bool Focused);
public sealed record PreviewLine(ActionItem Action, string Title, string Device, string Current, string Next, string Note, bool Problem);

/// <summary>
/// Motore di automazione. Un solo ciclo riceve gli eventi e decide quali profili sono attivi;
/// le sequenze di ogni profilo girano in fila, separate da quelle degli altri e dalla UI.
/// </summary>
public sealed class AutomationEngine : IAsyncDisposable
{
    private sealed class Session(Profile profile)
    {
        public readonly Profile Profile = profile;
        public readonly DateTimeOffset Since = DateTimeOffset.Now;
        public readonly CancellationTokenSource Cts = new();
        public CancellationTokenSource FocusCts = new();
        public volatile IReadOnlyList<ProcessInfo> Triggers = [];
        /// <summary>Calcolato quando serve, così segue la lingua scelta.</summary>
        public volatile Func<string> Reason = () => "";
        public volatile string? Error;
        public volatile bool Applying;
        public volatile bool Held;
        public volatile bool Stale;
        public volatile bool Focused;
        public CancellationTokenSource? Grace;
    }

    private readonly ActionRegistry _registry;
    private readonly ResourceArbiter _arbiter;
    private readonly IProcessSource _source;
    private readonly IConditionEvaluator _conditions;
    private readonly ActivityLog _log;
    private readonly int _focusDebounceMs;
    private readonly Channel<Func<Task>> _queue = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly ProcessTracker _tracker = new();
    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly Dictionary<Guid, Task> _tails = [];
    private readonly object _viewGate = new();
    /// <summary>Profili osservati in questa sessione. Lo modifica solo il ciclo del motore.</summary>
    private readonly HashSet<Guid> _monitored = [];
    /// <summary>Processi per cui i comandi di avvio sono già partiti: sospendere e riprendere non li ripete.</summary>
    private readonly Dictionary<Guid, HashSet<(int, long)>> _commandsRun = [];
    private bool _recovering;
    private volatile List<Profile> _profiles = [];
    private IReadOnlyList<ProfileStatus> _view = [];
    private Task? _loop;
    private bool _paused, _profilesDirty = true, _adopting = true, _started;
    private volatile bool _ready;
    private CancellationTokenSource _exitCts = new();
    private int _refreshQueued, _focusQueued;
    private DateTime _lastRetry, _lastProbe;

    public event Action? StatusChanged;
    /// <summary>App di un profilo appena rilevata: id del profilo e percorso dell'eseguibile.</summary>
    public event Action<Guid, string>? AppFound;
    /// <summary>Notifiche per l'utente: livello, titolo, testo.</summary>
    public event Action<LogLevel, string, string>? Notify;

    public ResourceArbiter Arbiter => _arbiter;
    public bool Paused => Volatile.Read(ref _paused);

    public AutomationEngine(ActionRegistry registry, ResourceArbiter arbiter, IProcessSource source, IConditionEvaluator conditions, ActivityLog log, int focusDebounceMs = 250)
    {
        (_registry, _arbiter, _source, _conditions, _log, _focusDebounceMs) = (registry, arbiter, source, conditions, log, focusDebounceMs);
        _arbiter.Changed += () => StatusChanged?.Invoke();
    }

    public IReadOnlyList<ProfileStatus> Status { get { lock (_viewGate) return _view; } }

    // ---- Ciclo di vita -------------------------------------------------------------

    /// <summary>Avvia il motore, riprende le app già aperte e poi conclude i ripristini rimasti in sospeso.</summary>
    /// <param name="atLogin">Avvio automatico con Windows: osserva solo i profili che lo chiedono. Altrimenti tutti quelli abilitati.</param>
    public async Task StartAsync(IEnumerable<Profile> profiles, bool paused, bool atLogin = false)
    {
        _profiles = Json.Clone(profiles.ToList());
        _monitored.UnionWith(_profiles.Where(p => p.Enabled && (!atLogin || p.MonitorAtLogin)).Select(p => p.Id));
        _recovering = _arbiter.Status.Count > 0;
        if (atLogin)
        {
            var idle = _profiles.Where(p => p.Enabled && !p.MonitorAtLogin).Select(p => p.Name).ToList();
            _log.Info(L.T("Motore"), L.F($"Accesso a Windows: profili monitorati {_monitored.Count}") + (idle.Count > 0 ? L.F($". Da avviare a mano: {string.Join(", ", idle)}") : ""));
        }
        _paused = paused;
        _started = true;
        _loop = Task.Run(LoopAsync);
        await Post(RefreshCore);
        await Post(() => _recovering = false);
        await DrainAsync();
        await _arbiter.RetryPendingAsync();
        _ready = true;
    }

    private async Task LoopAsync()
    {
        await foreach (var work in _queue.Reader.ReadAllAsync())
        {
            try { await work(); }
            catch (Exception ex) { _log.Error(L.T("Motore"), Errors.Text(ex)); }
            UpdateView();
        }
    }

    private Task Post(Func<Task> work)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = _queue.Writer.TryWrite(async () =>
        {
            try { await work(); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetResult(); _log.Error(L.T("Motore"), ex.ToString()); }
        });
        if (!queued) done.TrySetResult();
        return done.Task;
    }

    private Task Post(Action work) => Post(() => { work(); return Task.CompletedTask; });

    /// <summary>Attende le sequenze in corso di tutti i profili.</summary>
    public async Task DrainAsync()
    {
        Task[] tails = [];
        await Post(() => tails = [.. _tails.Values]);
        await Task.WhenAll(tails);
    }

    /// <summary>Chiude il motore ripristinando ciò che i profili attivi hanno cambiato.</summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        if (!_started) return;
        _started = false;
        var work = Task.Run(async () =>
        {
            await Post(() => { Volatile.Write(ref _paused, true); EndAll(); });
            await DrainAsync();
            await _arbiter.ReleaseAsync(_ => true);
        });
        if (await Task.WhenAny(work, Task.Delay(timeout)) != work) _log.Warn(L.T("Motore"), L.T("Ripristino non completato in tempo: verrà ripreso al prossimo avvio"));
        _queue.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync() => await StopAsync(TimeSpan.FromSeconds(5));

    // ---- Comandi -------------------------------------------------------------------

    /// <summary>Sospende: ripristina i profili applicati e smette di reagire. Riprendendo, riapplica quelli delle app aperte.</summary>
    public async Task SetPausedAsync(bool paused)
    {
        if (paused == Paused) return;
        await Post(() =>
        {
            Volatile.Write(ref _paused, paused);
            if (paused) EndAll();
            else { _adopting = true; _profilesDirty = true; }
            _log.Info(L.T("Motore"), paused ? L.T("Automazioni sospese") : L.T("Automazioni riprese"));
        });
        if (paused) await DrainAsync(); else await Post(RefreshCore);
        StatusChanged?.Invoke();
    }

    /// <summary>Inizia o smette di osservare un profilo abilitato, solo per questa sessione.</summary>
    public async Task SetMonitoredAsync(Guid id, bool on)
    {
        await Post(() =>
        {
            if (_profiles.Find(p => p.Id == id) is not { Enabled: true, NeedsReview: false } p) return;
            if (on ? !_monitored.Add(id) : !_monitored.Remove(id)) return;
            _log.Info(p.Name, on ? L.T("Monitoraggio avviato per questa sessione") : L.T("Monitoraggio interrotto per questa sessione"));
            if (on) _profilesDirty = true;
            else if (_sessions.TryGetValue(id, out var s)) End(s, runExit: false);
        });
        await Post(RefreshCore);
        StatusChanged?.Invoke();
    }

    /// <summary>Riporta tutto all'originale. I profili attivi restano fermi fino al prossimo avvio della loro app.</summary>
    public async Task<int> RestoreAllAsync()
    {
        await Post(() =>
        {
            CancelExits();
            foreach (var s in _sessions.Values)
            {
                s.Held = true;
                s.Cts.Cancel();
                s.FocusCts.Cancel();
            }
        });
        await Task.WhenAny(DrainAsync(), Task.Delay(8000));
        int n = await _arbiter.RestoreAllAsync();
        _log.Success(L.T("Ripristino"), n == 0 ? L.T("Nessuna impostazione da ripristinare") : L.F($"Ripristino manuale completato ({n} impostazioni)"));
        await Post(() => { });
        StatusChanged?.Invoke();
        return n;
    }

    public async Task UpdateProfilesAsync(IEnumerable<Profile> profiles)
    {
        var copy = Json.Clone(profiles.ToList());
        await Post(async () =>
        {
            // Abilitare un profilo è già una richiesta esplicita: da quel momento viene osservato.
            foreach (var p in copy)
                if (!p.Enabled) _monitored.Remove(p.Id);
                else if (_profiles.Find(x => x.Id == p.Id) is not { Enabled: true }) _monitored.Add(p.Id);
            _monitored.IntersectWith(copy.Select(p => p.Id));
            _profiles = copy;
            _profilesDirty = true;
            foreach (var s in _sessions.Values.ToList())
            {
                var p = copy.Find(x => x.Id == s.Profile.Id);
                if (p is null || !p.Enabled || p.NeedsReview || p.Matchers.Count == 0) { End(s, runExit: false); _log.Info(s.Profile.Name, L.T("Profilo disattivato: impostazioni rilasciate")); }
                else s.Stale = !SameContent(p, s.Profile);
            }
            await _arbiter.UpdateRankingAsync(copy.Select((p, i) => (p, i)).ToDictionary(x => x.p.Id, x => (x.p.Priority, x.i)));
        });
        await Post(RefreshCore);
        StatusChanged?.Invoke();

        static bool SameContent(Profile a, Profile b) => Strip(a) == Strip(b);
        static string Strip(Profile p)
        {
            p = Json.Clone(p);
            (p.Name, p.Notes, p.IconPath, p.Logo, p.Priority, p.Enabled, p.MonitorAtLogin, p.Matchers) = ("", "", "", "", 0, true, false, []);
            return System.Text.Json.JsonSerializer.Serialize(p, Json.Compact);
        }
    }

    /// <summary>Chiede una riconciliazione dei processi. Richieste ravvicinate vengono unite.</summary>
    public void RequestRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Post(() => { Interlocked.Exchange(ref _refreshQueued, 0); RefreshCore(); });
    }

    /// <summary>Segnala un cambio di finestra in primo piano. L'attesa breve assorbe i passaggi rapidi di Alt+Tab.</summary>
    public void RequestFocusCheck()
    {
        if (Interlocked.Exchange(ref _focusQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(_focusDebounceMs);
            Interlocked.Exchange(ref _focusQueued, 0);
            await Post(FocusCore);
        });
    }

    /// <summary>Riscrive gli stati mostrati, ad esempio dopo un cambio di lingua. Non tocca i profili applicati.</summary>
    public async Task RefreshStatusAsync()
    {
        await _arbiter.RefreshViewAsync();
        await Post(() => { });
        StatusChanged?.Invoke();
    }

    public async Task OnResumeAsync()
    {
        _log.Info(L.T("Motore"), L.T("Ripresa dalla sospensione: verifico le impostazioni"));
        await Post(RefreshCore);
        await DrainAsync();
        await _arbiter.ReassertAsync(all: true);
        await _arbiter.RetryPendingAsync();
    }

    public async Task OnDevicesChangedAsync()
    {
        if (_arbiter.Status.Count == 0) return;
        await _arbiter.ReassertAsync(all: false);
        await _arbiter.RetryPendingAsync();
    }

    // ---- Decisioni (solo nel ciclo del motore) ---------------------------------------

    private void RefreshCore()
    {
        if (_paused) return;
        var eligible = _profiles.Where(p => p.Enabled && !p.NeedsReview && p.Matchers.Count > 0 && _monitored.Contains(p.Id)).ToList();
        if (_arbiter.HasPending && DateTime.UtcNow - _lastRetry > TimeSpan.FromSeconds(20) && _ready)
        {
            _lastRetry = DateTime.UtcNow;
            _ = Task.Run(_arbiter.RetryPendingAsync);
        }
        if (_sessions.Count > 0 && _ready && DateTime.UtcNow - _lastProbe > TimeSpan.FromSeconds(5))
        {
            _lastProbe = DateTime.UtcNow;
            _ = Task.Run(_arbiter.ReassertLostAsync);
        }
        // Senza profili non serve osservare nulla; quando ne tornerà uno, ciò che è aperto andrà trattato come "già in esecuzione".
        if (eligible.Count == 0 && _sessions.Count == 0) { _adopting = true; return; }

        var (added, removed) = _tracker.Update(_source.Snapshot());
        if (added.Count == 0 && removed.Count == 0 && !_profilesDirty) return;
        bool adopting = _adopting;
        _adopting = _profilesDirty = false;
        var fresh = added.ToHashSet();

        foreach (var p in eligible)
        {
            var matched = new List<ProcessTracker.Node>();
            foreach (var n in _tracker.Alive)
                if (ProcessTracker.Match(p, n) is not null) matched.Add(n);

            _sessions.TryGetValue(p.Id, out var s);
            if (matched.Count == 0)
            {
                if (s is { Triggers.Count: > 0 }) BeginGrace(s);
                continue;
            }
            bool isNew = s is null;
            if (s is null) _sessions[p.Id] = s = new Session(Json.Clone(p));
            s.Grace?.Cancel();
            s.Grace = null;
            s.Triggers = [.. matched.Select(n => n.Info)];
            var (first, others) = (matched[0], matched.Count - 1);
            s.Reason = () => ProcessTracker.Match(p, first) is var why && others > 1 ? L.F($"{why}, più altre {others} istanze") : others == 1 ? L.F($"{why}, più un'altra istanza") : why ?? "";
            if (!isNew) continue;
            if (matched.Select(n => ProcessTracker.AppPath(p, n)).FirstOrDefault(x => x is not null) is { } exe) AppFound?.Invoke(p.Id, exe);
            Begin(s, alreadyRunning: adopting || !matched.Exists(fresh.Contains));
        }
        _source.WatchExit([.. _sessions.Values.SelectMany(s => s.Triggers).Distinct()]);
        FocusCore();
    }

    private void Begin(Session s, bool alreadyRunning)
    {
        var p = s.Profile;
        _log.Info(p.Name, (alreadyRunning ? L.T("App già aperta: ") : L.T("Avvio rilevato: ")) + s.Reason());
        if (alreadyRunning && p.AlreadyRunning == AlreadyRunningBehavior.Ignore)
        {
            s.Held = true;
            _log.Info(p.Name, L.T("Ignorata fino al prossimo avvio, come da impostazioni del profilo"));
            return;
        }
        // Dopo un arresto imprevisto o una pausa i programmi sono già stati avviati: si riprendono solo le impostazioni.
        var ids = s.Triggers.Select(t => (t.Pid, t.StartTime)).ToHashSet();
        bool repeated = _recovering || (_commandsRun.TryGetValue(p.Id, out var ran) && ran.Overlaps(ids));
        var filter = alreadyRunning && (repeated || p.AlreadyRunning == AlreadyRunningBehavior.SettingsOnly) ? RunFilter.SettingsOnly : RunFilter.All;
        _commandsRun[p.Id] = ids;
        Enqueue(p.Id, async () =>
        {
            s.Applying = true;
            try
            {
                var r = await RunAsync(s.Profile, ProfileEvent.Start, p.OnStart, () => s.Triggers, filter, skipDelays: alreadyRunning, isTest: false, s.Cts.Token);
                if (!r.Success && !s.Cts.IsCancellationRequested) s.Error = r.Actions.LastOrDefault(a => a.Status == ActionStatus.Failed)?.Message ?? L.T("Sequenza non completata");
                else if (r.Success && p.OnStart.Count > 0) Notify?.Invoke(LogLevel.Success, p.Name, L.T("Profilo applicato"));
            }
            finally { s.Applying = false; }
        });
    }

    private void BeginGrace(Session s)
    {
        s.Triggers = [];
        s.Reason = () => L.T("Nessuna istanza aperta, attendo conferma della chiusura");
        var cts = s.Grace = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(s.Profile.ExitGraceMs, cts.Token); } catch (OperationCanceledException) { return; }
            await Post(() =>
            {
                if (cts.IsCancellationRequested || s.Triggers.Count > 0 || !_sessions.TryGetValue(s.Profile.Id, out var cur) || cur != s) return;
                _log.Info(s.Profile.Name, L.T("Ultima istanza chiusa"));
                End(s, runExit: true);
            });
        });
    }

    private void End(Session s, bool runExit)
    {
        var p = s.Profile;
        _sessions.Remove(p.Id);
        s.Grace?.Cancel();
        s.Cts.Cancel();
        s.FocusCts.Cancel();
        bool wasFocused = s.Focused;
        var exit = _exitCts.Token;
        s.Focused = false;
        Enqueue(p.Id, async () =>
        {
            await _arbiter.ReleaseAsync(c => c.ProfileId == p.Id && !c.IsTest);
            if (!runExit) return;
            // Dopo «Ripristina impostazioni» restano validi solo i comandi, non i nuovi valori.
            var filter = s.Held ? RunFilter.CommandsOnly : RunFilter.All;
            if (wasFocused) await RunAsync(p, ProfileEvent.Blur, p.OnBlur, () => [], filter, false, false, exit);
            await RunAsync(p, ProfileEvent.Exit, p.OnExit, () => [], filter, false, false, exit);
        });
    }

    private void EndAll()
    {
        CancelExits();
        foreach (var s in _sessions.Values.ToList()) End(s, runExit: false);
    }

    /// <summary>Interrompe le sequenze di chiusura ancora in attesa di un ritardo.</summary>
    private void CancelExits()
    {
        _exitCts.Cancel();
        _exitCts = new CancellationTokenSource();
    }

    private void FocusCore()
    {
        if (_paused || _sessions.Count == 0) return;
        if (_sessions.Values.All(s => s.Profile.OnFocus.Count == 0 && s.Profile.OnBlur.Count == 0)) return;
        int pid = _source.ForegroundPid();
        foreach (var s in _sessions.Values)
        {
            bool focused = s.Triggers.Any(t => t.Pid == pid);
            if (focused == s.Focused || s.Held) continue;
            s.Focused = focused;
            var p = s.Profile;
            if (focused)
            {
                var cts = s.FocusCts = new CancellationTokenSource();
                Enqueue(p.Id, async () =>
                {
                    if (cts.IsCancellationRequested) return;
                    _log.Info(p.Name, L.T("Entrata in primo piano"));
                    await RunAsync(p, ProfileEvent.Focus, p.OnFocus, () => s.Triggers, RunFilter.All, false, false, cts.Token);
                });
            }
            else
            {
                s.FocusCts.Cancel();
                var exit = _exitCts.Token; // la chiusura dell'app non deve interrompere questa sequenza
                Enqueue(p.Id, async () =>
                {
                    _log.Info(p.Name, L.T("Uscita dal primo piano"));
                    await _arbiter.ReleaseAsync(c => c.ProfileId == p.Id && c.Event == ProfileEvent.Focus && !c.IsTest);
                    await RunAsync(p, ProfileEvent.Blur, p.OnBlur, () => s.Triggers, RunFilter.All, false, false, exit);
                });
            }
        }
    }

    /// <summary>Accoda lavoro per un profilo: avvio, primo piano e chiusura non si sovrappongono mai.</summary>
    private void Enqueue(Guid profile, Func<Task> work)
    {
        var previous = _tails.GetValueOrDefault(profile) ?? Task.CompletedTask;
        _tails[profile] = Task.Run(async () =>
        {
            await previous;
            try { await work(); }
            catch (Exception ex) { _log.Error(L.T("Motore"), Errors.Text(ex)); }
            await Post(() => { });
            StatusChanged?.Invoke();
        });
    }

    // ---- Sequenze ------------------------------------------------------------------

    private static bool IsPersistent(ProfileEvent e) => e is ProfileEvent.Exit or ProfileEvent.Blur;

    private ActionContext Context(Profile p, ActionItem a, IReadOnlyList<ProcessInfo> triggers, bool probe) =>
        new() { Profile = p, Action = a, Triggers = triggers, Probe = probe, Baseline = _arbiter.Baseline, Launched = _arbiter.Launched };

    /// <summary>Vale la più restrittiva tra la versione in esecuzione e quella salvata: accendere la modalità ha effetto subito, anche sulla chiusura.</summary>
    private string? Blocked(Profile p, ActionItem a) =>
        _registry.Blocked(p, a) ?? (_profiles.Find(x => x.Id == p.Id) is { WindowsOnly: true } saved ? _registry.Blocked(saved, a) : null);

    private async Task<SequenceResult> RunAsync(Profile p, ProfileEvent ev, List<ActionItem> actions, Func<IReadOnlyList<ProcessInfo>> triggers, RunFilter filter, bool skipDelays, bool isTest, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var results = new List<ActionResult>();
        var undo = new Stack<Func<Task>>();
        var run = actions.Where(a => a.Enabled && Included(a, filter)).ToList();
        foreach (var a in run.ToList())
            if (Blocked(p, a) is { } why)
            {
                // Prima di leggere dispositivi o attendere ritardi: un'azione esclusa non deve avere alcun effetto.
                run.Remove(a);
                results.Add(new(a, ActionStatus.Skipped, why));
                _log.Warn(p.Name, L.F($"{_registry.Title(a)} ({ActionRegistry.EventName(ev)}): saltata. {why}"));
            }
        if (run.Count == 0) return new SequenceResult(id, true, results);

        var captured = new Dictionary<ResourceKey, JsonNode>();
        if (!IsPersistent(ev))
        {
            var keys = new List<ResourceKey>();
            foreach (var a in run)
                if (_registry.Find(a.Type) is ISettingHandler h)
                    try { keys.AddRange((await h.ResolveAsync(a.Params, Context(p, a, triggers(), probe: true), ct)).Select(t => t.Key)); }
                    catch (Exception) { /* dispositivo non ancora disponibile: verrà letto quando servirà */ }
            captured = await _arbiter.CaptureAsync(keys);
        }

        foreach (var a in run)
        {
            var title = _registry.Title(a);
            try
            {
                if (a.DelayMs > 0 && !skipDelays) await Task.Delay(a.DelayMs, ct);
                ct.ThrowIfCancellationRequested();
                if (Blocked(p, a) is { } late) { results.Add(new(a, ActionStatus.Skipped, late)); _log.Warn(p.Name, L.F($"{title}: saltata. {late}")); continue; }
                if (a.Conditions.Find(c => _conditions.Evaluate(c) == c.Negate) is { } unmet)
                {
                    results.Add(new(a, ActionStatus.Skipped, L.T("Condizione non soddisfatta: ") + Describe(unmet)));
                    _log.Info(p.Name, L.F($"{title}: saltata, {Describe(unmet)}"));
                    continue;
                }
                if (_registry.Validate(a) is { Count: > 0 } errors) throw new ActionException(errors[0]);

                var (status, message) = _registry.Find(a.Type) switch
                {
                    ICommandHandler c => (ActionStatus.Applied, await c.ExecuteAsync(a.Params, Context(p, a, triggers(), false), ct)),
                    ISettingHandler h => await ApplySettingAsync(p, ev, a, h, id, captured, undo, triggers(), isTest, ct),
                    _ => throw new ActionException(L.T("Tipo di azione non eseguibile")),
                };
                results.Add(new(a, status, message));
                _log.Write(status == ActionStatus.Applied ? LogLevel.Success : LogLevel.Info, p.Name, $"{title}: {message}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _log.Info(p.Name, L.F($"{title}: sequenza interrotta"));
                return new SequenceResult(id, false, results);
            }
            catch (Exception ex)
            {
                var message = L.F($"{title} (azione {actions.IndexOf(a) + 1}, {ActionRegistry.EventName(ev)}): {Errors.Text(ex)}");
                results.Add(new(a, ActionStatus.Failed, message));
                if (a.ContinueOnError) { _log.Warn(p.Name, message + L.T(" — proseguo")); Notify?.Invoke(LogLevel.Error, p.Name, message); continue; }

                _log.Error(p.Name, message);
                await _arbiter.ReleaseAsync(c => c.SequenceId == id, forceOriginal: true);
                while (undo.TryPop(out var step)) await step();
                bool commands = results.Exists(r => r.Status == ActionStatus.Applied && _registry.Find(r.Action.Type) is ICommandHandler);
                _log.Warn(p.Name, L.T("Modifiche della sequenza annullate") + (commands ? L.T(" (i programmi già avviati o chiusi restano come sono)") : ""));
                Notify?.Invoke(LogLevel.Error, p.Name, message);
                return new SequenceResult(id, false, results);
            }
        }
        return new SequenceResult(id, true, results);
    }

    private bool Included(ActionItem a, RunFilter f) => f switch
    {
        RunFilter.SettingsOnly => _registry.Find(a.Type) is not ICommandHandler,
        RunFilter.CommandsOnly => _registry.Find(a.Type) is ICommandHandler,
        _ => true,
    };

    private async Task<(ActionStatus, string)> ApplySettingAsync(Profile p, ProfileEvent ev, ActionItem a, ISettingHandler h, Guid sequence, Dictionary<ResourceKey, JsonNode> captured, Stack<Func<Task>> undo, IReadOnlyList<ProcessInfo> triggers, bool isTest, CancellationToken ct)
    {
        var ctx = Context(p, a, triggers, probe: false);
        var targets = await h.ResolveAsync(a.Params, ctx, ct);
        if (targets.Count == 0) throw new ActionException(L.T("Nessun valore da applicare"));
        var messages = new List<string>();

        if (IsPersistent(ev) && !isTest)
        {
            foreach (var t in targets)
            {
                var (message, back) = await _arbiter.SetAsync(t);
                undo.Push(back);
                messages.Add(message);
            }
            return (ActionStatus.Applied, string.Join(", ", messages));
        }

        var explicitValues = a.Restore == RestoreMode.Explicit
            ? (await h.ResolveAsync(ActionRegistry.MergeRestore(h, a), ctx, ct)).ToDictionary(t => t.Key, t => t.Value)
            : [];
        bool winning = false;
        int order = _profiles.FindIndex(x => x.Id == p.Id);
        // Priorità aggiornata: l'utente può averla cambiata dopo l'avvio dell'app.
        int priority = order >= 0 ? _profiles[order].Priority : p.Priority;
        foreach (var t in targets)
        {
            var outcome = await _arbiter.ClaimAsync(t, new Claim
            {
                ProfileId = p.Id,
                ProfileName = isTest ? p.Name + L.T(" (prova)") : p.Name,
                SequenceId = sequence,
                Event = ev,
                IsTest = isTest,
                Priority = a.Priority ?? priority,
                OwnPriority = a.Priority is not null,
                Order = order < 0 ? int.MaxValue : order,
                Restore = a.Restore,
                ExplicitValue = explicitValues.GetValueOrDefault(t.Key),
            }, captured.GetValueOrDefault(t.Key), ct);
            var name = _registry.Adapter(t.Key.Kind).DescribeResource(t.Key.Id);
            winning |= outcome.Winning;
            messages.Add(outcome.Winning ? $"{name} → {outcome.Value}" : L.F($"{name}: in attesa, vince «{outcome.WinnerName}» con {outcome.Value}"));
        }
        return (winning ? ActionStatus.Applied : ActionStatus.Shadowed, string.Join(", ", messages));
    }

    private static string Describe(ActionCondition c)
    {
        var what = c.Label.Length > 0 ? c.Label : c.Target;
        return c.Type switch
        {
            ConditionType.MonitorConnected => L.F($"monitor {what} {(c.Negate ? L.T("collegato") : L.T("non collegato"))}"),
            ConditionType.AudioDeviceAvailable => L.F($"dispositivo audio {what} {(c.Negate ? L.T("disponibile") : L.T("non disponibile"))}"),
            _ => L.F($"processo {what} {(c.Negate ? L.T("in esecuzione") : L.T("non in esecuzione"))}"),
        };
    }

    // ---- Prova manuale e anteprima ---------------------------------------------------

    /// <summary>Esegue subito un elenco di azioni con precedenza su tutto. Va conclusa con EndTestAsync.</summary>
    public Task<SequenceResult> TestAsync(Profile profile, ProfileEvent ev, bool includeCommands, CancellationToken ct)
    {
        var copy = Json.Clone(profile);
        _log.Info(copy.Name, L.F($"Prova manuale: {ActionRegistry.EventName(ev)}"));
        return Task.Run(() => RunAsync(copy, ev, copy.ActionsFor(ev), () => TriggersFor(copy), includeCommands && !copy.NeedsReview ? RunFilter.All : RunFilter.SettingsOnly, false, isTest: true, ct), CancellationToken.None);
    }

    public async Task EndTestAsync(Guid sequenceId)
    {
        await _arbiter.ReleaseAsync(c => c.IsTest && c.SequenceId == sequenceId, forceOriginal: true);
        _log.Info(L.T("Prova"), L.T("Prova conclusa, valori precedenti ripristinati"));
    }

    private List<ProcessInfo> TriggersFor(Profile p)
    {
        var tracker = new ProcessTracker();
        tracker.Update(_source.Snapshot());
        return [.. tracker.Alive.Where(n => ProcessTracker.Match(p, n) is not null).Select(n => n.Info)];
    }

    /// <summary>Mostra cosa cambierebbe adesso, senza modificare nulla.</summary>
    public Task<List<PreviewLine>> PreviewAsync(Profile profile, ProfileEvent ev) => Task.Run(async () =>
    {
        var lines = new List<PreviewLine>();
        var p = Json.Clone(profile);
        var triggers = TriggersFor(p);
        foreach (var a in p.ActionsFor(ev))
        {
            var h = _registry.Find(a.Type);
            var title = _registry.Title(a);
            if (h is null) { lines.Add(new(a, title, "", "", "", L.T("Tipo di azione sconosciuto"), true)); continue; }
            var d = h.Describe(a.Params);
            if (!a.Enabled) { lines.Add(new(a, title, d.Device, "", d.Value, L.T("Azione disattivata"), false)); continue; }
            if (Blocked(p, a) is { } why) { lines.Add(new(a, title, d.Device, "", d.Value, why, false)); continue; }
            if (_registry.Validate(a) is { Count: > 0 } errors) { lines.Add(new(a, title, d.Device, "", d.Value, errors[0], true)); continue; }
            if (a.Conditions.Find(c => _conditions.Evaluate(c) == c.Negate) is { } unmet) { lines.Add(new(a, title, d.Device, "", d.Value, L.T("Verrebbe saltata: ") + Describe(unmet), false)); continue; }
            if (h is not ISettingHandler s) { lines.Add(new(a, title, d.Device, "", d.Value, a.DelayMs > 0 ? L.F($"Dopo {a.DelayMs / 1000.0:0.#} s") : "", false)); continue; }
            try
            {
                foreach (var t in await s.ResolveAsync(a.Params, Context(p, a, triggers, probe: true), CancellationToken.None))
                {
                    var adapter = _registry.Adapter(t.Key.Kind);
                    var now = await adapter.ReadAsync(t.Key.Id, CancellationToken.None);
                    var note = await _arbiter.OwnerAsync(t.Key) is { } o && o.Name != p.Name ? L.F($"In uso da «{o.Name}» (priorità {o.Priority})") : adapter.AreEqual(now, t.Value) ? L.T("Già impostato") : "";
                    lines.Add(new(a, title, adapter.DescribeResource(t.Key.Id), adapter.Format(now), adapter.Format(t.Value), note, false));
                }
            }
            catch (Exception ex) { lines.Add(new(a, title, d.Device, "", d.Value, Errors.Text(ex), ex is not ResourceUnavailableException)); }
        }
        return lines;
    });

    // ---- Stato per la UI -------------------------------------------------------------

    private void UpdateView()
    {
        var view = new List<ProfileStatus>();
        foreach (var p in _profiles)
        {
            _sessions.TryGetValue(p.Id, out var s);
            var (state, reason) = (p, s) switch
            {
                ({ NeedsReview: true }, _) => (ProfileState.NeedsReview, L.T("Importato: esamina le azioni prima di attivarlo")),
                ({ Enabled: false }, _) => (ProfileState.Disabled, L.T("Profilo disattivato")),
                _ when _paused => (ProfileState.Paused, L.T("Automazioni sospese")),
                _ when !_monitored.Contains(p.Id) => (ProfileState.Idle, L.T("Non reagisce finché non premi «Monitora ora»")),
                (_, null) => (ProfileState.Waiting, p.Matchers.Count == 0 ? L.T("Nessuna applicazione associata") : L.T("L'app non è aperta")),
                (_, { Held: true }) => (ProfileState.Held, L.F($"Fermo fino al prossimo avvio. {s.Reason()}")),
                (_, { Applying: true }) => (ProfileState.Applying, s.Reason()),
                (_, { Error: not null }) => (ProfileState.Failed, s.Error),
                _ => (ProfileState.Active, s!.Reason() + (s.Stale ? L.T(". Le modifiche valgono dal prossimo avvio") : "")),
            };
            view.Add(new ProfileStatus(p.Id, p.Name, state, reason, s?.Since, s?.Focused ?? false));
        }
        bool changed;
        lock (_viewGate) { changed = !_view.SequenceEqual(view); _view = view; }
        if (changed) StatusChanged?.Invoke();
    }
}
