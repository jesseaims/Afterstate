using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Afterstate.Core;
using Afterstate.Windows;
using Microsoft.Win32;

namespace Afterstate.App;

/// <summary>Campi generati dalle definizioni dei parametri: una nuova azione non richiede nuova interfaccia.</summary>
public sealed class ParamForm : StackPanel
{
    private readonly List<Action<JsonObject>> _collect = [];
    private readonly Window _owner;
    private event Action? MonitorChanged;
    private Func<string> _monitor;

    public ParamForm(Window owner, IEnumerable<ParamSpec> specs, JsonObject values, Func<string>? monitor = null)
    {
        _owner = owner;
        _monitor = monitor ?? (() => "primary");
        foreach (var s in specs) Add(s, values);
    }

    public string Monitor => _monitor();

    public void Collect(JsonObject into) { foreach (var c in _collect) c(into); }

    private void Add(ParamSpec s, JsonObject v)
    {
        var text = v.Str(s.Key);
        FrameworkElement control;
        switch (s.Kind)
        {
            case ParamKind.Toggle:
                var check = new CheckBox { Content = new TextBlock { Text = s.Label, TextWrapping = TextWrapping.Wrap }, IsChecked = v.Bool(s.Key) };
                _collect.Add(o => o[s.Key] = check.IsChecked == true);
                check.Margin = new Thickness(0, 16, 0, 0);
                Children.Add(check);
                AddHelp(s);
                return;
            case ParamKind.OptionalToggle:
                control = Combo([new("", L.T("Non cambiare")), new("true", L.T("Sì")), new("false", "No")], v.OptBool(s.Key) switch { true => "true", false => "false", _ => "" },
                    (o, x) => o[s.Key] = x == "" ? null : x == "true");
                break;
            case ParamKind.Choice:
                control = Combo(s.Choices.Select(c => new Option(c.Value, c.Label)), text, (o, x) => o[s.Key] = x);
                break;
            case ParamKind.Monitor:
                var monitors = Displays.All(true);
                var mc = Combo(Known([new("primary", L.T("Monitor principale")), .. monitors.Select(m => new Option(m.Id, m.Name + (m.Primary ? L.T(" (ora principale)") : "")))], text, v.Str("monitorLabel")), text,
                    (o, x) => { o[s.Key] = x; o["monitorLabel"] = monitors.FirstOrDefault(m => m.Id == x)?.Name ?? v.Str("monitorLabel"); });
                _monitor = () => (mc.SelectedItem as Option)?.Value ?? "primary";
                mc.SelectionChanged += (_, _) => MonitorChanged?.Invoke();
                control = mc;
                break;
            case ParamKind.RenderDevice or ParamKind.CaptureDevice:
                bool capture = s.Kind == ParamKind.CaptureDevice;
                var devices = CoreAudio.Devices(capture, true);
                var options = devices.Select(d => new Option(d.Id, d.Name + (d.Default ? L.T(" (ora predefinito)") : ""))).ToList();
                if (s.Default is not null) options.Insert(0, new(CoreAudio.DefaultId, L.T("Dispositivo predefinito")));
                control = Combo(Known(options, text, v.Str("deviceLabel")), text, (o, x) => { o[s.Key] = x; o["deviceLabel"] = devices.FirstOrDefault(d => d.Id == x)?.Name ?? v.Str("deviceLabel"); });
                break;
            case ParamKind.DisplayMode:
                control = ModePicker(s, text);
                break;
            case ParamKind.Percent:
                control = PercentPicker(s, v);
                break;
            case ParamKind.File or ParamKind.Folder or ParamKind.Process:
                control = PathPicker(s, text);
                break;
            default:
                control = Box(s, text, s.Kind == ParamKind.Integer);
                break;
        }
        AutomationProperties.SetName(control, s.Label);
        Children.Add(new TextBlock { Text = s.Label, Style = Ui.Style("Label"), Margin = new Thickness(0, 16, 0, 8) });
        Children.Add(control);
        AddHelp(s);
    }

    private void AddHelp(ParamSpec s) { if (s.Help.Length > 0) Children.Add(Ui.Text(s.Help, top: 4)); }

    /// <summary>Un dispositivo scollegato resta selezionabile, per non perdere la configurazione.</summary>
    private static List<Option> Known(List<Option> options, string value, string label)
    {
        if (value.Length > 0 && !options.Exists(o => o.Value == value)) options.Add(new(value, (label.Length > 0 ? label : L.T("Dispositivo")) + L.T(" (non collegato)")));
        return options;
    }

