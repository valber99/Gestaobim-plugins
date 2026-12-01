using System;
using System.Collections.Generic;
using System.Linq;

namespace Gestaobim.Cotas.Core;

/// <summary>Direcao medida pela cota, nos eixos da VISTA (x = para a direita, y = para cima), valha a vista que valer.</summary>
public enum Dir { X, Y }

/// <summary>De que lado da construcao a linha de cota fica. Cotas em X ficam em cima ou embaixo; em Y, a esquerda ou a direita.</summary>
public enum Side { Top, Bottom, Left, Right }

/// <summary>Nivel da cadeia: interna (vaos), intermediaria (eixos e paredes) e externa (medida total). A externa fica mais longe.</summary>
public enum Level { Internal = 0, Intermediate = 1, External = 2 }

/// <summary>O que a referencia e no modelo.</summary>
public enum RefKind { ExteriorFace, InteriorFace, WallCore, Axis, Opening, Column }

/// <summary>
/// Uma referencia de cota ja extraida do Revit: um plano perpendicular a direcao medida.
/// <paramref name="Pos"/> e a coordenada ao longo da direcao medida (mm, nos eixos da vista); <paramref name="PerpMin"/> e
/// <paramref name="PerpMax"/> sao o trecho que a referencia ocupa na outra direcao (uma face de parede ocupa o comprimento da parede),
/// usado para saber a que fachada ela pertence. O <paramref name="Id"/> e o que a IA ve (r01, r02...): ela nunca recebe
/// coordenadas para alterar. <paramref name="HostId"/> e a parede que hospeda a abertura (para saber a que ambiente ela pertence).
/// </summary>
public sealed record RefPoint(string Id, Dir Dir, RefKind Kind, double Pos, double PerpMin, double PerpMax, string Label, long? ElementId = null, long? HostId = null)
{
    public bool IsWallFace => Kind is RefKind.ExteriorFace or RefKind.InteriorFace;
};

/// <summary>Retangulo alinhado aos eixos da vista, em mm. Usado para tags, textos, cotas existentes e as faixas das cadeias.</summary>
public readonly record struct Box(double MinX, double MinY, double MaxX, double MaxY)
{
    public bool Intersects(Box other, double margin = 0) =>
        MinX < other.MaxX + margin && MaxX > other.MinX - margin && MinY < other.MaxY + margin && MaxY > other.MinY - margin;

    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public double Area => Width * Height;
    public double CenterX => (MinX + MaxX) / 2;
    public double CenterY => (MinY + MaxY) / 2;

    public bool Contains(double x, double y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;

    public Box Expand(double margin) => new(MinX - margin, MinY - margin, MaxX + margin, MaxY + margin);

    public static Box Union(Box a, Box b) =>
        new(Math.Min(a.MinX, b.MinX), Math.Min(a.MinY, b.MinY), Math.Max(a.MaxX, b.MaxX), Math.Max(a.MaxY, b.MaxY));
}

/// <summary>Segmento de desenho (parede, contorno de ambiente) em mm da vista. Serve para a previa da janela, nao para cotar.</summary>
public readonly record struct PlanLine(double X1, double Y1, double X2, double Y2);

/// <summary>
/// Um ambiente da vista: o retangulo que ele ocupa e as referencias que o delimitam. Cadeia de ambiente e ancorada neste
/// retangulo (a linha fica dentro do ambiente), e nao na fachada do predio.
/// </summary>
public sealed record RoomRef(string Id, string Name, Box Box, IReadOnlyList<string> RefIds, bool Selected = false)
{
    public double AreaM2 => Box.Area / 1_000_000;
};

/// <summary>O resumo da vista que o planejador (por regras ou por IA) recebe.</summary>
public sealed record ViewSummary(
    double Scale,
    string ViewName,
    string Discipline,
    Box Building,
    IReadOnlyList<RefPoint> Refs,
    IReadOnlyList<Box> Obstacles,
    IReadOnlyList<RoomRef>? Rooms = null)
{
    public IEnumerable<RefPoint> RefsOf(Dir dir) => Refs.Where(r => r.Dir == dir);

    public RefPoint? Find(string id) => Refs.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

    public IReadOnlyList<RoomRef> AllRooms => Rooms ?? [];

    public RoomRef? FindRoom(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : AllRooms.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

    /// <summary>Ambiente cujo retangulo contem o ponto (para saber de quem e uma abertura).</summary>
    public RoomRef? RoomAt(double x, double y) => AllRooms.FirstOrDefault(r => r.Box.Contains(x, y));
}

/// <summary>
/// Uma cadeia do plano: quais referencias, em que direcao, de que lado e em que nivel. <paramref name="Room"/> vazio = cadeia da
/// fachada do predio; preenchido = cadeia interna daquele ambiente, desenhada dentro dele.
/// </summary>
public sealed record Chain(string Id, Dir Dir, Side Side, Level Level, IReadOnlyList<string> RefIds, string? Room = null)
{
    public bool IsRoom => !string.IsNullOrWhiteSpace(Room);
};

public sealed record ChainError(string ChainId, string Message);

/// <summary>Cadeia ja posicionada: a linha de cota esta em <see cref="LinePos"/> (mm, na direcao perpendicular a medida).</summary>
public sealed record PlacedChain(
    Chain Chain,
    IReadOnlyList<RefPoint> Refs,          // em ordem crescente de Pos
    double LinePos,
    Box Strip,                              // faixa ocupada: linha, texto e eventuais textos deslocados
    IReadOnlyList<int> ShiftedSegments,     // segmentos curtos demais para o texto: o texto sobe para a segunda fileira
    IReadOnlyList<double> SegmentLengths,
    int Attempts);

/// <summary>Cadeia que nao coube: o motivo vai para o preview e para o relatorio.</summary>
public sealed record UnplacedChain(Chain Chain, string Reason);

public sealed record SolverResult(IReadOnlyList<PlacedChain> Placed, IReadOnlyList<UnplacedChain> Unplaced);