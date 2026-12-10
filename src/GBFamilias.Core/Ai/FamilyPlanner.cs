using System.Text;
using Gestaobim.Ai;

namespace Gestaobim.Familias.Core.Ai;

/// <summary>O pedido do usuario: texto, imagens (foto, croqui, paginas de PDF), geometria selecionada e, no refino, a familia atual.</summary>
public sealed record FamilyRequest(
    string Text,
    FamilyKind Kind,
    FamilyMode Mode,
    IReadOnlyList<ImagePart>? Images = null,
    string? SelectionSummary = null,
    FamilySpec? Current = null);

public sealed record FamilyPlanOutcome(
    FamilySpec? Spec,
    IReadOnlyList<SpecIssue> Errors,
    IReadOnlyList<SpecIssue> Fixes,
    bool Retried,
    string? Failure,
    TimeSpan Elapsed);

/// <summary>Pede a familia a IA em JSON, confere e, se vier com erro, pede a correcao uma vez.</summary>
public static class FamilyPlanner
{
    public const string SystemPrompt = """
        Voce modela familias do Revit. Responda SOMENTE com um objeto JSON (sem texto antes ou depois, sem cerca de codigo).

        UNIDADES E EIXOS
        - Tudo em milimetros. X = largura (esquerda negativa, direita positiva). Y = profundidade (frente negativa, fundo positivo).
          Z = altura (0 = piso). A origem fica no centro da peca em planta, no piso: use x de -Largura/2 a Largura/2.
        - Porta e janela: a origem e o centro do vao, no eixo da parede. X atravessa a largura do vao, Y e a espessura da parede
          (a parede vai de y=-75 a y=75) e z=0 e a base do vao (piso na porta, peitoril na janela). Os parametros "Largura" e
          "Altura" sao obrigatorios e sao o tamanho do vao; o corte na parede ja existe, modele so marco, folha, vidro e ferragens.

        FORMATO
        {
          "name": "Nome curto da familia",
          "category": "furniture | casework | generic | plumbing | equipment | lighting | door | window | detail | annotation",
          "parameters": [
            {"name": "Largura", "type": "length", "value": 1600},
            {"name": "Espessura do Tampo", "type": "length", "value": 40, "instance": false},
            {"name": "Altura do Assento", "type": "length", "value": 450, "formula": "Altura * 0.45"},
            {"name": "Material do Tampo", "type": "material", "value": "Madeira Carvalho", "color": "#B58A5A"},
            {"name": "Com Gaveta", "type": "yesno", "value": true}
          ],
          "types": [{"name": "160 x 90", "values": {"Largura": 1600, "Profundidade": 900}}],
          "solids": [ ...pecas... ],
          "notes": "uma frase sobre o que foi suposto"
        }
        Tipos de parametro: length (mm), number, integer, angle (graus), material (value = nome do material, color = cor em hex),
        yesno, text. Nome de parametro: so letras, numeros e espacos, sem sinais.

        PECAS ("solids"). Toda medida pode ser um numero ou uma conta com parametros entre aspas: "Largura / 2 - 60".
        So valem + - * / e parenteses. Cada peca tem "id" unico e pode ter "material" (nome de um parametro de material),
        "visible" (nome de um parametro yesno) e "void": true (um vazio que recorta as pecas que atravessa).
        - Caixa:      {"id":"tampo","shape":"box","x":["-Largura/2","Largura/2"],"y":["-Profundidade/2","Profundidade/2"],"z":["Altura - Espessura do Tampo","Altura"]}
        - Cilindro:   {"id":"pe1","shape":"cylinder","axis":"z","center":["Largura/2 - 60","Profundidade/2 - 60"],"radius":25,"from":0,"to":"Altura - Espessura do Tampo"}
                      center = as duas coordenadas perpendiculares ao eixo (eixo z: [x,y]; eixo x: [y,z]; eixo y: [x,z]).
        - Extrusao:   {"id":"lateral","shape":"extrusion","plane":"xz","profile":[[0,0],[400,0],[400,700],[0,900]],"from":-10,"to":10}
                      plane "xy" (pontos [x,y], extruda em z), "xz" (pontos [x,z], extruda em y) ou "yz" (pontos [y,z], extruda em x).
                      O perfil e um poligono fechado, sem repetir o primeiro ponto e sem se cruzar.
        - Revolucao:  {"id":"cuba","shape":"revolve","axis":"z","center":[0,0],"profile":[[0,0],[180,0],[200,150],[190,150],[170,10],[0,10]]}
                      profile = pontos [raio, altura no eixo], poligono fechado; raio nunca negativo.
        - Tubo:       {"id":"braco","shape":"sweep","path":[[0,0,0],[0,0,700],[300,0,700]],"radius":15}
                      path = pontos [x,y,z] num mesmo plano; secao redonda ("radius") ou retangular ("width" e "height").
        - Transicao:  {"id":"pe","shape":"blend","bottom":[[-15,-15],[15,-15],[15,15],[-15,15]],"top":[[-25,-25],[25,-25],[25,25],[-25,25]],"from":0,"to":700}
                      dois poligonos [x,y] com o mesmo numero de pontos: a base em z=from e o topo em z=to.
        - Esfera:     {"id":"puxador","shape":"sphere","center":[0,-300,400],"radius":15}

        FAMILIAS 2D (category "detail" ou "annotation"): em vez de "solids", use "lines" com pontos [x,y] em mm
        (item de detalhe: tamanho real; anotacao: milimetros no papel, simbolo de 3 a 15 mm):
          {"type":"line","from":[0,0],"to":[100,0]}  {"type":"rect","x":[0,100],"y":[0,50],"filled":false}
          {"type":"polyline","points":[[0,0],[50,30],[100,0]],"closed":false}  {"type":"circle","center":[0,0],"radius":25}
          {"type":"arc","center":[0,0],"radius":25,"start":0,"end":90}  {"type":"text","at":[0,0],"text":"A","size":2.5}
        Os pontos e raios de "lines" aceitam contas com parametros, como nas pecas: {"type":"rect","x":[0,"Largura"],"y":[0,"Altura"]}.
        No modo parametrico, crie os parametros das medidas principais do desenho e escreva os tracos em funcao deles (os angulos
        "start" e "end" e o texto ficam fixos). So entram parametros de comprimento que algum traco usa.

        COMO MODELAR
        - Monte o objeto com pecas simples e reconheciveis, no tamanho real de mercado. De 3 a 40 pecas; nada de detalhe menor que 3 mm.
        - As pecas devem se encostar ou se sobrepor um pouco (nada solto no ar) e nenhuma pode ficar abaixo de z=0.
        - Sempre crie os parametros das medidas principais (Largura, Profundidade, Altura) e escreva as pecas em funcao deles,
          para a familia inteira acompanhar quando a medida muda. Medidas de detalhe (espessuras, raios) podem ser numeros fixos.
        - De um parametro de material para cada material diferente, com uma cor em hex parecida com o material real.
        - Inclua de 1 a 4 "types" quando o objeto existe em tamanhos padrao.
        """;

