using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Afterstate.Core;

namespace Afterstate.App;

/// <summary>
/// «Come funziona Afterstate»: indice e un capitolo alla volta. I testi stanno in <see cref="Guide"/>, qui si decide solo come mostrarli.
/// Con poco spazio l'indice si apre sopra il capitolo.
/// </summary>
public sealed class GuidePage : UserControl, IPage
{
    private readonly ActionRegistry _registry;
    private readonly Window _window;
    private readonly Action<string> _open;
    private readonly IReadOnlyList<GuideChapter> _chapters = Guide.Chapters();
    private readonly ListBox _index = new();
    private readonly ColumnDefinition _sideColumn = new();
    private readonly DockPanel _side = new() { Margin = new Thickness(12, 20, 8, 12) };
    private readonly TextBlock _where = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Expander _fold = new() { IsExpanded = true };
    private readonly StackPanel _top = new() { Margin = new Thickness(24, 16, 24, 12) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    private readonly StackPanel _body = new() { Margin = new Thickness(32, 20, 32, 32) };
    private readonly Dictionary<string, FrameworkElement> _titles = [];
    private readonly List<Grid> _rows = [];
    private bool? _narrow;
    private bool _stacked;

    /// <param name="open">Apre un'altra pagina dell'app: «profiles», «activity» o «settings».</param>
    public GuidePage(ActionRegistry registry, Window window, Action<string> open)
    {
        (_registry, _window, _open) = (registry, window, open);
        AutomationProperties.SetName(_index, L.T("Capitoli della guida"));
        foreach (var c in _chapters)
        {
            var item = new ListBoxItem { Content = new TextBlock { Text = c.Title, TextWrapping = TextWrapping.Wrap }, Tag = c };
            AutomationProperties.SetName(item, c.Title);
            _index.Items.Add(item);
        }
        _index.SelectionChanged += (_, _) => { if (Chapter is { } c) Show(c); };
        // Solo sulle voci: la barra di scorrimento dell'indice non deve chiuderlo.
        _index.PreviewMouseLeftButtonUp += (_, e) => { if (_narrow == true && e.OriginalSource is DependencyObject o && ItemsControl.ContainerFromElement(_index, o) is not null) _fold.IsExpanded = false; };
        _index.KeyDown += (_, e) => { if (e.Key == Key.Enter) { if (_narrow == true) _fold.IsExpanded = false; FocusTitle(Chapter!.Id); e.Handled = true; } };

        var title = new TextBlock { Text = L.T("Come funziona Afterstate"), Style = Ui.Style("H1"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 0, 16) };
        DockPanel.SetDock(title, Dock.Top);
        _side.Children.Add(title);
        _top.Children.Add(new TextBlock { Text = L.T("Come funziona Afterstate"), Style = Ui.Style("H1"), Margin = new Thickness(0, 0, 0, 12) });
        _fold.Header = _where;
        AutomationProperties.SetName(_fold, L.T("Indice"));
        _top.Children.Add(_fold);

        _scroll.Content = Ui.Cap(_body, 760);
        var reader = new DockPanel();
        var bar = new Border { Child = _top, BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(0, 0, 0, 1) };
        DockPanel.SetDock(bar, Dock.Top);
        reader.Children.Add(bar);
        reader.Children.Add(_scroll);
        var edge = new Border { Child = _side, BorderBrush = Ui.Brush("Line"), BorderThickness = new Thickness(0, 0, 1, 0) };
        var root = new Grid();
        root.ColumnDefinitions.Add(_sideColumn);
        root.ColumnDefinitions.Add(new());
        Grid.SetColumn(reader, 1);
        root.Children.Add(edge);
        root.Children.Add(reader);
        Content = root;

        SizeChanged += (_, _) => Arrange();
        Go(_chapters[0].Id);
    }

    public void Refresh() { }

    private GuideChapter? Chapter => (_index.SelectedItem as ListBoxItem)?.Tag as GuideChapter;

    /// <summary>Capitolo aperto, per ritrovarlo dopo un cambio di lingua.</summary>
    public string Current => Chapter!.Id;

    /// <summary>Apre «capitolo» o «capitolo/sezione».</summary>
    public void Go(string target)
    {
        var parts = target.Split('/');
        _index.SelectedItem = _index.Items.Cast<ListBoxItem>().First(i => ((GuideChapter)i.Tag).Id == parts[0]);
        _index.ScrollIntoView(_index.SelectedItem);
        if (!IsLoaded) return;
        if (_narrow == true) _fold.IsExpanded = false;
        FocusTitle(parts[^1]);
    }

    /// <summary>Porta in cima un titolo e gli dà il fuoco: da lì Tab, frecce e PagGiù proseguono la lettura.</summary>
    private void FocusTitle(string id) => Dispatcher.BeginInvoke(() =>
    {
        if (!_titles.TryGetValue(id, out var t) || !t.IsVisible) return;
        t.Focus();
        _scroll.ScrollToVerticalOffset(id == Current ? 0 : t.TranslatePoint(default, _body).Y + _body.Margin.Top - 20);
    }, DispatcherPriority.Background);

    // ---- Spazio disponibile ------------------------------------------------------------

    private void Arrange()
    {
        bool narrow = ActualWidth < 860;
        if (narrow != _narrow)
        {
            _fold.IsExpanded = _narrow is null; // aperto la prima volta, poi decide chi legge
            _narrow = narrow;
            _side.Children.Remove(_index);
            _fold.Content = null;
            if (narrow) _fold.Content = _index; else _side.Children.Add(_index);
            _sideColumn.Width = new GridLength(narrow ? 0 : 280);
            _top.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            _index.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        }
        // Aperto sopra il capitolo, l'indice lascia comunque vedere l'inizio del testo.
        _index.MaxHeight = narrow ? Math.Max(120, ActualHeight - 220) : double.PositiveInfinity;
        double width = ActualWidth - _sideColumn.Width.Value;
        _body.Margin = new Thickness(narrow ? 24 : 32, 20, narrow ? 24 : 32, 32);
        if (_stacked == width < 560) return;
        _stacked = !_stacked;
        foreach (var r in _rows) Arrange(r);
    }

    /// <summary>Nome accanto alla spiegazione, o sopra se lo spazio è poco.</summary>
    private void Arrange(Grid row)
    {
        row.ColumnDefinitions[0].Width = new GridLength(_stacked ? 0 : 200);
        Grid.SetColumnSpan(row.Children[0], _stacked ? 2 : 1);
        Grid.SetColumn(row.Children[1], _stacked ? 0 : 1);
        Grid.SetColumnSpan(row.Children[1], _stacked ? 2 : 1);
        Grid.SetRow(row.Children[1], _stacked ? 1 : 0);
    }

    // ---- Capitolo ------------------------------------------------------------------------

    private void Show(GuideChapter c)
    {
        _titles.Clear();
        _rows.Clear();
        _body.Children.Clear();
        _where.Inlines.Clear();
        _where.Inlines.Add(new Run(L.T("Indice")) { FontWeight = FontWeights.Medium });
        _where.Inlines.Add(new Run("  ·  " + c.Title) { Foreground = Ui.Brush("Muted") });

        Title(c.Id, c.Title, 24, AutomationHeadingLevel.Level1, 0);
        _body.Children.Add(Text(c.Intro, 8));
        Contents(c);
        foreach (var s in c.Sections)
        {
            _body.Children.Add(new Border { Height = 1, Background = Ui.Brush("Line"), Margin = new Thickness(0, 28, 0, 0) });
            Title(s.Id, s.Title, 18, AutomationHeadingLevel.Level2, 24);
            if (_registry.Find(s.Id) is { } h) _body.Children.Add(Facts(h));
            foreach (var b in s.Blocks) Add(b);
        }
        if (_chapters.SkipWhile(x => x.Id != c.Id).ElementAtOrDefault(1) is { } next)
        {
            var go = new Button { Content = new TextBlock { Text = L.T("Avanti: ") + next.Title, TextTrimming = TextTrimming.CharacterEllipsis }, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 36, 0, 0) };
            AutomationProperties.SetName(go, L.T("Avanti: ") + next.Title);
            go.Click += (_, _) => Go(next.Id);
            _body.Children.Add(go);
        }
        _scroll.ScrollToTop();
        Motion.Enter(_body);
    }

