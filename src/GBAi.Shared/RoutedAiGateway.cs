using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gestaobim.Ai.Higgsfield;

namespace Gestaobim.Ai;

/// <summary>
/// A porta unica da IA para os plugins: o planejamento continua no gateway local (chave ou assinatura) e a imagem
/// sai do gateway ou da conta Higgsfield do usuario, conforme a escolha em "Configurar IA".
/// </summary>
public sealed class RoutedAiGateway : IAiGateway, IDisposable
{
    private readonly AiClient? _gateway;
    private readonly Exception? _gatewayFailure;
    private readonly AiSettings _settings;
    private readonly Func<HiggsfieldClient> _higgsfieldFactory;
    private readonly Func<string, IAiGateway> _openAiDirectFactory;
    private HiggsfieldClient? _higgsfield;

    public RoutedAiGateway(AiClient? gateway, AiSettings settings, Exception? gatewayFailure = null,
        Func<HiggsfieldClient>? higgsfield = null, Func<string, IAiGateway>? openAiDirect = null)
    {
        _gateway = gateway;
        _settings = settings;
        _gatewayFailure = gatewayFailure;
        _higgsfieldFactory = higgsfield ?? (() => HiggsfieldClient.Create(typeof(AiSettings).Assembly.GetName().Version?.ToString() ?? "1.0"));
        _openAiDirectFactory = openAiDirect ?? (apiKey => new AiClient("https://api.openai.com", apiKey, sendGoogleKeyHeader: false));
    }

    /// <summary>Verdadeiro quando as imagens devem sair pela conta Higgsfield.</summary>
    public bool ImagesViaHiggsfield => _settings.UsesHiggsfield;

    /// <summary>Por que o gateway nao subiu (nulo quando ele esta de pe).</summary>
    public Exception? GatewayFailure => _gatewayFailure;

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default)
    {
        var models = new List<string>();
        if (_gateway is not null) models.AddRange(await _gateway.ListModelsAsync(cancel).ConfigureAwait(false));
        if (HiggsfieldAuth.IsConnected) models.AddRange(HiggsfieldClient.KnownImageModels);
        return models.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default)
    {
        if (_gateway is not null) return await _gateway.ChatAsync(model, system, user, cancel).ConfigureAwait(false);
        throw new AiException(
            "O gateway de IA não está de pé"
            + (_gatewayFailure is null ? "." : ": " + _gatewayFailure.Message)
            + "\n\nA geração de imagens pela sua conta Higgsfield continua funcionando. Para planejar cotas ou gerar estudos de layout, abra \"Configurar IA\" e conecte uma conta ou informe uma chave de API.");
    }

    public async Task<string> ChatMessagesAsync(string model, IReadOnlyList<ChatMessage> messages, double temperature = 0.2, CancellationToken cancel = default)
    {
        if (_gateway is not null) return await _gateway.ChatMessagesAsync(model, messages, temperature, cancel).ConfigureAwait(false);
        throw new AiException(
            "O gateway de IA não está de pé"
            + (_gatewayFailure is null ? "." : ": " + _gatewayFailure.Message)
            + "\n\nAbra \"Configurar IA\" e conecte uma conta ou informe uma chave de API.");
    }

    public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default)
        => GenerateImageAsync(model, prompt, images, aspectRatio, imageSize, ImageOptions.None, cancel);

    /// <summary>Os recursos do Nano Banana 3 so existem no gateway; Higgsfield e OpenAI direta recebem o pedido comum.</summary>
    public async Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, ImageOptions options, CancellationToken cancel = default)
    {
        if (options.Task == ImageOptions.Upscale && (_settings.UsesHiggsfield || _settings.UsesOpenAiDirect))
            throw new AiException("A ampliação usa o Nano Banana 3 pelo gateway. Em \"Configurar IA\", escolha o gateway (contas Antigravity) para ampliar.");
        if (_settings.UsesHiggsfield)
        {
            // O modelo escolhido na janela manda; sem ele, aceita um modelo da Higgsfield que venha do render (edicao) e
            // nunca manda para ela um nome de modelo do gateway.
            var chosen = _settings.HiggsfieldModel;
            if (string.IsNullOrWhiteSpace(chosen))
                chosen = HiggsfieldClient.KnownImageModels.Contains(model, StringComparer.OrdinalIgnoreCase) ? model : HiggsfieldClient.DefaultModel;
            return await Higgsfield().GenerateImageAsync(chosen, prompt, images, aspectRatio, cancel).ConfigureAwait(false);
        }
        if (_settings.UsesOpenAiDirect)
        {
            if (!_settings.Keys.TryGetValue("codex", out var openAiKey) || string.IsNullOrWhiteSpace(openAiKey))
                throw new AiException("Nenhuma chave de API da OpenAI configurada. Abra \"Configurar IA…\" > \"Contas & Chaves\" e informe a chave da OpenAI.");
            var chosen = _settings.OpenAiImageModel;
            if (string.IsNullOrWhiteSpace(chosen))
                chosen = AiClient.IsOpenAiImageModel(model) ? model : AiSettings.KnownOpenAiImageModels[0];
            var direct = _openAiDirectFactory(openAiKey.Trim());
            try
            {
                return await direct.GenerateImageAsync(chosen, prompt, images, aspectRatio, imageSize, cancel).ConfigureAwait(false);
            }
            finally
            {
                (direct as IDisposable)?.Dispose();
            }
        }
        if (_gateway is null)
            throw new AiException(
                "As imagens estão configuradas para o gateway local, mas ele não está de pé"
                + (_gatewayFailure is null ? "." : ": " + _gatewayFailure.Message)
                + "\n\nAbra \"Configurar IA…\" e escolha a OpenAI API direta, a sua conta Higgsfield ou conecte uma conta no gateway.");
        return await _gateway.GenerateImageAsync(model, prompt, images, aspectRatio, imageSize, options, cancel).ConfigureAwait(false);
    }

    /// <summary>O cliente Higgsfield so nasce quando a primeira imagem vai sair por ele.</summary>
    public HiggsfieldClient Higgsfield() => _higgsfield ??= _higgsfieldFactory();

    public void Dispose()
    {
        _gateway?.Dispose();
        _higgsfield?.Dispose();
    }
}
