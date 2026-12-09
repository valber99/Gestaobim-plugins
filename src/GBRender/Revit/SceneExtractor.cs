using Autodesk.Revit.DB;
using Gestaobim.Render.Core;
using RenderVec = Gestaobim.Render.Core.Vec3;

namespace Gestaobim.Render.Revit;

/// <summary>A cena de uma vista 3D pronta para rasterizar: triangulos em metros, elementos e a camera.</summary>
public sealed class ExtractedScene
{
    public required Scene Scene { get; init; }
    public required Camera Camera { get; init; }
    public required CameraMeta Meta { get; init; }
    public required string ViewName { get; init; }
    public required int SkippedTransparent { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required Dictionary<long, XYZ[]> BoundingCorners { get; init; }   // por id do elemento, os 8 cantos (para a autoverificacao)
    public string CameraSource { get; init; } = "";                          // de onde saiu a janela da camera (diagnostico)
    public IReadOnlyDictionary<string, byte[]> Swatches { get; init; } = new Dictionary<string, byte[]>();  // miniaturas de material por chave
}

/// <summary>
/// Le a geometria visivel de uma vista 3D com o CustomExporter (o mesmo caminho dos exportadores do Revit): todos os triangulos que
/// o Revit desenharia, ja com as transformacoes das instancias e dos vinculos, por elemento. Vidro (transparencia acima de 50%) nao
/// entra: a janela aparece "aberta" e o que esta atras dela aparece, como numa abertura real para o fundo.
/// </summary>
public static class SceneExtractor
{
    public const double FtToM = 0.3048;

    /// <summary>Quantas miniaturas de material podem ir no pedido (as mesmas de ManifestOptions.MaxSwatches).</summary>
    public const int MaxSwatches = 3;

    public const string NeedsCropMessage = "Esta vista em perspectiva está sem recorte. Assim o Revit usa um enquadramento próprio que o plugin não consegue reproduzir. Nas propriedades da vista, ligue \"Recortar vista\" e ajuste o recorte ao enquadramento desejado. Depois gere de novo.";

    public static ExtractedScene Extract(Document doc, View3D view) => Extract(doc, view, null);

