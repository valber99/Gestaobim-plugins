using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Gestaobim.Ai;

namespace Gestaobim.Layout.Core;

/// <summary>
/// Orquestra a geracao paralela de 4 estudos de layout em ArchLang com pipeline completo de qualidade:
/// spec completa + exemplo de referencia + fix automatico + lint/validate/suggest/score + loop de autocorrecao.
/// </summary>
public sealed class LayoutStudyOrchestrator
{
    private static readonly (string Title, string Strategy)[] DefaultStrategies =
    [
        ("Opção 1 — Conceito Aberto",
            "PARTIDO INTEGRADO: integre Sala de Estar, Jantar e Cozinha (use `open between` em `walls from rooms`), com ilha/bancada americana, corredor curto levando ao setor íntimo e máxima sensação de amplitude."),
        ("Opção 2 — Setorizado Clássico",
            "PARTIDO SETORIZADO: crie um hall de entrada bem definido que distribui para a Sala (área social), Cozinha fechada com acesso de serviço e corredor privativo para os quartos e banheiro (nunca abra quarto ou banheiro direto na sala/cozinha)."),
        ("Opção 3 — Compacto e Eficiente",
            "PARTIDO EFICIENTE: agrupe áreas molhadas (cozinha, serviço e banheiro) encostadas no mesmo eixo hidráulico, minimize ao máximo a área de circulação e maximize a área útil dos quartos e da sala."),
        ("Opção 4 — Iluminação e Versatilidade",
            "PARTIDO ILUMINADO E FLEXÍVEL: posicione sala e quartos nas fachadas principais com janelas amplas e ventilação cruzada, inclua um cantinho de home office/estudo bem posicionado e circulação fluida sem cantos mortos."),
    ];