    private const string ParametricHint = """
        MODO PARAMETRICO: a familia sera construida com planos de referencia e cotas, e os parametros movem a geometria no Revit.
        Todas as formas acompanham os parametros: caixa, extrusao (inclusive lados inclinados), cilindro, revolucao, tubo,
        transicao e esfera. Para isso, escreva em funcao dos parametros cada ponto que deve mudar (perfil, caminho, centro, raio).
        O caminho de um tubo deve ficar num plano de frente, de lado ou em planta (todos os pontos com o mesmo x, o mesmo y ou
        o mesmo z). Use caixas e extrusoes quando bastarem: sao as mais simples de editar depois.
        Cada medida que muda precisa virar uma conta com parametros que continue positiva nos tamanhos de todos os tipos.
        """;

    private const string FaithfulHint = """
        MODO FORMA FIEL: o que importa e a familia parecer com o objeto. Use a forma que melhor representa cada parte
        (revolucao para pecas torneadas e loucas, tubo para estruturas curvas, transicao para pecas conicas). Os parametros de
        medida ainda devem existir e aparecer nas contas, mas a prioridade e a fidelidade da forma.
        """;

    public static string BuildUserPrompt(FamilyRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Categoria pedida: {request.Kind.Key} ({request.Kind.Label}).");
        sb.AppendLine(request.Mode == FamilyMode.Parametric ? ParametricHint : FaithfulHint);
        if (request.Current is not null)
        {
            sb.AppendLine("Esta e a familia atual. Aplique o pedido abaixo e devolva a familia INTEIRA de novo, mudando so o necessario:");
            sb.AppendLine(request.Current.ToJson());
            sb.AppendLine();
            sb.AppendLine("Pedido de ajuste: " + request.Text.Trim());
        }
        else
        {
            sb.AppendLine("Pedido: " + (request.Text.Trim().Length > 0 ? request.Text.Trim() : "modele o objeto das imagens."));
        }
        if (request.Images is { Count: > 0 })
            sb.AppendLine($"Ha {request.Images.Count} imagem(ns) anexa(s) ({string.Join(", ", request.Images.Select(i => i.Label))}): use-as para a forma, as proporcoes e, se houver cotas ou tabela, as medidas e os tipos.");
        if (!string.IsNullOrWhiteSpace(request.SelectionSummary))
        {
            sb.AppendLine("Geometria selecionada no modelo do Revit (caixas envolventes em mm, ja com a origem no centro em planta e z=0 na base):");
            sb.AppendLine(request.SelectionSummary);
            sb.AppendLine("Reproduza essa geometria como familia, com parametros para as medidas gerais.");
        }
        return sb.ToString();
    }

