using System.IO;
using System.Windows;
using System.Windows.Controls;
using Afterstate.Core;

namespace Afterstate.App;

/// <summary>Propone la nuova versione e, se l'utente accetta, la scarica accanto all'exe. <c>ShowDialog</c> è vero quando il file è pronto.</summary>
public sealed class UpdateWindow : Window
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
    private readonly ProgressBar _bar = new() { Height = 6, Margin = new Thickness(0, 20, 0, 0), Foreground = Ui.Brush("Accent"), Background = Ui.Brush("Raised"), BorderThickness = new Thickness(0), Visibility = Visibility.Collapsed };
    private readonly TextBlock _status;
    private bool _failed;

    public UpdateWindow(MainWindow owner, UpdateClient client, Update update, string exe, string current, bool applied)
    {
        Title = L.T("Aggiornamento disponibile");
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        Ui.Dialog(this, owner);
        Closed += (_, _) => _cancel.Cancel();

        long size = update.Manifest.Size;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(Ui.Text(L.F($"È uscita Afterstate {update.Manifest.Version.ToString(3)}"), "H2"));
        panel.Children.Add(Ui.Text(L.F($"Stai usando la {current}"), top: 4));
        if (update.Notes.TryGetValue(L.Language, out var notes))
            panel.Children.Add(new TextBlock { Text = notes, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Margin = new Thickness(0, 16, 0, 0) });
        _status = Ui.Text(L.F($"Scarica {Mb(size)} MB e riapre l'app. Profili e impostazioni restano.") + (applied ? " " + L.T("C'è un profilo applicato: se stai giocando, conviene aggiornare dopo.") : ""), top: 16);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Polite);
        System.Windows.Automation.AutomationProperties.SetName(_bar, L.T("Avanzamento del download"));
        panel.Children.Add(_status);
        panel.Children.Add(_bar);

        var later = new Button { Content = L.T("Più tardi"), IsCancel = true };
        var go = new Button { Content = L.T("Aggiorna ora"), Style = Ui.Style("Primary"), Margin = new Thickness(8, 0, 0, 0) };
        _buttons.Children.Add(later);
        _buttons.Children.Add(go);
        panel.Children.Add(_buttons);
        Content = panel;
        Loaded += (_, _) => later.Focus(); // compare da sola: Invio non deve avviare nulla per sbaglio

        go.Click += async (_, _) =>
        {
            if (_failed) { App.OpenShell(UpdateClient.Page); Close(); return; }
            if (!owner.CanLeave()) return; // modifiche non salvate: si chiede prima di scaricare
            go.Visibility = Visibility.Collapsed;
            later.Content = L.T("Annulla");
            _bar.Visibility = Visibility.Visible;
            _bar.Maximum = size;
            Show(0);
            try
            {
                await client.DownloadAsync(update, UpdateFiles.New(exe), new Progress<long>(Show), _cancel.Token);
                if (!_cancel.IsCancellationRequested) DialogResult = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is UpdateException or IOException or UnauthorizedAccessException)
            {
                App.Host.Log.Warn(L.T("Aggiornamento"), Errors.Text(ex));
                if (_cancel.IsCancellationRequested) return;
                _bar.Visibility = Visibility.Collapsed;
                _status.Text = Errors.Text(ex);
                _status.Foreground = Ui.Brush("Danger");
                later.Content = L.T("Chiudi");
                go.Content = L.T("Scarica dal sito");
                go.Visibility = Visibility.Visible;
                _failed = true;
            }
        };

        void Show(long received)
        {
            if (_failed) return;
            _bar.Value = received;
            _status.Text = L.F($"Download: {Mb(received)} di {Mb(size)} MB");
        }
    }

    private static long Mb(long bytes) => (bytes + (1 << 19)) >> 20;
}