    private void Title(string id, string text, double size, AutomationHeadingLevel level, double top)
    {
        var t = new TextBlock { Text = text, Style = Ui.Style("H1"), FontSize = size, TextWrapping = TextWrapping.Wrap, Focusable = true, FocusVisualStyle = Ui.Style("FocusRing"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, top, 0, 0) };
        AutomationProperties.SetHeadingLevel(t, level);
        _titles[id] = t;
        _body.Children.Add(t);
    }

    /// <summary>Sezioni del capitolo. Il catalogo delle azioni le divide nelle stesse categorie di «Aggiungi azione».</summary>
    private void Contents(GuideChapter c)
    {
        _body.Children.Add(Heading(L.T("In questo capitolo"), 20));
        foreach (var group in c.Sections.GroupBy(s => _registry.Find(s.Id)?.Category ?? (s.Id == "keyboard" ? L.T("Tastiera") : "")))
        {
            var links = new StackPanel { Margin = new Thickness(0, -4, 0, 0) };
            foreach (var s in group) links.Children.Add(Link(s.Title, $"{c.Id}/{s.Id}"));
            if (group.Key.Length == 0) { links.Margin = new Thickness(0, 4, 0, 0); _body.Children.Add(links); }
            else _body.Children.Add(Row(group.Key, links, 8));
        }
    }