    private ComboBox Combo(IEnumerable<Option> options, string value, Action<JsonObject, string> save)
    {
        var list = options.ToList();
        var c = NoWheel(new ComboBox { ItemsSource = list, SelectedItem = list.Find(o => o.Value == value) });
        _collect.Add(o => save(o, (c.SelectedItem as Option)?.Value ?? ""));
        return c;
    }

    /// <summary>La rotellina scorre la pagina invece di cambiare per sbaglio un valore.</summary>
    private static ComboBox NoWheel(ComboBox c)
    {
        c.PreviewMouseWheel += (_, e) =>
        {
            if (c.IsDropDownOpen || c.Parent is not UIElement parent) return;
            e.Handled = true;
            parent.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        };
        return c;
    }

    private TextBox Box(ParamSpec s, string text, bool number)
    {
        var b = new TextBox { Text = text, Style = Ui.Style("MonoBox") };
        if (number) { b.Width = 140; b.HorizontalAlignment = HorizontalAlignment.Left; }
        _collect.Add(o => o[s.Key] = number && int.TryParse(b.Text.Trim(), out var n) ? n : b.Text.Trim());
        return b;
    }

    private FrameworkElement PathPicker(ParamSpec s, string text)
    {
        var panel = new DockPanel();
        var box = Box(s, text, false);
        void Side(string label, Action click)
        {
            var b = new Button { Content = label, Margin = new Thickness(8, 0, 0, 0) };
            b.Click += (_, _) => click();
            DockPanel.SetDock(b, Dock.Right);
            panel.Children.Add(b);
        }
        if (s.Kind == ParamKind.Process) Side(L.T("Processi aperti"), () => { if (ProcessPicker.Pick(_owner) is { } p) box.Text = p.Path ?? p.Name; });
        Side(L.T("Sfoglia"), () =>
        {
            if (s.Kind == ParamKind.Folder)
            {
                var f = new OpenFolderDialog();
                if (f.ShowDialog(_owner) == true) box.Text = f.FolderName;
                return;
            }
            var d = new OpenFileDialog { Filter = s.Kind == ParamKind.Process ? L.T("Applicazioni|*.exe") : L.T("Programmi e script|*.exe;*.bat;*.cmd;*.ps1|Tutti i file|*.*") };
            if (d.ShowDialog(_owner) == true) box.Text = d.FileName;
        });
        AutomationProperties.SetName(box, s.Label);
        panel.Children.Add(box);
        return panel;
    }

    private FrameworkElement PercentPicker(ParamSpec s, JsonObject v)
    {
        var start = v.OptInt(s.Key);
        var panel = new DockPanel();
        var on = new CheckBox { IsChecked = start is not null, ToolTip = L.T("Cambia il volume"), Margin = new Thickness(0, 0, 16, 0) };
        var value = new TextBlock { Style = Ui.Style("Code"), Width = 46, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = start ?? 50, IsSnapToTickEnabled = true, TickFrequency = 1, SmallChange = 1, LargeChange = 10 };
        void Update() { slider.IsEnabled = on.IsChecked == true; value.Text = slider.IsEnabled ? $"{slider.Value:0}%" : "—"; }
        slider.ValueChanged += (_, _) => Update();
        Ui.OnToggle(on, Update);
        AutomationProperties.SetName(on, L.T("Cambia ") + s.Label.ToLowerInvariant());
        AutomationProperties.SetName(slider, s.Label);
        DockPanel.SetDock(value, Dock.Right);
        panel.Children.Add(on);
        panel.Children.Add(value);
        panel.Children.Add(slider);
        _collect.Add(o => o[s.Key] = on.IsChecked == true ? (int)slider.Value : null);
        Update();
        return panel;
    }

