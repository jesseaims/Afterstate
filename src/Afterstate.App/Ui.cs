using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Afterstate.Core;

namespace Afterstate.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public void RaiseAll() => PropertyChanged?.Invoke(this, new(null));
}

public sealed record Option(string Value, string Label)
{
    public override string ToString() => Label;
}

public static class Ui
{
    public static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    public static Style Style(string key) => (Style)Application.Current.FindResource(key);

    public static (string Text, Brush Color) State(ProfileState s) => s switch
    {
        ProfileState.Active => (L.T("Applicato"), Brush("Accent")),
        ProfileState.Applying => (L.T("In applicazione"), Brush("Accent")),
        ProfileState.Failed => (L.T("Errore"), Brush("Danger")),
        ProfileState.Held => (L.T("Fermo"), Brush("Amber")),
        ProfileState.NeedsReview => (L.T("Da esaminare"), Brush("Amber")),
        ProfileState.Paused => (L.T("Sospeso"), Brush("Amber")),
        ProfileState.Waiting => (L.T("In attesa"), Brush("Muted")),
        ProfileState.Idle => (L.T("Non monitorato"), Brush("ControlLine")),
        _ => (L.T("Disabilitato"), Brush("ControlLine")),
    };

    public static TextBlock Text(string text, string style = "Hint", double top = 0) => new() { Text = style == "Hint" ? Bare(text) : text, Style = Style(style), Margin = new Thickness(0, top, 0, style == "Label" ? 8 : 0), TextWrapping = TextWrapping.Wrap };

    /// <summary>Una frase sola sta senza punto finale, un paragrafo lo tiene.</summary>
    private static string Bare(string text) => text.EndsWith('.') && !text.Contains(". ") ? text[..^1] : text;

    /// <summary>Barra del titolo scura, coerente con lo sfondo. Le cornici restano quelle di Windows.</summary>
    public static void DarkTitle(Window w) => w.SourceInitialized += (_, _) =>
    {
        var h = new WindowInteropHelper(w).Handle;
        int dark = 1, color = 0x100F0F;
        DwmSetWindowAttribute(h, 20, ref dark, 4);
        DwmSetWindowAttribute(h, 35, ref color, 4);
    };

    /// <summary>Prepara una finestra secondaria: stile comune, centrata, Esc per chiudere.</summary>
    public static void Dialog(Window w, Window? owner)
    {
        w.Style = Style("AppWindow");
        w.Owner = owner;
        w.ShowInTaskbar = owner is null;
        w.WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        w.MaxHeight = SystemParameters.WorkArea.Height;
        w.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape && e.OriginalSource is not ComboBoxItem and not ComboBox { IsDropDownOpen: true }) { e.Handled = true; w.Close(); } };
        DarkTitle(w);
    }

    /// <summary>Reagisce al cambio di stato e non al clic, così vale anche per tastiera e tecnologie assistive.</summary>
    public static void OnToggle(CheckBox c, Action action)
    {
        c.Checked += (_, _) => action();
        c.Unchecked += (_, _) => action();
    }

    /// <summary>Limita la larghezza restando allineato a sinistra.</summary>
    public static Grid Cap(UIElement child, double max)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new() { MaxWidth = max });
        g.Children.Add(child);
        return g;
    }

    /// <summary>Menu sotto un pulsante. Una voce senza azione è un'intestazione, un testo vuoto è un separatore.</summary>
    public static void Menu(Button button, params (string Text, string Glyph, Action? Click)[] items)
    {
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (text, glyph, click) in items)
        {
            if (text.Length == 0) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = text, Icon = new TextBlock { Text = glyph, Style = Style("Glyph") }, IsEnabled = click is not null };
            // Differito: il menu si chiude prima che l'azione apra una finestra.
            if (click is not null) item.Click += (_, _) => button.Dispatcher.BeginInvoke(click);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>Salva (true), scarta (false) o annulla (null).</summary>
    public static bool? AskSave(Window owner, string name)
    {
        bool? result = null;
        var w = new Window { Title = L.T("Modifiche non salvate"), Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize };
        Dialog(w, owner);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
        var save = new Button { Content = L.T("Salva"), Style = Style("Primary"), IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        var discard = new Button { Content = L.T("Scarta"), Margin = new Thickness(8, 0, 0, 0) };
        save.Click += (_, _) => { result = true; w.Close(); };
        discard.Click += (_, _) => { result = false; w.Close(); };
        buttons.Children.Add(new Button { Content = L.T("Annulla"), IsCancel = true });
        buttons.Children.Add(discard);
        buttons.Children.Add(save);
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(Text(L.F($"Salvare le modifiche a «{name}»?"), "H2"));
        panel.Children.Add(Text(L.T("Se le scarti, il profilo torna all'ultima versione salvata."), top: 8));
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => save.Focus();
        w.ShowDialog();
        return result;
    }

    public static bool Confirm(Window owner, string title, string text, string action, bool canCancel = true)
    {
        var ok = new Button { Content = action, Style = Style("Primary"), IsDefault = !canCancel, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
        var w = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize };
        Dialog(w, owner);
        if (canCancel) buttons.Children.Add(new Button { Content = L.T("Annulla"), IsCancel = true });
        buttons.Children.Add(ok);
        ok.Click += (_, _) => w.DialogResult = true;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(Text(title, "H2"));
        panel.Children.Add(new ScrollViewer { Content = Text(text), MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 0), Focusable = false });
        panel.Children.Add(buttons);
        w.Content = panel;
        w.Loaded += (_, _) => buttons.Children[0].Focus(); // se si può annullare, Invio non conferma per sbaglio
        return w.ShowDialog() == true;
    }

    public static void Info(Window owner, string title, string text) => Confirm(owner, title, text, L.T("Ho capito"), canCancel: false);

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
