using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Afterstate.App;

/// <summary>Cosa cambia il profilo, per disegnarlo. Mode è nullo se la risoluzione resta quella di Windows.</summary>
public sealed record DeskState(Size Native, Size? Mode, string Scaling, int? Volume, bool Mouse, bool On, bool Playing, ImageSource? Icon)
{
    public static readonly DeskState Empty = new(new(1920, 1080), null, "", null, false, true, false, null);
}

/// <summary>
/// La scrivania del profilo: il monitor con la collina del logo e, se il profilo li tocca, cassa e mouse.
/// Di giorno il profilo è abilitato, di notte è spento. L'immagine segue l'adattamento scelto: stirata o centrata.
/// </summary>
public sealed class Desk : FrameworkElement
{
    private const double W = 360, H = 200, Floor = 184;
    private static readonly DependencyProperty LightProperty = DependencyProperty.Register("Light", typeof(double), typeof(Desk), new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    private DeskState _state = DeskState.Empty;

    public Desk() => (Width, Height, IsHitTestVisible) = (W, H, false);

    public void Show(DeskState s, bool animate)
    {
        bool turned = s.On != _state.On;
        _state = s;
        double to = s.On ? 1 : 0;
        if (turned && animate && Motion.Allowed(this)) BeginAnimation(LightProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(500)) { EasingFunction = Motion.Out });
        else if (turned || !animate) { BeginAnimation(LightProperty, null); SetValue(LightProperty, to); }
        InvalidateVisual();
    }

    // ---- Colori: notte e giorno ----