    public static async Task<FamilyPlanOutcome> PlanAsync(IAiGateway ai, string model, FamilyRequest request, CancellationToken cancel = default)
    {
        var started = DateTime.UtcNow;
        var user = BuildUserPrompt(request);
        FamilySpecResult? best = null;
        var retried = false;
        string? failure = null;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var answer = request.Images is { Count: > 0 }
                    ? await ai.ChatMessagesAsync(model, [new ChatMessage("system", SystemPrompt), new ChatMessage("user", user, request.Images)], 0.2, cancel).ConfigureAwait(false)
                    : await ai.ChatAsync(model, SystemPrompt, user, cancel).ConfigureAwait(false);
                var json = JsonExtract.FirstObject(answer ?? "");
                var current = json is null
                    ? new FamilySpecResult(null, [new SpecIssue("(familia)", "A resposta nao tinha um objeto JSON.")], [])
                    : FamilySpecParser.Parse(json, request.Mode, request.Kind.Key);
                if (best is null || (current.Spec is not null && (best.Spec is null || current.Fixes.Count <= best.Fixes.Count))) best = current;
                if (current.Ok && current.Fixes.Count == 0) break;
                if (attempt == 0)
                {
                    // Erro impede a familia; aviso (peca tirada) tambem merece uma chance de conserto, mas a primeira resposta fica de reserva.
                    retried = true;
                    user += "\n\nSua resposta anterior teve estes problemas. Corrija e devolva a familia inteira de novo, so o JSON:\n"
                            + string.Join("\n", current.Errors.Concat(current.Fixes).Select(e => $"- {e.Where}: {e.Message}"));
                }
            }
        }
        catch (AiException error)
        {
            failure = error.Status == 429 || error.Message.Contains("429", StringComparison.Ordinal)
                ? $"A cota do modelo {model} acabou por enquanto. Escolha outro modelo e tente de novo. ({error.Message})"
                : error.Message;
        }

        var elapsed = DateTime.UtcNow - started;
        if (best?.Spec is not null) return new FamilyPlanOutcome(best.Spec, best.Errors, best.Fixes, retried, null, elapsed);
        return new FamilyPlanOutcome(null, best?.Errors ?? [], best?.Fixes ?? [], retried,
            failure ?? "A IA nao devolveu uma familia valida.", elapsed);
    }

    /// <summary>O texto para a imagem ilustrativa (opcional): um produto em fundo neutro, para conferir o estilo antes de modelar.</summary>
    public static string IllustrationPrompt(string request, FamilyKind kind) =>
        $"Foto de produto, fundo branco liso de estudio, luz suave, vista em tres quartos levemente de cima, objeto inteiro e centralizado, sem pessoas, sem texto, sem marca. Objeto ({kind.Label}): {request.Trim()}";
}
