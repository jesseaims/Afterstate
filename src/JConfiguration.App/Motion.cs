using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace JConfiguration.App;

/// <summary>
/// Movimenti dell'interfaccia: brevi, e solo in risposta all'utente. Aprendo una pagina o passando a un altro profilo
/// i controlli compaiono già nello stato giusto. Segue «Effetti di animazione» di Windows.
/// </summary>
public static class Motion
{
    public static readonly IEasingFunction Out = new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>Vero mentre si caricano dati: i cambi di stato non vanno animati.</summary>
    public static bool Quiet { get; set; }

    public static PopupAnimation Popup => SystemParameters.ClientAreaAnimation ? PopupAnimation.Fade : PopupAnimation.None;

    public static bool Allowed(FrameworkElement e) => e.IsLoaded && Fresh(e);

    /// <summary>Come Allowed, ma anche per righe appena create, che non hanno ancora ricevuto Loaded.</summary>
    private static bool Fresh(FrameworkElement e) => !Quiet && SystemParameters.ClientAreaAnimation && e.IsVisible;

    private static DoubleAnimation To(double value, int ms) => new(value, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Out };

    private static void Set(IAnimatable o, DependencyProperty p, double value, int ms, bool animate)
    {
        if (animate) { o.BeginAnimation(p, To(value, ms)); return; }
        o.BeginAnimation(p, null);
        ((DependencyObject)o).SetValue(p, value);
    }

    private static T Transform<T>(UIElement e) where T : Transform, new()
    {
        if (e.RenderTransform is T { IsFrozen: false } t) return t;
        e.RenderTransform = t = new T();
        return t;
    }

    // ---- Valori impostati dai trigger dello stile: il cambio diventa un passaggio graduale ----

    private static DependencyProperty Eased(string name, Action<FrameworkElement, double, bool> apply) => DependencyProperty.RegisterAttached(name, typeof(double), typeof(Motion),
        new(double.NaN, (o, e) => { if (o is FrameworkElement f && e.NewValue is double v && !double.IsNaN(v)) apply(f, v, e.OldValue is double old && !double.IsNaN(old) && Allowed(f)); }));

    /// <summary>Opacità: sfondi al passaggio del mouse, segni di selezione.</summary>
    public static readonly DependencyProperty LevelProperty = Eased("Level", (e, v, move) => Set(e, UIElement.OpacityProperty, v, 140, move));
    public static double GetLevel(DependencyObject o) => (double)o.GetValue(LevelProperty);
    public static void SetLevel(DependencyObject o, double value) => o.SetValue(LevelProperty, value);

    /// <summary>Rotazione in gradi: frecce dei pannelli.</summary>
    public static readonly DependencyProperty AngleProperty = Eased("Angle", (e, v, move) => Set(Transform<RotateTransform>(e), RotateTransform.AngleProperty, v, 200, move));
    public static double GetAngle(DependencyObject o) => (double)o.GetValue(AngleProperty);
    public static void SetAngle(DependencyObject o, double value) => o.SetValue(AngleProperty, value);

