using System;
using System.Collections.Generic;
using Gestaobim.Ai;

namespace Gestaobim.Layout.Core;

public enum LayoutSourceKind
{
    ExistingRevit,
    FromScratch,
    FromImage,
    FromPdf,
    FromDwg,
}

public enum ReferenceRole
{
    BasePlan,
    StyleReference,
}

public enum LayoutApplyMode
{
    ActiveViewDirect,
    NewDesignOption,
}

public sealed record Point2D(double X, double Y);

public sealed record ExistingWall(
    long ElementId,
    string TypeName,
    Point2D Start,
    Point2D End,
    double ThicknessMm,
    double HeightMm,
    bool IsExterior,
    bool IsStructural);

public sealed record ExistingOpening(
    long ElementId,
    string Kind, // "door" | "window"
    string TypeName,
    Point2D Center,
    double WidthMm,
    double HeightMm,
    double SillMm,
    long? HostWallId);

public sealed record ExistingRoom(
    long ElementId,
    string Id,
    string Name,
    double AreaM2,
    IReadOnlyList<Point2D> Polygon);

/// <summary>
/// Movel existente no Revit convertido para um retangulo orientado em planta com as mesmas medidas (largura x profundidade).
/// </summary>
public sealed record ExistingFurniture(
    long ElementId,
    string ArchId,
    string Category,
    string ArchCategory,
    string Label,
    string FamilyName,
    string TypeName,
    double XMm,
    double YMm,
    double WidthMm,
    double DepthMm,
    double HeightMm,
    int RotationDeg,
    string? RoomId);

/// <summary>
/// Fotografia 2D em milimetros (eixo +x direita, +y baixo, padrao ArchLang) de uma planta do Revit ou DWG.
/// Guarda a origem em pes do Revit para reconstruir tudo no local exato.
/// </summary>
public sealed record RevitProjectSnapshot(
    string SourceName,
    string LevelName,
    double OriginXFt,
    double OriginYFt,
    double ElevationFt,
    double BoundsWidthMm,
    double BoundsHeightMm,
    IReadOnlyList<ExistingWall> Walls,
    IReadOnlyList<ExistingOpening> Openings,
    IReadOnlyList<ExistingRoom> Rooms,
    IReadOnlyList<ExistingFurniture> Furniture);

public sealed record ReferenceAsset(
    string FilePath,
    string Label,
    ReferenceRole Role,
    string MimeType,
    byte[] Bytes);

public sealed record ArchDiagnostic(
    string Code,
    string Severity,
    string Message,
    int Line,
    int Col,
    string? Fix);

public sealed record CompiledWall(
    string Id,
    string Category, // "exterior" | "partition" | "existing" | "new" | "demolish"
    double ThicknessMm,
    double HeightMm,
    Point2D Start,
    Point2D End,
    string Status);

public sealed record CompiledRoom(
    string Id,
    string Label,
    string RoomType,
    double X,
    double Y,
    double Width,
    double Height,
    double AreaM2,
    IReadOnlyList<Point2D> Polygon);

public sealed record CompiledOpening(
    string Id,
    string Kind, // "door" | "window" | "opening"
    double X,
    double Y,
    double WidthMm,
    double SillMm,
    double HeadMm,
    string? Hinge,
    string? Swing);

public sealed record CompiledFurniture(
    string Id,
    string Category,
    string Label,
    double X,
    double Y,
    double WidthMm,
    double DepthMm,
    int RotationDeg,
    string? RoomId,
    long? ExistingRevitElementId);

public sealed record CompiledPlan(
    string PlanName,
    string Caption,
    double TotalAreaM2,
    double BoundsWidthMm,
    double BoundsHeightMm,
    IReadOnlyList<CompiledWall> Walls,
    IReadOnlyList<CompiledRoom> Rooms,
    IReadOnlyList<CompiledOpening> Openings,
    IReadOnlyList<CompiledFurniture> Furniture);

public sealed record ArchCompileResult(
    bool Ok,
    string ArchSource,
    string? SvgContent,
    byte[]? PreviewPngBytes,
    string? PlanJson,
    string? DescribeJson,
    CompiledPlan? Plan,
    IReadOnlyList<ArchDiagnostic> Diagnostics,
    IReadOnlyList<string> Suggestions,
    double? TasteScore,
    IReadOnlyList<string> TasteAdvice,
    string? ErrorOutput);

public sealed record VariantRevision(
    int RevisionNumber,
    string Note,
    string ArchSource,
    string? SvgContent,
    byte[]? PreviewPngBytes,
    CompiledPlan? Plan,
    IReadOnlyList<ArchDiagnostic> Diagnostics,
    double? TasteScore,
    DateTime TimestampUtc);

public sealed class LayoutVariant
{
    public int Index { get; init; }
    public string Title { get; set; } = "";
    public string Strategy { get; set; } = "";
    public string ArchSource { get; set; } = "";
    public string? SvgContent { get; set; }
    public byte[]? PreviewPngBytes { get; set; }
    public CompiledPlan? Plan { get; set; }
    public List<ArchDiagnostic> Diagnostics { get; set; } = [];
    public double? TasteScore { get; set; }
    public List<string> TasteAdvice { get; set; } = [];
    public string? ErrorMessage { get; set; }
    public List<ChatMessage> ChatHistory { get; } = [];
    public List<VariantRevision> Revisions { get; } = [];
    public HashSet<string> LockedRooms { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsValid => Plan is not null && (!string.IsNullOrWhiteSpace(SvgContent) || PreviewPngBytes is { Length: > 0 });
    public int ErrorCount => Diagnostics.FindAll(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)).Count;
    public int WarningCount => Diagnostics.FindAll(d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase)).Count;
}

public sealed record StudyRequest(
    LayoutSourceKind SourceKind,
    string UserBrief,
    RevitProjectSnapshot? Snapshot,
    string? BaseArchCode,
    IReadOnlyList<ReferenceAsset> References,
    string? ReferenceScaleHint,
    int VariantCount = 4,
    string Theme = "presentation");
