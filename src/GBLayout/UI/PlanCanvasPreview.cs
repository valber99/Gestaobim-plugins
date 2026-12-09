using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Gestaobim.Layout.Core;

namespace Gestaobim.Layout.UI;

/// <summary>
/// Renderizador vetorial nativo em WPF para pre-visualizacao instantanea de plantas compiladas do ArchLang
/// (suporta grade 2x2 e visualizacao detalhada, diferenciando moveis existentes do Revit de moveis novos).
/// </summary>
public sealed class PlanCanvasPreview : FrameworkElement
{
    private CompiledPlan? _plan;
    private HashSet<string> _lockedRooms = new(StringComparer.OrdinalIgnoreCase);

    private static readonly SolidColorBrush BgBrush = Freeze(Color.FromRgb(0xFA, 0xFB, 0xFC));
    private static readonly SolidColorBrush GridBrush = Freeze(Color.FromRgb(0xEE, 0xF2, 0xF6));
    private static readonly SolidColorBrush WallExtBrush = Freeze(Color.FromRgb(0x1E, 0x29, 0x3B));
    private static readonly SolidColorBrush WallPartBrush = Freeze(Color.FromRgb(0x47, 0x55, 0x69));
    private static readonly SolidColorBrush DoorBrush = Freeze(Color.FromRgb(0xD9, 0x77, 0x06));
    private static readonly SolidColorBrush WindowBrush = Freeze(Color.FromRgb(0x02, 0x84, 0xC7));
    private static readonly SolidColorBrush ExistingFurnFill = Freeze(Color.FromArgb(0xCC, 0xDB, 0xEA, 0xFE));
    private static readonly SolidColorBrush ExistingFurnStroke = Freeze(Color.FromRgb(0x1D, 0x4E, 0xD8));
    private static readonly SolidColorBrush NewFurnFill = Freeze(Color.FromArgb(0xCC, 0xFE, 0xF3, 0xC7));
    private static readonly SolidColorBrush NewFurnStroke = Freeze(Color.FromRgb(0xB4, 0x53, 0x09));
    private static readonly SolidColorBrush LockedStroke = Freeze(Color.FromRgb(0x05, 0x96, 0x69));
    private static readonly SolidColorBrush LabelBrush = Freeze(Color.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush SubLabelBrush = Freeze(Color.FromRgb(0x64, 0x74, 0x8B));

    private static readonly Color[] RoomPalette =
    [
        Color.FromRgb(0xF0, 0xF9, 0xFF),
        Color.FromRgb(0xF0, 0xFD, 0xF4),
        Color.FromRgb(0xFF, 0xFB, 0xEB),
        Color.FromRgb(0xFA, 0xF5, 0xFF),
        Color.FromRgb(0xFF, 0xF1, 0xF2),
        Color.FromRgb(0xEC, 0xFE, 0xFF),
    ];

    public void SetPlan(CompiledPlan? plan, IEnumerable<string>? lockedRooms = null)
    {
        _plan = plan;
        _lockedRooms = lockedRooms is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(lockedRooms, StringComparer.OrdinalIgnoreCase);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 10 || h < 10) return;

        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        if (_plan is null)
        {
            DrawCenteredMessage(dc, w, h, "Sem prévia compilada");
            return;
        }

        // Calcula bounding box geral em mm
        var xs = new List<double>();
        var ys = new List<double>();
        foreach (var r in _plan.Rooms)
        {
            foreach (var p in r.Polygon) { xs.Add(p.X); ys.Add(p.Y); }
        }
        foreach (var wall in _plan.Walls)
        {
            xs.Add(wall.Start.X); xs.Add(wall.End.X);
            ys.Add(wall.Start.Y); ys.Add(wall.End.Y);
        }
        foreach (var f in _plan.Furniture)
        {
            var (fw, fd) = PlanGeometry.EffectiveSize(f.WidthMm, f.DepthMm, f.RotationDeg);
            xs.Add(f.X); xs.Add(f.X + fw);
            ys.Add(f.Y); ys.Add(f.Y + fd);
        }
        if (xs.Count == 0)
        {
            DrawCenteredMessage(dc, w, h, "Planta vazia");
            return;
        }

        var minX = xs.Min();
        var maxX = xs.Max();
        var minY = ys.Min();
        var maxY = ys.Max();
        var spanX = Math.Max(1000, maxX - minX);
        var spanY = Math.Max(1000, maxY - minY);

        var pad = Math.Min(w, h) < 220 ? 14.0 : 26.0;
        pad = Math.Min(pad, Math.Min(w, h) * 0.2);
        var scale = Math.Min((w - pad * 2) / spanX, (h - pad * 2) / spanY);
        if (scale <= 0 || double.IsNaN(scale)) return;
        var offX = (w - spanX * scale) * 0.5 - minX * scale;
        var offY = (h - spanY * scale) * 0.5 - minY * scale;

        Point ToPx(double xMm, double yMm) => new(offX + xMm * scale, offY + yMm * scale);

        // 1) Ambientes preenchidos
        for (var i = 0; i < _plan.Rooms.Count; i++)
        {
            var r = _plan.Rooms[i];
            if (r.Polygon.Count < 3) continue;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(ToPx(r.Polygon[0].X, r.Polygon[0].Y), isFilled: true, isClosed: true);
                for (var k = 1; k < r.Polygon.Count; k++)
                    ctx.LineTo(ToPx(r.Polygon[k].X, r.Polygon[k].Y), isStroked: true, isSmoothJoin: false);
            }
            geo.Freeze();

            var fill = new SolidColorBrush(RoomPalette[i % RoomPalette.Length]);
            fill.Freeze();
            var isLocked = _lockedRooms.Contains(r.Id);
            var pen = isLocked ? new Pen(LockedStroke, 1.8) { DashStyle = DashStyles.Dash } : new Pen(GridBrush, 0.8);
            dc.DrawGeometry(fill, pen, geo);
        }

