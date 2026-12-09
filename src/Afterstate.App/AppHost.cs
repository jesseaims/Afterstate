using System.IO;
using Afterstate.Core;
using Afterstate.Windows;

namespace Afterstate.App;

/// <summary>Mette insieme motore, archivio e rilevamento. Non dipende da alcuna finestra.</summary>
public sealed class AppHost : IDisposable
{
    public DataStore Store { get; }
    public ActivityLog Log { get; }
    public AppSettings Settings { get; }
    public List<Profile> Profiles { get; }
    public ActionRegistry Registry { get; }
    public AutomationEngine Engine { get; }
    public ProcessMonitor Monitor { get; } = new();
    public ProfileExchange Exchange { get; }

    /// <summary>Notifica da mostrare nell'area di notifica: titolo, testo.</summary>
    public event Action<string, string>? Notification;
    public event Action? ProfilesChanged;
    /// <summary>Un file non è stato scritto: testo da mostrare all'utente.</summary>
    public event Action<string>? SaveFailed;
    /// <summary>File trovati danneggiati all'avvio, da segnalare appena c'è una finestra.</summary>
    public List<string> Damaged { get; } = [];
    private bool _profilesPending, _settingsPending;
    /// <summary>Trovato l'eseguibile da cui leggere l'icona di un profilo.</summary>
    public event Action<Profile>? IconFound;

    public AppHost(string folder)
    {
        Store = new DataStore(folder);
        Directory.CreateDirectory(folder);
        Log = new ActivityLog(Store.LogPath);
        void Warn(string m) { Log.Warn(L.T("Archivio"), m); Damaged.Add(m); }
        Settings = Store.LoadSettings(Warn);
        if (Settings.Language is null)
        {
            Settings.Language = L.Language;
            SaveSettings();
        }
        L.Language = Settings.Language;
        Registry = Catalog.Create(() => Settings, (t, m) => Notification?.Invoke(t, m));
        bool first = !File.Exists(Store.ProfilesPath) && !File.Exists(Store.ProfilesPath + ".bak");
        Profiles = Store.LoadProfiles(Warn) ?? (first ? Catalog.Examples() : []);
        if (first || Damaged.Count > 0) Store.SaveProfiles(Profiles);
        Exchange = new ProfileExchange(Registry);
        Engine = new AutomationEngine(Registry, new ResourceArbiter(Registry, Log, Store.JournalPath), Monitor, new WindowsConditions(), Log);
        Engine.Notify += (level, title, text) =>
        {
            if (level == LogLevel.Error ? Settings.NotifyOnError : Settings.NotifyOnApply) Notification?.Invoke(title, text);
        };
    }

    /// <param name="atLogin">Avviata da Windows all'accesso: parte solo il monitoraggio dei profili che lo chiedono.</param>
    public async Task StartAsync(bool atLogin)
    {
        Log.Info("Afterstate", L.T("Avviata") + (Settings.Paused ? L.T(" con automazioni sospese") : ""));
        Monitor.ProcessesChanged += Engine.RequestRefresh;
        Monitor.ForegroundChanged += Engine.RequestFocusCheck;
        await Engine.StartAsync(Profiles, Settings.Paused, atLogin);
        Monitor.Start(Settings.PollIntervalMs);
    }

    /// <summary>Salva e passa la nuova versione al motore. Va chiamato dal thread della UI.</summary>
    public void SaveProfiles()
    {
        WriteProfiles();
        var copy = Json.Clone(Profiles);
        _ = Task.Run(() => Engine.UpdateProfilesAsync(copy));
        ProfilesChanged?.Invoke();
        _ = FindIconsAsync();
    }

    /// <summary>Cerca gli eseguibili dei profili che indicano solo un nome. Va chiamato dal thread della UI.</summary>
    public async Task FindIconsAsync()
    {
        var missing = Profiles.Where(p => ProfileLogo.Executable(p) is null && ProfileLogo.Names(p).Any()).Select(p => (p.Id, Names: ProfileLogo.Names(p).ToList())).ToList();
        if (missing.Count == 0) return;
        var found = await Task.Run(() =>
        {
            var known = ExeLocator.KnownPaths();
            return missing.Select(m => (m.Id, Path: ExeLocator.Find(m.Names, known))).ToList();
        });
        foreach (var (id, path) in found) if (path is not null) SetIcon(id, path);
    }

    /// <summary>Ricorda dove si trova l'app, se non lo si sapeva già. Va chiamato dal thread della UI.</summary>
    public void SetIcon(Guid id, string path)
    {
        if (Profiles.Find(p => p.Id == id) is not { } p || ProfileLogo.Executable(p) is not null || !ProfileLogo.Fits(p, path)) return;
        p.IconPath = path;
        WriteProfiles(quiet: true);
        IconFound?.Invoke(p);
    }

    public void SaveSettings() => _settingsPending = !TryWrite(Store.SettingsPath, () => Store.SaveSettings(Settings), quiet: false);

    private void WriteProfiles(bool quiet = false) => _profilesPending = !TryWrite(Store.ProfilesPath, () => Store.SaveProfiles(Profiles), quiet);

    /// <summary>Se il disco non collabora le modifiche restano valide in memoria e si riprova più avanti: l'utente deve saperlo.</summary>
    private bool TryWrite(string path, Action write, bool quiet)
    {
        try { write(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var name = Path.GetFileName(path);
            Log.Error(L.T("Archivio"), $"{name}: {Errors.Text(ex)}");
            if (!quiet) SaveFailed?.Invoke(L.F($"Non riesco a scrivere {name} in {Store.Folder}.\n\n{Errors.Text(ex)}\n\nLe modifiche valgono finché Afterstate resta aperta. Riproverò alla prossima modifica e all'uscita."));
            return false;
        }
    }

    public async Task SetPausedAsync(bool paused)
    {
        Settings.Paused = paused;
        SaveSettings();
        await Task.Run(() => Engine.SetPausedAsync(paused));
    }

    public Task SetMonitoredAsync(Guid id, bool on) => Task.Run(() => Engine.SetMonitoredAsync(id, on));

    public Task<int> RestoreAsync() => Task.Run(Engine.RestoreAllAsync);

    public async Task StopAsync(TimeSpan timeout)
    {
        await Engine.StopAsync(timeout).ConfigureAwait(false);
        if (_profilesPending) WriteProfiles(quiet: true);
        if (_settingsPending) TryWrite(Store.SettingsPath, () => Store.SaveSettings(Settings), quiet: true);
        Log.Info("Afterstate", L.T("Chiusa"));
    }

    public void Dispose() => Monitor.Dispose();

    /// <summary>Usato da --restore quando l'app non è in esecuzione.</summary>
    public static async Task<int> RestoreOfflineAsync(string folder)
    {
        var store = new DataStore(folder);
        var log = new ActivityLog(store.LogPath);
        var arbiter = new ResourceArbiter(Catalog.Create(() => new(), (_, _) => { }), log, store.JournalPath);
        int n = await arbiter.RestoreAllAsync();
        log.Info(L.T("Ripristino"), L.F($"--restore: {n} impostazioni esaminate"));
        return arbiter.HasPending ? 1 : 0;
    }
}