    /// <summary>
    /// <paramref name="uiView"/> e a janela aberta da vista: e dela que sai o retangulo que a pessoa esta vendo quando o recorte
    /// esta desligado (a vista guarda o enquadramento do recorte, nao o zoom/pan da tela).
    /// </summary>
    public static ExtractedScene Extract(Document doc, View3D view, Autodesk.Revit.UI.UIView? uiView)
    {
        if (view.IsTemplate) throw new InvalidOperationException("Escolha uma vista 3D de verdade, não um modelo de vista.");
        var context = new Context(doc);
        var exporter = new CustomExporter(doc, context) { ShouldStopOnError = false };
        exporter.Export(view);
        if (context.Scene.TriangleCount == 0)
            throw new InvalidOperationException("A vista 3D não tem geometria visível. Confira os filtros, o corte e a visibilidade das categorias.");

        var orientation = view.GetOrientation();
        var eye = ToVec(orientation.EyePosition);
        var forward = ToDir(orientation.ForwardDirection);
        var up = ToDir(orientation.UpDirection);
        var warnings = new List<string>(context.Warnings);
        // Com o recorte desligado a vista guarda um recorte antigo (ou nenhum), que nao e o que esta na tela: nesse caso quem
        // manda e a janela aberta. Conferido no autoteste contra o ExportImage: com o recorte ligado as imagens batem.
        var screenWindow = ScreenWindow(uiView, orientation, view.IsPerspective);

        Camera camera;
        string cameraSource;
        if (view.IsPerspective)
        {
            var crop = view.CropBox;
            var depth = -crop.Max.Z;
            var boxWindow = depth > 1e-6 && crop.Max.X > crop.Min.X && crop.Max.Y > crop.Min.Y
                ? (crop.Min.X / depth, crop.Max.X / depth, crop.Min.Y / depth, crop.Max.Y / depth)
                : ((double, double, double, double)?)null;
            // A janela da perspectiva vem do contorno do recorte em coordenadas do modelo: cada canto, visto do olho, da a tangente
            // direto. Nao depende de como o Revit guarda a CropBox (o plano do x/y nela varia entre vistas).
            var shapeWindow = CropWindow(view, orientation, perspective: true);
            var window = (view.CropBoxActive ? shapeWindow ?? boxWindow : null) ?? screenWindow;
            cameraSource = $"perspectiva por {(shapeWindow is not null ? "contorno do recorte" : boxWindow is not null ? "CropBox" : "padrao 60 graus")}; " +
                           $"contorno {Describe(shapeWindow)}, CropBox {Describe(boxWindow)}; " +
                           FormattableString.Invariant($"bruto: box min ({crop.Min.X:0.####}, {crop.Min.Y:0.####}, {crop.Min.Z:0.####}) max ({crop.Max.X:0.####}, {crop.Max.Y:0.####}, {crop.Max.Z:0.####}), ") +
                           FormattableString.Invariant($"origem-olho {(crop.Transform.Origin - orientation.EyePosition).GetLength():0.####}, Z.frente {crop.Transform.BasisZ.DotProduct(orientation.ForwardDirection):0.####}, ") +
                           RawShape(view, orientation) + $", recorte ativo {view.CropBoxActive}, recorte visivel {view.CropBoxVisible}";
            if (window is { } w)
                camera = Camera.CreatePerspectiveWindow(eye, forward, up, w.Item1, w.Item2, w.Item3, w.Item4);
            else
            {
                camera = Camera.CreatePerspective(eye, forward, up, 16 / 9.0, 60 * Math.PI / 180);
                warnings.Add("Não consegui ler o enquadramento da vista em perspectiva; usei 60 graus de abertura.");
            }
        }
        else if (view.CropBoxActive && CropWindow(view, orientation, perspective: false) is { } w)
        {
            camera = Camera.CreateOrthographicWindow(eye, forward, up, w.Item1 * FtToM, w.Item2 * FtToM, w.Item3 * FtToM, w.Item4 * FtToM);
            cameraSource = $"ortografica pelo contorno do recorte {Describe(w)}";
        }
        else if (screenWindow is { } s)
        {
            // Sem recorte ativo: enquadra exatamente o que esta na tela, sem pedir nada ao usuario.
            camera = Camera.CreateOrthographicWindow(eye, forward, up, s.Item1 * FtToM, s.Item2 * FtToM, s.Item3 * FtToM, s.Item4 * FtToM);
            cameraSource = $"ortografica pelo que esta na tela {Describe(s)}";
            if (CoversWholeScene(context.Corners, orientation, s))
                warnings.Add("A vista está afastada o bastante para mostrar o modelo inteiro. Aproxime o que quer renderizar para o render pegar só essa parte.");
        }
        else if (view.CropBoxActive)
        {
            camera = FitOrthographic(context.Scene, eye, forward, up);
            cameraSource = "ortografica enquadrando toda a geometria (recorte sem contorno utilizavel)";
            warnings.Add("Não consegui ler o contorno do recorte; enquadrei toda a geometria.");
        }
        else
        {
            // Sem recorte e sem a janela da vista (vista fechada, ponte MCP, autoteste): o mesmo "Zoom para ajustar" do Revit, o
            // modelo inteiro na direcao da vista. Melhor que recusar; o aviso diz como enquadrar so uma parte.
            camera = FitOrthographic(context.Scene, eye, forward, up);
            cameraSource = "ortografica enquadrando toda a geometria (sem recorte e sem a janela da vista)";
            warnings.Add("A vista não tem recorte e não está aberta na tela; enquadrei o modelo inteiro. Para renderizar só uma parte, ligue \"Recortar vista\" ou abra a vista e aproxime.");
        }

        var sun = SunAzimuth(view);
        var meta = new CameraMeta(Math.Max(0, orientation.EyePosition.Z * FtToM - LowestZ(doc, view)), sun);
        return new ExtractedScene
        {
            Scene = context.Scene,
            Camera = camera,
            Meta = meta,
            ViewName = view.Name,
            SkippedTransparent = context.SkippedTransparent,
            Warnings = warnings,
            BoundingCorners = context.Corners,
            CameraSource = cameraSource,
            Swatches = context.Swatches,
        };
    }

