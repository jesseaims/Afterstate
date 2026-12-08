using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using JConfigs.Core;
using JConfigs.Windows;
using Microsoft.Win32;

namespace JConfigs.App;

/// <summary>
/// Elenco a sinistra, profilo a destra. Si lavora su una bozza: il motore vede le modifiche solo dopo «Salva».
/// Fa eccezione «Profilo abilitato», che vale subito.
/// </summary>
public partial class ProfilesPage : UserControl, IPage
{
    private const double ListWidth = 280;
    public static readonly DependencyProperty NarrowProperty = DependencyProperty.Register(nameof(Narrow), typeof(bool), typeof(ProfilesPage));
    /// <summary>Poco spazio per il profilo: la linea di ripristino va sotto il testo.</summary>
    public bool Narrow { get => (bool)GetValue(NarrowProperty); set => SetValue(NarrowProperty, value); }

    public static readonly DependencyProperty StackedProperty = DependencyProperty.Register(nameof(Stacked), typeof(bool), typeof(ProfilesPage));
    /// <summary>Ancora meno spazio: le cifre vanno sotto la scrivania, in riga.</summary>
    public bool Stacked { get => (bool)GetValue(StackedProperty); set => SetValue(StackedProperty, value); }

    private readonly AppHost _host;
    private Profile? _stored;
    private string _storedJson = "";
    private bool _loading, _filling, _overlay;
    private ActionRow? _open;
    private ImageSource? _icon;
    private bool _playing;
    private readonly Dictionary<string, Size> _native = [];

    public Profile? Draft { get; private set; }
    public ActionRegistry Registry => _host.Registry;
    public event Action? SettingsRequested;