        // 2) Moveis (retangulos com medidas exatas)
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var f in _plan.Furniture)
        {
            var (effW, effD) = PlanGeometry.EffectiveSize(f.WidthMm, f.DepthMm, f.RotationDeg);
            var tl = ToPx(f.X, f.Y);
            var rw = Math.Max(3, effW * scale);
            var rh = Math.Max(3, effD * scale);
            var isExisting = f.ExistingRevitElementId.HasValue;
            var rect = new Rect(tl.X, tl.Y, rw, rh);
            dc.DrawRectangle(
                isExisting ? ExistingFurnFill : NewFurnFill,
                new Pen(isExisting ? ExistingFurnStroke : NewFurnStroke, 1.1),
                rect);

            if (rw > 26 && rh > 14 && !string.IsNullOrWhiteSpace(f.Label))
            {
                var fontSize = Math.Clamp(Math.Min(rw / 8.0, rh / 2.2), 7.5, 10.5);
                var ft = new FormattedText(
                    Truncate(f.Label, 16),
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    fontSize,
                    isExisting ? ExistingFurnStroke : NewFurnStroke,
                    dpi);
                ft.MaxTextWidth = Math.Max(10, rw - 4);
                ft.TextAlignment = TextAlignment.Center;
                dc.DrawText(ft, new Point(tl.X + 2, tl.Y + (rh - ft.Height) * 0.5));
            }
        }

        // 3) Paredes
        foreach (var wall in _plan.Walls)
        {
            var isExt = string.Equals(wall.Category, "exterior", StringComparison.OrdinalIgnoreCase);
            var strokePx = Math.Clamp(wall.ThicknessMm * scale, isExt ? 2.4 : 1.4, 9.0);
            var pen = new Pen(isExt ? WallExtBrush : WallPartBrush, strokePx)
            {
                StartLineCap = PenLineCap.Square,
                EndLineCap = PenLineCap.Square,
            };
            dc.DrawLine(pen, ToPx(wall.Start.X, wall.Start.Y), ToPx(wall.End.X, wall.End.Y));
        }

        // 4) Portas e janelas
        foreach (var op in _plan.Openings)
        {
            var center = ToPx(op.X, op.Y);
            var rPx = Math.Clamp(op.WidthMm * scale * 0.45, 3.5, 14.0);
            var isWin = string.Equals(op.Kind, "window", StringComparison.OrdinalIgnoreCase);
            if (isWin)
            {
                dc.DrawRectangle(Brushes.White, new Pen(WindowBrush, 2.0), new Rect(center.X - rPx, center.Y - 3, rPx * 2, 6));
            }
            else
            {
                dc.DrawEllipse(Brushes.White, new Pen(DoorBrush, 1.6), center, rPx * 0.55, rPx * 0.55);
            }
        }

        // 5) Rotulos e areas dos ambientes
        foreach (var r in _plan.Rooms)
        {
            // Ambientes em poligono podem vir sem x/y/width/height: mede pela caixa do poligono.
            var (rWidth, rHeight) = r.Polygon.Count >= 3
                ? (r.Polygon.Max(p => p.X) - r.Polygon.Min(p => p.X), r.Polygon.Max(p => p.Y) - r.Polygon.Min(p => p.Y))
                : (r.Width, r.Height);
            var rwPx = rWidth * scale;
            var rhPx = rHeight * scale;
            if (rwPx < 28 || rhPx < 18) continue;

            var labelAt = PlanGeometry.InteriorPoint(r);
            var cx = offX + labelAt.X * scale;
            var cy = offY + labelAt.Y * scale;
            var nameText = (_lockedRooms.Contains(r.Id) ? "🔒 " : "") + (string.IsNullOrWhiteSpace(r.Label) ? r.Id : r.Label);
            var fontSize = Math.Clamp(Math.Min(w, h) / 28.0, 8.5, 12.5);
            var ftName = new FormattedText(
                Truncate(nameText, 20),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                fontSize,
                LabelBrush,
                dpi)
            {
                TextAlignment = TextAlignment.Center,
            };
            var ftArea = new FormattedText(
                $"{r.AreaM2:0.0} m²",
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),
                Math.Max(7.5, fontSize - 1.5),
                SubLabelBrush,
                dpi)
            {
                TextAlignment = TextAlignment.Center,
            };
            dc.DrawText(ftName, new Point(cx, cy - ftName.Height));
            dc.DrawText(ftArea, new Point(cx, cy));
        }
    }

    private void DrawCenteredMessage(DrawingContext dc, double w, double h, string text)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12, SubLabelBrush, dpi);
        dc.DrawText(ft, new Point((w - ft.Width) * 0.5, (h - ft.Height) * 0.5));
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