    /// <summary>Ingrandimento: pressione dei pulsanti, pallino delle scelte.</summary>
    public static readonly DependencyProperty ScaleProperty = Eased("Scale", (e, v, move) =>
    {
        var t = Transform<ScaleTransform>(e);
        Set(t, ScaleTransform.ScaleXProperty, v, 120, move);
        Set(t, ScaleTransform.ScaleYProperty, v, 120, move);
    });
    public static double GetScale(DependencyObject o) => (double)o.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject o, double value) => o.SetValue(ScaleProperty, value);

    /// <summary>Menu ed elenchi a discesa: scendono di poco mentre compaiono.</summary>
    public static readonly DependencyProperty DropProperty = DependencyProperty.RegisterAttached("Drop", typeof(bool), typeof(Motion), new(false, (o, _) =>
        ((FrameworkElement)o).IsVisibleChanged += (s, e) =>
        {
            if (e.NewValue is true && SystemParameters.ClientAreaAnimation)
                Transform<TranslateTransform>((UIElement)s).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = Out });
        }));
    public static bool GetDrop(DependencyObject o) => (bool)o.GetValue(DropProperty);
    public static void SetDrop(DependencyObject o, bool value) => o.SetValue(DropProperty, value);

    // ---- Movimenti avviati dal codice ----

    /// <summary>Nuovo contenuto al posto del precedente: appare salendo di pochi pixel.</summary>
    public static void Enter(FrameworkElement e)
    {
        if (!Allowed(e)) return;
        // Nascosto subito e animato dopo il calcolo della pagina, così non si vede un fotogramma già completo.
        e.BeginAnimation(UIElement.OpacityProperty, null);
        e.Opacity = 0;
        e.Dispatcher.BeginInvoke(() =>
        {
            e.Opacity = 1;
            e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { FillBehavior = FillBehavior.Stop });
            Slide(e, 10);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Riporta l'elemento al suo posto partendo da una distanza verticale.</summary>
    public static void Slide(FrameworkElement e, double from)
    {
        if (!Fresh(e)) return;
        // Resta alla partenza finché la pagina non è pronta, poi si muove.
        var t = Transform<TranslateTransform>(e);
        t.BeginAnimation(TranslateTransform.YProperty, null);
        t.Y = from;
        e.Dispatcher.BeginInvoke(() =>
        {
            if (t.Y != from) return; // nel frattempo è partito un altro movimento
            t.Y = 0;
            t.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Riga scavalcata da un'altra: ricompare mentre scorre, così i due testi non si sovrappongono.</summary>
    public static void Reveal(FrameworkElement e)
    {
        if (Fresh(e)) e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }, FillBehavior = FillBehavior.Stop });
    }

    /// <summary>Riga appena aggiunta: fa spazio e compare.</summary>
    public static void Grow(FrameworkElement e)
    {
        if (!Fresh(e) || e.ActualHeight <= 0) return;
        e.ClipToBounds = true;
        var a = new DoubleAnimation(0, e.ActualHeight, TimeSpan.FromMilliseconds(220)) { EasingFunction = Out, FillBehavior = FillBehavior.Stop };
        a.Completed += (_, _) => e.ClipToBounds = false;
        a.CurrentTimeInvalidated += (_, _) => e.Dispatcher.BeginInvoke(e.BringIntoView, DispatcherPriority.Loaded);
        e.BeginAnimation(FrameworkElement.HeightProperty, a);
        e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { FillBehavior = FillBehavior.Stop });
    }

    /// <summary>Riga rimossa: si richiude, poi esegue il resto.</summary>
    public static void Shrink(FrameworkElement? e, Action then)
    {
        if (e is null || !Allowed(e) || e.ActualHeight <= 0) { then(); return; }
        (e.ClipToBounds, e.IsHitTestVisible) = (true, false);
        var a = new DoubleAnimation(e.ActualHeight, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = Out };
        a.Completed += (_, _) => then();
        e.BeginAnimation(FrameworkElement.HeightProperty, a);
        e.BeginAnimation(UIElement.OpacityProperty, To(0, 130));
    }

    /// <summary>Pannello che entra da sinistra sopra la pagina, con lo sfondo che si scurisce.</summary>
    public static void Drawer(FrameworkElement pane, FrameworkElement scrim, bool open, bool animate = true)
    {
        bool was = pane.Visibility == Visibility.Visible && pane.IsHitTestVisible;
        pane.IsHitTestVisible = scrim.IsHitTestVisible = open;
        var t = Transform<TranslateTransform>(pane);
        if (open && !was && pane.Visibility != Visibility.Visible) { Set(t, TranslateTransform.XProperty, -pane.Width, 0, false); Set(scrim, UIElement.OpacityProperty, 0, 0, false); }
        animate &= !Quiet && SystemParameters.ClientAreaAnimation;
        if (open) pane.Visibility = scrim.Visibility = Visibility.Visible;
        if (!animate)
        {
            Set(t, TranslateTransform.XProperty, 0, 0, false);
            Set(scrim, UIElement.OpacityProperty, 1, 0, false);
            if (!open) pane.Visibility = scrim.Visibility = Visibility.Collapsed;
            return;
        }
        if (open == was) return;
        var a = To(open ? 0 : -pane.Width, 210);
        a.Completed += (_, _) => { if (!pane.IsHitTestVisible) pane.Visibility = scrim.Visibility = Visibility.Collapsed; };
        t.BeginAnimation(TranslateTransform.XProperty, a);
        scrim.BeginAnimation(UIElement.OpacityProperty, To(open ? 1 : 0, 210));
    }

    // ---- Interruttori e spunte ----

    private static readonly Duration Time = TimeSpan.FromMilliseconds(200);
    private static Color Off => ((SolidColorBrush)Ui.Brush("Muted")).Color; // letto a ogni uso: il tema può non essere ancora caricato
    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

    public static readonly DependencyProperty AnimatedProperty = DependencyProperty.RegisterAttached("Animated", typeof(bool), typeof(Motion), new(false, OnAnimated));
    public static bool GetAnimated(DependencyObject o) => (bool)o.GetValue(AnimatedProperty);
    public static void SetAnimated(DependencyObject o, bool value) => o.SetValue(AnimatedProperty, value);

    /// <summary>0 = spento, 1 = acceso.</summary>
    private static readonly DependencyProperty ProgressProperty = DependencyProperty.RegisterAttached("Progress", typeof(double), typeof(Motion), new(0d, (o, _) => Draw((CheckBox)o)));

    private static void OnAnimated(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not CheckBox c || e.NewValue is not true) return;
        c.Checked += OnChanged;
        c.Unchecked += OnChanged;
        c.Loaded += (_, _) => { Go(c, false); Draw(c); };
    }

    private static void OnChanged(object sender, RoutedEventArgs e)
    {
        var c = (CheckBox)sender;
        if (!(c.IsLoaded && c.IsVisible && c.IsFocused && SystemParameters.ClientAreaAnimation)) { Go(c, false); return; }
        // Parte dopo che la pagina ha finito di aggiornarsi, altrimenti i primi fotogrammi andrebbero persi.
        c.Dispatcher.BeginInvoke(() => Go(c, true), DispatcherPriority.Loaded);
    }

    private static void Go(CheckBox c, bool animate)
    {
        double to = c.IsChecked == true ? 1 : 0;
        // Senza valore iniziale riparte da dov'è: un secondo clic a metà corsa inverte il movimento senza scatti.
        if (animate) { c.BeginAnimation(ProgressProperty, new DoubleAnimation(to, Time) { EasingFunction = Ease }); return; }
        c.BeginAnimation(ProgressProperty, null);
        c.SetValue(ProgressProperty, to);
    }

    private static void Draw(CheckBox c)
    {
        double p = (double)c.GetValue(ProgressProperty);
        if (c.Template?.FindName("On", c) is UIElement on) on.Opacity = p;
        if (c.Template?.FindName("K", c) is not FrameworkElement k) return;
        if (k is Border knob)
        {
            // Il pomello si allunga a metà corsa e torna tondo all'arrivo.
            double stretch = 5 * Math.Sin(Math.PI * p);
            knob.Width = 10 + stretch;
            knob.Background = new SolidColorBrush(Off + (Colors.White - Off) * (float)p);
            knob.Margin = new Thickness(4 + (16 - stretch) * p, 0, 0, 0);
        }
        else
        {
            k.Opacity = p;
            k.RenderTransform = new ScaleTransform(0.5 + p / 2, 0.5 + p / 2);
        }
    }
}