    /// <summary>Risoluzione e frequenza in due elenchi, letti dal driver per il monitor scelto.</summary>
    private FrameworkElement ModePicker(ParamSpec s, string text)
    {
        var wanted = DisplayMode.Parse(text);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(3, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(2, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var size = NoWheel(new ComboBox());
        var hz = NoWheel(new ComboBox { Margin = new Thickness(8, 0, 0, 0) });
        var refresh = new Button { Content = L.T("Aggiorna"), Margin = new Thickness(8, 0, 0, 0), ToolTip = L.T("Rilegge le modalità, ad esempio dopo aver creato una risoluzione personalizzata nel pannello GPU") };
        AutomationProperties.SetName(size, L.T("Risoluzione"));
        AutomationProperties.SetName(hz, L.T("Frequenza"));
        Grid.SetColumn(hz, 1);
        Grid.SetColumn(refresh, 2);
        grid.Children.Add(size);
        grid.Children.Add(hz);
        grid.Children.Add(refresh);
        List<DisplayMode> modes = [];

        void LoadSizes()
        {
            var m = Displays.TryFind(_monitor(), fresh: true);
            modes = m is null ? [] : Displays.Modes(m);
            var current = (size.SelectedItem as Option)?.Value ?? (wanted is null ? "" : $"{wanted.Width}x{wanted.Height}");
            var list = new List<Option> { new("", L.T("Non cambiare")) };
            list.AddRange(modes.Select(x => (x.Width, x.Height)).Distinct().Select(x => new Option($"{x.Width}x{x.Height}", $"{x.Width} × {x.Height}")));
            if (!list.Exists(o => o.Value == current)) list.Add(new(current, current.Replace("x", " × ") + L.T(" (non disponibile)")));
            size.ItemsSource = list;
            size.SelectedItem = list.Find(o => o.Value == current);
        }

        void LoadRates()
        {
            var sel = (size.SelectedItem as Option)?.Value ?? "";
            var current = (hz.SelectedItem as Option)?.Value ?? (wanted?.Hz ?? 0).ToString();
            var list = new List<Option> { new("0", L.T("Hz massimi")) };
            list.AddRange(modes.Where(x => $"{x.Width}x{x.Height}" == sel).Select(x => new Option(x.Hz.ToString(), x.Hz + " Hz")));
            hz.ItemsSource = list;
            hz.SelectedItem = list.Find(o => o.Value == current) ?? list[0];
            hz.IsEnabled = sel != "";
        }

        size.SelectionChanged += (_, _) => { if (size.SelectedItem is not null) LoadRates(); };
        refresh.Click += (_, _) => LoadSizes();
        MonitorChanged += LoadSizes;
        LoadSizes();
        _collect.Add(o => o[s.Key] = (size.SelectedItem as Option)?.Value is { Length: > 0 } x ? $"{x}@{(hz.SelectedItem as Option)?.Value ?? "0"}" : "");
        return grid;
    }
}

/// <summary>
/// Editor che si apre dentro la riga. Scrive subito nella bozza del profilo: si salva o si scarta tutto insieme.
/// </summary>
public sealed class ActionForm : StackPanel
{
    private readonly ActionItem _action;
    private readonly ProfileEvent _event;
    private readonly ParamForm _form;
    private readonly ParamForm? _restoreForm;
    private readonly Fold? _restoreFold, _explicitFold;
    private readonly RadioButton? _previous, _explicit;
    private readonly TextBox _delay, _priority;
    private readonly CheckBox _proceed;
    private readonly StackPanel _conditionList = new();
    private readonly TextBlock _error = new() { Style = Ui.Style("Hint"), Foreground = Ui.Brush("Danger"), Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Window _owner;
    private string _last = "";
    private bool _ready;

    /// <summary>Un valore scritto a metà, che non può ancora entrare nella bozza.</summary>
    public string Error { get; private set; } = "";
    public event Action? Changed;

    public ActionForm(Window owner, AppHost host, Profile profile, ActionItem action, ProfileEvent ev, string? blocked)
    {
        (_owner, _action, _event) = (owner, action, ev);
        var h = host.Registry.Find(action.Type)!;
        Margin = new Thickness(36, 4, 12, 16);
        if (blocked is not null) Children.Add(Notice(blocked + L.T(". L'azione resta salvata ma non viene eseguita. Spegni la modalità nel profilo per usarla.")));
        if (h.Help.Length > 0) Children.Add(Ui.Text(h.Help, top: 4));
        if (blocked is null && h.Experimental && !(h.Type == "display.scale" ? host.Settings.ExperimentalDisplayScale : host.Settings.ExperimentalDefaultDevice))
            Children.Add(Notice(L.T("Questa funzione è spenta. Abilitala in Impostazioni → Funzioni sperimentali, altrimenti l'azione darà errore.")));
        var body = new StackPanel { IsEnabled = blocked is null };
        Children.Add(Ui.Cap(body, 620));
        body.Children.Add(_form = new ParamForm(owner, h.Specs, action.Params));

        if (h is ISettingHandler && ev is ProfileEvent.Start or ProfileEvent.Focus)
        {
            var restore = new StackPanel { Margin = new Thickness(0, 20, 0, 0) };
            restore.Children.Add(Ui.Text(ev == ProfileEvent.Focus ? L.T("Uscendo dal primo piano torna") : L.T("Alla chiusura torna"), "Label"));
            _previous = new RadioButton { Content = L.T("Al valore precedente"), IsChecked = action.Restore != RestoreMode.Explicit };
            _explicit = new RadioButton { Content = L.T("A un valore scelto da me"), IsChecked = action.Restore == RestoreMode.Explicit };
            _restoreForm = new ParamForm(owner, h.Specs.Where(s => !s.IsTarget), action.RestoreParams ?? action.Params, () => _form.Monitor) { Margin = new Thickness(24, -8, 0, 4) };
            restore.Children.Add(_previous);
            restore.Children.Add(_explicit);
            restore.Children.Add(_explicitFold = new Fold { Child = _restoreForm });
            body.Children.Add(_restoreFold = new Fold { Child = restore });
        }

        // ---- Opzioni avanzate ----
        _delay = Number((action.DelayMs / 1000.0).ToString("0.##"), L.T("Ritardo in secondi"));
        _priority = Number(action.Priority?.ToString() ?? "", L.T("Priorità dell'azione"));
        _priority.Tag = L.F($"{profile.Priority}, dal profilo");
        _priority.Width = 140;
        var numbers = new WrapPanel();
        numbers.Children.Add(Field(L.T("Ritardo (secondi)"), _delay));
        if (h is ISettingHandler) numbers.Children.Add(Field(L.T("Priorità nei conflitti (0–100)"), _priority));
        var add = new Button { Content = L.T("Aggiungi condizione"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) };
        add.Click += (_, _) => AddConditionMenu(add);
        _proceed = new CheckBox { Content = new TextBlock { Text = L.T("Se fallisce, prosegui con le azioni successive"), TextWrapping = TextWrapping.Wrap }, IsChecked = action.ContinueOnError, Margin = new Thickness(0, 16, 0, 0), ToolTip = L.T("Se è spento, un errore annulla anche le modifiche già fatte da questa sequenza") };
        var advanced = new StackPanel { Margin = new Thickness(24, 12, 0, 0) };
        foreach (var e in new UIElement[] { numbers, Ui.Text(L.T("Condizioni"), "Label", 4), _conditionList, add, _proceed }) advanced.Children.Add(e);
        var fold = new Expander { Header = new TextBlock { Text = L.T("Opzioni avanzate"), FontWeight = FontWeights.Medium, FontSize = 13 }, Content = advanced, Margin = new Thickness(0, 20, 0, 0) };
        AutomationProperties.SetName(fold, L.T("Opzioni avanzate"));
        body.Children.Add(fold);
        body.Children.Add(_error);
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);
        ShowConditions();
        SyncRestore();

        // Ogni campo notifica risalendo fin qui: una nuova azione non deve collegare nulla.
        AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => Update()));
        AddHandler(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => Update()));
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler((_, _) => Update()));
        AddHandler(System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler((_, _) => Update()));
        AddHandler(System.Windows.Controls.Primitives.RangeBase.ValueChangedEvent, new RoutedPropertyChangedEventHandler<double>((_, _) => Update()));
        _last = Snapshot();
        _ready = true;
    }

    /// <summary>Se ripristinare si decide con la linea nella riga: qui si sceglie solo a quale valore.</summary>
    public void SyncRestore()
    {
        if (_restoreFold is null) return;
        _restoreFold.Open = _action.Restore != RestoreMode.Keep;
        _explicitFold!.Open = _explicit!.IsChecked == true;
    }

    /// <summary>La riga si sta chiudendo: da qui in poi non scrive più nella bozza.</summary>
    public void Retire() => _ready = false;

    /// <summary>Stato dei campi: aprire una riga o un menu non deve risultare una modifica.</summary>
    private string Snapshot()
    {
        var o = new JsonObject();
        _form.Collect(o);
        var r = new JsonObject();
        _restoreForm?.Collect(r);
        return string.Join("\n", o.ToJsonString(), r.ToJsonString(), _explicit?.IsChecked, _delay.Text, _priority.Text, _proceed.IsChecked, _event);
    }

    private void Update()
    {
        if (!_ready || Snapshot() is var now && now == _last) return;
        _last = now;
        _form.Collect(_action.Params);
        if (_restoreForm is not null && _action.Restore != RestoreMode.Keep)
        {
            _action.Restore = _explicit!.IsChecked == true ? RestoreMode.Explicit : RestoreMode.Previous;
            _action.RestoreParams = null;
            if (_action.Restore == RestoreMode.Explicit) _restoreForm.Collect(_action.RestoreParams = []);
        }
        _action.ContinueOnError = _proceed.IsChecked == true;
        Error = "";
        if (double.TryParse(_delay.Text.Trim().Replace(',', '.') is { Length: > 0 } d ? d : "0", NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 0 and <= 600) _action.DelayMs = (int)(seconds * 1000);
        else Error = L.T("Il ritardo deve essere tra 0 e 600 secondi");
        if (_priority.Text.Trim().Length == 0) _action.Priority = null;
        else if (int.TryParse(_priority.Text, out var p) && p is >= 0 and <= 100) _action.Priority = p;
        else Error = L.T("La priorità deve essere un numero tra 0 e 100, oppure vuota");
        _error.Text = Error;
        _error.Visibility = Error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncRestore();
        Changed?.Invoke();
    }

    private static Border Notice(string text) => new() { Style = Ui.Style("Notice"), Margin = new Thickness(0, 8, 0, 8), Child = Ui.Text(text) };

    private static TextBox Number(string text, string name)
    {
        var b = new TextBox { Text = text, Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Style = Ui.Style("MonoBox") };
        AutomationProperties.SetName(b, name);
        return b;
    }

    private static StackPanel Field(string label, UIElement control)
    {
        var p = new StackPanel { Margin = new Thickness(0, 0, 24, 12) };
        p.Children.Add(new TextBlock { Text = label, Style = Ui.Style("Label") });
        p.Children.Add(control);
        return p;
    }

    private void ConditionsChanged() { ShowConditions(); Changed?.Invoke(); }

    private void ShowConditions()
    {
        _conditionList.Children.Clear();
        foreach (var c in _action.Conditions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var remove = new Button { Content = "", Style = Ui.Style("IconButton"), ToolTip = L.T("Rimuovi condizione") };
            AutomationProperties.SetName(remove, L.T("Rimuovi condizione"));
            remove.Click += (_, _) => { _action.Conditions.Remove(c); ConditionsChanged(); };
            var negate = new Button { Content = L.T("Inverti"), Margin = new Thickness(8, 0, 4, 0), ToolTip = L.T("Passa da «è» a «non è»") };
            negate.Click += (_, _) => { c.Negate = !c.Negate; ConditionsChanged(); };
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(negate, Dock.Right);
            row.Children.Add(remove);
            row.Children.Add(negate);
            row.Children.Add(new TextBlock { Text = L.T("Solo se ") + ActionRow.ConditionText(c), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            _conditionList.Children.Add(row);
        }
    }

    private void AddConditionMenu(Button button)
    {
        void Add(ConditionType type, string target, string label) { _action.Conditions.Add(new() { Type = type, Target = target, Label = label }); ConditionsChanged(); }
        var items = new List<(string, string, Action?)> { (L.T("Monitor collegato"), "", null) };
        foreach (var m in Displays.All(true)) items.Add((m.Name, "", () => Add(ConditionType.MonitorConnected, m.Id, m.Name)));
        items.Add((L.T("Dispositivo audio disponibile"), "", null));
        foreach (var d in CoreAudio.Devices(false, true).Concat(CoreAudio.Devices(true, true))) items.Add((d.Name, "", () => Add(ConditionType.AudioDeviceAvailable, d.Id, d.Name)));
        items.Add((L.T("Altro"), "", null));
        items.Add((L.T("Programma in esecuzione…"), "", () => { if (ProcessPicker.Pick(_owner) is { } p) Add(ConditionType.ProcessRunning, p.Name, p.Name); }));
        Ui.Menu(button, [.. items]);
    }
}

/// <summary>Selettore ricercabile delle azioni, diviso per categoria. Quelle escluse restano visibili con il motivo.</summary>
public sealed class ActionPicker : Window
{
    private IActionHandler? _result;

    public static IActionHandler? Pick(Window owner, AppHost host, Profile profile, ProfileEvent ev)
    {
        var w = new ActionPicker(owner, host, profile, ev);
        return w.ShowDialog() == true ? w._result : null;
    }

    private ActionPicker(Window owner, AppHost host, Profile profile, ProfileEvent ev)
    {
        Title = L.T("Aggiungi azione");
        Width = 560;
        Height = 620;
        Ui.Dialog(this, owner);
        var search = new TextBox { Tag = L.T("Cerca volume, schermo, mouse"), Margin = new Thickness(0, 16, 0, 12) };
        AutomationProperties.SetName(search, L.T("Cerca azioni"));
        var list = new ListBox();
        AutomationProperties.SetName(list, L.T("Azioni disponibili"));

        void Fill()
        {
            list.Items.Clear();
            var words = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool Match(params string[] texts) => words.All(w => texts.Any(t => CultureInfo.CurrentCulture.CompareInfo.IndexOf(t, w, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));
            foreach (var group in host.Registry.Handlers.GroupBy(h => h.Category))
            {
                var found = group.Where(h => Match(h.Title, h.ShortTitle, h.Category, h.Help)).ToList();
                if (found.Count > 0) Header(group.Key);
                foreach (var h in found)
                {
                    var blocked = host.Registry.Blocked(profile, new ActionItem { Type = h.Type });
                    Add(h.Title + (h.Experimental ? L.T(" (sperimentale)") : ""), blocked ?? Short(h.Help), blocked is null ? h : null, blocked is not null);
                }
            }
            if (Match(L.T("Profilo tastiera Wooting"), "App Linking Wootility")) { Header(L.T("Tastiera")); Add(L.T("Profilo tastiera Wooting"), L.T("Si cambia con App Linking di Wootility. Apre la guida."), "wooting", false); }
            if (list.Items.Count == 0) list.Items.Add(new ListBoxItem { Content = Ui.Text(L.T("Nessuna azione corrisponde alla ricerca")), IsEnabled = false });
            list.SelectedItem = words.Length > 0 ? list.Items.Cast<ListBoxItem>().FirstOrDefault(i => i.IsEnabled && i.Tag is not null) : null;
        }

        void Header(string text) => list.Items.Add(new ListBoxItem { Content = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.Medium, Foreground = Ui.Brush("Muted") }, IsEnabled = false, Focusable = false, Margin = new Thickness(4, 8, 0, -4) });

        void Add(string title, string help, object? tag, bool blocked)
        {
            var p = new StackPanel();
            p.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Medium, Foreground = Ui.Brush(blocked ? "Faint" : "Text") });
            if (help.Length > 0) { var t = Ui.Text(help, top: 2); if (blocked) t.Foreground = Ui.Brush("Amber"); p.Children.Add(t); }
            var item = new ListBoxItem { Content = p, Tag = tag, IsEnabled = !blocked };
            AutomationProperties.SetName(item, title);
            AutomationProperties.SetHelpText(item, help);
            // Differito: aprire finestre dentro l'evento del mouse lascerebbe la riga premuta.
            item.PreviewMouseLeftButtonUp += (_, _) => Dispatcher.BeginInvoke(() => Accept(item));
            list.Items.Add(item);
        }

        void Accept(ListBoxItem? item)
        {
            if (item?.Tag is string) { WootingGuide.Show(this); return; }
            if (item?.Tag is not IActionHandler h || !IsVisible) return;
            _result = h;
            DialogResult = true;
        }

        search.TextChanged += (_, _) => Fill();
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Down) return;
            var first = list.SelectedItem as ListBoxItem ?? list.Items.Cast<ListBoxItem>().FirstOrDefault(i => i.IsEnabled);
            first?.Focus();
            e.Handled = true;
        };
        var ok = new Button { Content = L.T("Aggiungi"), Style = Ui.Style("Primary"), IsDefault = true, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        list.SelectionChanged += (_, _) => ok.IsEnabled = (list.SelectedItem as ListBoxItem)?.Tag is not null;
        ok.Click += (_, _) => Accept(list.SelectedItem as ListBoxItem);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(new Button { Content = L.T("Annulla"), IsCancel = true });
        buttons.Children.Add(ok);
        var head = new StackPanel();
        head.Children.Add(new TextBlock { Text = L.T("Aggiungi azione"), Style = Ui.Style("H1"), FontSize = 24 });
        head.Children.Add(Ui.Text(ActionRegistry.EventName(ev), top: 4));
        head.Children.Add(search);
        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(head);
        root.Children.Add(buttons);
        root.Children.Add(list);
        Content = root;
        Fill();
        Loaded += (_, _) => search.Focus();
    }

    /// <summary>Prima frase della spiegazione: il resto si legge nell'editor.</summary>
    private static string Short(string help)
    {
        var first = help.IndexOf(". ", StringComparison.Ordinal) is > 0 and var i ? help[..(i + 1)] : help;
        return first.Length <= 120 ? first : "";
    }
}