    private void Add(GuideBlock b)
    {
        var first = b.Items.Length > 0 ? b.Items[0].Text : "";
        switch (b.Kind)
        {
            case GuideKind.Text: _body.Children.Add(Text(first, 8)); break;
            case GuideKind.Heading: _body.Children.Add(Heading(first, 20)); break;
            case GuideKind.Steps:
                for (int i = 0; i < b.Items.Length; i++) _body.Children.Add(Marked($"{i + 1}.", b.Items[i].Text));
                break;
            case GuideKind.Bullets:
                foreach (var i in b.Items) _body.Children.Add(Marked("•", i.Text));
                break;
            case GuideKind.Rows:
                foreach (var i in b.Items) _body.Children.Add(Row(i.Name, Text(i.Text, 0), 12));
                break;
            case GuideKind.Check: _body.Children.Add(Box("Panel", "", "Accent", L.T("Come capire che ha funzionato"), first)); break;
            case GuideKind.Example: _body.Children.Add(Box("Panel", "", "Muted", L.T("Esempio"), first)); break;
            case GuideKind.Warning: _body.Children.Add(Box("Notice", "", "Amber", L.T("Attenzione"), first)); break;
            case GuideKind.See:
                _body.Children.Add(Heading(L.T("Vedi anche"), 20));
                foreach (var i in b.Items) _body.Children.Add(Link(TitleOf(i.Text), i.Text));
                break;
            case GuideKind.Open:
                var open = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 8) };
                open.Content = first switch { "wooting" => L.T("Guida a Wooting App Linking"), "profiles" => L.T("Apri Profili"), "activity" => L.T("Apri Attività"), _ => L.T("Apri Impostazioni") };
                open.Click += (_, _) => { if (first == "wooting") WootingGuide.Show(_window); else _open(first); };
                _body.Children.Add(open);
                break;
        }
    }

    private string TitleOf(string target)
    {
        var parts = target.Split('/');
        var c = _chapters.First(x => x.Id == parts[0]);
        return parts.Length == 1 ? c.Title : c.Sections.First(s => s.Id == parts[1]).Title;
    }

    /// <summary>Ciò che il catalogo dichiara dell'azione: non può restare indietro rispetto all'app.</summary>
    private TextBlock Facts(IActionHandler h)
    {
        var t = new TextBlock { Style = Ui.Style("Hint"), Margin = new Thickness(0, 4, 0, 0) };
        void Fact(string text, string color)
        {
            if (t.Inlines.Count > 0) t.Inlines.Add("  ·  ");
            t.Inlines.Add(new Run(text) { Foreground = Ui.Brush(color) });
        }
        Fact(h is ISettingHandler ? L.T("Si ripristina") : L.T("Non si annulla"), h is ISettingHandler ? "Accent" : "Muted");
        if (h.Experimental) Fact(L.T("Sperimentale"), "Amber");
        if (h.Type == "mouse.razer.dpi") Fact(L.T("Richiede un mouse Razer compatibile"), "Amber");
        if (h.WindowsNative) Fact(L.T("Consentita da «Solo impostazioni di Windows»"), "Muted");
        if (h.RequiresReview) Fact(L.T("Da approvare nei profili importati"), "Muted");
        return t;
    }

    // ---- Elementi --------------------------------------------------------------------------

    private static TextBlock Heading(string text, double top)
    {
        var t = new TextBlock { Text = text, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level3);
        return t;
    }

    /// <summary>[Salva] è un comando dell'app, `30%` un valore.</summary>
    private static TextBlock Text(string text, double top)
    {
        var t = new TextBlock { Style = Ui.Style("Hint"), FontSize = 14, LineHeight = 21, Margin = new Thickness(0, top, 0, 0) };
        foreach (var part in Regex.Split(text, @"(\[[^\]]+\]|`[^`]+`)").Where(p => p.Length > 0))
            t.Inlines.Add(part[0] switch
            {
                '[' => new Run(part[1..^1]) { Foreground = Ui.Brush("Text"), FontWeight = FontWeights.Medium },
                '`' => new Run(part[1..^1]) { Foreground = Ui.Brush("Text"), FontFamily = (System.Windows.Media.FontFamily)Application.Current.FindResource("Mono"), FontSize = 13 },
                _ => new Run(part),
            });
        return t;
    }

    private static DockPanel Marked(string mark, string text)
    {
        var m = new TextBlock { Text = mark, Style = Ui.Style("Hint"), FontSize = 14, LineHeight = 21, Width = 28, Foreground = Ui.Brush("Text") };
        DockPanel.SetDock(m, Dock.Left);
        var p = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        p.Children.Add(m);
        p.Children.Add(Text(text, 0));
        return p;
    }

    private Grid Row(string name, UIElement content, double top)
    {
        var g = new Grid { Margin = new Thickness(0, top, 0, 0) };
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new());
        g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        g.RowDefinitions.Add(new() { Height = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = name, LineHeight = 21, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 16, 2) });
        g.Children.Add(content);
        Arrange(g);
        _rows.Add(g);
        return g;
    }

    private static Border Box(string style, string glyph, string color, string title, string text)
    {
        var icon = new TextBlock { Text = glyph, Style = Ui.Style("Glyph"), Foreground = Ui.Brush(color), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 12, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Medium, LineHeight = 21 });
        words.Children.Add(Text(text, 2));
        var p = new DockPanel();
        p.Children.Add(icon);
        p.Children.Add(words);
        return new Border { Style = Ui.Style(style), Child = p, Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 16, 0, 0) };
    }

    private TextBlock Link(string text, string target)
    {
        var link = new Hyperlink(new Run(text)) { Foreground = Ui.Brush("Text"), FocusVisualStyle = Ui.Style("FocusRing") };
        AutomationProperties.SetName(link, text);
        link.Click += (_, _) => Go(target);
        return new TextBlock(link) { TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left, LineHeight = 21, Margin = new Thickness(0, 4, 0, 0) };
    }
}
