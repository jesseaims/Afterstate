using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Afterstate.Core;
using Afterstate.Windows;

namespace Afterstate.App;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _show, _restore;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private ContextMenu? _menu;
    private bool _exiting, _saveWarning;
    private DateTime _lastError;

    /// <summary>Vero durante l'uscita o la chiusura di Windows: niente più domande all'utente.</summary>
    public static bool Exiting => ((App)Current)._exiting;
    public static AppHost Host { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;
        // Dopo un aggiornamento la versione precedente sta ancora uscendo: si aspetta che finisca.
        int u = Array.IndexOf(args, Updated);
        if (u >= 0 && u + 1 < args.Length && int.TryParse(args[u + 1], out int previous))
            try { using var p = Process.GetProcessById(previous); p.WaitForExit(30_000); } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        int d = Array.IndexOf(args, "--data-dir");
        var folder = d >= 0 && d + 1 < args.Length ? Path.GetFullPath(args[d + 1]) : DataStore.DefaultFolder;
        // Prima di qualunque messaggio. Se i dati sono ancora quelli di JConfiguration, la lingua si legge da lì.
        L.Language = new DataStore(folder == DataStore.DefaultFolder && !Directory.Exists(folder) && Directory.Exists(DataStore.OldFolder) ? DataStore.OldFolder : folder).ReadLanguage();
        // Una sola istanza per cartella dati, così due copie non si contendono le impostazioni.
        bool ownData = folder == DataStore.DefaultFolder;
        var id = InstanceId(folder);
        // I nomi restano quelli di JConfigs: così Afterstate.exe e un vecchio JConfigs.exe non girano mai insieme sugli stessi dati.
        _single = new Mutex(true, $@"Local\{Instance}.{id}", out bool first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{Instance}.{id}.Show");
        _restore = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{Instance}.{id}.Restore");
        bool restoreOnly = args.Contains("--restore");
        if (!first)
        {
            (restoreOnly ? _restore : _show).Set();
            Shutdown();
            return;
        }
        if (ownData && Mutex.TryOpenExisting($@"Local\JConfiguration.{InstanceId(DataStore.OldFolder)}", out var old))
        {
            old.Dispose();
            MessageBox.Show(L.T("È ancora aperta la versione precedente, JConfiguration.\n\nChiudila con «Esci» dal menu della sua icona nell'area di notifica, poi riapri Afterstate: profili e impostazioni verranno ripresi da lì."), "Afterstate", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }
        bool moved = false;
        try { if (ownData) moved = DataStore.MoveOldData(DataStore.OldFolder, folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(L.F($"Impossibile spostare i dati da {DataStore.OldFolder} a {folder}. Chiudi i programmi che usano quella cartella e riprova.\n\n{Errors.Text(ex)}"), "Afterstate", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        if (restoreOnly)
        {
            Shutdown(await Task.Run(() => AppHost.RestoreOfflineAsync(folder)));
            return;
        }

        try { Host = new AppHost(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(L.F($"Impossibile usare la cartella dati {folder}.\n\n{Errors.Text(ex)}"), "Afterstate", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        if (moved) Host.Log.Info(L.T("Archivio"), L.T("Profili e impostazioni ripresi da JConfiguration"));
        DispatcherUnhandledException += (_, x) =>
        {
            Host.Log.Error(L.T("Interfaccia"), x.Exception.ToString());
            x.Handled = true;
            if (DateTime.UtcNow - _lastError < TimeSpan.FromMinutes(1)) return;
            _lastError = DateTime.UtcNow;
            _tray?.Notify(L.T("Errore imprevisto"), L.T("L'ultima operazione potrebbe non essere riuscita. I dettagli sono nella pagina Attività."));
        };
        TaskScheduler.UnobservedTaskException += (_, x) => { Host.Log.Error(L.T("Motore"), x.Exception.ToString()); x.SetObserved(); };

        _tray = new TrayIcon();
        _tray.Open += ShowMain;
        _tray.Menu += ShowMenu;
        _tray.DevicesChanged += OnDevicesChanged;
        _tray.Resumed += () => _ = Task.Run(async () => { await Task.Delay(4000); Invalidate(); await Host.Engine.OnResumeAsync(); });
        Host.Notification += (title, text) => Dispatcher.BeginInvoke(() => _tray.Notify(title, text));
        Host.SaveFailed += text => Dispatcher.BeginInvoke(() => OnSaveFailed(text));
        Host.Engine.StatusChanged += QueueTrayUpdate;
        Host.Engine.AppFound += (id, path) => Dispatcher.BeginInvoke(() => Host.SetIcon(id, path));
        SessionEnding += (_, _) => { if (!_exiting) { _exiting = true; Task.Run(() => Host.StopAsync(TimeSpan.FromSeconds(4))).Wait(4500); } };
        Listen(_show, ShowMain);
        Listen(_restore, () => _ = Host.RestoreAsync());
        UpdateTray();

        // --login arriva solo dalla voce di avvio automatico di Windows; --tray è un avvio manuale senza finestra.
        bool atLogin = args.Contains("--login");
        if (!atLogin && !args.Contains("--tray")) ShowMain();
        await Task.Run(() => Host.StartAsync(atLogin));
        bool updateFailed = args.Contains(UpdateFailed);
        if (u >= 0 && !updateFailed) Host.Log.Info(L.T("Aggiornamento"), L.F($"Ora è in uso la versione {Version.ToString(3)}"));
        await Task.Run(() => UpdateFiles.Clean(Environment.ProcessPath!));
        ReportDamage();
        _started = true;
        if (updateFailed)
        {
            _checked = DateTime.UtcNow; // niente nuova proposta subito dopo un tentativo fallito
            ReportUpdateFailed(L.T("Windows non ha avviato la nuova versione. Potrebbe averla bloccata l'antivirus."));
        }
        _ = OfferUpdateAsync();
        // Con --data-dir è una prova: l'avvio con Windows resta dell'app vera.
        if (ownData) await Task.Run(() => { try { Autostart.Repair(); } catch (Exception ex) { Host.Log.Warn(L.T("Avvio"), Errors.Text(ex)); } });
        UpdateTray();
    }

    /// <summary>Un avviso alla volta, nella finestra se è aperta.</summary>
    private void OnSaveFailed(string text)
    {
        if (_window is null) { _tray?.Notify(L.T("Modifiche non salvate su disco"), text); return; }
        if (_saveWarning) return;
        _saveWarning = true;
        Ui.Info(_window, L.T("Modifiche non salvate su disco"), text);
        _saveWarning = false;
    }

    private void ReportDamage()
    {
        if (Host.Damaged.Count == 0) return;
        var title = L.T("Alcuni dati erano danneggiati");
        if (_window is null) { _tray?.Notify(title, string.Join(". ", Host.Damaged)); return; }
        Ui.Info(_window, title, string.Join("\n", Host.Damaged.Select(m => "• " + m)) + "\n\n" + L.F($"I file illeggibili sono conservati con estensione .corrotto in {Host.Store.Folder}."));
    }

    private const string Instance = "JConfigs";
    private static string InstanceId(string folder) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToLowerInvariant())))[..16];

    private void Listen(EventWaitHandle handle, Action action) =>
        ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => Dispatcher.BeginInvoke(action), null, Timeout.Infinite, executeOnlyOnce: false);

    private static void Invalidate() { Displays.Invalidate(); CoreAudio.Invalidate(); }

    private int _devicesQueued;

    private void OnDevicesChanged()
    {
        Invalidate();
        // Collegare un dispositivo genera molti messaggi: basta un controllo quando si calmano.
        if (Interlocked.Exchange(ref _devicesQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500);
            Interlocked.Exchange(ref _devicesQueued, 0);
            Invalidate();
            await Host.Engine.OnDevicesChangedAsync();
        });
    }

    public void ShowMain()
    {
        if (_exiting) return;
        if (_window is null)
        {
            var w = _window = new MainWindow(Host);
            w.Closed += (_, _) =>
            {
                if (_window != w) return; // sostituita cambiando lingua
                _window = null;
                if (_exiting) return; // «Esci» chiude davvero: niente avviso che l'app resta attiva
                if (!Host.Settings.CloseToTray) { _ = ExitAsync(); return; }
                if (!Host.Settings.TrayHintShown)
                {
                    Host.Settings.TrayHintShown = true;
                    Host.SaveSettings();
                    _tray?.Notify(L.T("Afterstate resta attiva"), L.T("La trovi nell'area di notifica. Da lì puoi sospenderla o uscire."));
                }
                // La finestra viene distrutta, non nascosta: nel tray non restano rendering né timer della UI.
                Dispatcher.BeginInvoke(() => GC.Collect(2, GCCollectionMode.Aggressive, true, true), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            };
            w.Show();
            if (_started) _ = OfferUpdateAsync();
        }
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Cambia lingua subito: ricrea la finestra, mentre il motore e i profili applicati non se ne accorgono.</summary>
    public void SetLanguage(string language)
    {
        if (language == L.Language || _window is not { } old || !old.CanLeave()) return;
        Host.Settings.Language = L.Language = language;
        Host.SaveSettings();
        _window = null;
        ShowMain();
        _window!.TakePlaceOf(old);
        old.Close();
        _ = Host.Engine.RefreshStatusAsync();
        UpdateTray();
    }

    // ---- Aggiornamenti ---------------------------------------------------------------

    private const string Updated = "--updated", UpdateFailed = "--update-failed";
    private bool _started, _checking;
    private DateTime _checked;

    public static Version Version => typeof(App).Assembly.GetName().Version!;

    private static UpdateClient Updates()
    {
        using var key = new StreamReader(typeof(App).Assembly.GetManifestResourceStream("update-public-key.txt")!);
        return new(Version, key.ReadToEnd(), typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateServer")?.Value);
    }

    /// <summary>
    /// Cerca una nuova versione e la propone. Da sola lo fa quando si apre la finestra, al massimo due volte al giorno e senza
    /// disturbare se non riesce. Con <paramref name="asked"/> l'ha chiesto l'utente, che riceve sempre una risposta.
    /// </summary>
    public async Task OfferUpdateAsync(bool asked = false)
    {
        if (_checking || _exiting || _window is null || !asked && (!Host.Settings.CheckUpdates || DateTime.UtcNow - _checked < TimeSpan.FromHours(12))) return;
        _checking = true;
        try
        {
            using var client = Updates();
            Update? update;
            try { update = await Task.Run(() => client.CheckAsync()); }
            catch (UpdateException ex)
            {
                Host.Log.Info(L.T("Aggiornamento"), ex.Message);
                if (asked && _window is { } w) Ui.Info(w, L.T("Controllo non riuscito"), ex.Message);
                return;
            }
            if (update is null)
            {
                _checked = DateTime.UtcNow;
                if (asked && _window is { } w) Ui.Info(w, L.T("Nessun aggiornamento"), L.F($"La {Version.ToString(3)} è l'ultima versione."));
                return;
            }
            // Mai sopra un'altra finestra di dialogo, per esempio durante una prova a tempo.
            while (_window is not null && System.Windows.Interop.ComponentDispatcher.IsThreadModal) await Task.Delay(500);
            if (_window is not { } owner || _exiting) return; // chiusa nel frattempo: si riproverà alla prossima apertura
            _checked = DateTime.UtcNow;
            var exe = Environment.ProcessPath!;
            if (new UpdateWindow(owner, client, update, exe, Version.ToString(3), Applied().Count > 0).ShowDialog() == true) await InstallAsync(exe, update.Manifest.Version);
        }
        finally { _checking = false; }
    }

    private void ReportUpdateFailed(string why)
    {
        if (_window is { } w && Ui.Confirm(w, L.T("Aggiornamento non riuscito"), why + "\n\n" + L.T("Continui a usare la versione attuale. Puoi scaricare quella nuova dal sito."), L.T("Scarica dal sito"))) OpenShell(UpdateClient.Page);
    }

    private async Task InstallAsync(string exe, Version version)
    {
        try { UpdateFiles.Swap(exe); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Host.Log.Error(L.T("Aggiornamento"), Errors.Text(ex));
            UpdateFiles.Clean(exe);
            ReportUpdateFailed(Errors.Text(ex));
            return;
        }
        Host.Log.Info(L.T("Aggiornamento"), L.F($"Installata la versione {version.ToString(3)}, riavvio"));
        await ExitAsync(() =>
        {
            var args = new List<string> { Updated, Environment.ProcessId.ToString() };
            if (Host.Store.Folder != DataStore.DefaultFolder) args.AddRange(["--data-dir", Host.Store.Folder]);
            try { Process.Start(new ProcessStartInfo(exe, args))?.Dispose(); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Per esempio bloccata dall'antivirus: torna la versione che funzionava.
                Host.Log.Error(L.T("Aggiornamento"), ex.Message);
                args.Add(UpdateFailed);
                try { UpdateFiles.Undo(exe); Process.Start(new ProcessStartInfo(exe, args))?.Dispose(); }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Host.Log.Error(L.T("Aggiornamento"), Errors.Text(x)); }
            }
        });
    }

    // ---- Area di notifica ------------------------------------------------------------

    private int _trayQueued;

    private void QueueTrayUpdate()
    {
        if (Interlocked.Exchange(ref _trayQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref _trayQueued, 0); UpdateTray(); });
    }

    private static List<string> Applied() => [.. Host.Engine.Status.Where(s => s.State is ProfileState.Active or ProfileState.Applying).Select(s => s.Name)];

    private void UpdateTray()
    {
        bool paused = Host.Settings.Paused;
        var applied = Applied();
        _tray?.Update(paused, "Afterstate · " + (paused ? L.T("automazioni sospese") : applied.Count > 0 ? L.T("applicati: ") + string.Join(", ", applied) : L.T("monitoraggio attivo")));
    }

    private void ShowMenu()
    {
        if (_menu is { IsOpen: true }) { _menu.IsOpen = false; return; }
        bool paused = Host.Settings.Paused;
        _menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        Add(paused ? L.T("Automazioni sospese") : L.T("Monitoraggio attivo"), paused ? "" : "", null);
        var applied = Applied();
        if (applied.Count == 0) Add(L.T("Nessun profilo applicato"), "", null);
        foreach (var name in applied) Add(name, "", null);
        foreach (var s in Host.Engine.Status.Where(s => s.State == ProfileState.Idle).Take(10)) Add(L.F($"Monitora «{s.Name}»"), "\uE768", () => _ = Host.SetMonitoredAsync(s.Id, true));
        _menu.Items.Add(new Separator());
        Add(L.T("Apri Afterstate"), "", ShowMain);
        Add(paused ? L.T("Riprendi automazioni") : L.T("Sospendi automazioni"), paused ? "" : "", () => _ = Host.SetPausedAsync(!paused));
        Add(L.T("Ripristina impostazioni"), "", async () =>
        {
            int n = await Host.RestoreAsync();
            _tray?.Notify(L.T("Ripristino completato"), n == 0 ? L.T("Non c'era nulla da ripristinare.") : L.F($"Impostazioni riportate ai valori originali: {n}."));
        });
        _menu.Items.Add(new Separator());
        Add(L.T("Esci"), "", () => _ = ExitAsync());
        _menu.Closed += (_, _) => _menu = null;
        _tray!.Foreground(); // necessario perché il menu si chiuda cliccando altrove
        _menu.IsOpen = true;

        void Add(string text, string glyph, Action? click)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 },
                Icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph") },
                IsEnabled = click is not null,
            };
            if (click is not null) item.Click += (_, _) => click();
            _menu.Items.Add(item);
        }
    }

    /// <param name="last">Da fare a impostazioni ripristinate, subito prima di terminare.</param>
    public async Task ExitAsync(Action? last = null)
    {
        if (_exiting || _window?.CanLeave() == false) return;
        _exiting = true;
        _window?.Close();
        await Task.Run(() => Host.StopAsync(TimeSpan.FromSeconds(8)));
        _tray?.Dispose();
        Host.Dispose();
        last?.Invoke();
        Shutdown();
    }

    public static void OpenShell(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
}
