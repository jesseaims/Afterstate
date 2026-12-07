using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using JConfigs.Core;

namespace JConfigs.App;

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

    /// <summary>Con poco spazio la barra laterale mostra solo le icone.</summary>
    private void OnSize(object sender, SizeChangedEventArgs e)
    {
        bool compact = ActualWidth < 1000;
        if (compact == _compact) return;
        _compact = compact;
        RailColumn.Width = new GridLength(compact ? 60 : 240);
        Rail.Margin = new Thickness(compact ? 10 : 16, 16, compact ? 9 : 16, 16);
        Logo.Width = Logo.Height = compact ? 40 : 72;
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
        StatusText.Text = paused ? "Automazioni sospese" : "Monitoraggio attivo";
        int idle = _host.Engine.Status.Count(s => s.State == ProfileState.Idle);
        StatusDetail.Text = paused ? "Nessun profilo verrà applicato" : applied.Count > 0 ? "Applicati: " + string.Join(", ", applied)
            : waiting == 0 ? "Nessuna app da cercare" : waiting == 1 ? "1 profilo in attesa della sua app" : $"{waiting} profili in attesa delle loro app";
        if (!paused && idle > 0) StatusDetail.Text += idle == 1 ? ". 1 profilo abilitato non monitorato" : $". {idle} profili abilitati non monitorati";
        StatusCard.ToolTip = StatusText.Text + ". " + StatusDetail.Text;
        var pause = paused ? "Riprendi automazioni" : "Sospendi automazioni";
        PauseButton.Content = Label(pause, paused ? "\uE768" : "\uE769");
        PauseButton.ToolTip = pause;
        System.Windows.Automation.AutomationProperties.SetName(PauseButton, pause);
        RestoreButton.Content = Label("Ripristina impostazioni", "\uE777");
        (Page.Content as IPage)?.Refresh();
    }

    private void OnNav(object sender, RoutedEventArgs e)
    {
        if (Page is null) return;
        Page.Content = sender == NavActivity ? _activity ??= new ActivityPage(_host)
            : sender == NavSettings ? _settings ??= new SettingsPage(_host, this)
            : _profiles;
        (Page.Content as IPage)?.Refresh();
        Motion.Enter(Page);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        var nav = e.Key switch { Key.D1 => NavProfiles, Key.D2 => NavActivity, Key.D3 => NavSettings, _ => null };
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
        Ui.Info(this, "Ripristina impostazioni", pending.Count > 0
            ? "Alcuni dispositivi non sono disponibili. Li ripristinerò appena tornano:\n\n" + string.Join("\n", pending)
            : n == 0 ? "Non c'è nulla da ripristinare: nessuna impostazione risulta modificata da JConfigs." : $"Fatto. Impostazioni riportate ai valori originali: {n}.");
    }
}
