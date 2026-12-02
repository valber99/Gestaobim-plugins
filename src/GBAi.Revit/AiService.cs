using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gestaobim.Ai.Higgsfield;

namespace Gestaobim.Ai.Revit;

/// <summary>Uma conexao pronta com a IA: o cliente roteado, as configuracoes e os modelos disponiveis.</summary>
public sealed class AiConnection : IDisposable
{
    public AiConnection(IAiGateway client, AiSettings settings, IReadOnlyList<string> models, string? clientToken = null,
        IReadOnlyList<ModelInfo>? gatewayModelInfos = null, IReadOnlyList<string>? higgsfieldModels = null)
    {
        Client = client;
        Settings = settings;
        Models = models;
        ClientToken = clientToken;
        GatewayModelInfos = gatewayModelInfos ?? [];
        HiggsfieldModels = higgsfieldModels ?? [];
    }

    public IAiGateway Client { get; }
    public AiSettings Settings { get; }
    public IReadOnlyList<string> Models { get; }
    public IReadOnlyList<ModelInfo> GatewayModelInfos { get; }
    public IReadOnlyList<string> HiggsfieldModels { get; }
    public string? ClientToken { get; }

    /// <summary>True quando o render vai gastar creditos da conta Higgsfield do usuario.</summary>
    public bool UsesHiggsfield => Settings.UsesHiggsfield;

    /// <summary>True quando o render vai chamar diretamente api.openai.com com a chave de API do usuario.</summary>
    public bool UsesOpenAiDirect => Settings.UsesOpenAiDirect;

    /// <summary>O modelo que planeja: o escolhido pelo usuario se o gateway o oferece, senao o primeiro adequado.</summary>
    public string PlanModel => Resolve(Settings.PlanModel, image: false);

    /// <summary>O modelo de imagem: o da conta Higgsfield, o da OpenAI API direta, ou o do gateway.</summary>
    public string ImageModel => Settings.UsesHiggsfield
        ? HiggsfieldImageModel()
        : Settings.UsesOpenAiDirect
            ? OpenAiImageModel()
            : Resolve(Settings.ImageModel, image: true);

    private string OpenAiImageModel()
    {
        if (!string.IsNullOrWhiteSpace(Settings.OpenAiImageModel)) return Settings.OpenAiImageModel;
        return AiSettings.KnownOpenAiImageModels[0];
    }

    private string HiggsfieldImageModel()
    {
        if (!string.IsNullOrWhiteSpace(Settings.HiggsfieldModel)) return Settings.HiggsfieldModel;
        return HiggsfieldModels.FirstOrDefault()
               ?? Models.FirstOrDefault(m => HiggsfieldClient.KnownImageModels.Contains(m, StringComparer.OrdinalIgnoreCase))
               ?? HiggsfieldClient.DefaultModel;
    }

    private string Resolve(string chosen, bool image)
    {
        var gatewayIds = GatewayModelInfos.Count > 0 ? GatewayModelInfos.Select(m => m.Id).ToList() : Models;
        var hasOpenAiKey = Settings.HasKey("codex");
        if (!string.IsNullOrWhiteSpace(chosen) && gatewayIds.Contains(chosen, StringComparer.OrdinalIgnoreCase))
        {
            // Se o usuario deixou um modelo de texto no campo de render mas ha um modelo de imagem disponivel, usa o de imagem.
            if (image && !AiUi.LooksLikeImageModel(chosen))
            {
                var autoImg = AiSettings.PickModel(gatewayIds, image: true, hasOpenAiKey: hasOpenAiKey);
                if (!string.IsNullOrWhiteSpace(autoImg) && AiUi.LooksLikeImageModel(autoImg)) return autoImg;
            }
            return gatewayIds.First(m => string.Equals(m, chosen, StringComparison.OrdinalIgnoreCase));
        }
        return AiSettings.PickModel(gatewayIds, image, hasOpenAiKey: hasOpenAiKey);
    }

    public void Dispose() => (Client as IDisposable)?.Dispose();
}

public static class AiService
{
    /// <summary>
    /// Sobe o gateway (se ainda nao estiver de pe) e lista os modelos. Quando o gateway nao sobe mas as imagens estao
    /// na conta Higgsfield, a conexao continua valendo para gerar imagem.
    /// </summary>
    public static async Task<AiConnection> ConnectAsync(CancellationToken cancel = default, string? imageProviderOverride = null, string? imageModelOverride = null)
    {
        var settings = AiSettings.Load();
        if (imageProviderOverride is not null)
            settings.ImageProvider = imageProviderOverride;
        if (imageModelOverride is not null)
        {
            if (settings.UsesHiggsfield) settings.HiggsfieldModel = imageModelOverride;
            else if (settings.UsesOpenAiDirect) settings.OpenAiImageModel = imageModelOverride;
            else settings.ImageModel = imageModelOverride;
        }
        var gatewayInfos = new List<ModelInfo>();
        var models = new List<string>();
        AiClient? client = null;
        string? clientToken = null;
        Exception? failure = null;
        try
        {
            var endpoint = await GatewayHost.EnsureStartedAsync(settings.ProviderKeys(), cancel).ConfigureAwait(false);
            client = new AiClient(endpoint);
            clientToken = endpoint.ClientToken;
            gatewayInfos.AddRange(await client.ListModelInfosAsync(cancel).ConfigureAwait(false));
            models.AddRange(gatewayInfos.Select(m => m.Id));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            client?.Dispose();
            client = null;
            failure = error;
        }
        if (client is null && !settings.UsesHiggsfield && !settings.UsesOpenAiDirect) throw failure!;
        var higgsModels = HiggsfieldAuth.IsConnected ? HiggsfieldClient.KnownImageModels.ToList() : new List<string>();
        if (settings.UsesHiggsfield) models.AddRange(higgsModels.Count > 0 ? higgsModels : HiggsfieldClient.KnownImageModels);
        if (settings.UsesOpenAiDirect) models.AddRange(AiSettings.KnownOpenAiImageModels);
        var routed = new RoutedAiGateway(client, settings, failure);
        return new AiConnection(routed, settings, models.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), clientToken, gatewayInfos, higgsModels);
    }

    /// <summary>Mensagem curta para quando nao ha conta nem chave.</summary>
    public const string NoModelsMessage =
        "O gateway de IA esta de pe, mas nao ha nenhum modelo disponivel. Abra \"Configurar IA\" e conecte uma conta, informe uma chave de API ou use a sua conta Higgsfield para as imagens.";
}
