using System.Windows;
using System.Windows.Controls;
using JConfigs.Core;
using JConfigs.Windows;

namespace JConfigs.App;

public sealed class SettingsPage : UserControl, IPage
{
    private readonly AppHost _host;
    private readonly Window _window;
    private readonly CheckBox _autostart;
    private readonly StackPanel _devices = new();

    public SettingsPage(AppHost host, Window window)
    {
        (_host, _window) = (host, window);
        var s = host.Settings;
        var root = new StackPanel { Margin = new Thickness(32, 20, 32, 16) };
        root.Children.Add(new TextBlock { Text = L.T("Impostazioni"), Style = Ui.Style("H1"), Margin = new Thickness(0, 0, 0, 20) });

        _autostart = new CheckBox();
        Ui.OnToggle(_autostart, () =>
        {
            if (_autostart.IsChecked == Autostart.IsEnabled) return;
            try { Autostart.Set(_autostart.IsChecked == true); host.Log.Info(L.T("Avvio"), Autostart.IsEnabled ? L.T("Avvio con Windows attivato") : L.T("Avvio con Windows disattivato")); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException) { Ui.Info(_window, L.T("Avvio con Windows"), Errors.Text(ex)); }
            Refresh();
        });
        root.Children.Add(Group(L.T("Avvio e finestra"),
            Row(_autostart, L.T("Avvia JConfigs con Windows"), L.T("Parte nell'area di notifica, senza privilegi di amministratore. Cerca subito solo le app dei profili abilitati con «Monitora all'accesso a Windows».")),
            Row(Toggle(s.CloseToTray, v => s.CloseToTray = v), L.T("Resta attiva quando chiudo la finestra"), L.T("Se è spento, chiudere la finestra ripristina le impostazioni ed esce"))));

        root.Children.Add(Group(L.T("Notifiche"),
            Row(Toggle(s.NotifyOnError, v => s.NotifyOnError = v), L.T("Quando un'azione non riesce"), L.T("Indica profilo e azione precisa")),
            Row(Toggle(s.NotifyOnApply, v => s.NotifyOnApply = v), L.T("Quando un profilo viene applicato"), "")));

        var check = new Button { Content = L.T("Controlla ora"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 20) };
        check.Click += async (_, _) => { check.IsEnabled = false; await ((App)Application.Current).OfferUpdateAsync(asked: true); check.IsEnabled = true; };
        root.Children.Add(Group(L.T("Aggiornamenti"),
            Row(Toggle(s.CheckUpdates, v => s.CheckUpdates = v), L.T("Cerca aggiornamenti quando apro la finestra"), L.T("Chiede a GitHub qual è l'ultima versione, senza inviare dati sui profili. Nulla viene installato senza il tuo consenso.")),
            check));

        var poll = new ComboBox { ItemsSource = new Option[] { new("1000", L.T("Ogni secondo")), new("2000", L.T("Ogni 2 secondi")), new("5000", L.T("Ogni 5 secondi")), new("10000", L.T("Ogni 10 secondi")) }, Width = 170 };
        poll.SelectedItem = poll.Items.Cast<Option>().FirstOrDefault(o => o.Value == s.PollIntervalMs.ToString()) ?? poll.Items[1];
        poll.SelectionChanged += (_, _) => { s.PollIntervalMs = int.Parse(((Option)poll.SelectedItem).Value); host.SaveSettings(); host.Monitor.SetInterval(s.PollIntervalMs); };
        System.Windows.Automation.AutomationProperties.SetName(poll, L.T("Controllo periodico dei processi"));
        root.Children.Add(Group(L.T("Rilevamento"),
            Row(poll, L.T("Controllo periodico dei processi"), L.T("Le app con una finestra e le chiusure vengono rilevate subito. Questo controllo copre i programmi che partono senza finestra."))));

        root.Children.Add(Group(L.T("Funzioni sperimentali"),
            Row(Toggle(s.ExperimentalDisplayScale, v => s.ExperimentalDisplayScale = v), L.T("Scala dello schermo per monitor"), L.T("Metodo non documentato di Windows. Viene usato solo se la lettura coincide con quella ufficiale, e ogni cambio è verificato.")),
            Row(Toggle(s.ExperimentalDefaultDevice, v => s.ExperimentalDefaultDevice = v), L.T("Cambio dell'uscita audio predefinita"), L.T("Interfaccia non documentata di Windows. Il risultato viene sempre riletto."))));

        var scan = new Button { Content = L.T("Rileva dispositivi"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 20) };
        scan.Click += async (_, _) => { scan.IsEnabled = false; await ScanAsync(); scan.IsEnabled = true; };
        _devices.Children.Add(Ui.Text(L.T("Controlla monitor, audio e mouse senza modificare nulla")));
        root.Children.Add(Group(L.T("Dispositivi"), _devices, scan));

        var wooting = new Button { Content = L.T("Guida a Wooting App Linking"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 8, 0) };
        wooting.Click += (_, _) => WootingGuide.Show(_window);
        var folder = new Button { Content = L.T("Apri cartella dati") };
        folder.Click += (_, _) => App.OpenShell(host.Store.Folder);
        var quit = new Button { Content = L.T("Esci da JConfigs"), Margin = new Thickness(8, 0, 0, 0) };
        quit.Click += (_, _) => _ = ((App)Application.Current).ExitAsync();
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        foreach (var b in new[] { wooting, folder, quit }) bar.Children.Add(b);
        root.Children.Add(Group(L.T("Altro"), bar,
            new TextBlock { Text = $"JConfigs {App.Version.ToString(3)} · .NET {Environment.Version} · {host.Store.Folder}", Style = Ui.Style("Code"), Foreground = Ui.Brush("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) }));

        Content = new ScrollViewer { Content = Ui.Cap(root, 984), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
        SizeChanged += (_, _) => { foreach (var g in root.Children.OfType<Border>()) Arrange(g, ActualWidth < 760); };
        Refresh();
    }

    public void Refresh() => _autostart.IsChecked = Autostart.IsEnabled;

    private CheckBox Toggle(bool value, Action<bool> set)
    {
        var c = new CheckBox { IsChecked = value };
        Ui.OnToggle(c, () => { set(c.IsChecked == true); _host.SaveSettings(); });
        return c;
    }

    private static FrameworkElement Row(Control control, string title, string help)
    {
        System.Windows.Automation.AutomationProperties.SetName(control, title);
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 20) };
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(24, 0, 0, 0);
        DockPanel.SetDock(control, Dock.Right);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        if (help.Length > 0) text.Children.Add(Ui.Text(help, top: 4));
        row.Children.Add(control);
        row.Children.Add(text);
        return row;
    }

    private static Border Group(string title, params UIElement[] rows)
    {
        var p = new StackPanel();
        foreach (var r in rows) p.Children.Add(r);
        var g = new Grid();
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = title, Style = Ui.Style("H2"), VerticalAlignment = VerticalAlignment.Top, TextWrapping = TextWrapping.Wrap });
        g.Children.Add(p);
        var group = new Border { Child = g, BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 20, 0, 4) };
        Arrange(group, false);
        return group;
    }

