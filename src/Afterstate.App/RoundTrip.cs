using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Afterstate.App;

/// <summary>Momento del profilo evidenziato sulla linea.</summary>
public enum TripPart { Whole, Start, Exit, Focus }

/// <summary>
/// La linea di andata e ritorno: sale quando l'app si apre e torna giù quando si chiude.
/// Se il valore non viene ripristinato resta in alto, se torna a un valore scelto si ferma a metà.
/// </summary>
public sealed class RoundTrip : FrameworkElement
{
    private static DependencyProperty Dp<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(RoundTrip), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender, changed));

    /// <summary>1 = torna com'era, 0,5 = torna a un valore scelto, 0 = resta.</summary>
    public static readonly DependencyProperty BackProperty = Dp("Back", 1d, (o, e) => ((RoundTrip)o).Go((double)e.NewValue));
    public static readonly DependencyProperty StrokeProperty = Dp<Brush?>("Stroke", null);
    public static readonly DependencyProperty RestProperty = Dp<Brush?>("Rest", null);
    public static readonly DependencyProperty PartProperty = Dp("Part", TripPart.Whole);
    private static readonly DependencyProperty DropProperty = Dp("Drop", 1d);

    public double Back { get => (double)GetValue(BackProperty); set => SetValue(BackProperty, value); }
    /// <summary>Colore della linea, o del solo momento evidenziato.</summary>
    public Brush? Stroke { get => (Brush?)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    /// <summary>Colore del resto della linea quando è evidenziato un momento solo.</summary>
    public Brush? Rest { get => (Brush?)GetValue(RestProperty); set => SetValue(RestProperty, value); }
    public TripPart Part { get => (TripPart)GetValue(PartProperty); set => SetValue(PartProperty, value); }

    /// <summary>Per le schede: quale momento rappresentano.</summary>
    public static readonly DependencyProperty PhaseProperty = DependencyProperty.RegisterAttached("Phase", typeof(TripPart), typeof(RoundTrip), new(TripPart.Whole));
    public static TripPart GetPhase(DependencyObject o) => (TripPart)o.GetValue(PhaseProperty);
    public static void SetPhase(DependencyObject o, TripPart value) => o.SetValue(PhaseProperty, value);

    public RoundTrip() => (Width, Height, VerticalAlignment) = (36, 16, VerticalAlignment.Center);

    private void Go(double to)
    {
        if (Motion.Allowed(this)) { BeginAnimation(DropProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(200)) { EasingFunction = Motion.Out }); return; }
        BeginAnimation(DropProperty, null);
        SetValue(DropProperty, to);
    }

    protected override void OnRender(DrawingContext dc)
    {
        const double low = 12.5, high = 3.5;
        double end = high + (low - high) * (double)GetValue(DropProperty);
        Point[] p = [new(2, low), new(8, low), new(12, high), new(24, high), new(28, end), new(34, end)];
        void Line(Brush? brush, int from, int to)
        {
            if (brush is null) return;
            var g = new StreamGeometry();
            using (var c = g.Open()) { c.BeginFigure(p[from], false, false); c.PolyLineTo(p[(from + 1)..(to + 1)], true, true); }
            dc.DrawGeometry(null, new Pen(brush, 1.75) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, g);
        }
        if (Part == TripPart.Whole) { Line(Stroke, 0, 5); return; }
        Line(Rest, 0, 5);
        var (a, b) = Part switch { TripPart.Start => (0, 2), TripPart.Exit => (3, 5), _ => (2, 3) };
        Line(Stroke, a, b);
    }
}