    /// <summary>
    /// A janela do recorte vista do olho, a partir do contorno do recorte em coordenadas do modelo: em perspectiva, as tangentes
    /// (x/z, y/z); em ortografica, x e y em pes. Null se nao ha contorno utilizavel.
    /// </summary>
    private static (double, double, double, double)? CropWindow(View3D view, ViewOrientation3D orientation, bool perspective)
    {
        IList<CurveLoop> loops;
        try { loops = view.GetCropRegionShapeManager().GetCropShape(); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        var forward = orientation.ForwardDirection.Normalize();
        var up = orientation.UpDirection.Normalize();
        var right = forward.CrossProduct(up).Normalize();
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        var any = false;
        foreach (var loop in loops)
            foreach (var curve in loop)
                foreach (var p in curve.Tessellate())
                {
                    var v = p - orientation.EyePosition;
                    var z = v.DotProduct(forward);
                    double x = v.DotProduct(right), y = v.DotProduct(up);
                    if (perspective)
                    {
                        if (z <= 1e-6) return null;
                        x /= z; y /= z;
                    }
                    any = true;
                    minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                }
        return any && maxX - minX > 1e-6 && maxY - minY > 1e-6 ? (minX, maxX, minY, maxY) : null;
    }

    private static string RawShape(View3D view, ViewOrientation3D o)
    {
        try
        {
            var f = o.ForwardDirection.Normalize(); var u = o.UpDirection.Normalize(); var r = f.CrossProduct(u);
            var pts = view.GetCropRegionShapeManager().GetCropShape().SelectMany(l => l.Select(c => c.GetEndPoint(0))).Take(4)
                .Select(p => { var d = p - o.EyePosition; return FormattableString.Invariant($"({d.DotProduct(r):0.###},{d.DotProduct(u):0.###},{d.DotProduct(f):0.###})"); });
            return "contorno bruto (x,y,z do olho) " + string.Join(" ", pts);
        }
        catch (Exception error) { return "contorno bruto indisponivel: " + error.Message; }
    }

    private static string Describe((double, double, double, double)? w) =>
        w is { } v ? FormattableString.Invariant($"[{v.Item1:0.###}, {v.Item2:0.###}] x [{v.Item3:0.###}, {v.Item4:0.###}] (proporcao {(v.Item2 - v.Item1) / (v.Item4 - v.Item3):0.###})") : "indisponivel";

    /// <summary>
    /// A janela que a pessoa esta vendo: os cantos do retangulo de zoom da vista aberta, projetados no plano da camera. Em
    /// ortografica sai em pes (como a CropBox); em perspectiva, nas tangentes de <see cref="CropWindow"/>. Null quando a vista
    /// nao esta aberta na tela ou o Revit nao informa os cantos.
    /// </summary>
    private static (double, double, double, double)? ScreenWindow(Autodesk.Revit.UI.UIView? uiView, ViewOrientation3D orientation, bool perspective)
    {
        if (uiView is null) return null;
        IList<XYZ> corners;
        try { corners = uiView.GetZoomCorners(); }
        catch (Exception) { return null; }
        if (corners is null || corners.Count < 2) return null;
        var eye = orientation.EyePosition;
        var forward = orientation.ForwardDirection.Normalize();
        var up = orientation.UpDirection.Normalize();
        var right = forward.CrossProduct(up).Normalize();
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var corner in corners.Take(2))
        {
            var v = corner - eye;
            double x = v.DotProduct(right), y = v.DotProduct(up);
            if (perspective)
            {
                var depth = v.DotProduct(forward);
                if (depth <= 1e-6) return null;
                x /= depth; y /= depth;
            }
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        return maxX - minX > 1e-4 && maxY - minY > 1e-4 ? (minX, maxX, minY, maxY) : null;
    }

    /// <summary>
    /// Diz se a janela lida cobre praticamente toda a geometria da vista: e o caso em que o render sai "o modelo inteiro" e a
    /// pessoa precisa saber disso em vez de descobrir na imagem.
    /// </summary>
    private static bool CoversWholeScene(Dictionary<long, XYZ[]> corners, ViewOrientation3D orientation, (double, double, double, double) window)
    {
        var eye = orientation.EyePosition;
        var forward = orientation.ForwardDirection.Normalize();
        var up = orientation.UpDirection.Normalize();
        var right = forward.CrossProduct(up).Normalize();
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        var any = false;
        foreach (var box in corners.Values)
            foreach (var p in box)
            {
                var v = p - eye;
                var x = v.DotProduct(right);
                var y = v.DotProduct(up);
                any = true;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        if (!any) return false;
        var (minWinX, maxWinX, minWinY, maxWinY) = window;
        var marginX = (maxWinX - minWinX) * 0.06;
        var marginY = (maxWinY - minWinY) * 0.06;
        return minWinX <= minX + marginX && maxWinX >= maxX - marginX
            && minWinY <= minY + marginY && maxWinY >= maxY - marginY;
    }

    private static RenderVec ToVec(XYZ p) => new(p.X * FtToM, p.Y * FtToM, p.Z * FtToM);

    private static RenderVec ToDir(XYZ p) => new(p.X, p.Y, p.Z);

    /// <summary>Vista ortografica sem recorte: enquadra tudo o que foi extraido, com 4% de margem.</summary>
    private static Camera FitOrthographic(Scene scene, RenderVec eye, RenderVec forward, RenderVec up)
    {
        var probe = Camera.CreateOrthographic(eye, forward, up, 1, 1);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (a, b, c, _) in scene.Triangles)
            foreach (var p in new[] { a, b, c })
            {
                var cam = probe.ToCamera(p);
                if (cam.X < minX) minX = cam.X;
                if (cam.X > maxX) maxX = cam.X;
                if (cam.Y < minY) minY = cam.Y;
                if (cam.Y > maxY) maxY = cam.Y;
            }
        var mx = (maxX - minX) * 0.04 + 0.01;
        var my = (maxY - minY) * 0.04 + 0.01;
        return Camera.CreateOrthographicWindow(eye, forward, up, minX - mx, maxX + mx, minY - my, maxY + my);
    }

    /// <summary>A altura do olho e a distancia dele ate o nivel mais baixo do projeto (aproximacao: o menor nivel).</summary>
    private static double LowestZ(Document doc, View3D view)
    {
        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Select(l => l.Elevation).ToList();
        if (levels.Count == 0) return 0;
        var eyeZ = view.GetOrientation().EyePosition.Z;
        var below = levels.Where(z => z <= eyeZ).DefaultIfEmpty(levels.Min()).Max();
        return below * FtToM;
    }

    private static double? SunAzimuth(View3D view)
    {
        try
        {
            var settings = view.SunAndShadowSettings;
            return settings is null ? null : settings.GetFrameAzimuth(0) * 180.0 / Math.PI;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static readonly HashSet<BuiltInCategory> Environment =
    [
        BuiltInCategory.OST_Topography, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_Planting, BuiltInCategory.OST_Site,
        BuiltInCategory.OST_Entourage, BuiltInCategory.OST_Roads, BuiltInCategory.OST_Parking,
    ];

    private sealed class Context(Document host) : IModelExportContext
    {
        public Scene Scene { get; } = new();
        public int SkippedTransparent { get; private set; }
        public List<string> Warnings { get; } = [];
        public Dictionary<long, XYZ[]> Corners { get; } = [];

        private sealed class ElementFrame(ElementId id, bool skip)
        {
            public ElementId Id { get; } = id;
            public int Index { get; set; } = -1;
            public bool Skip { get; } = skip;
            public string? Material { get; set; }
            public ElementId MaterialId { get; set; } = ElementId.InvalidElementId;
        }

        private readonly Stack<Transform> _transforms = new([Transform.Identity]);
        private readonly Stack<Document> _documents = new([host]);
        private int _linkOrdinal;
        private readonly Stack<long> _offsets = new([0]);
        private readonly Stack<ElementFrame> _elements = new();
        private Document Doc => _documents.Peek();
        private ElementFrame? CurrentElement => _elements.Count > 0 ? _elements.Peek() : null;
        private bool _transparent;
        private bool _meshWarned;
        private readonly Dictionary<(Document, long, long), int> _indexes = [];

        public bool Start() => true;

        public void Finish()
        {
        }

        public bool IsCanceled() => false;

        public RenderNodeAction OnViewBegin(ViewNode node) => RenderNodeAction.Proceed;

        public void OnViewEnd(ElementId elementId)
        {
        }

        public RenderNodeAction OnElementBegin(ElementId elementId)
        {
            var element = Doc.GetElement(elementId);
            if (element?.Category is not { } category || category.CategoryType != CategoryType.Model)
            {
                _elements.Push(new ElementFrame(elementId, skip: true));
                return RenderNodeAction.Skip;
            }
            _elements.Push(new ElementFrame(elementId, skip: false));
            return RenderNodeAction.Proceed;
        }

        public void OnElementEnd(ElementId elementId)
        {
            if (_elements.Count > 0) _elements.Pop();
        }

        public RenderNodeAction OnInstanceBegin(InstanceNode node)
        {
            _transforms.Push(_transforms.Peek().Multiply(node.GetTransform()));
            return RenderNodeAction.Proceed;
        }

        public void OnInstanceEnd(InstanceNode node) => _transforms.Pop();

        public RenderNodeAction OnLinkBegin(LinkNode node)
        {
            var linked = node.GetDocument();
            if (linked is null) return RenderNodeAction.Skip;
            _transforms.Push(_transforms.Peek().Multiply(node.GetTransform()));
            _documents.Push(linked);
            _offsets.Push(++_linkOrdinal * 10_000_000_000L);
            return RenderNodeAction.Proceed;
        }

        public void OnLinkEnd(LinkNode node)
        {
            _transforms.Pop();
            _documents.Pop();
            _offsets.Pop();
        }

        public RenderNodeAction OnFaceBegin(FaceNode node) => RenderNodeAction.Proceed;

        public void OnFaceEnd(FaceNode node)
        {
        }

        public void OnMaterial(MaterialNode node)
        {
            _transparent = node.Transparency > 0.5;
            if (!_transparent && CurrentElement is { Material: null } current && node.MaterialId != ElementId.InvalidElementId)
            {
                current.Material = Doc.GetElement(node.MaterialId)?.Name;
                current.MaterialId = node.MaterialId;
            }
        }

        public void OnPolymesh(PolymeshTopology node)
        {
            var current = CurrentElement;
            if (current is null || current.Skip) return;
            if (_transparent)
            {
                SkippedTransparent += node.NumberOfFacets;
                return;
            }
            if (current.Index < 0) current.Index = Register(current.Id, current.Material, current.MaterialId);
            if (current.Index < 0) return;
            var points = node.GetPoints();
            var xf = _transforms.Peek();
            var world = new RenderVec[points.Count];
            for (var i = 0; i < world.Length; i++)
            {
                var p = xf.OfPoint(points[i]);
                world[i] = new RenderVec(p.X * FtToM, p.Y * FtToM, p.Z * FtToM);
            }
            foreach (var facet in node.GetFacets())
            {
                if (facet.V1 >= world.Length || facet.V2 >= world.Length || facet.V3 >= world.Length)
                {
                    if (!_meshWarned) { Warnings.Add("Uma malha com índices fora do intervalo foi ignorada."); _meshWarned = true; }
                    continue;
                }
                Scene.AddTriangle(current.Index, world[facet.V1], world[facet.V2], world[facet.V3]);
            }
        }

        private int Register(ElementId id, string? material, ElementId materialId)
        {
            var doc = Doc;
            var offset = _offsets.Peek();
            var key = (doc, offset, id.Value);
            if (_indexes.TryGetValue(key, out var existing)) return existing;
            var element = doc.GetElement(id);
            if (element is null) return -1;
            var category = element.Category;
            var typeElement = doc.GetElement(element.GetTypeId());
            string familyType;
            if (element is FamilyInstance { Symbol: { } symbol }) familyType = $"{symbol.FamilyName} — {symbol.Name}";
            else familyType = typeElement is not null ? $"{category?.Name} — {typeElement.Name}" : element.Name;
            var role = category is not null && Environment.Contains((BuiltInCategory)category.Id.Value) ? SceneRole.Environment : SceneRole.Model;
            var info = new SceneElement(id.Value + offset, category?.Name ?? "Sem categoria", familyType,
                Text(typeElement, BuiltInParameter.ALL_MODEL_MANUFACTURER), Text(typeElement, BuiltInParameter.ALL_MODEL_MODEL), material, role,
                SwatchKeyFor(materialId));
            var index = Scene.AddElement(info);
            _indexes[key] = index;
            var bb = element.get_BoundingBox(null);
            if (bb is not null && doc == host && bb.Transform.IsIdentity)
                Corners[info.Id] = [bb.Min, bb.Max];
            return index;
        }

        public Dictionary<string, byte[]> Swatches { get; } = [];

        private string? SwatchKeyFor(ElementId materialId)
        {
            if (materialId == ElementId.InvalidElementId) return null;
            var key = "mat_" + materialId.Value;
            if (Swatches.ContainsKey(key)) return key;
            if (Swatches.Count >= SceneExtractor.MaxSwatches) return null;
            var png = TexturePng(materialId);
            if (png is null) return null;
            Swatches[key] = png;
            return key;
        }

        /// <summary>
        /// Miniatura do material: o PNG que a aparencia do material aponta. So PNG de ate 300 KB entra, porque cada
        /// miniatura viaja junto com o pedido e o limite de tamanho do request e curto.
        /// </summary>
        private byte[]? TexturePng(ElementId materialId)
        {
            try
            {
                if (Doc.GetElement(materialId) is not Material material) return null;
                if (Doc.GetElement(material.AppearanceAssetId) is not AppearanceAssetElement appearance) return null;
                var path = FindBitmap(appearance.GetRenderingAsset());
                if (path is null || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
                var info = new FileInfo(path);
                if (!info.Exists || info.Length is <= 0 or > 300_000) return null;
                return File.ReadAllBytes(path);
            }
            catch (Exception)
            {
                // Aparencia exotica (biblioteca do Autodesk, bitmap interno): seguir sem miniatura e melhor que falhar o render.
                return null;
            }
        }

        private static string? FindBitmap(Autodesk.Revit.DB.Visual.Asset? asset)
        {
            try
            {
                if (asset is null) return null;
                for (var i = 0; i < asset.Size; i++)
                    if (FindBitmapProperty(asset[i]) is { } hit) return hit;
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static string? FindBitmapProperty(Autodesk.Revit.DB.Visual.AssetProperty property)
        {
            if (property is Autodesk.Revit.DB.Visual.AssetPropertyString text)
            {
                // No asset de aparencia o caminho da textura fica em "unifiedbitmap_Bitmap" (as vezes com variantes no nome).
                return !string.IsNullOrWhiteSpace(text.Value)
                       && text.Name.Contains("bitmap", StringComparison.OrdinalIgnoreCase)
                       && (text.Value.Contains('/') || text.Value.Contains('\\'))
                    ? text.Value
                    : null;
            }
            if (property.Type == Autodesk.Revit.DB.Visual.AssetPropertyType.Asset)
                return FindBitmap(property.GetSingleConnectedAsset());
            if (property is Autodesk.Revit.DB.Visual.AssetPropertyList list)
                foreach (var child in list.GetValue())
                    if (child is not null && FindBitmapProperty(child) is { } hit) return hit;
            return null;
        }

        private static string? Text(Element? element, BuiltInParameter parameter)
        {
            var value = element?.get_Parameter(parameter)?.AsString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        public void OnRPC(RPCNode node)
        {
        }

        public void OnLight(LightNode node)
        {
        }

        public RenderNodeAction OnPoint(PointNode node) => RenderNodeAction.Skip;

        public RenderNodeAction OnCurve(CurveNode node) => RenderNodeAction.Skip;

        public RenderNodeAction OnPolyline(PolylineNode node) => RenderNodeAction.Skip;

        public void OnLineSegment(LineSegment segment)
        {
        }

        public void OnPolylineSegments(PolylineSegments segments)
        {
        }

        public void OnText(TextNode node)
        {
        }
    }
}