    /// <summary>Titolo accanto alle voci, o sopra se la finestra è stretta.</summary>
    private static void Arrange(Border group, bool narrow)
    {
        var g = (Grid)group.Child;
        g.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 232);
        Grid.SetColumnSpan(g.Children[0], narrow ? 2 : 1);
        Grid.SetColumn(g.Children[1], narrow ? 0 : 1);
        Grid.SetColumnSpan(g.Children[1], narrow ? 2 : 1);
        Grid.SetRow(g.Children[1], narrow ? 1 : 0);
        ((FrameworkElement)g.Children[1]).Margin = new Thickness(0, narrow ? 16 : 0, 0, 0);
    }

    private async Task ScanAsync()
    {
        var lines = await Task.Run(() =>
        {
            var l = new List<(string, string)>();
            foreach (var m in Displays.All(true))
            {
                var scale = Displays.ReadScale(m);
                l.Add((m.Name + (m.Primary ? L.T(" (principale)") : ""), L.F($"{new DisplayModeAdapter().Format(Displays.Read(m))} · {Displays.Modes(m).Count} modalità · scala {(scale is null ? L.T("non verificabile") : scale.Current + "%")}")));
            }
            foreach (var d in CoreAudio.Devices(false, true).Where(d => d.Default)) l.Add((d.Name, L.F($"uscita predefinita · {CoreAudio.GetVolume(d.Id) * 100:0}%")));
            foreach (var d in CoreAudio.Devices(true, true).Where(d => d.Default)) l.Add((d.Name, L.F($"microfono predefinito · {CoreAudio.GetVolume(d.Id) * 100:0}%")));
            try { var name = RazerMouse.Detect(); l.Add((name ?? L.T("Mouse Razer"), name is null ? L.T("nessuna risposta: se è wireless muovilo e riprova") : L.F($"{RazerMouse.Read().X} DPI hardware"))); }
            catch (ResourceUnavailableException ex) { l.Add((L.T("Mouse Razer"), ex.Message)); }
            l.Add((L.T("Script RobrunStretch"), LegacyScript.IsRunning ? L.T("in esecuzione") : LegacyScript.IsInstalled ? L.T("parte con Windows") : L.T("non attivo")));
            return l;
        });
        _devices.Children.Clear();
        foreach (var (name, value) in lines)
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            g.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new() { Width = new GridLength(3, GridUnitType.Star) });
            g.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) });
            var v = new TextBlock { Text = value, Style = Ui.Style("Code") };
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            _devices.Children.Add(g);
        }
    }
}
