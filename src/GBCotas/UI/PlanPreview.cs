using System.Windows;
using System.Windows.Media;
using Gestaobim.Cotas.Core;

namespace Gestaobim.Cotas.UI;

/// <summary>
/// Previa desenhada do plano: paredes e ambientes da vista ao fundo, cadeias de cota por cima, na mesma geometria que vai para o
/// Revit. Cadeia desmarcada aparece tracejada em cinza. E so leitura: nada aqui mexe no modelo.
/// </summary>
public sealed class PlanPreview : FrameworkElement
{
    private static readonly Brush WallBrush = Freeze(new SolidColorBrush(Color.FromRgb(120, 128, 140)));
    private static readonly Brush RoomBrush = Freeze(new SolidColorBrush(Color.FromRgb(196, 214, 236)));
    private static readonly Brush InternalBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
    private static readonly Brush MiddleBrush = Freeze(new SolidColorBrush(Color.FromRgb(180, 83, 9)));
    private static readonly Brush ExternalBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 24, 39)));
    private static readonly Brush OffBrush = Freeze(new SolidColorBrush(Color.FromRgb(170, 176, 184)));

    private readonly IReadOnlyList<PlanLine> _walls;
    private readonly IReadOnlyList<RoomRef> _rooms;
    private IReadOnlyList<PlacedChain> _chains = [];
    private Func<PlacedChain, bool> _isOn = _ => true;

    public PlanPreview(ExtractionView view)
    {
        _walls = view.Walls;
        _rooms = view.Rooms;
        ClipToBounds = true;
        Background = Brushes.Transparent;
    }

    public Brush? Background { get; set; }

    public void SetChains(IReadOnlyList<PlacedChain> chains, Func<PlacedChain, bool> isOn)
    {
        _chains = chains;
        _isOn = isOn;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 8 || height < 8) return;
        if (Background is not null) dc.DrawRectangle(Background, null, new Rect(0, 0, width, height));
        var box = Extent();
        if (box.Width <= 0 || box.Height <= 0) return;

        var scale = Math.Min(width / box.Width, height / box.Height);
        var ox = (width - box.Width * scale) / 2;
        var oy = (height - box.Height * scale) / 2;
        Point P(double x, double y) => new(ox + (x - box.MinX) * scale, height - oy - (y - box.MinY) * scale);

        var wallPen = new Pen(WallBrush, 1);
        var roomPen = new Pen(RoomBrush, 1) { DashStyle = new DashStyle([4, 3], 0) };
        foreach (var room in _rooms)
            dc.DrawRectangle(null, roomPen, new Rect(P(room.Box.MinX, room.Box.MaxY), P(room.Box.MaxX, room.Box.MinY)));
        foreach (var wall in _walls)
            dc.DrawLine(wallPen, P(wall.X1, wall.Y1), P(wall.X2, wall.Y2));

        foreach (var chain in _chains)
        {
            var on = _isOn(chain);
            var brush = !on ? OffBrush : chain.Chain.Level switch
            {
                Level.Internal => InternalBrush,
                Level.Intermediate => MiddleBrush,
                _ => ExternalBrush,
            };
            var pen = new Pen(brush, on ? 1.4 : 1) { DashStyle = on ? null : new DashStyle([3, 3], 0) };
            var first = chain.Refs[0].Pos;
            var last = chain.Refs[^1].Pos;
            var a = chain.Chain.Dir == Dir.X ? P(first, chain.LinePos) : P(chain.LinePos, first);
            var b = chain.Chain.Dir == Dir.X ? P(last, chain.LinePos) : P(chain.LinePos, last);
            dc.DrawLine(pen, a, b);
            foreach (var point in chain.Refs)
            {
                var tick = chain.Chain.Dir == Dir.X ? P(point.Pos, chain.LinePos) : P(chain.LinePos, point.Pos);
                dc.DrawLine(pen, new Point(tick.X - 2.5, tick.Y - 2.5), new Point(tick.X + 2.5, tick.Y + 2.5));
            }
        }
    }

    private Box Extent()
    {
        var has = false;
        var box = new Box(0, 0, 0, 0);
        void Add(Box other)
        {
            box = has ? Box.Union(box, other) : other;
            has = true;
        }
        foreach (var room in _rooms) Add(room.Box);
        foreach (var wall in _walls)
            Add(new Box(Math.Min(wall.X1, wall.X2), Math.Min(wall.Y1, wall.Y2), Math.Max(wall.X1, wall.X2), Math.Max(wall.Y1, wall.Y2)));
        foreach (var chain in _chains)
        {
            var first = chain.Refs[0].Pos;
            var last = chain.Refs[^1].Pos;
            Add(chain.Chain.Dir == Dir.X
                ? new Box(first, chain.LinePos, last, chain.LinePos)
                : new Box(chain.LinePos, first, chain.LinePos, last));
        }
        return has ? box.Expand(Math.Max(box.Width, box.Height) * 0.04 + 200) : box;
    }

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>O que a previa precisa da vista, sem carregar as <c>Reference</c> do Revit.</summary>
public sealed record ExtractionView(IReadOnlyList<PlanLine> Walls, IReadOnlyList<RoomRef> Rooms);