/// <summary>Scelta tra i processi aperti: prima quelli con una finestra.</summary>
public sealed class ProcessPicker : Window
{
    private sealed record Row(ProcessInfo Info, string Title, string Path, bool HasWindow);
    private ProcessInfo? _result;

    public static ProcessInfo? Pick(Window owner)
    {
        var w = new ProcessPicker(owner);
        return w.ShowDialog() == true ? w._result : null;
    }

    private ProcessPicker(Window owner)
    {
        Title = L.T("Processi aperti");
        Width = 660;
        Height = 560;
        Ui.Dialog(this, owner);
        var root = new DockPanel { Margin = new Thickness(24, 20, 24, 20) };
        var search = new TextBox { Tag = L.T("Cerca per nome, titolo o percorso"), Margin = new Thickness(0, 16, 0, 12) };
        AutomationProperties.SetName(search, L.T("Cerca processi"));
        var list = new ListBox();
        AutomationProperties.SetName(list, L.T("Processi"));
        var ok = new Button { Content = L.T("Usa questo processo"), Style = Ui.Style("Primary"), IsDefault = true, IsEnabled = false, Margin = new Thickness(8, 0, 0, 0) };
        var rows = Load();

        void Fill()
        {
            var q = search.Text.Trim();
            list.Items.Clear();
            foreach (var r in rows.Where(r => q.Length == 0 || r.Info.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) || r.Path.Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                var p = new StackPanel();
                p.Children.Add(new TextBlock { Text = r.Info.Name + (r.Title.Length > 0 ? " · " + r.Title : ""), FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis });
                p.Children.Add(new TextBlock { Text = r.Path, Style = Ui.Style("Code"), Foreground = Ui.Brush("Muted"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
                var item = new ListBoxItem { Content = p, Tag = r.Info };
                AutomationProperties.SetName(item, r.Info.Name + " " + r.Title);
                item.MouseDoubleClick += (_, _) => Accept();
                list.Items.Add(item);
            }
        }

        void Accept()
        {
            if ((list.SelectedItem as ListBoxItem)?.Tag is not ProcessInfo p) return;
            _result = p;
            DialogResult = true;
        }

        search.TextChanged += (_, _) => Fill();
        list.SelectionChanged += (_, _) => ok.IsEnabled = list.SelectedItem is not null;
        ok.Click += (_, _) => Accept();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(new Button { Content = L.T("Annulla"), IsCancel = true });
        buttons.Children.Add(ok);
        var title = new TextBlock { Text = L.T("Processi aperti"), Style = Ui.Style("H1"), FontSize = 24 };
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(title);
        root.Children.Add(search);
        root.Children.Add(buttons);
        root.Children.Add(list);
        Content = root;
        Fill();
        Loaded += (_, _) => search.Focus();
    }

    private static List<Row> Load()
    {
        var titles = new Dictionary<int, string>();
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try { if (p.MainWindowTitle is { Length: > 0 } t) titles[p.Id] = t; } catch (InvalidOperationException) { }
            p.Dispose();
        }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return [.. new ProcessList().Snapshot()
            .Where(p => p.Pid != Environment.ProcessId && (titles.ContainsKey(p.Pid) || p.Path?.StartsWith(windows, StringComparison.OrdinalIgnoreCase) != true))
            .Select(p => new Row(p, titles.GetValueOrDefault(p.Pid, ""), p.Path ?? L.T("percorso non leggibile: verrà usato il nome"), titles.ContainsKey(p.Pid)))
            .OrderByDescending(r => r.HasWindow).ThenBy(r => r.Info.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(r => (r.Info.Name, r.Path, r.Title))];
    }
}