    private static Color C(uint rgb, double alpha = 1) => Color.FromArgb((byte)Math.Round(255 * Math.Clamp(alpha, 0, 1)), (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    private static Color Mix(uint night, uint day, double t) => C(night) * (float)(1 - t) + C(day) * (float)t;
    private static SolidColorBrush Fill(uint rgb, double alpha = 1) => new(C(rgb, alpha));
    private static LinearGradientBrush Down(params (Color Color, double At)[] stops) => new(new GradientStopCollection(stops.Select(s => new GradientStop(s.Color, s.At))), 90);

    private static StreamGeometry Shape(Point from, bool closed, params Point[] beziers)
    {
        var g = new StreamGeometry();
        using (var c = g.Open()) { c.BeginFigure(from, closed, closed); c.PolyBezierTo(beziers, true, true); }
        g.Freeze();
        return g;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double light = (double)GetValue(LightProperty);
        double ratio = Math.Clamp(_state.Native.Width / _state.Native.Height, 0.6, 3.6);
        double sw = Math.Min(236, 134 * ratio), sh = sw / ratio;
        var screen = new Rect(Math.Round((W - sw) / 2), Math.Round(150 - sh), Math.Round(sw), Math.Round(sh));
        double mid = W / 2;

        // Ombra sul piano, piede e collo
        dc.DrawEllipse(new RadialGradientBrush(C(0, 0.5), C(0, 0)), null, new Point(mid, Floor + 1), 96, 8);
        dc.DrawRectangle(Down((C(0x18181A), 0), (C(0x2E2E32), 1)), null, new Rect(mid - 15, 154, 30, 26));
        dc.DrawRoundedRectangle(Down((C(0x48484D), 0), (C(0x29292C), 0.35), (C(0x1F1F22), 1)), null, new Rect(mid - 44, 178, 88, 6), 3, 3);

        // Cornice
        var bezel = Rect.Inflate(screen, 6, 6);
        dc.DrawRoundedRectangle(Down((C(0x4A4A50), 0), (C(0x2A2A2D), 0.04), (C(0x222225), 1)), null, bezel, 8, 8);
        dc.DrawRoundedRectangle(Fill(0x050506), null, Rect.Inflate(screen, 1, 1), 3, 3);
        dc.DrawRoundedRectangle(new SolidColorBrush(Mix(0x55555A, 0xA3CC4A, light)), null, new Rect(bezel.Right - 18, bezel.Bottom - 4, 6, 2), 1, 1);

        dc.PushClip(new RectangleGeometry(screen, 2, 2));
        DrawPicture(dc, screen, light);
        // Riflesso leggero del vetro
        var glass = new StreamGeometry();
        using (var c = glass.Open())
        {
            c.BeginFigure(new(screen.Left + screen.Width * 0.58, screen.Top), true, true);
            c.PolyLineTo([new(screen.Right, screen.Top), new(screen.Right, screen.Bottom), new(screen.Left + screen.Width * 0.86, screen.Bottom)], false, false);
        }
        dc.DrawGeometry(Fill(0xFFFFFF, 0.045), null, glass);
        dc.Pop();

        if (_state.Volume is { } v) DrawSpeaker(dc, v);
        if (_state.Mouse) DrawMouse(dc);
    }

    /// <summary>L'immagine come la vedrà l'utente: piena, stirata rispetto alle sue proporzioni, oppure centrata con le bande nere.</summary>
    private void DrawPicture(DrawingContext dc, Rect screen, double light)
    {
        var mode = _state.Mode ?? _state.Native;
        if (_state.Mode is not null && _state.Scaling == "center")
        {
            double w = screen.Width * Math.Min(1, mode.Width / _state.Native.Width), h = screen.Height * Math.Min(1, mode.Height / _state.Native.Height);
            var r = new Rect(screen.X + (screen.Width - w) / 2, screen.Y + (screen.Height - h) / 2, w, h);
            dc.PushClip(new RectangleGeometry(r));
            dc.PushTransform(new TranslateTransform(r.X, r.Y));
            DrawScene(dc, r.Width, r.Height, light);
            dc.Pop();
            dc.Pop();
            return;
        }
        double wide = _state.Scaling == "stretch" ? screen.Height * mode.Width / mode.Height : screen.Width;
        dc.PushTransform(new TransformGroup { Children = { new ScaleTransform(screen.Width / wide, 1), new TranslateTransform(screen.X, screen.Y) } });
        DrawScene(dc, wide, screen.Height, light);
        dc.Pop();
    }

    private static readonly (double X, double Y)[] Stars = [(0.07, 0.36), (0.15, 0.12), (0.24, 0.3), (0.33, 0.08), (0.41, 0.24), (0.5, 0.13), (0.57, 0.34), (0.66, 0.09), (0.73, 0.25), (0.9, 0.12), (0.95, 0.33)];
    private static readonly (double X, double Y, double Rx, double Ry, double A)[] Clouds =
    [
        (0.30, 0.22, 0.15, 0.060, 0.95), (0.23, 0.25, 0.10, 0.045, 0.85), (0.38, 0.26, 0.12, 0.040, 0.80),
        (0.74, 0.14, 0.17, 0.050, 0.90), (0.83, 0.18, 0.13, 0.055, 0.90), (0.66, 0.18, 0.10, 0.035, 0.75),
        (0.55, 0.40, 0.16, 0.030, 0.70), (0.10, 0.42, 0.13, 0.028, 0.65), (0.92, 0.40, 0.12, 0.030, 0.65),
    ];

    private void DrawScene(DrawingContext dc, double w, double h, double light)
    {
        Point P(double x, double y) => new(x * w, y * h);
        dc.DrawRectangle(Down((Mix(0x070D3A, 0x3F82D2, light), 0), (Mix(0x13218A, 0x7FB3E8, light), 0.36), (Mix(0x2F49B5, 0xDCECF7, light), 0.64)), null, new Rect(0, 0, w, h));
        if (light < 1)
        {
            foreach (var (x, y) in Stars) dc.DrawEllipse(Fill(0xE8ECFF, 0.85 * (1 - light)), null, P(x, y), 0.8, 0.8);
            dc.DrawEllipse(Fill(0xF1F0E2, 1 - light), null, P(0.82, 0.22), h * 0.055, h * 0.055);
        }
        foreach (var (x, y, rx, ry, a) in Clouds)
            dc.DrawEllipse(new RadialGradientBrush(new GradientStopCollection { new(C(0xFFFFFF, a * light), 0), new(C(0xFFFFFF, a * light * 0.75), 0.45), new(C(0xFFFFFF, 0), 1) }), null, P(x, y), rx * w, ry * h * 1.7);

        // Colline: quella dietro, più fredda, poi il crinale in luce
        dc.DrawGeometry(Down((Mix(0x12305A, 0x7FB04A, light), 0), (Mix(0x0C1F3D, 0x4F8A2B, light), 1)), null,
            Shape(P(0.42, 1), true, P(0.52, 0.70), P(0.74, 0.56), P(1.02, 0.60), P(1.02, 0.8), P(1.02, 0.9), P(1.02, 1.02), P(0.8, 1.02), P(0.6, 1.02), P(0.42, 1)));
        var hill = Shape(P(-0.02, 0.72), true, P(0.16, 0.60), P(0.36, 0.53), P(0.56, 0.60), P(0.74, 0.66), P(0.88, 0.74), P(1.02, 0.76), P(1.02, 0.85), P(1.02, 0.95), P(1.02, 1.02), P(0.7, 1.02), P(0.3, 1.02), P(-0.02, 1.02));
        dc.DrawGeometry(Down((Mix(0x1D4A52, 0xBEDC55, light), 0), (Mix(0x15383F, 0x86BC35, light), 0.4), (Mix(0x0B2228, 0x4C8A20, light), 1)), null, hill);
        dc.PushClip(hill);
        // Ombre delle nuvole sul prato
        dc.DrawEllipse(new RadialGradientBrush(C(0x2B5C12, 0.42 * light + 0.12), C(0x2B5C12, 0)), null, P(0.24, 0.80), w * 0.22, h * 0.07);
        dc.DrawEllipse(new RadialGradientBrush(C(0x2B5C12, 0.38 * light + 0.12), C(0x2B5C12, 0)), null, P(0.72, 0.90), w * 0.26, h * 0.08);
        dc.Pop();

        if (_state.Playing)
        {
            dc.DrawRectangle(Fill(0x000000, 0.28), null, new Rect(0, 0, w, h));
            DrawIcon(dc, new Rect(w / 2 - 24, h / 2 - 24, 48, 48), 10);
            return;
        }
        // Desktop in attesa: collegamento dell'app e barra delle applicazioni
        DrawIcon(dc, new Rect(10, 10, 24, 24), 5);
        double bar = 9;
        dc.DrawRectangle(Fill(0x0B0D14, 0.62), null, new Rect(0, h - bar, w, bar));
        dc.DrawRoundedRectangle(new SolidColorBrush(Mix(0x4B6A6E, 0xA3CC4A, light)), null, new Rect(3, h - bar + 2.5, 14, 4), 2, 2);
        dc.DrawRoundedRectangle(Fill(0xFFFFFF, 0.35), null, new Rect(w - 17, h - bar + 3.5, 12, 2), 1, 1);
    }

    private void DrawIcon(DrawingContext dc, Rect r, double radius)
    {
        if (_state.Icon is null) return;
        dc.PushClip(new RectangleGeometry(r, radius, radius));
        dc.DrawImage(_state.Icon, r);
        dc.Pop();
    }

    /// <summary>Cassa: gli archi accesi sono in proporzione al volume.</summary>
    private static void DrawSpeaker(DrawingContext dc, int volume)
    {
        var box = new Rect(4, Floor - 68, 34, 68);
        dc.DrawEllipse(new RadialGradientBrush(C(0, 0.45), C(0, 0)), null, new Point(21, Floor + 1), 26, 5);
        dc.DrawRoundedRectangle(Down((C(0x47474C), 0), (C(0x29292C), 0.05), (C(0x1E1E21), 1)), null, box, 6, 6);
        foreach (var (y, r) in new[] { (Floor - 52, 7.0), (Floor - 24, 12.0) })
        {
            var c = new Point(21, y);
            dc.DrawEllipse(Fill(0x111113), new Pen(Fill(0x3B3B40), 1), c, r, r);
            dc.DrawEllipse(new RadialGradientBrush(C(0x3A3A3F), C(0x18181A)), null, c, r * 0.5, r * 0.5);
        }
        for (int i = 0; i < 3; i++)
        {
            bool on = volume > i * 33;
            double r = 7 + i * 4;
            var arc = new StreamGeometry();
            using (var g = arc.Open()) { g.BeginFigure(new(36 + i * 2.6, Floor - 24 - r * 0.8), false, false); g.ArcTo(new(36 + i * 2.6, Floor - 24 + r * 0.8), new(r, r), 0, false, SweepDirection.Clockwise, true, false); }
            dc.DrawGeometry(null, new Pen(on ? Fill(0xA3CC4A) : Fill(0xFFFFFF, 0.12), 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, arc);
        }
    }

    private static void DrawMouse(DrawingContext dc)
    {
        double x = 320, y = Floor;
        dc.DrawEllipse(new RadialGradientBrush(C(0, 0.45), C(0, 0)), null, new Point(x + 16, y + 1), 24, 5);
        dc.DrawGeometry(Down((C(0x55555B), 0), (C(0x2E2E32), 0.3), (C(0x1D1D20), 1)), null,
            Shape(new(x, y), true, new(x, y - 13), new(x + 7, y - 20), new(x + 16, y - 20), new(x + 25, y - 20), new(x + 32, y - 13), new(x + 32, y), new(x + 22, y + 1), new(x + 10, y + 1), new(x, y)));
        dc.DrawLine(new Pen(Fill(0x0E0E10), 1), new(x + 16, y - 19), new(x + 16, y - 6));
        dc.DrawRoundedRectangle(Fill(0xA3CC4A), null, new Rect(x + 14.5, y - 17, 3, 6), 1.5, 1.5);
    }
}
