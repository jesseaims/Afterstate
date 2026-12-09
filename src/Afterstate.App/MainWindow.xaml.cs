using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Afterstate.Core;

namespace Afterstate.App;

/// <summary>Pagina che si aggiorna quando cambia lo stato del motore.</summary>
public interface IPage
{
    void Refresh();
}

public partial class MainWindow : Window
{
    private readonly AppHost _host;
    private readonly ProfilesPage _profiles;
    private ActivityPage? _activity;
    private SettingsPage? _settings;
    private GuidePage? _guide;
    private int _queued;
    private bool _compact;

    public MainWindow(AppHost host)
    {
        _host = host;
        _profiles = new ProfilesPage(host);
        InitializeComponent();
        Ui.DarkTitle(this);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 20);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 20);
        Page.Content = _profiles;
        ShowLanguage();
        _profiles.SettingsRequested += () => NavSettings.IsChecked = true;
        Closing += (_, e) => { if (!CanLeave()) e.Cancel = true; };
        host.Engine.StatusChanged += Queue;
        host.IconFound += _profiles.OnIconFound;
        Closed += (_, _) => { host.Engine.StatusChanged -= Queue; host.IconFound -= _profiles.OnIconFound; _activity?.Detach(); };
        PreviewKeyDown += OnKey;
        Refresh();
        _ = host.FindIconsAsync();
    }

    /// <summary>Chiede cosa fare delle modifiche non salvate. Falso se l'utente annulla.</summary>
    public bool CanLeave() => _profiles.CanLeave();

    /// <summary>Riprende posizione, misure e profilo aperto della finestra precedente, nella stessa pagina.</summary>
    public void TakePlaceOf(MainWindow old)
    {
        var b = old.RestoreBounds;
        if (!b.IsEmpty) (Left, Top, Width, Height) = (b.Left, b.Top, b.Width, b.Height);
        WindowState = old.WindowState;
        _profiles.Open(old._profiles.Draft?.Id);
        (old.NavActivity.IsChecked == true ? NavActivity : old.NavSettings.IsChecked == true ? NavSettings : old.NavGuide.IsChecked == true ? NavGuide : NavProfiles).IsChecked = true;
        if (old._guide is { } g) (_guide ??= NewGuide()).Go(g.Current);
        (L.Language == L.English ? English : Italian).Focus();
    }

    private void ShowLanguage() => (L.Language == L.English ? English : Italian).IsChecked = true;

    private void OnLanguage(object sender, RoutedEventArgs e)
    {
        var choice = sender == English ? L.English : L.Italian;
        // Differito: la finestra viene sostituita, e non può succedere durante il suo stesso clic. Se l'utente annulla, torna la scelta di prima.
        Dispatcher.BeginInvoke(() => { ((App)Application.Current).SetLanguage(choice); ShowLanguage(); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>Con poco spazio la barra laterale mostra solo le icone.</summary>
    private void OnSize(object sender, SizeChangedEventArgs e)
    {
        bool compact = ActualWidth < 1000;
        if (compact == _compact) return;
        _compact = compact;
        RailColumn.Width = new GridLength(compact ? 60 : 240);
        Rail.Margin = new Thickness(compact ? 10 : 16, 16, compact ? 9 : 16, 16);
        Logo.Width = Logo.Height = compact ? 40 : 72;
        Languages.Rows = compact ? 2 : 1;
        (Italian.Content, English.Content) = compact ? ("IT", "EN") : ("Italiano", "English");
        StatusDot.Margin = new Thickness(compact ? 16 : 4, 0, 8, 0);
        AppName.Visibility = StatusText.Visibility = StatusDetail.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    private object Label(string text, string glyph) => _compact ? new TextBlock { Text = glyph, Style = Ui.Style("Glyph") } : text;

    /// <summary>Unisce gli aggiornamenti ravvicinati in uno solo.</summary>
    private void Queue()
    {
        if (Interlocked.Exchange(ref _queued, 1) == 1) return;
        Dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref _queued, 0); Refresh(); }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void Refresh()
    {
        bool paused = _host.Settings.Paused;
        var applied = _host.Engine.Status.Where(s => s.State is ProfileState.Active or ProfileState.Applying).Select(s => s.Name).ToList();
        int waiting = _host.Engine.Status.Count(s => s.State == ProfileState.Waiting);
        StatusDot.Fill = Ui.Brush(paused ? "Amber" : "Accent");
        StatusText.Text = paused ? L.T("Automazioni sospese") : L.T("Monitoraggio attivo");
        int idle = _host.Engine.Status.Count(s => s.State == ProfileState.Idle);
        StatusDetail.Text = paused ? L.T("Nessun profilo verrà applicato") : applied.Count > 0 ? L.T("Applicati: ") + string.Join(", ", applied)
            : waiting == 0 ? L.T("Nessuna app da cercare") : waiting == 1 ? L.T("1 profilo in attesa della sua app") : L.F($"{waiting} profili in attesa delle loro app");
        if (!paused && idle > 0) StatusDetail.Text += idle == 1 ? L.T(". 1 profilo abilitato non monitorato") : L.F($". {idle} profili abilitati non monitorati");
        StatusCard.ToolTip = StatusText.Text + ". " + StatusDetail.Text;
        var pause = paused ? L.T("Riprendi automazioni") : L.T("Sospendi automazioni");
        PauseButton.Content = Label(pause, paused ? "\uE768" : "\uE769");
        PauseButton.ToolTip = pause;
        System.Windows.Automation.AutomationProperties.SetName(PauseButton, pause);
        RestoreButton.Content = Label(L.T("Ripristina impostazioni"), "\uE777");
        (Page.Content as IPage)?.Refresh();
    }

    private void OnNav(object sender, RoutedEventArgs e)
    {
        if (Page is null) return;
        Page.Content = sender == NavActivity ? _activity ??= new ActivityPage(_host)
            : sender == NavSettings ? _settings ??= new SettingsPage(_host, this)
            : sender == NavGuide ? _guide ??= NewGuide()
            : _profiles;
        (Page.Content as IPage)?.Refresh();
        Motion.Enter(Page);
    }

    private GuidePage NewGuide() => new(_host.Registry, this, page => (page switch { "activity" => NavActivity, "settings" => NavSettings, _ => NavProfiles }).IsChecked = true);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        var nav = e.Key switch { Key.D1 => NavProfiles, Key.D2 => NavActivity, Key.D3 => NavSettings, Key.D4 => NavGuide, _ => null };
        if (nav is not null) { nav.IsChecked = true; nav.Focus(); e.Handled = true; }
        else if (e.Key == Key.F) { NavProfiles.IsChecked = true; _profiles.FocusSearch(); e.Handled = true; }
    }

    private async void OnPause(object sender, RoutedEventArgs e)
    {
        PauseButton.IsEnabled = false;
        await _host.SetPausedAsync(!_host.Settings.Paused);
        PauseButton.IsEnabled = true;
        Refresh();
    }

    private async void OnRestore(object sender, RoutedEventArgs e)
    {
        RestoreButton.IsEnabled = false;
        int n = await _host.RestoreAsync();
        RestoreButton.IsEnabled = true;
        Refresh();
        var pending = _host.Engine.Arbiter.Status.Where(s => s.PendingRestore).Select(s => $"• {s.Description}: {s.Error}").ToList();
        Ui.Info(this, L.T("Ripristina impostazioni"), pending.Count > 0
            ? L.T("Alcuni dispositivi non sono disponibili. Li ripristinerò appena tornano:\n\n") + string.Join("\n", pending)
            : n == 0 ? L.T("Non c'è nulla da ripristinare: nessuna impostazione risulta modificata da Afterstate.") : L.F($"Fatto. Impostazioni riportate ai valori originali: {n}."));
    }
}