    public ProfilesPage(AppHost host)
    {
        _host = host;
        InitializeComponent();
        RunningBox.ItemsSource = new[] { L.T("Applica tutte le azioni"), L.T("Applica solo le impostazioni"), L.T("Ignora fino al prossimo avvio") };
        Show(host.Profiles.FirstOrDefault());
        List.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (_overlay && ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is not null) Dispatcher.BeginInvoke(HideOverlay, DispatcherPriority.Background);
        };
        List.KeyDown += (_, e) => { if (e.Key == Key.Enter) { HideOverlay(); NameBox.Focus(); e.Handled = true; } };
    }

    private Window Window => Window.GetWindow(this)!;

    // ---- Elenco ----------------------------------------------------------------------

    /// <summary>Riempie l'elenco. Cercare non cambia il profilo aperto, anche se esce dai risultati.</summary>
    private void FillList()
    {
        var q = Search.Text.Trim();
        bool Match(Profile p) => q.Length == 0 || p.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
            || p.Matchers.Exists(m => m.Value.Contains(q, StringComparison.OrdinalIgnoreCase) || m.ChildName.Contains(q, StringComparison.OrdinalIgnoreCase));
        var rows = _host.Profiles.Where(Match).Select(p => new ProfileRow(p)).ToList();
        _filling = true;
        foreach (var r in rows) _ = r.LoadIcon();
        List.ItemsSource = rows;
        List.SelectedItem = rows.Find(r => r.Profile.Id == _stored?.Id);
        if (List.SelectedItem is not null) List.ScrollIntoView(List.SelectedItem);
        _filling = false;
        EmptyList.Text = q.Length > 0 ? L.T("Nessun profilo corrisponde alla ricerca") : L.T("Non ci sono profili");
        EmptyList.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
    }

    public void Refresh()
    {
        var status = _host.Engine.Status.ToDictionary(s => s.Id);
        foreach (ProfileRow r in List.Items) r.Update(status.GetValueOrDefault(r.Profile.Id));
        if (_stored is null || Draft is null) return;
        var sel = new ProfileRow(_stored);
        sel.Update(status.GetValueOrDefault(_stored.Id));
        StateDot.Fill = sel.Color;
        StateReason.Text = sel.StateText + (sel.Reason.Length > 0 && sel.State != ProfileState.Disabled ? "  ·  " + sel.Reason : "");
        StateReason.ToolTip = StateReason.Text;
        _playing = sel.State is ProfileState.Active or ProfileState.Applying;
        ShowDesk();
        bool idle = sel.State == ProfileState.Idle;
        MonitorButton.Visibility = sel.State is ProfileState.Disabled or ProfileState.NeedsReview or ProfileState.Paused ? Visibility.Collapsed : Visibility.Visible;
        MonitorButton.Content = idle ? L.T("Monitora ora") : L.T("Interrompi");
        AutomationProperties.SetName(MonitorButton, idle ? L.T("Monitora ora") : L.T("Interrompi monitoraggio"));
        MonitorButton.Style = idle ? Ui.Style("Primary") : (Style)FindResource(typeof(Button));
        MonitorButton.ToolTip = idle ? L.T("Inizia a cercare questa app, solo per la sessione corrente") : L.T("Interrompe il monitoraggio per la sessione corrente. Se il profilo è applicato, ripristina i valori");
        ShowLoginHint();
    }

    private void ShowLoginHint()
    {
        bool global = Autostart.IsEnabled;
        LoginHint.Text = !global ? L.T("Non partirà da solo: in Impostazioni «Avvia JConfigs con Windows» è spento.")
            : LoginSwitch.IsChecked != true ? L.T("Dopo l'accesso resta fermo finché non premi «Monitora ora»")
            : EnabledSwitch.IsChecked != true ? L.T("Non partirà finché «Profilo abilitato» è spento")
            : L.T("Dopo l'accesso cerca l'app, le azioni partono solo quando la trova");
        LoginHint.Foreground = Ui.Brush(!global && LoginSwitch.IsChecked == true ? "Amber" : "Muted");
        // Un collegamento non ha Visibility: si toglie dal testo quando non serve.
        LoginSettings.Inlines.Clear();
        if (!global) LoginSettings.Inlines.Add(L.T("Apri Impostazioni"));
        LoginSettings.Focusable = !global;
    }

    private void OnSearch(object sender, TextChangedEventArgs e) { if (List is not null) FillList(); }

    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Enter) || List.Items.Count == 0) return;
        e.Handled = true;
        if (List.SelectedItem is null || e.Key == Key.Enter) List.SelectedIndex = 0;
        List.UpdateLayout();
        (List.ItemContainerGenerator.ContainerFromItem(List.SelectedItem) as ListBoxItem)?.Focus();
    }

    private void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || List.SelectedItem is not ProfileRow r || r.Profile.Id == _stored?.Id) return;
        var id = r.Profile.Id;
        if (!Dirty) { Show(r.Profile, refill: false); return; }
        // La selezione torna sul profilo aperto finché l'utente non ha deciso cosa fare delle modifiche.
        _filling = true;
        List.SelectedItem = List.Items.Cast<ProfileRow>().FirstOrDefault(x => x.Profile.Id == _stored?.Id);
        _filling = false;
        Dispatcher.BeginInvoke(() => { if (CanLeave()) Show(_host.Profiles.Find(p => p.Id == id)); });
    }

    // ---- Finestra stretta --------------------------------------------------------------

    private void OnSize(object sender, SizeChangedEventArgs e)
    {
        bool overlay = ActualWidth < 800;
        double detail = ActualWidth - (overlay ? 0 : ListWidth);
        Narrow = detail < 700;
        // Affiancati se c'è spazio, altrimenti uno sotto l'altro.
        bool stacked = Stacked = detail < 620;
        Switches.ColumnDefinitions.Clear();
        if (!stacked) for (int i = 0; i < 2; i++) Switches.ColumnDefinitions.Add(new());
        Grid.SetColumn(NativeCell, stacked ? 0 : 1);
        Grid.SetRow(NativeCell, stacked ? 1 : 0);
        Grid.SetColumn(Figures, stacked ? 0 : 1);
        Grid.SetRow(Figures, stacked ? 1 : 0);
        Figures.Margin = stacked ? new Thickness(0, 20, 0, 4) : new Thickness(32, 0, 0, 0);
        if (overlay == _overlay && e.PreviousSize.Width > 0) return;
        _overlay = overlay;
        ListColumn.Width = new GridLength(overlay ? 0 : ListWidth);
        ShowList.Visibility = ShowListEmpty.Visibility = HideList.Visibility = overlay ? Visibility.Visible : Visibility.Collapsed;
        Motion.Drawer(ListPane, Scrim, open: !overlay, animate: false);
        Scrim.Visibility = Visibility.Collapsed;
    }

    private void OnShowList(object sender, RoutedEventArgs e) => FocusSearch();
    private void OnHideList(object sender, RoutedEventArgs e) { HideOverlay(); ShowList.Focus(); }

    private void HideOverlay()
    {
        if (_overlay) Motion.Drawer(ListPane, Scrim, open: false);
    }

    public void FocusSearch()
    {
        if (_overlay) Motion.Drawer(ListPane, Scrim, open: true);
        Dispatcher.BeginInvoke(() => { Search.Focus(); Search.SelectAll(); }, DispatcherPriority.Loaded);
    }

    private void OnPageKey(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && e.Key == Key.S) { if (Dirty) Save(); e.Handled = true; }
        else if (ctrl && e.Key == Key.N)
        {
            FocusSearch();
            Dispatcher.BeginInvoke(() => OnAddApp(AddButton, e), DispatcherPriority.Background);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _overlay && ListPane is { IsVisible: true, IsHitTestVisible: true }) { HideOverlay(); ShowList.Focus(); e.Handled = true; }
    }

    // ---- Bozza ---------------------------------------------------------------------------

    private static string Serialize(Profile p) => JsonSerializer.Serialize(p, Json.Compact);
    public bool Dirty => Draft is not null && (_open?.Editor?.Error.Length > 0 || Serialize(Draft) != _storedJson);

    /// <summary>Profili salvati, con la bozza al posto della versione precedente.</summary>
    public List<Profile> ProfilesWithDraft() => [.. _host.Profiles.Select(p => p.Id == Draft?.Id ? Draft! : p)];

    private void Show(Profile? p, bool refill = true, bool openApp = false)
    {
        bool other = p?.Id != _stored?.Id;
        _stored = p;
        Draft = p is null ? null : Json.Clone(p);
        _storedJson = Draft is null ? "" : Serialize(Draft);
        _open = null;
        Detail.Visibility = p is null ? Visibility.Collapsed : Visibility.Visible;
        NoSelection.Visibility = p is null ? Visibility.Visible : Visibility.Collapsed;
        if (Draft is { } d)
        {
            _loading = Motion.Quiet = true;
            if (other) (_icon, _playing) = (null, false);
            NameBox.Text = d.Name;
            EnabledSwitch.IsChecked = d.Enabled;
            LoginSwitch.IsChecked = d.MonitorAtLogin;
            NativeSwitch.IsChecked = d.WindowsOnly;
            PriorityBox.Text = d.Priority.ToString();
            GraceBox.Text = (d.ExitGraceMs / 1000.0).ToString("0.##");
            RunningBox.SelectedIndex = d.AlreadyRunning switch { AlreadyRunningBehavior.Everything => 0, AlreadyRunningBehavior.SettingsOnly => 1, _ => 2 };
            NotesBox.Text = d.Notes;
            AppFold.IsExpanded = openApp;
            TabStart.IsChecked = true;
            _loading = false;
            LoadMatchers();
            LoadSections();
            ShowDesk(animate: false);
            Motion.Quiet = false;
            if (other) { Scroll.ScrollToTop(); Motion.Enter(Body); }
        }
        if (refill) FillList(); else Refresh();
        UpdateBar();
    }

    public void Open(Guid? id) { if (_host.Profiles.Find(p => p.Id == id) is { } p) Show(p); }

    /// <summary>Qualcosa nella bozza è cambiato: aggiorna testi e barra senza ricreare le righe aperte.</summary>
    public void Touched()
    {
        if (_loading || Draft is null) return;
        foreach (SectionRow s in Sections.Items) foreach (var r in s.Actions) r.RaiseAll();
        ShowCounts();
        ShowDesk();
        UpdateBar();
        ShowLoginHint();
    }

    private void UpdateBar() => SaveBar.Open = Dirty;

    /// <summary>Vero se si può lasciare il profilo: nessuna modifica, salvata oppure scartata.</summary>
    public bool CanLeave()
    {
        if (!Dirty || App.Exiting) return true;
        switch (Ui.AskSave(Window, Draft!.Name))
        {
            case true: return Save();
            case false: Show(_stored); return true;
            default: return false;
        }
    }

    private void OnSave(object sender, RoutedEventArgs e) => Save();
    private void OnDiscard(object sender, RoutedEventArgs e) => Show(_stored);

    private bool Save()
    {
        if (Draft is not { } d || _stored is null) return true;
        if (_open?.Editor?.Error is { Length: > 0 } unfinished) { Ui.Info(Window, L.T("Controlla l'azione aperta"), unfinished); return false; }
        var next = Json.Clone(d);
        ProfileExchange.Normalize(next);
        if (next.Enabled && Registry.Validate(next) is { Count: > 0 } errors)
        {
            Ui.Info(Window, L.T("Il profilo non è completo"), L.T("Correggi questi punti oppure spegni «Profilo abilitato» per salvarlo com'è.\n\n") + string.Join("\n", errors.Select(x => "• " + x)));
            return false;
        }
        _host.Profiles[_host.Profiles.FindIndex(p => p.Id == next.Id)] = next;
        _host.SaveProfiles();
        // La riga aperta e la posizione restano dove sono: alla bozza manca solo la pulizia degli spazi.
        _stored = next;
        (d.Name, d.Matchers) = (next.Name, Json.Clone(next.Matchers));
        _storedJson = Serialize(d);
        _loading = true;
        if (NameBox.Text != next.Name) NameBox.Text = next.Name;
        _loading = false;
        LoadMatchers();
        FillList();
        UpdateBar();
        return true;
    }

    // ---- Dettaglio -------------------------------------------------------------------

    private void LoadMatchers()
    {
        var d = Draft!;
        Matchers.ItemsSource = d.Matchers.Select(m => new MatcherRow(m, d, () => { ShowApp(); Touched(); })).ToList();
        ShowApp();
    }

    // ---- Logo ------------------------------------------------------------------------

    /// <summary>Mostra il logo della bozza, quindi anche una scelta non ancora salvata.</summary>
    private async void ShowLogo()
    {
        var d = Draft!;
        var icon = await AppIcons.For(d);
        if (Draft != d) return;
        LogoImage.Source = _icon = icon;
        ShowDesk();
        LogoLetter.Text = icon is null && d.Name.Trim() is { Length: > 0 } n ? n[..1].ToUpperInvariant() : "";
    }

    /// <summary>L'app ha trovato da sola un'icona: non è una modifica dell'utente e non va segnalata come tale.</summary>
    public void OnIconFound(Profile p)
    {
        if (Draft is { } d && d.Id == p.Id)
        {
            var saved = JsonSerializer.Deserialize<Profile>(_storedJson, Json.Compact)!;
            d.IconPath = saved.IconPath = p.IconPath;
            _storedJson = Serialize(saved);
            ShowLogo();
        }
        foreach (ProfileRow r in List.Items) if (r.Profile.Id == p.Id) _ = r.LoadIcon();
    }

    private void OnLogo(object sender, RoutedEventArgs e) => Ui.Menu(LogoButton,
        (L.T("Scegli un'immagine…"), "\uE91B", () => PickLogo(L.T("Immagini|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico;*.tif;*.tiff;*.webp"))),
        (L.T("Usa l'icona di un altro programma…"), "\uE7AC", () => PickLogo(L.T("Applicazioni|*.exe"))),
        ("", "", null),
        (L.T("Torna all'icona dell'app"), "\uE7A7", Draft?.Logo.Length > 0 ? () => SetLogo("") : null));

    private async void PickLogo(string filter)
    {
        var d = Draft;
        var dialog = new OpenFileDialog { Filter = filter, Title = L.T("Logo del profilo") };
        if (d is null || dialog.ShowDialog(Window) != true) return;
        var logo = await Task.Run(() => AppIcons.Import(dialog.FileName));
        if (Draft != d) return;
        if (logo is null) Ui.Info(Window, L.T("Logo non utilizzabile"), L.F($"Non riesco a leggere un'immagine da «{Path.GetFileName(dialog.FileName)}». Prova con un file PNG o JPG."));
        else SetLogo(logo);
    }

    private void SetLogo(string logo)
    {
        Draft!.Logo = logo;
        ShowLogo();
        Touched();
    }

    // ---- Scrivania ---------------------------------------------------------------------

    private sealed record Figure(string Value, string Label);
    /// <summary>Le impostazioni che si leggono meglio a colpo d'occhio, dalla più visibile.</summary>
    private static readonly string[] Headline = ["display.mode", "audio.output", "mouse.razer.dpi", "pointer.speed", "audio.app", "audio.input", "display.scale"];

    /// <summary>Disegna e riassume ciò che le azioni di avvio cambierebbero davvero: quelle spente o bloccate non contano.</summary>
    private async void ShowDesk(bool animate = true)
    {
        if (Draft is not { } d) return;
        var live = d.OnStart.Where(a => a.Enabled && Registry.Blocked(d, a) is null).ToList();
        var shown = Headline.Select(t => live.Find(a => a.Type == t)).OfType<ActionItem>().Select(a => new ActionRow(a, ProfileEvent.Start, this)).Where(x => x.Value.Length > 0).Take(3).ToList();
        FigureList.ItemsSource = shown.Select(x => new Figure(x.Value, x.Title + (x.ValueRest.Length > 0 ? ", " + x.ValueRest : ""))).ToList();
        int more = live.Count - shown.Count;
        FigureMore.Text = live.Count == 0 ? L.T("Nessuna azione attiva all'avvio") : more == 0 ? "" : shown.Count == 0 ? (more == 1 ? L.T("1 azione all'avvio") : L.F($"{more} azioni all'avvio")) : more == 1 ? L.T("e un'altra azione") : L.F($"e altre {more} azioni");

        var screen = live.Find(a => a.Type == "display.mode");
        var sound = live.Find(a => a.Type is "audio.output" or "audio.app" && (a.Params.OptInt("volume") is not null || a.Params.OptBool("mute") is not null));
        var id = screen?.Params.Str("monitor") ?? "primary";
        void Draw() => Scene.Show(new(_native.GetValueOrDefault(id, DeskState.Empty.Native), DisplayMode.Parse(screen?.Params.Str("mode") ?? "") is { } m ? new Size(m.Width, m.Height) : null, screen?.Params.Str("scaling") ?? "",
            sound is null ? null : sound.Params.OptBool("mute") == true ? 0 : sound.Params.OptInt("volume") ?? 50, live.Exists(a => a.Type is "mouse.razer.dpi" or "pointer.speed"), d.Enabled, _playing, _icon), animate);
        Draw();
        if (_native.ContainsKey(id)) return;
        _native[id] = DeskState.Empty.Native;
        // Le proporzioni vere del monitor: la modalità più grande che dichiara.
        var best = await Task.Run(() =>
        {
            try { return Displays.TryFind(id) is { } m ? Displays.Modes(m).MaxBy(x => (long)x.Width * x.Height) : null; }
            catch (ResourceUnavailableException) { return null; }
        });
        if (best is null) return;
        _native[id] = new Size(best.Width, best.Height);
        if (Draft == d) ShowDesk(animate);
    }

    private void ShowApp()
    {
        var d = Draft!;
        ShowLogo();
        var names = d.Matchers.Select(m => Path.GetFileName(m.Value.Trim())).Where(n => n.Length > 0).ToList();
        AppSummary.Text = "  ·  " + (names.Count == 0 ? L.T("nessun eseguibile") : names[0] + (names.Count == 2 ? L.T(" e un altro") : names.Count > 2 ? L.F($" e altri {names.Count - 1}") : "")) + L.F($"  ·  priorità {d.Priority}");
        bool sameApp = names.Exists(n => Path.GetFileNameWithoutExtension(n).Equals("ROB RUN", StringComparison.OrdinalIgnoreCase));
        ScriptNotice.Visibility = sameApp && (LegacyScript.IsRunning || LegacyScript.IsInstalled) ? Visibility.Visible : Visibility.Collapsed;
        ScriptText.Text = L.T("Lo script RobrunStretch è ancora ") + (LegacyScript.IsRunning ? L.T("in esecuzione") : L.T("impostato per partire con Windows")) +
            L.T(" e cambia le stesse impostazioni. Prima di abilitare questo profilo apri la cartella dello script ed esegui «Disinstalla avvio automatico.bat».");
    }

    private ProfileEvent[] TabEvents => TabExit.IsChecked == true ? [ProfileEvent.Exit] : TabFocus.IsChecked == true ? [ProfileEvent.Focus, ProfileEvent.Blur] : [ProfileEvent.Start];

    private void LoadSections()
    {
        if (Draft is not { } d) return;
        var keep = _open?.Item;
        _open = null;
        SectionRow Section(ProfileEvent e)
        {
            var (name, hint) = e switch
            {
                ProfileEvent.Start => (L.T("Azioni"), L.T("Partono in ordine quando si apre la prima istanza")),
                ProfileEvent.Exit => (L.T("Azioni aggiuntive"), L.T("Partono dopo i ripristini, quando si chiude l'ultima istanza")),
                ProfileEvent.Focus => (L.T("Entrata in primo piano"), L.T("Opzionale, vale solo mentre la finestra dell'app è in primo piano")),
                _ => (L.T("Uscita dal primo piano"), L.T("Opzionale, quando passi a un'altra finestra anche se l'app resta aperta")),
            };
            return new(e, name, hint, [.. d.ActionsFor(e).Select(a => new ActionRow(a, e, this))]);
        }
        var sections = TabEvents.Select(Section).ToList();
        Sections.ItemsSource = sections;
        if (keep is not null && sections.SelectMany(s => s.Actions).FirstOrDefault(r => r.Item == keep) is { } row) Expand(row, scroll: false);
        ReviewNotice.Visibility = d.NeedsReview ? Visibility.Visible : Visibility.Collapsed;
        ShowCounts();
    }

    private void ShowCounts()
    {
        var d = Draft!;
        TabStart.Tag = d.OnStart.Count.ToString();
        TabExit.Tag = d.OnExit.Count.ToString();
        TabFocus.Tag = (d.OnFocus.Count + d.OnBlur.Count).ToString();
        foreach (var t in new[] { TabStart, TabExit, TabFocus }) AutomationProperties.SetHelpText(t, L.F($"Azioni: {t.Tag}"));
        RestorePanel.Visibility = TabExit.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (TabExit.IsChecked != true) return;
        var rows = d.OnStart.Where(a => a.Enabled && a.Restore != RestoreMode.Keep && Registry.Find(a.Type) is ISettingHandler && Registry.Blocked(d, a) is null)
            .Select(a => new ActionRow(a, ProfileEvent.Start, this))
            .Select(r => new RestoreRow(r.Title, r.DevicePart, r.Item.Restore == RestoreMode.Explicit ? " → " + r.RestoreValue : L.T(" → valore precedente"), r.Item)).ToList();
        Restores.ItemsSource = rows;
        RestoreHint.Text = rows.Count > 0 ? L.T("Già compresi nelle azioni di «All'avvio»: non serve aggiungerli. Premi una riga per modificarla.")
            : L.T("Nessuno. Per averne uno, premi la linea accanto a un'azione di «All'avvio» finché torna giù.");
    }

    private void OnTab(object sender, RoutedEventArgs e)
    {
        if (_loading || Draft is null) return;
        LoadSections();
        UpdateBar();
        Motion.Enter(Sections);
        Motion.Enter(RestorePanel);
    }

    private void OnRestoreOpen(object sender, RoutedEventArgs e)
    {
        var item = ((RestoreRow)((FrameworkElement)sender).DataContext).Item;
        TabStart.IsChecked = true;
        if (RowOf(item) is { } r) Expand(r);
    }

    private void OnHeaderChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || Draft is not { } d) return;
        bool native = NativeSwitch.IsChecked == true, modeChanged = native != d.WindowsOnly;
        d.Name = NameBox.Text;
        d.MonitorAtLogin = LoginSwitch.IsChecked == true;
        d.WindowsOnly = native;
        if (int.TryParse(PriorityBox.Text, out var n)) d.Priority = Math.Clamp(n, 0, 100);
        if (double.TryParse(GraceBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var g)) d.ExitGraceMs = (int)Math.Clamp(g * 1000, 0, 60_000);
        d.AlreadyRunning = RunningBox.SelectedIndex switch { 0 => AlreadyRunningBehavior.Everything, 1 => AlreadyRunningBehavior.SettingsOnly, _ => AlreadyRunningBehavior.Ignore };
        d.Notes = NotesBox.Text;
        ShowApp();
        if (modeChanged) LoadSections(); // l'editor aperto cambia disponibilità
        Touched();
    }

    /// <summary>Uscendo dal campo mostra il valore realmente usato.</summary>
    private void OnNumbersDone(object sender, RoutedEventArgs e)
    {
        if (Draft is not { } d) return;
        _loading = true;
        PriorityBox.Text = d.Priority.ToString();
        GraceBox.Text = (d.ExitGraceMs / 1000.0).ToString("0.##");
        _loading = false;
    }

    private void OnEnabled(object sender, RoutedEventArgs e)
    {
        if (_loading || Draft is not { } d) return;
        bool on = EnabledSwitch.IsChecked == true;
        bool script = ScriptNotice.Visibility == Visibility.Visible;
        if (!on || (!d.NeedsReview && !script)) { Enable(on); return; }
        SetSwitch(false);
        // Differito: una finestra modale aperta dentro il comando bloccherebbe i lettori dello schermo.
        Dispatcher.BeginInvoke(() =>
        {
            if (Draft != d || (d.NeedsReview && !Review())) return;
            if (script && !Ui.Confirm(Window, L.T("Lo script ROB RUN è ancora attivo"),
                L.T("JConfigs e lo script cambierebbero insieme risoluzione e DPI, con risultati imprevedibili alla chiusura del gioco. Conviene prima eseguire «Disinstalla avvio automatico.bat» nella cartella dello script."), L.T("Abilita comunque"))) return;
            SetSwitch(true);
            Enable(true);
        });
    }

    private void SetSwitch(bool value) { _loading = true; EnabledSwitch.IsChecked = value; _loading = false; }

    /// <summary>
    /// Accende o spegne subito il profilo salvato. Le altre modifiche restano nella bozza, in attesa di «Salva»:
    /// se il profilo può funzionare solo con quelle, anche l'accensione aspetta.
    /// </summary>
    private void Enable(bool on)
    {
        var d = Draft!;
        var saved = JsonSerializer.Deserialize<Profile>(_storedJson, Json.Compact)!;
        (saved.Enabled, saved.NeedsReview) = (d.Enabled, d.NeedsReview);
        bool edited = _open?.Editor?.Error.Length > 0 || Serialize(saved) != Serialize(d);
        // L'approvazione vale per le azioni mostrate: con altre modifiche in corso non passa alla versione salvata.
        if (edited) saved.NeedsReview = _stored!.NeedsReview;
        saved.Enabled = on;
        var errors = on ? Registry.Validate(saved) : [];
        if (on && !edited && errors.Count > 0)
        {
            SetSwitch(false);
            // Differito come sopra.
            Dispatcher.BeginInvoke(() => Ui.Info(Window, L.T("Il profilo non è completo"), L.T("Correggi questi punti per abilitarlo.\n\n") + string.Join("\n", errors.Select(x => "• " + x))));
            return;
        }
        d.Enabled = on;
        if (!on || (errors.Count == 0 && !saved.NeedsReview))
        {
            (_stored!.Enabled, _stored.NeedsReview) = (on, saved.NeedsReview);
            _storedJson = Serialize(saved);
            _host.SaveProfiles();
        }
        Touched();
        Refresh();
    }

    private async void OnMonitor(object sender, RoutedEventArgs e)
    {
        if (_stored is not { } p) return;
        bool idle = _host.Engine.Status.FirstOrDefault(s => s.Id == p.Id)?.State == ProfileState.Idle;
        MonitorButton.IsEnabled = false;
        await _host.SetMonitoredAsync(p.Id, idle);
        MonitorButton.IsEnabled = true;
        Refresh();
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    // ---- Comandi sul profilo -----------------------------------------------------------

    private void OnAddApp(object sender, RoutedEventArgs e) => Ui.Menu(AddButton,
        (L.T("Scegli un file .exe…"), "", () => { if (CanLeave() && PickExe() is { } m) AddProfile(m); }),
        (L.T("Dai processi aperti…"), "", () => { if (CanLeave() && PickProcess() is { } m) AddProfile(m); }),
        (L.T("Scrivi il nome dell'eseguibile"), "", () => { if (CanLeave()) AddProfile(new() { Kind = MatchKind.Name }); }),
        ("", "", null),
        (L.T("Importa profilo…"), "", () => { if (CanLeave()) Import(); }));

    private void AddProfile(ProcessMatcher m)
    {
        var name = Path.GetFileNameWithoutExtension(m.Value);
        Add(new Profile { Name = name.Length > 0 ? name : L.T("Nuova applicazione"), Matchers = [m] }, _host.Profiles.Count, openApp: name.Length == 0);
    }

    private void Add(Profile p, int index, bool openApp = false)
    {
        _host.Profiles.Insert(index, p);
        _host.SaveProfiles();
        Search.Text = "";
        Show(p, openApp: openApp);
        HideOverlay();
        Dispatcher.BeginInvoke(() => { NameBox.Focus(); NameBox.SelectAll(); }, DispatcherPriority.Loaded);
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (_stored is not { } p) return;
        int i = _host.Profiles.IndexOf(p);
        Ui.Menu(MoreButton,
            (L.T("Duplica"), "", () => { if (CanLeave()) Add(ProfileExchange.Duplicate(_stored!, _stored!.Name + L.T(" (copia)")), i + 1); }),
            (L.T("Esporta…"), "", () => { if (CanLeave()) Export(); }),
            (L.T("Sposta più in alto nell'elenco"), "", i > 0 ? () => MoveProfile(-1) : null),
            (L.T("Sposta più in basso nell'elenco"), "", i < _host.Profiles.Count - 1 ? () => MoveProfile(1) : null),
            ("", "", null),
            (L.T("Elimina…"), "", Delete));
    }

    private void Delete()
    {
        if (_stored is not { } p || !Ui.Confirm(Window, L.F($"Eliminare «{p.Name}»?"), L.T("Se il profilo è applicato, le sue impostazioni vengono prima rilasciate. L'eliminazione non si può annullare."), L.T("Elimina"))) return;
        int i = _host.Profiles.IndexOf(p);
        _host.Profiles.Remove(p);
        _host.SaveProfiles();
        Show(_host.Profiles.ElementAtOrDefault(Math.Min(i, _host.Profiles.Count - 1)));
    }

    private void Export()
    {
        var p = _stored!;
        var d = new SaveFileDialog { Filter = L.T("Profilo JConfigs|*.json"), FileName = string.Concat(p.Name.Split(Path.GetInvalidFileNameChars())) + ".json" };
        if (d.ShowDialog(Window) != true) return;
        try { AtomicFile.Write(d.FileName, ProfileExchange.Export([p]), backup: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Ui.Info(Window, L.T("Esportazione non riuscita"), Errors.Text(ex)); }
    }

    private void Import()
    {
        var d = new OpenFileDialog { Filter = L.T("Profili JConfigs|*.json|Tutti i file|*.*") };
        if (d.ShowDialog(Window) != true) return;
        try
        {
            var r = _host.Exchange.ImportFile(d.FileName);
            _host.Profiles.AddRange(r.Profiles);
            _host.SaveProfiles();
            Search.Text = "";
            Show(r.Profiles[0]);
            HideOverlay();
            Ui.Info(Window, r.Profiles.Count == 1 ? L.T("Profilo importato") : L.F($"{r.Profiles.Count} profili importati"),
                L.T("I profili importati sono disabilitati e non vengono monitorati all'accesso. Controlla applicazioni e azioni prima di abilitarli.") + (r.Warnings.Count > 0 ? L.T("\n\nDa completare:\n") + string.Join("\n", r.Warnings.Select(w => "• " + w)) : ""));
        }
        catch (Exception ex) when (ex is ImportException or IOException or UnauthorizedAccessException) { Ui.Info(Window, L.T("Importazione non riuscita"), Errors.Text(ex)); }
    }

    private void OnReview(object sender, RoutedEventArgs e) => Review();

    private bool Review()
    {
        var p = Draft!;
        var lines = Enum.GetValues<ProfileEvent>().SelectMany(ev => p.ActionsFor(ev).Select(a => (ev, a)))
            .Where(x => Registry.Find(x.a.Type)?.RequiresReview ?? true)
            .Select(x => $"{ActionRegistry.EventName(x.ev)} · {Registry.Title(x.a)}\n" + string.Join("\n", Registry.ReviewLines(x.a).Select(l => "    " + l)));
        if (!Ui.Confirm(Window, L.F($"Esamina «{p.Name}»"), L.T("Queste azioni avviano, aprono o chiudono programmi con i tuoi permessi. Approva solo se riconosci ogni voce.\n\n") + string.Join("\n\n", lines), L.T("Approva le azioni"))) return false;
        p.NeedsReview = false;
        LoadSections();
        Touched();
        return true;
    }

    private void MoveProfile(int by)
    {
        int i = _host.Profiles.IndexOf(_stored!), j = i + by;
        if (i < 0 || j < 0 || j >= _host.Profiles.Count) return;
        (_host.Profiles[i], _host.Profiles[j]) = (_host.Profiles[j], _host.Profiles[i]);
        _host.SaveProfiles();
        FillList();
        Touched();
    }

    // ---- Eseguibili -------------------------------------------------------------------

    private ProcessMatcher? PickExe()
    {
        var d = new OpenFileDialog { Filter = L.T("Applicazioni|*.exe"), DereferenceLinks = true };
        return d.ShowDialog(Window) == true ? new() { Value = d.FileName } : null;
    }

    private ProcessMatcher? PickProcess() => ProcessPicker.Pick(Window) is not { } p ? null : p.Path is null ? new() { Kind = MatchKind.Name, Value = p.Name } : new() { Value = p.Path };

    private void OnAddMatcher(object sender, RoutedEventArgs e)
    {
        void AddOne(ProcessMatcher? m)
        {
            if (m is null || Draft is null) return;
            Draft.Matchers.Add(m);
            LoadMatchers();
            Touched();
        }
        Ui.Menu((Button)sender,
            (L.T("Scegli un file .exe…"), "", () => AddOne(PickExe())),
            (L.T("Dai processi aperti…"), "", () => AddOne(PickProcess())),
            (L.T("Scrivi il nome dell'eseguibile"), "", () => AddOne(new() { Kind = MatchKind.Name })));
    }

    private void OnMatcherDelete(object sender, RoutedEventArgs e)
    {
        Draft!.Matchers.Remove(((MatcherRow)((FrameworkElement)sender).DataContext).Matcher);
        LoadMatchers();
        Touched();
    }

    // ---- Azioni ------------------------------------------------------------------------

    private static ActionRow Row(object sender) => (ActionRow)((FrameworkElement)sender).DataContext;
    private ActionRow? RowOf(ActionItem item) => Sections.Items.Cast<SectionRow>().SelectMany(s => s.Actions).FirstOrDefault(r => r.Item == item);

    /// <summary>Un solo editor aperto alla volta.</summary>
    private void Expand(ActionRow? r, bool scroll = true)
    {
        _open?.Close();
        _open = r;
        r?.Open(Window, _host);
        UpdateBar();
        if (r is not null && scroll) Dispatcher.BeginInvoke(() => Container(r)?.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void OnActionToggle(object sender, RoutedEventArgs e) { var r = Row(sender); Expand(r == _open ? null : r); }

    private void OnAddAction(object sender, RoutedEventArgs e)
    {
        var ev = ((SectionRow)((FrameworkElement)sender).DataContext).Event;
        Dispatcher.BeginInvoke(() =>
        {
            if (Draft is not { } d || ActionPicker.Pick(Window, _host, d, ev) is not { } h) return;
            var a = Catalog.NewAction(h);
            d.ActionsFor(ev).Add(a);
            Insert(a, ev, RowsOf(ev)?.Count ?? 0);
        });
    }

    /// <summary>Ricrea le righe dopo un cambio di struttura e, se indicata, apre quell'azione.</summary>
    private void Rebuild(ActionItem? open = null)
    {
        LoadSections();
        if (open is not null && RowOf(open) is { } r)
        {
            Expand(r);
            FocusEditor(r);
        }
        Touched();
    }

    private void OnActionCopy(object sender, RoutedEventArgs e)
    {
        var r = Row(sender);
        var copy = Json.Clone(r.Item);
        copy.Id = Guid.NewGuid();
        var list = Draft!.ActionsFor(r.Event);
        list.Insert(list.IndexOf(r.Item) + 1, copy);
        Insert(copy, r.Event, (RowsOf(r.Event)?.IndexOf(r) ?? -1) + 1);
    }

    private ObservableCollection<ActionRow>? RowsOf(ProfileEvent ev) => Sections.Items.Cast<SectionRow>().FirstOrDefault(s => s.Event == ev)?.Actions;

    /// <summary>Mostra e apre un'azione appena aggiunta alla bozza: le altre righe restano e le fanno spazio.</summary>
    private void Insert(ActionItem item, ProfileEvent ev, int index)
    {
        if (RowsOf(ev) is not { Count: > 0 } rows) { Rebuild(item); return; } // la sezione era vuota: cambia aspetto
        var r = new ActionRow(item, ev, this);
        rows.Insert(index, r);
        Expand(r);
        FocusEditor(r);
        Touched();
        Sections.UpdateLayout();
        if (Container(r) is { } c) Motion.Grow(c);
    }

    private void FocusEditor(ActionRow r) => Dispatcher.BeginInvoke(() => r.Editor?.MoveFocus(new(FocusNavigationDirection.First)), DispatcherPriority.Input);

    private void OnActionDelete(object sender, RoutedEventArgs e)
    {
        var (r, d) = (Row(sender), Draft!);
        d.ActionsFor(r.Event).Remove(r.Item);
        r.Editor?.Retire();
        if (r == _open) _open = null;
        Motion.Shrink(Container(r), () =>
        {
            if (Draft != d) return;
            if (RowsOf(r.Event) is { Count: > 1 } rows) { rows.Remove(r); Touched(); }
            else Rebuild();
        });
        UpdateBar();
    }
    private void OnActionUp(object sender, RoutedEventArgs e) => MoveAction(Row(sender), -1, 0);
    private void OnActionDown(object sender, RoutedEventArgs e) => MoveAction(Row(sender), 1, 1);

    private void MoveAction(ActionRow r, int by, int focus)
    {
        var list = Draft!.ActionsFor(r.Event);
        int i = list.IndexOf(r.Item), j = i + by;
        if (i < 0 || j < 0 || j >= list.Count) return;
        if (RowsOf(r.Event) is not { } rows || RowOf(list[j]) is not { } other || Container(r) is not { } moved || Container(other) is not { } passed) return;
        double Seen(FrameworkElement c) => c.TranslatePoint(default, Sections).Y;
        double Place(FrameworkElement c) => Seen(c) - ((c.RenderTransform as TranslateTransform)?.Y ?? 0);
        var (from, fromOther) = (Seen(moved), Seen(passed));
        (list[i], list[j]) = (list[j], list[i]);
        rows.Move(rows.IndexOf(r), rows.IndexOf(other));
        Touched();
        Sections.UpdateLayout();
        // Ognuna parte da dove si vedeva, così le due righe si scambiano di posto.
        if (Container(r) is { } a) Motion.Slide(a, from - Place(a));
        if (Container(other) is { } b) { Motion.Slide(b, fromOther - Place(b)); Motion.Reveal(b); }
        // Spostandola la riga può perdere il fuoco: riporta il fuoco dove l'utente stava lavorando.
        Dispatcher.BeginInvoke(() => { if (RowOf(r.Item) is { } n && Container(n) is { } c) Descendants(c).OfType<Button>().ElementAtOrDefault(focus)?.Focus(); }, DispatcherPriority.Loaded);
    }

    private FrameworkElement? Container(ActionRow r) => Descendants(Sections).OfType<ContentPresenter>().FirstOrDefault(c => c.Content == r);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject o)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
        {
            var c = VisualTreeHelper.GetChild(o, i);
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }

    private void OnSectionsKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers != ModifierKeys.Alt || key is not (Key.Up or Key.Down) || e.OriginalSource is not Button { DataContext: ActionRow r }) return;
        MoveAction(r, key == Key.Up ? -1 : 1, 2);
        e.Handled = true;
    }

    private void OnSectionPreview(object sender, RoutedEventArgs e)
    {
        var ev = ((SectionRow)((FrameworkElement)sender).DataContext).Event;
        Dispatcher.BeginInvoke(() => { if (Draft is { } d) new PreviewWindow(Window, _host, Json.Clone(d), ev).ShowDialog(); });
    }
}
