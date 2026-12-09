using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Afterstate.Core;

namespace Afterstate.App;

public sealed record RuleRow(string Name, string State, string Reason, string Since, Brush Color);
public sealed record ResourceRow(string Name, string Owner, string Value, string Original);

public sealed record LogRow(LogEntry Entry)
{
    public string Time => Entry.Time.ToString(Entry.Time.Date == DateTime.Today ? "HH:mm:ss" : "dd/MM HH:mm");
    public string Source => Entry.Source;
    public string Message => Entry.Message;
    public Brush Color => Ui.Brush(Entry.Level switch { LogLevel.Error => "Danger", LogLevel.Warning => "Amber", LogLevel.Success => "Accent", _ => "ControlLine" });
    public Brush TextColor => Ui.Brush(Entry.Level is LogLevel.Error or LogLevel.Warning or LogLevel.Success ? "Text" : "Muted");
}

public partial class ActivityPage : UserControl, IPage
{
    private readonly AppHost _host;
    private readonly ObservableCollection<LogRow> _rows = [];

    public ActivityPage(AppHost host)
    {
        _host = host;
        InitializeComponent();
        Log.ItemsSource = _rows;
        Fill();
        host.Log.Added += OnLog;
    }

    public void Detach() => _host.Log.Added -= OnLog;

    private bool Visible2(LogEntry e) => OnlyProblems.IsChecked != true || e.Level is LogLevel.Error or LogLevel.Warning;

    private void Fill()
    {
        _rows.Clear();
        foreach (var e in _host.Log.Snapshot().Where(Visible2).Reverse()) _rows.Add(new(e));
    }

    private void OnLog(LogEntry e) => Dispatcher.BeginInvoke(() =>
    {
        if (!Visible2(e)) return;
        _rows.Insert(0, new(e));
        if (_rows.Count > 400) _rows.RemoveAt(400);
    });

    private void OnFilter(object sender, RoutedEventArgs e) => Fill();
    private void OnFolder(object sender, RoutedEventArgs e) => App.OpenShell(_host.Store.Folder);

    public void Refresh()
    {
        var rules = _host.Engine.Status.Where(s => s.Since is not null).Select(s =>
        {
            var (text, color) = Ui.State(s.State);
            return new RuleRow(s.Name, "  " + text.ToLowerInvariant() + (s.Focused ? L.T(", in primo piano") : ""), s.Reason, s.Since!.Value.ToString("HH:mm"), color);
        }).ToList();
        Rules.ItemsSource = rules;
        NoRules.Visibility = rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int waiting = _host.Engine.Status.Count(s => s.State == ProfileState.Waiting);
        NoRules.Text = _host.Settings.Paused ? L.T("Le automazioni sono sospese") : waiting > 0 ? L.F($"Nessuna, profili in attesa della loro app: {waiting}") : L.T("Nessuna, attiva un profilo nella pagina Profili");

        var resources = _host.Engine.Arbiter.Status.Select(r => new ResourceRow(r.Description,
            r.PendingRestore ? L.T("Ripristino in attesa: ") + (r.Error ?? L.T("verifica in corso")) : L.F($"Decide «{r.Winner}»") + (r.Waiting.Count > 0 ? L.T(". In attesa: ") + string.Join("; ", r.Waiting) : "") + (r.Error is null ? "" : L.T(". Errore: ") + r.Error),
            r.Value, L.T("Originale: ") + r.Original)).ToList();
        Resources2.ItemsSource = resources;
        NoResources.Visibility = resources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
