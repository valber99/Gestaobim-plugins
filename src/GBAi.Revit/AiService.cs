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
    public AiConnection(IAiGateway client, AiSettings settings, IReadOnlyList<string> models, string? clientToken = null)
    {
        Client = client;
        Settings = settings;
        Models = models;
        ClientToken = clientToken;
    }

    public IAiGateway Client { get; }
    public AiSettings Settings { get; }
    public IReadOnlyList<string> Models { get; }
    public string? ClientToken { get; }

    /// <summary>True quando o render vai gastar creditos da conta Higgsfield do usuario.</summary>
    public bool UsesHiggsfield => Settings.UsesHiggsfield;

    /// <summary>O modelo que planeja: o escolhido pelo usuario se o gateway o oferece, senao o primeiro adequado.</summary>
    public string PlanModel => Resolve(Settings.PlanModel, image: false);

    /// <summary>O modelo de imagem: o da conta Higgsfield quando ela gera, senao o do gateway.</summary>
    public string ImageModel => Settings.UsesHiggsfield ? HiggsfieldImageModel() : Resolve(Settings.ImageModel, image: true);

    private string HiggsfieldImageModel()
    {
        if (!string.IsNullOrWhiteSpace(Settings.HiggsfieldModel)) return Settings.HiggsfieldModel;
        return Models.FirstOrDefault(m => HiggsfieldClient.KnownImageModels.Contains(m, StringComparer.OrdinalIgnoreCase))
               ?? HiggsfieldClient.DefaultModel;
    }

    private string Resolve(string chosen, bool image)
    {
        if (!string.IsNullOrWhiteSpace(chosen) && Models.Contains(chosen))
        {
            // Se o usuario deixou um modelo de texto no campo de render mas ha um modelo de imagem disponivel, usa o de imagem.
            if (image && !AiUi.LooksLikeImageModel(chosen))
            {
                var autoImg = AiSettings.PickModel(Models, image: true);
                if (!string.IsNullOrWhiteSpace(autoImg) && AiUi.LooksLikeImageModel(autoImg)) return autoImg;
            }
            return chosen;
        }
        return AiSettings.PickModel(Models, image);
    }

    public void Dispose() => (Client as IDisposable)?.Dispose();
}

public static class AiService
{
    /// <summary>
    /// Sobe o gateway (se ainda nao estiver de pe) e lista os modelos. Quando o gateway nao sobe mas as imagens estao
    /// na conta Higgsfield, a conexao continua valendo para gerar imagem.
    /// </summary>
    public static async Task<AiConnection> ConnectAsync(CancellationToken cancel = default)
    {
        var settings = AiSettings.Load();
        var models = new List<string>();
        AiClient? client = null;
        string? clientToken = null;
        Exception? failure = null;
        try
        {
            var endpoint = await GatewayHost.EnsureStartedAsync(settings.ProviderKeys(), cancel).ConfigureAwait(false);
            client = new AiClient(endpoint);
            clientToken = endpoint.ClientToken;
            models.AddRange(await client.ListModelsAsync(cancel).ConfigureAwait(false));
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
        if (client is null && !settings.UsesHiggsfield) throw failure!;
        if (settings.UsesHiggsfield) models.AddRange(HiggsfieldClient.KnownImageModels);
        var routed = new RoutedAiGateway(client, settings, failure);
        return new AiConnection(routed, settings, models.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), clientToken);
    }

    /// <summary>Mensagem curta para quando nao ha conta nem chave.</summary>
    public const string NoModelsMessage =
        "O gateway de IA esta de pe, mas nao ha nenhum modelo disponivel. Abra \"Configurar IA\" e conecte uma conta, informe uma chave de API ou use a sua conta Higgsfield para as imagens.";
}
