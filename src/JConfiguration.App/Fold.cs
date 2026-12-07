using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace JConfiguration.App;

/// <summary>
/// Contenuto che si apre e si chiude in altezza. Da chiuso non occupa spazio e non è raggiungibile
/// con Tab o dai lettori dello schermo.
/// </summary>
public sealed class Fold : Decorator
{
    public static readonly DependencyProperty OpenProperty = DependencyProperty.Register(nameof(Open), typeof(bool), typeof(Fold), new(false, (o, _) => ((Fold)o).OnOpen()));
    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register("Progress", typeof(double), typeof(Fold),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure, (o, _) => ((Fold)o).OnProgress()));

    public bool Open { get => (bool)GetValue(OpenProperty); set => SetValue(OpenProperty, value); }

    /// <summary>Mentre si apre, scorre la pagina quanto basta per tenerlo visibile insieme a ciò che lo contiene.</summary>
    public bool Follow { get; set; }

    private double Progress => (double)GetValue(ProgressProperty);

    public Fold() => (ClipToBounds, Opacity, IsHitTestVisible) = (true, 0, false);

    public override UIElement Child { get => base.Child; set { base.Child = value; Sync(); } }

    private void Sync()
    {
        if (Child is { } c) c.Visibility = Open || Progress > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpen()
    {
        IsHitTestVisible = Open; // mentre si chiude non si può più premere
        Sync();
        if (!Motion.Allowed(this))
        {
            BeginAnimation(ProgressProperty, null);
            SetValue(ProgressProperty, Open ? 1d : 0d);
            Sync();
            return;
        }
        // Dopo il primo calcolo del contenuto: così il tempo speso a crearlo non mangia l'inizio del movimento.
        Dispatcher.BeginInvoke(() =>
        {
            double height = Child?.DesiredSize.Height ?? 0;
            var a = new DoubleAnimation(Open ? 1 : 0, TimeSpan.FromMilliseconds(Math.Clamp(170 + height * 0.2, 180, 280))) { EasingFunction = Motion.Out };
            a.Completed += (_, _) => { Sync(); Announce(); };
            BeginAnimation(ProgressProperty, a);
        }, DispatcherPriority.ContextIdle);
    }

    /// <summary>
    /// WPF conserva l'elenco dei controlli letto dalle tecnologie assistive e dentro gli elenchi non lo rinnova.
    /// Con un nodo proprio, invisibile a chi naviga, il pannello può aggiornare il suo contenuto.
    /// </summary>
    private sealed class Peer(Fold f) : FrameworkElementAutomationPeer(f)
    {
        protected override bool IsControlElementCore() => false;
        protected override bool IsContentElementCore() => false;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private void Announce() => UIElementAutomationPeer.FromElement(this)?.ResetChildrenCache();

    private void OnProgress()
    {
        Opacity = Progress;
        ClipToBounds = Progress < 1;
        if (Follow && Open && Motion.Allowed(this)) Dispatcher.BeginInvoke(() => { if (Open) (Parent as FrameworkElement)?.BringIntoView(); }, DispatcherPriority.Loaded);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not { } c) return default;
        c.Measure(new Size(constraint.Width, double.PositiveInfinity));
        return new Size(c.DesiredSize.Width, c.DesiredSize.Height * Progress);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Child?.Arrange(new Rect(0, 0, size.Width, Child.DesiredSize.Height));
        return size;
    }
}
