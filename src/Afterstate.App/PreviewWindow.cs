using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Afterstate.Core;

namespace Afterstate.App;

/// <summary>
/// Anteprima di una sequenza e prova reale. La prova si annulla da sola se l'utente non conferma in tempo,
/// ad esempio perché lo schermo è diventato illeggibile.
/// </summary>
public sealed class PreviewWindow : Window
{
    private const int ConfirmSeconds = 15;
    private readonly AppHost _host;
    private readonly Profile _profile;
    private readonly ProfileEvent _event;
    private readonly StackPanel _lines = new();
    private readonly TextBlock _message = new() { Style = Ui.Style("Hint"), Foreground = Ui.Brush("Text"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
    private readonly Button _run = new() { Style = Ui.Style("Primary"), Content = L.T("Avvia prova") };
    private readonly Button _keep = new() { Content = L.T("Va bene, mantieni"), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _close = new() { Content = L.T("Chiudi"), Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox? _commands;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource _cts = new();
    private Guid? _test;
    private bool _busy, _closeWhenDone;
    private int _left;

    public PreviewWindow(Window owner, AppHost host, Profile profile, ProfileEvent ev)
    {
        (_host, _profile, _event) = (host, profile, ev);
        Title = L.T("Anteprima e prova");
        Width = 760;
        SizeToContent = SizeToContent.Height;
        MinHeight = 300;
        ResizeMode = ResizeMode.NoResize;
        Ui.Dialog(this, owner);
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Assertive);

        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 16) };
        body.Children.Add(new TextBlock { Text = profile.Name, Style = Ui.Style("H1"), FontSize = 24, TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(Ui.Text(L.F($"{ActionRegistry.EventName(ev)}. Ecco cosa cambierebbe adesso. La prova applica le impostazioni e le annulla dopo {ConfirmSeconds} secondi se non confermi."), top: 4));
        body.Children.Add(new ScrollViewer { Content = _lines, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 16, 0, 0), Focusable = false });
        if (profile.ActionsFor(ev).Exists(a => a.Enabled && host.Registry.Find(a.Type) is ICommandHandler && host.Registry.Blocked(profile, a) is null))
        {
            _commands = new CheckBox { Content = profile.NeedsReview ? L.T("Programmi e comandi esclusi: il profilo va prima esaminato") : L.T("Esegui anche programmi, notifiche e comandi (non si annullano)"), IsEnabled = !profile.NeedsReview, Margin = new Thickness(0, 16, 0, 0) };
            body.Children.Add(_commands);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new[] { _close, _keep, _run }) buttons.Children.Add(b);
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new DockPanel();
        bar.Children.Add(buttons);
        bar.Children.Add(_message);
        var footer = new Border { Child = bar, BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 16, 24, 16) };
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        Content = root;

        _run.Click += async (_, _) => { if (_test is null) await RunAsync(); else await EndAsync(); };
        _keep.Click += (_, _) => Keep();
        _close.Click += (_, _) => Close();
        _timer.Tick += async (_, _) => await TickAsync();
        Closing += OnClosing;
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        _lines.Children.Clear();
        var lines = await _host.Engine.PreviewAsync(_profile, _event);
        if (lines.Count == 0) { _lines.Children.Add(Ui.Text(L.T("Questa sezione non ha azioni"))); _run.IsEnabled = false; return; }
        foreach (var l in lines)
        {
            var grid = new Grid { Margin = new Thickness(0, 12, 12, 12) };
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(5, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(6, GridUnitType.Star) });
            var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(new TextBlock { Text = l.Title, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(Ui.Text(l.Device, top: 2));
            var right = new StackPanel();
            right.Children.Add(new TextBlock { Text = l.Current.Length > 0 ? $"{l.Current}  →  {l.Next}" : l.Next, Style = Ui.Style("Code"), FontSize = 13, TextWrapping = TextWrapping.Wrap });
            if (l.Note.Length > 0) { var n = Ui.Text(l.Note, top: 4); if (l.Problem) n.Foreground = Ui.Brush("Danger"); right.Children.Add(n); }
            Grid.SetColumn(right, 1);
            grid.Children.Add(left);
            grid.Children.Add(right);
            _lines.Children.Add(new Border { Child = grid, BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(0, 1, 0, 0) });
        }
    }

    private async Task RunAsync()
    {
        _busy = true;
        _run.IsEnabled = false;
        _message.Text = L.T("Applico le azioni…");
        Topmost = true;
        var r = await _host.Engine.TestAsync(_profile, _event, _commands?.IsChecked == true, _cts.Token);
        _busy = false;
        _run.IsEnabled = true;
        if (!r.Success)
        {
            await _host.Engine.EndTestAsync(r.SequenceId);
            Topmost = false;
            _message.Text = L.T("Prova annullata e valori ripristinati. ") + (r.Actions.LastOrDefault(a => a.Status == ActionStatus.Failed)?.Message ?? "");
            if (_closeWhenDone) Close();
            return;
        }
        _test = r.SequenceId;
        if (_closeWhenDone) { Close(); return; }
        // La risoluzione può essere cambiata: riporta la finestra dove si vede.
        await Task.Delay(400);
        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2);
        Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2);
        Activate();
        _left = ConfirmSeconds;
        _run.Content = L.T("Ripristina ora");
        _keep.Visibility = Visibility.Visible;
        _close.Visibility = Visibility.Collapsed;
        _run.Focus();
        ShowCountdown();
        _timer.Start();
    }

    private void ShowCountdown() => _message.Text = L.F($"Tutto a posto? Ripristino automatico tra {_left} s.");

    private async Task TickAsync()
    {
        if (--_left > 0) { ShowCountdown(); return; }
        await EndAsync();
    }

    private void Keep()
    {
        _timer.Stop();
        Topmost = false;
        _keep.Visibility = Visibility.Collapsed;
        _run.Content = L.T("Termina prova");
        _run.Focus();
        _message.Text = L.T("Prova attiva finché non la termini o chiudi questa finestra.");
    }

    private async Task EndAsync()
    {
        _timer.Stop();
        if (_test is not { } id) return;
        _test = null;
        _run.IsEnabled = false;
        await Task.Run(() => _host.Engine.EndTestAsync(id));
        Topmost = false;
        _run.IsEnabled = true;
        _run.Content = L.T("Avvia prova");
        _keep.Visibility = Visibility.Collapsed;
        _close.Visibility = Visibility.Visible;
        _message.Text = L.T("Valori precedenti ripristinati.");
        await LoadAsync();
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_busy)
        {
            // Interrompe l'attesa e chiude appena la sequenza si è fermata.
            e.Cancel = true;
            _closeWhenDone = true;
            _cts.Cancel();
            return;
        }
        _timer.Stop();
        if (_test is { } id) { _test = null; await Task.Run(() => _host.Engine.EndTestAsync(id)); }
    }
}
