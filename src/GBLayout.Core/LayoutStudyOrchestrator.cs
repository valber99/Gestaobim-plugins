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

    private readonly IAiGateway _ai;
    private readonly ArchLangRunner _archLang;
    private readonly string _model;
    private readonly int _maxFixAttempts;

    public LayoutStudyOrchestrator(IAiGateway ai, ArchLangRunner archLang, string model, int maxFixAttempts = 2)
    {
        _ai = ai;
        _archLang = archLang;
        _model = model;
        _maxFixAttempts = Math.Clamp(maxFixAttempts, 0, 4);
    }

    public async Task<IReadOnlyList<LayoutVariant>> GenerateStudiesAsync(
        StudyRequest request,
        IProgress<string>? progress = null,
        CancellationToken cancel = default,
        IProgress<LayoutVariant>? variantReady = null)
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
                idx + 1, title, strategy, systemPrompt, request, baseArch, images, progress, cancel, variantReady);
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
        CancellationToken cancel,
        IProgress<LayoutVariant>? variantReady)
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
            variant.ErrorMessage = ex.Message.Contains("429", StringComparison.Ordinal)
                ? $"A cota do modelo {_model} acabou por enquanto. Escolha outro modelo na lista \"Modelo\" e gere de novo. ({ex.Message})"
                : ex.Message;
            progress?.Report($"{title}: erro ({variant.ErrorMessage}).");
        }

        // Cada estudo aparece na janela assim que fica pronto (os outros seguem gerando).
        variantReady?.Report(variant);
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
        int maxRooms = 0, maxFurniture = 0, stale = 0;

        var retriedFirstAnswer = false;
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
            catch (Exception ex) when (bestCompiled is null && !retriedFirstAnswer && !cancel.IsCancellationRequested
                                       && !ex.Message.Contains("429", StringComparison.Ordinal)
                                       && !ex.Message.Contains("demorou demais", StringComparison.Ordinal))
            {
                // A 1a resposta falhou (resposta vazia, queda do gateway): tenta de novo uma vez antes de perder a opcao.
                // Cota estourada (429) ou tempo esgotado nao adianta repetir (seria esperar tudo de novo).
                retriedFirstAnswer = true;
                attempt--;
                continue;
            }

            var errors = Errors(compiled);
            var warnings = Warnings(compiled);
            // Uma "correcao" que apaga ambientes ou moveis some com os avisos, mas estraga o estudo: conta como piora.
            maxRooms = Math.Max(maxRooms, compiled.Plan?.Rooms.Count ?? 0);
            maxFurniture = Math.Max(maxFurniture, compiled.Plan?.Furniture.Count ?? 0);
            if (bestCompiled is not null)
                bestPenalty = Penalty(bestCompiled) + ShrinkPenalty(bestCompiled, maxRooms, maxFurniture);
            var shrink = ShrinkPenalty(compiled, maxRooms, maxFurniture);
            var penalty = Penalty(compiled) + shrink;
            var improved = penalty < bestPenalty;
            stale = improved ? 0 : stale + 1;
            if (improved)
            {
                bestPenalty = penalty;
                bestReply = reply;
                bestArch = compiled.ArchSource.Length > 0 ? compiled.ArchSource : archCode;
                bestCompiled = compiled;
            }

            // Pronto quando compila e passa no `validate --strict` sem nenhum aviso (o mesmo criterio do ArchLang).
            if (compiled.Ok && warnings.Count == 0 && shrink == 0)
                return (bestArch, bestCompiled!, bestReply);

            // Cada volta custa uma resposta inteira da IA (minutos nos modelos grandes): para depois de duas correcoes
            // seguidas sem melhora, se ja ha uma versao que compila; sem ela, usa todas as voltas.
            if (attempt == _maxFixAttempts || (stale >= 2 && bestCompiled is { Ok: true }))
                break;

            var fixPrompt = BuildQualityFixPrompt(compiled, errors, warnings);
            messages.Add(new ChatMessage("assistant", reply));
            messages.Add(new ChatMessage("user", fixPrompt));
        }

        return (bestArch, bestCompiled!, bestReply);
    }

    private static List<ArchDiagnostic> Errors(ArchCompileResult compiled) =>
        compiled.Diagnostics.Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();

    private static List<ArchDiagnostic> Warnings(ArchCompileResult compiled) =>
        compiled.Diagnostics.Where(d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Quanto pior a planta, maior: nao compilar pesa mais que tudo, depois erros e avisos do lint/validate. Todos os avisos contam
    /// (antes o plugin so cobrava uma lista de codigos que o ArchLang nao tem, e "caminho estreito demais" passava).
    /// </summary>
    public static int Penalty(ArchCompileResult compiled) =>
        (compiled.Ok ? 0 : 1000) + Errors(compiled).Count * 100 + Warnings(compiled).Count * 10;

    /// <summary>Quanto a versao perdeu em relacao a mais completa da mesma opcao (ambiente sumido pesa como 6 avisos).</summary>
    public static int ShrinkPenalty(ArchCompileResult compiled, int maxRooms, int maxFurniture) =>
        Math.Max(0, maxRooms - (compiled.Plan?.Rooms.Count ?? 0)) * 60
        + Math.Max(0, maxFurniture - (compiled.Plan?.Furniture.Count ?? 0)) * 5;

    public static string BuildSystemPrompt(string archLangSpec)
    {
        return $$"""
            Você é um arquiteto sênior especialista em estudos preliminares de planta baixa e na linguagem ArchLang (.arch).
            Sua missão é produzir plantas baixas arquitetonicamente EXCELENTES, limpas, proporcionais, realistas e com ZERO erros ou avisos críticos de lint.

            REGRAS ARQUITETÔNICAS INEGOCIÁVEIS:
            1. Responda com o código ArchLang completo dentro de um único bloco ```arch ... ```.
            2. Cabeçalho: `units mm`, `grid 50`, `north up`, `dims auto overall` (coordenadas e medidas múltiplas de 50). NÃO escreva `paper`, `title`, `schedule`
               nem `legend`: a prévia mostra só a planta, e a prancha é montada depois.
            3. AMBIENTES PRIMEIRO, EM MOSAICO FECHADO: cada ambiente é um `room id=... label "..." uses ...` encostado nos vizinhos
               (`at (x,y)`, `right-of`, `below`, `align top|bottom|left|right`), formando um retângulo ou L sem buracos nem
               sobreposições. Depois, `walls from rooms exterior 200 partition 100 { open between ... }` (a circulação também é um room).
            4. PROPORÇÕES REAIS: sala ≥ 3200 mm de largura; cozinha ≥ 2200; quarto ≥ 2600x3000; suíte/casal ≥ 3000x3600;
               banheiro ≥ 1500x2400; corredor com 1100–1200 mm de largura.
            5. ACESSOS: uma porta de entrada externa (`door id=d_entrada on <room>.<lado> ...`); todo ambiente com porta ou vão a partir
               da circulação; banheiro social nunca só por dentro de um quarto; o banheiro da suíte abre para a suíte.
               Larguras de porta: entrada 900, quartos e cozinha 800–900, banheiros 800 (nunca 700: o vão livre fica estreito).
               `against <room>.<lado>` só em parede de verdade — nunca num lado declarado em `open between`.
               Todo quarto e a sala com janela em parede externa (`window on <room>.<lado> ...`).
            6. CIRCULAÇÃO LIVRE (o validador mede o caminho da entrada até cada ambiente): deixe ≥ 900 mm livres entre móveis e na frente
               de cada porta, e não ponha móvel no raio de abertura das portas.
            7. MOBILIÁRIO: posicione por âncora (`in <room> anchor <pos> flush [inset N]`) ou encostado (`against <room>.<lado> offset N`),
               não por coordenada solta. Cozinha sempre com `kitchen_sink` e `stove`; banheiro com `wc`, `basin` e `shower`;
               quarto com cama e guarda-roupa; sala com sofá e mesa. Loucas e eletros de costas para a parede.
            8. MÓVEIS EXISTENTES DO REVIT (`id=rvt_*`): preserve exatamente o mesmo `id=rvt_<numero>` e o mesmo `size WxH`.
            9. Rótulos (`label "..."`) em português.

            EXEMPLO DE PLANTA QUE PASSA NO `archlang validate --strict` SEM NENHUM AVISO (nota 97%):
            ```arch
            plan "Apartamento 2 Quartos" {
              units mm
              grid 50
              north up
              dims auto overall

              room id=sala    at (0,0)       size 4000x8000 label "Sala / Cozinha" uses kitchen living
              room id=suite   at (4000,0)    size 6000x3600 label "Quarto Casal" uses bedroom
              room id=hall    at (4000,3600) size 6000x1400 label "Circulação" uses hall
              room id=banho   at (4000,5000) size 2400x3000 label "Banheiro" uses bath
              room id=quarto2 right-of banho align top size 3600x3000 label "Quarto 2" uses bedroom

              walls from rooms exterior 300 partition 100 { open between hall and sala }

              door id=d_entrada on hall.right at center width 900 hinge near start swing into hall
              door between hall and suite   at 1000 from start width 900 swing into suite
              door between hall and banho   at 1000 from start width 800 swing into banho
              door between hall and quarto2 at 1000 from start width 900 swing into quarto2

              window on sala.top width 2000
              window on sala.left at 5500 from start width 1500
              window on suite.top at 2600 from end width 2400
              window on quarto2.bottom width 1400

              furniture bed      in suite anchor top-left flush inset 300 size 1800x2100 label "Cama"
              furniture wardrobe in suite anchor top-right flush size 1200x600
              furniture bed      in quarto2 anchor top-right flush size 1400x2000 label "Cama"
              furniture wardrobe in quarto2 anchor bottom-left flush size 600x1200 rotate 270

              furniture fridge       against wall exterior segment 3 offset 7500 size 600x700 in sala
              furniture stove        against wall exterior segment 3 offset 5000 in sala
              furniture kitchen_sink against wall exterior segment 3 offset 6100 in sala
              furniture counter      against wall exterior segment 3 offset 6800 in sala
              furniture counter      against wall exterior segment 3 offset 5500 size 400x600 in sala
              furniture counter      against wall exterior segment 3 offset 4500 size 400x600 in sala
              furniture sofa  at (2850,5400) size 900x2000 label "Sofá" in sala
              furniture id=t_jantar table at (800,5800) size 1300x800 label "Mesa" in sala
              furniture chair at (1200,5200) size 500x500 facing t_jantar in sala
              furniture chair at (1200,6700) size 500x500 facing t_jantar in sala

              furniture shower in banho anchor bottom-left flush size 900x900
              furniture wc     against banho.bottom offset 1600 size 400x700
              furniture basin  in banho anchor right flush size 500x600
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

        sb.AppendLine("Se for uma residência e o briefing não disser o contrário, inclua: entrada com lugar para casacos, guarda-roupa em cada quarto, área de serviço e algum armazenamento.");
        sb.AppendLine("Antes de escrever o código, garanta mentalmente que: (1) todos os quartos formam um mosaico fechado sem buracos; (2) todos os ambientes têm acesso por porta ou vão; (3) nenhum móvel colide com porta, parede ou outro móvel; (4) há janelas nas fachadas externas.");
        sb.AppendLine("Devolva o arquivo `.arch` completo dentro de um único bloco ```arch ... ```.");
        return sb.ToString();
    }

    private static string BuildQualityFixPrompt(
        ArchCompileResult compiled,
        List<ArchDiagnostic> errors,
        List<ArchDiagnostic> warnings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("O compilador e o `validate --strict` do ArchLang encontraram os problemas abaixo. Corrija TODOS e devolva o `.arch` completo em ```arch ... ```.");
        sb.AppendLine("Cada item traz o código, a linha e a correção que o próprio ArchLang sugere (`Fix`).");
        sb.AppendLine();

        void List(string title, IEnumerable<ArchDiagnostic> items, int max)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            sb.AppendLine(title);
            foreach (var d in list.Take(max))
            {
                sb.AppendLine($"- [{d.Code}] linha {d.Line}: {d.Message}");
                if (!string.IsNullOrWhiteSpace(d.Fix))
                    sb.AppendLine($"  Fix: {d.Fix}");
            }
            if (list.Count > max) sb.AppendLine($"- … e mais {list.Count - max} do mesmo tipo.");
            sb.AppendLine();
        }

        List("ERROS (a planta não compila sem corrigir):", errors, 10);
        List("AVISOS DO VALIDADOR (circulação, acessos, janelas, móveis):", warnings, 15);

        if (compiled.Suggestions.Count > 0)
        {
            sb.AppendLine("Portas e janelas que o `archlang suggest` propõe (pode colar):");
            foreach (var s in compiled.Suggestions.Take(6))
                sb.AppendLine($"- {s}");
            sb.AppendLine();
        }

        if (errors.Count == 0 && warnings.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(compiled.ErrorOutput))
                sb.AppendLine(compiled.ErrorOutput);
            else
                sb.AppendLine("O código não gerou planta (nenhum diagnóstico retornado). Confira se a resposta tem um único bloco ```arch com `plan \"...\" { ... }` completo e com as chaves fechadas.");
        }

        // A nota de "gosto" do `score` nao entra aqui de proposito: o ArchLang diz para nao iterar nela (so mostra ao usuario).
        sb.AppendLine("Mantenha o partido, TODOS os ambientes, os móveis e as dimensões que já estão certos; mexa só no necessário para zerar os itens acima.");
        sb.AppendLine("Não apague ambientes nem móveis para sumir com um aviso: mova, gire ou redimensione.");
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