    // Warnings que tornam a planta arquitetonicamente ruim e DEVEM ser corrigidos no loop automatico
    private static readonly HashSet<string> CriticalWarningCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "W_UNREACHABLE",
        "W_NO_ENTRANCE",
        "W_DOOR_OFF_WALL",
        "W_WINDOW_OFF_WALL",
        "W_FURNITURE_OVERLAP",
        "W_DOOR_BLOCKED",
        "W_FURNITURE_OUTSIDE_ROOM",
        "W_ROOM_OVERLAP",
        "W_CLEARANCE",
        "W_BEDROOM_NO_WINDOW",
        "W_BATH_VIA_BEDROOM",
        "W_ROOM_TOO_SMALL",
        "W_CORRIDOR_NARROW",
        "W_OPENING_OVERLAP",
        "W_DOOR_SWING_COLLISION",
        "W_SEAT_FACING_AWAY",
    };

    private readonly IAiGateway _ai;
    private readonly ArchLangRunner _archLang;
    private readonly string _model;
    private readonly int _maxFixAttempts;

    public LayoutStudyOrchestrator(IAiGateway ai, ArchLangRunner archLang, string model, int maxFixAttempts = 3)
    {
        _ai = ai;
        _archLang = archLang;
        _model = model;
        _maxFixAttempts = Math.Clamp(maxFixAttempts, 1, 4);
    }

    public async Task<IReadOnlyList<LayoutVariant>> GenerateStudiesAsync(
        StudyRequest request,
        IProgress<string>? progress = null,
        CancellationToken cancel = default)
    {
        progress?.Report("Carregando especificação completa do ArchLang...");
        var spec = await _archLang.GetSpecAsync(cancel).ConfigureAwait(false);
        var systemPrompt = BuildSystemPrompt(spec);

        var count = Math.Clamp(request.VariantCount, 1, 4);
        var baseArch = !string.IsNullOrWhiteSpace(request.BaseArchCode)
            ? request.BaseArchCode
            : request.Snapshot is not null
                ? RevitToArchSerializer.Serialize(request.Snapshot)
                : null;

        var images = request.References
            .Select(r => new ImagePart($"{(r.Role == ReferenceRole.BasePlan ? "PLANTA_BASE" : "REFERENCIA")}:{r.Label}", r.MimeType, r.Bytes))
            .ToList();

        progress?.Report($"Gerando {count} estudos arquitetônicos em paralelo com validação automática...");

        var tasks = new Task<LayoutVariant>[count];
        for (var i = 0; i < count; i++)
        {
            var idx = i;
            var (title, strategy) = DefaultStrategies[idx % DefaultStrategies.Length];
            tasks[idx] = GenerateSingleVariantAsync(
                idx + 1, title, strategy, systemPrompt, request, baseArch, images, progress, cancel);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.OrderBy(v => v.Index).ToList();
    }

    private async Task<LayoutVariant> GenerateSingleVariantAsync(
        int index,
        string title,
        string strategy,
        string systemPrompt,
        StudyRequest request,
        string? baseArch,
        IReadOnlyList<ImagePart> images,
        IProgress<string>? progress,
        CancellationToken cancel)
    {
        var variant = new LayoutVariant
        {
            Index = index,
            Title = title,
            Strategy = strategy,
        };

        try
        {
            var userPrompt = BuildInitialUserPrompt(request, baseArch, title, strategy);
            var messages = new List<ChatMessage>
            {
                new("system", systemPrompt),
                new("user", userPrompt, images.Count > 0 ? images : null),
            };

            var (archCode, compiled, finalReply) = await GenerateAndValidateLoopAsync(
                messages, request.Theme, temperature: 0.25 + (index - 1) * 0.08, cancel).ConfigureAwait(false);

            ApplyCompileResultToVariant(variant, archCode, compiled);

            variant.ChatHistory.Add(new ChatMessage("system", systemPrompt));
            variant.ChatHistory.Add(new ChatMessage("user", userPrompt, images.Count > 0 ? images : null));
            variant.ChatHistory.Add(new ChatMessage("assistant", finalReply));
            variant.Revisions.Add(new VariantRevision(
                1, title, archCode, compiled.SvgContent, compiled.PreviewPngBytes, compiled.Plan, compiled.Diagnostics, compiled.TasteScore, DateTime.UtcNow));

            var scoreText = compiled.TasteScore.HasValue ? $", nota {compiled.TasteScore:0}%" : "";
            progress?.Report($"{title}: {(compiled.Ok ? $"OK ({compiled.Plan?.Rooms.Count ?? 0} amb.{scoreText})" : "gerado com avisos")}.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Cancelado pelo usuario: propaga para a janela mostrar "Geracao cancelada" em vez de 4 cards de erro.
            throw;
        }
        catch (Exception ex)
        {
            variant.ErrorMessage = ex.Message;
            progress?.Report($"{title}: erro ({ex.Message}).");
        }

        return variant;
    }

    public async Task<LayoutVariant> RefineVariantByChatAsync(
        LayoutVariant variant,
        string userInstruction,
        IReadOnlyList<ReferenceAsset>? extraReferences = null,
        string theme = "presentation",
        IProgress<string>? progress = null,
        CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(userInstruction))
            throw new ArgumentException("Escreva o ajuste que a IA deve fazer nesta opção.", nameof(userInstruction));

        if (variant.ChatHistory.Count == 0)
        {
            var spec = await _archLang.GetSpecAsync(cancel).ConfigureAwait(false);
            variant.ChatHistory.Add(new ChatMessage("system", BuildSystemPrompt(spec)));
        }

        var sb = new StringBuilder();
        sb.AppendLine("Modifique o layout ArchLang atual conforme o pedido abaixo, mantendo a planta 100% válida, bem proporcionada e sem sobreposição de móveis.");
        sb.AppendLine("Devolva o código `.arch` completo e atualizado dentro de um único bloco ```arch ... ```.");
        if (variant.LockedRooms.Count > 0)
        {
            sb.AppendLine($"AMBIENTES TRAVADOS (NÃO altere posição nem dimensões destes ambientes): {string.Join(", ", variant.LockedRooms)}.");
        }
        sb.AppendLine();
        sb.AppendLine("Código `.arch` atual:");
        sb.AppendLine("```arch");
        sb.AppendLine(variant.ArchSource);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Pedido do arquiteto:");
        sb.AppendLine(userInstruction);

        var imgs = extraReferences?
            .Select(r => new ImagePart($"REF_CHAT:{r.Label}", r.MimeType, r.Bytes))
            .ToList();

        var workingMessages = new List<ChatMessage>(variant.ChatHistory)
        {
            new("user", sb.ToString(), imgs is { Count: > 0 } ? imgs : null),
        };

        progress?.Report($"Aplicando e validando alteração em \"{variant.Title}\"...");
        var (archCode, compiled, finalReply) = await GenerateAndValidateLoopAsync(
            workingMessages, theme, temperature: 0.15, cancel).ConfigureAwait(false);

        ApplyCompileResultToVariant(variant, archCode, compiled);

        variant.ChatHistory.Add(new ChatMessage("user", userInstruction, imgs is { Count: > 0 } ? imgs : null));
        variant.ChatHistory.Add(new ChatMessage("assistant", finalReply));
        variant.Revisions.Add(new VariantRevision(
            variant.Revisions.Count + 1,
            userInstruction.Length > 60 ? userInstruction[..60] + "…" : userInstruction,
            archCode,
            compiled.SvgContent,
            compiled.PreviewPngBytes,
            compiled.Plan,
            compiled.Diagnostics,
            compiled.TasteScore,
            DateTime.UtcNow));

        return variant;
    }

    private static void ApplyCompileResultToVariant(LayoutVariant variant, string archCode, ArchCompileResult compiled)
    {
        variant.ArchSource = compiled.ArchSource.Length > 0 ? compiled.ArchSource : archCode;
        variant.SvgContent = compiled.SvgContent;
        variant.PreviewPngBytes = compiled.PreviewPngBytes;
        variant.Plan = compiled.Plan;
        variant.Diagnostics = compiled.Diagnostics.ToList();
        variant.TasteScore = compiled.TasteScore;
        variant.TasteAdvice = compiled.TasteAdvice.ToList();
        variant.ErrorMessage = compiled.Ok ? null : DescribeCompileFailure(compiled);
    }

    private async Task<(string ArchCode, ArchCompileResult Compiled, string FinalReply)> GenerateAndValidateLoopAsync(
        List<ChatMessage> messages,
        string theme,
        double temperature,
        CancellationToken cancel)
    {
        string bestReply = "";
        string bestArch = "";
        ArchCompileResult? bestCompiled = null;
        int bestPenalty = int.MaxValue;

        for (var attempt = 0; attempt <= _maxFixAttempts; attempt++)
        {
            string reply;
            string archCode;
            ArchCompileResult compiled;
            try
            {
                reply = await _ai.ChatMessagesAsync(_model, messages, attempt == 0 ? temperature : 0.1, cancel).ConfigureAwait(false);
                archCode = ExtractArchBlock(reply);
                compiled = await _archLang.CompileAsync(archCode, theme, autoFix: true, runFinish: false, cancel).ConfigureAwait(false);
            }
            catch (Exception) when (bestCompiled is not null && !cancel.IsCancellationRequested)
            {
                // Falha de rede/timeout numa tentativa de correcao: fica com a melhor versao ja compilada
                // em vez de descartar o estudo inteiro.
                break;
            }

            var errors = compiled.Diagnostics.Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
            var critWarnings = compiled.Diagnostics.Where(d => IsCriticalWarning(d)).ToList();
            var penalty = errors.Count * 100 + critWarnings.Count * 15 + compiled.Diagnostics.Count * 2;
            if (!compiled.Ok) penalty += 1000;

            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestReply = reply;
                bestArch = compiled.ArchSource.Length > 0 ? compiled.ArchSource : archCode;
                bestCompiled = compiled;
            }

            // So aceita de primeira se compilou limpo E nao tem warnings criticos de arquitetura
            if (compiled.Ok && critWarnings.Count == 0)
            {
                return (bestArch, bestCompiled!, bestReply);
            }

            if (attempt == _maxFixAttempts)
                break;

            var fixPrompt = BuildQualityFixPrompt(compiled, errors, critWarnings);
            messages.Add(new ChatMessage("assistant", reply));
            messages.Add(new ChatMessage("user", fixPrompt));
        }

        return (bestArch, bestCompiled!, bestReply);
    }

    private static bool IsCriticalWarning(ArchDiagnostic d)
    {
        if (!string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase)) return false;
        if (CriticalWarningCodes.Contains(d.Code)) return true;
        var c = d.Code.ToUpperInvariant();
        return c.Contains("OVERLAP") || c.Contains("UNREACHABLE") || c.Contains("BLOCKED")
               || c.Contains("OFF_WALL") || c.Contains("OUTSIDE") || c.Contains("NO_ENTRANCE")
               || c.Contains("NO_WINDOW") || c.Contains("CLEARANCE") || c.Contains("COLLISION");
    }

    private static string BuildSystemPrompt(string archLangSpec)
    {
        return $$"""
            Você é um arquiteto sênior especialista em estudos preliminares de planta baixa e na linguagem ArchLang (.arch).
            Sua missão é produzir plantas baixas arquitetonicamente EXCELENTES, limpas, proporcionais, realistas e com ZERO erros ou avisos críticos de lint.

            REGRAS ARQUITETÔNICAS INEGOCIÁVEIS:
            1. Responda com o código ArchLang completo dentro de um único bloco ```arch ... ```.
            2. Comece TODO plano com cabeçalho técnico profissional:
               `units mm`, `grid 50`, `paper A3 landscape` (ou `portrait`), `north up`, `dims auto overall`, `schedule rooms`.
            3. CONSTRUÇÃO EM MOSAICO FECHADO (NUNCA SALAS SOLTAS):
               - Posicione os ambientes como um retângulo ou L limpo e fechado, sem buracos nem sobreposições.
               - Prefira `room id=...` alinhados em eixos comuns (`right-of`, `below`, `align top|bottom|left|right`) + `walls from rooms exterior 200 partition 100` (usando `{ open between sala and cozinha }` para integração).
               - Alinhe paredes em poucos eixos comuns (múltiplos de 100mm) para leitura limpa e estruturalmente coerente.
            4. PROPORÇÕES REALISTAS (NUNCA AMBIENTES ESQUELÉTICOS OU MINÚSCULOS):
               - Sala de estar/jantar: largura mínima 3200mm (ideal 3600–5000mm).
               - Cozinha: largura mínima 2200mm (ideal 2600–3500mm).
               - Quarto solteiro/escritório: mínimo 2600x3000mm.
               - Quarto casal/suíte: mínimo 3000x3600mm.
               - Banheiro: mínimo 1500x2400mm (lavabo mínimo 1200x1800mm).
               - Hall / corredor: largura mínima 1100–1200mm (nunca corredor estreito < 1000mm nem comprido demais).
            5. ACESSO, PORTAS E JANELAS:
               - TODA planta precisa de uma porta de entrada externa (`door on <room>.<edge> at ... width 900 swing into <room>`).
               - TODO ambiente precisa ser acessível a partir da entrada (nenhum quarto/banheiro isolado).
               - Banheiro social NÃO pode ser acessado apenas passando por dentro de um quarto (exceto suíte exclusiva).
               - Todo quarto e sala DEVE ter pelo menos uma janela em parede externa (`window on <room>.<edge> width 1400`).
               - Posicione portas perto de um canto da parede (300–600mm do canto) para sobrar parede útil para móveis, mas nunca colada no canto (< 200mm).
            6. MOBILIÁRIO COMPLETO, ENCOSTADO NAS PAREDES E SEM COLISÃO:
               - Use `against <room>.<edge> offset <mm> in <room>` ou `in <room> anchor <pos> flush` — isso evita móveis flutuando, atravessando paredes ou virados ao contrário!
               - Deixe circulação livre >= 750mm entre móveis e na frente de portas.
               - Mobílie TODOS os ambientes de forma coerente (sala: sofá + rack TV + mesa jantar; cozinha: pia + fogão + geladeira + bancada; quartos: cama + criado + guarda-roupa; banheiro: vaso + pia + box/chuveiro).
            7. MÓVEIS EXISTENTES DO REVIT (`id=rvt_*`):
               - Quando houver móveis com `id=rvt_<numero>` no contexto, PRESERVE exatamente o mesmo `id=rvt_<numero>` e exatamente o mesmo `size WxH` em mm. Posicione-os dentro dos ambientes corretos sem colidir com paredes ou portas.
            8. Todos os rótulos (`label "..."`) devem estar em português claro.

            EXEMPLO DE PLANTA ARCHLANG DE ALTA QUALIDADE (0 ERROS, 0 WARNINGS):
            ```arch
            plan "Apartamento 2 Quartos" {
              units mm
              grid 50
              paper A3 landscape
              north up
              dims auto overall
              schedule rooms

              room id=sala     at (0,0)                  size 4600x4800 label "Sala Estar/Jantar" uses living
              room id=cozinha  right-of sala align top   size 3000x3200 label "Cozinha"           uses kitchen
              room id=servico  below cozinha align left  size 3000x1600 label "Área de Serviço"   uses utility
              room id=hall     below sala align left     size 7600x1200 label "Circulação"        uses hall
              room id=suite    below hall align left     size 3400x3600 label "Suíte Casal"       uses bedroom
              room id=quarto2  right-of suite align top  size 2600x3600 label "Quarto 2"          uses bedroom
              room id=banho    right-of quarto2 align top size 1600x3600 label "Banheiro Social"  uses bath

              walls from rooms exterior 200 partition 100 {
                open between sala and cozinha
              }

              door id=d_entrada on hall.left at center width 900 swing into hall
              door between hall and sala     at 1000 from sala.left    width 900 swing into sala
              door between hall and servico  at 900  from servico.left width 800 swing into servico
              door between hall and suite    at 600  from suite.right  width 800 swing into suite
              door between hall and quarto2  at 600  from quarto2.left width 800 swing into quarto2
              door between hall and banho    at 600  from banho.left   width 700 swing into banho

              window on sala.top     at 2300 from sala.left    width 1800
              window on cozinha.top  at center                 width 1200
              window on servico.right at center                width 1000
              window on suite.bottom  at center                width 1500
              window on quarto2.bottom at center               width 1400
              window on banho.bottom  at center                width 800

              furniture tv_unit      in sala    anchor top-left     flush inset 400 size 1800x450
              furniture sofa         at (400,1900) size 2200x900 rotate 180 in sala
              furniture dining_table at (2800,2600) size 1400x900 in sala
              furniture counter      in cozinha anchor top-right    flush size 2400x600
              furniture fridge       in cozinha anchor bottom-right flush size 650x700
              furniture washer       in servico anchor bottom-right flush size 600x600
              furniture double_bed   in suite   anchor bottom-left  flush inset 400 size 1600x2000
              furniture wardrobe     in suite   anchor top-left     flush size 2000x600
              furniture bed          in quarto2 anchor bottom-right flush inset 300 size 1000x2000
              furniture wardrobe     in quarto2 anchor top-right    flush size 1400x600
              furniture shower       in banho   anchor bottom-right flush size 1000x900
              furniture wc           in banho   anchor right        flush inset 1400 size 400x650
              furniture basin        in banho   anchor top-right    flush size 600x450
            }
            ```

            === ESPECIFICAÇÃO COMPLETA DO ARCHLANG (versão instalada) ===
            {{archLangSpec}}
            """;
    }

    private static string BuildInitialUserPrompt(StudyRequest request, string? baseArch, string title, string strategy)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Crie o estudo **{title}**.");
        sb.AppendLine($"DIRETRIZ ARQUITETÔNICA DESTA OPÇÃO: {strategy}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(request.UserBrief))
        {
            sb.AppendLine("Briefing do usuário:");
            sb.AppendLine(request.UserBrief);
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(request.ReferenceScaleHint))
        {
            sb.AppendLine($"Escala / Dimensões de referência informadas: {request.ReferenceScaleHint}");
            sb.AppendLine();
        }

        if (request.Snapshot is not null && request.Snapshot.Furniture.Count > 0)
        {
            sb.AppendLine(RevitToArchSerializer.BuildFurnitureInventorySummary(request.Snapshot));
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(baseArch))
        {
            sb.AppendLine("Planta base extraída (respeite o perímetro externo e as dimensões gerais, mas organize os ambientes com `room` limpos e `walls from rooms` sempre que possível, sem buracos ou paredes soltas):");
            sb.AppendLine("```arch");
            sb.AppendLine(baseArch);
            sb.AppendLine("```");
            sb.AppendLine();
        }
        else if (request.References.Any(r => r.Role == ReferenceRole.BasePlan))
        {
            sb.AppendLine("Use a(s) imagem(ns) marcada(s) como [PLANTA_BASE] para reconstruir a planta em escala real (mm) e propor esta variação.");
        }

        if (request.References.Any(r => r.Role == ReferenceRole.StyleReference))
        {
            sb.AppendLine("Considere a(s) imagem(ns) marcada(s) como [REFERENCIA] como inspiração de distribuição espacial.");
        }

        sb.AppendLine("Antes de escrever o código, garanta mentalmente que: (1) todos os quartos formam um mosaico fechado sem buracos; (2) todos os ambientes têm acesso por porta ou vão; (3) nenhum móvel colide com porta, parede ou outro móvel; (4) há janelas nas fachadas externas.");
        sb.AppendLine("Devolva o arquivo `.arch` completo dentro de um único bloco ```arch ... ```.");
        return sb.ToString();
    }

    private static string BuildQualityFixPrompt(
        ArchCompileResult compiled,
        List<ArchDiagnostic> errors,
        List<ArchDiagnostic> critWarnings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("O compilador e o validador arquitetônico do ArchLang encontraram problemas que deixam a planta ruim. Corrija TODOS os itens abaixo e devolva o `.arch` completo e corrigido em ```arch ... ```:");
        sb.AppendLine();

        if (errors.Count > 0)
        {
            sb.AppendLine("ERROS DE COMPILAÇÃO (obrigatório corrigir):");
            foreach (var d in errors.Take(10))
            {
                sb.AppendLine($"- [{d.Code}] linha {d.Line}: {d.Message}");
                if (!string.IsNullOrWhiteSpace(d.Fix))
                    sb.AppendLine($"  Fix: {d.Fix}");
            }
            sb.AppendLine();
        }

        if (critWarnings.Count > 0)
        {
            sb.AppendLine("PROBLEMAS CRÍTICOS DE LAYOUT / LINT (obrigatório corrigir):");
            foreach (var d in critWarnings.Take(12))
            {
                sb.AppendLine($"- [{d.Code}] linha {d.Line}: {d.Message}");
                if (!string.IsNullOrWhiteSpace(d.Fix))
                    sb.AppendLine($"  Fix: {d.Fix}");
            }
            sb.AppendLine();
        }

        if (compiled.Suggestions.Count > 0)
        {
            sb.AppendLine("SUGESTÕES DO ARCHLANG (`archlang suggest`) para portas/janelas faltantes:");
            foreach (var s in compiled.Suggestions.Take(6))
                sb.AppendLine($"- {s}");
            sb.AppendLine();
        }

        if (compiled.TasteScore.HasValue && compiled.TasteScore < 75 && compiled.TasteAdvice.Count > 0)
        {
            sb.AppendLine($"NOTA ARQUITETÔNICA ATUAL: {compiled.TasteScore:0}% — melhorias recomendadas:");
            foreach (var a in compiled.TasteAdvice.Take(4))
                sb.AppendLine($"- {a}");
            sb.AppendLine();
        }

        if (errors.Count == 0 && critWarnings.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(compiled.ErrorOutput))
                sb.AppendLine(compiled.ErrorOutput);
            else
                sb.AppendLine("O código não gerou planta (nenhum diagnóstico retornado). Confira se a resposta tem um único bloco ```arch com `plan \"...\" { ... }` completo e com as chaves fechadas.");
        }

        sb.AppendLine("Reescreva o `.arch` corrigindo todos os problemas acima, mantendo proporções reais e móveis encostados nas paredes sem sobreposição.");
        return sb.ToString();
    }

    /// <summary>
    /// Extrai o codigo .arch da resposta da IA. Prefere um bloco marcado como <c>arch</c>/<c>archlang</c>;
    /// sem marcacao, usa o primeiro bloco que contem <c>plan "</c> (a IA as vezes manda antes um bloco de texto).
    /// </summary>
    public static string ExtractArchBlock(string llmOutput)
    {
        if (string.IsNullOrWhiteSpace(llmOutput)) return "";
        var blocks = Regex.Matches(llmOutput, @"```[ \t]*([A-Za-z0-9_+-]*)[ \t]*\r?\n([\s\S]*?)```");
        var labelled = blocks.FirstOrDefault(b =>
            b.Groups[1].Value.Equals("arch", StringComparison.OrdinalIgnoreCase)
            || b.Groups[1].Value.Equals("archlang", StringComparison.OrdinalIgnoreCase));
        if (labelled is not null) return labelled.Groups[2].Value.Trim();
        var withPlan = blocks.FirstOrDefault(b => Regex.IsMatch(b.Groups[2].Value, @"(^|\n)\s*plan\s+""", RegexOptions.IgnoreCase));
        if (withPlan is not null) return withPlan.Groups[2].Value.Trim();
        var unlabelled = blocks.FirstOrDefault(b => b.Groups[1].Value.Length == 0);
        if (unlabelled is not null) return unlabelled.Groups[2].Value.Trim();

        var planIdx = llmOutput.IndexOf("plan ", StringComparison.OrdinalIgnoreCase);
        if (planIdx >= 0) return llmOutput[planIdx..].Trim();
        return llmOutput.Trim();
    }

    /// <summary>Resumo curto do motivo de uma compilacao nao ter passado (para o card e a barra de status).</summary>
    public static string DescribeCompileFailure(ArchCompileResult compiled)
    {
        var errors = compiled.Diagnostics.Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0)
            return string.Join("\n", errors.Take(4).Select(e => $"[{e.Code}] L{e.Line}: {e.Message}"));
        return string.IsNullOrWhiteSpace(compiled.ErrorOutput) ? "Falha ao compilar o código ArchLang." : compiled.ErrorOutput;
    }
}
