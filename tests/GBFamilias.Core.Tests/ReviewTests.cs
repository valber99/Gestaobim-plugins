using System.Net;
using System.Net.Http;
using Gestaobim.Familias.Core;
using Gestaobim.Familias.Core.Server;
using static GBFamilias.Core.Tests.TestSupport;

namespace GBFamilias.Core.Tests;

/// <summary>Textos da interface que dependem de numero ou de contexto (UiText).</summary>
public class UiTextTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(41762, "41.762")]
    [InlineData(1234567, "1.234.567")]
    public void NumerosNoFormatoBrasileiro(long value, string expected) => Assert.Equal(expected, UiText.Number(value));

    [Fact]
    public void FamiliasNoSingularENoPlural()
    {
        Assert.Equal("1 família", UiText.Families(1));
        Assert.Equal("0 famílias", UiText.Families(0));
        Assert.Equal("41.762 famílias", UiText.Families(41762));
    }

    [Fact]
    public void ContagemDaBarraDeStatus()
    {
        Assert.Equal("41.762 famílias", UiText.ResultCount(41762, 41762));
        Assert.Equal("120 de 41.762 famílias", UiText.ResultCount(120, 41762));
        Assert.Equal("1 de 1.000 famílias", UiText.ResultCount(1, 1000));
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(-5, "")]
    [InlineData(300, "1 KB")]   // nunca "0 KB" para um arquivo que existe
    [InlineData(870_400, "850 KB")]
    [InlineData(2_621_440, "2,5 MB")]
    [InlineData(1_048_576, "1 MB")]
    public void TamanhoLegivel(long bytes, string expected) => Assert.Equal(expected, UiText.Size(bytes));

    [Fact]
    public void CopiasComPluralCorreto()
    {
        Assert.Null(UiText.Copies(0));
        Assert.Equal("Há 1 cópia idêntica na pasta de origem", UiText.Copies(1));
        Assert.Equal("Há 3 cópias idênticas na pasta de origem", UiText.Copies(3));
    }

    [Fact]
    public void AndamentoDoDownloadComESemTotal()
    {
        Assert.Equal("Baixando Sofá… 50% (1 de 2 MB)", UiText.DownloadProgress("Sofá", 1_048_576, 2_097_152));
        // servidor sem Content-Length: mostra o que ja chegou em vez de ficar parado em "Baixando…"
        Assert.Equal("Baixando Sofá… 1,5 MB", UiText.DownloadProgress("Sofá", 1_572_864, -1));
        Assert.Equal("Baixando Sofá…", UiText.DownloadProgress("Sofá", 0, -1));
        Assert.Contains("100%", UiText.DownloadProgress("Sofá", 3, 2)); // nunca passa de 100%
    }

    [Fact]
    public void ListaVaziaExplicaOMotivo()
    {
        Assert.Contains("favoritas", UiText.EmptyResults(ResultsScope.Favorites, false));
        Assert.Contains("estrela", UiText.EmptyResults(ResultsScope.Favorites, false));
        Assert.Contains("inserida", UiText.EmptyResults(ResultsScope.Recents, false));
        Assert.Contains("coleção está vazia", UiText.EmptyResults(ResultsScope.Collection, false));
        Assert.Contains("instalador", UiText.EmptyResults(ResultsScope.Library, false));
        // com busca ou filtro, o motivo e o filtro, qualquer que seja a colecao
        foreach (var scope in Enum.GetValues<ResultsScope>())
            Assert.Contains("Limpar filtros", UiText.EmptyResults(scope, true));
        Assert.Contains("Buscando", UiText.EmptyResults(ResultsScope.Library, true, searching: true));
    }
}

public class FilterSpecReviewTests
{
    [Fact]
    public void ColecaoSozinhaNaoContaComoFiltro()
    {
        var spec = new FilterSpec { OnlyShas = ["sha1"] };
        Assert.False(spec.HasFiltersBesidesCollection);
        Assert.NotNull(spec.OnlyShas); // a consulta nao altera o filtro original

        spec.Text = "sofa";
        Assert.True(spec.HasFiltersBesidesCollection);
        spec.Text = "";
        spec.Materials.Add("couro");
        Assert.True(spec.HasFiltersBesidesCollection);
        spec.Materials.Clear();
        spec.OnlyWithPreview = true;
        Assert.True(spec.HasFiltersBesidesCollection);
        spec.OnlyWithPreview = false;
        spec.Subcategories.Add("mobiliario|sofa");
        Assert.True(spec.HasFiltersBesidesCollection);
    }

    [Fact]
    public void FavoritasVaziasComFiltroDaZeroEMensagemDeFiltro()
    {
        var index = SampleIndex();
        var spec = new FilterSpec { OnlyShas = [], Text = "sofa" };
        Assert.Empty(index.Query(spec));
        Assert.Contains("Limpar filtros", UiText.EmptyResults(ResultsScope.Favorites, spec.HasFiltersBesidesCollection));
    }
}

/// <summary>Tempo esgotado e respostas estranhas nao podem virar "Cancelado." nem excecao crua na interface.</summary>
public sealed class TimeoutAndResponseTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("gbfam-review").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly string Sha = new('b', 64);

    private static ServerApi Api(FakeHandler handler) =>
        new(new HttpClient(handler), "https://api.test/", (_, _) => Task.FromResult("tk"));

    [Fact]
    public async Task TempoEsgotadoDoHttpClientViraServidorIndisponivel()
    {
        // O HttpClient sinaliza o Timeout com TaskCanceledException (o usuario NAO cancelou).
        var handler = new FakeHandler(_ => throw new TaskCanceledException("timeout", new TimeoutException()));
        var error = await Assert.ThrowsAsync<ServerUnavailableException>(() =>
            Api(handler).DownloadFamilyAsync(Sha, Path.Combine(_dir, "a.part"), null, CancellationToken.None));
        Assert.Contains("a tempo", error.Message);
        Assert.DoesNotContain("Cancelado", ServerMessages.Describe(error));
    }

    [Fact]
    public async Task CancelamentoDoUsuarioContinuaSendoCancelamento()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler(_ =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Api(handler).DownloadFamilyAsync(Sha, Path.Combine(_dir, "a.part"), null, cts.Token));
    }

    [Fact]
    public void MensagensDeTempoEsgotadoEPortaOcupada()
    {
        Assert.Contains("demorou", ServerMessages.Describe(new TaskCanceledException("x", new TimeoutException())));
        Assert.Equal("Cancelado.", ServerMessages.Describe(new TaskCanceledException()));
        // Porta do login ocupada e IOException, mas nao e "erro ao gravar na pasta de downloads".
        var busy = ServerMessages.Describe(new LoginPortsBusyException("Não há porta local livre."));
        Assert.Equal("Não há porta local livre.", busy);
        Assert.DoesNotContain("gravar", busy);
    }

    private (AuthClient Client, TokenStore Store) Auth(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        var store = new TokenStore(Path.Combine(_dir, "session.bin"), new NoProtection());
        store.Save(new TokenSet("velho", "ref", DateTime.UtcNow.AddMinutes(-5))); // vencido: forca a renovacao
        return (new AuthClient(new ServerConfig(), new HttpClient(new FakeHandler(respond)), store), store);
    }

    [Theory]
    [InlineData("<html>proxy</html>")]
    [InlineData("")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"access_token\": 42}")]
    public async Task RespostaDeLoginIlegivelNaoApagaASessao(string body)
    {
        var (client, store) = Auth(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }));
        await Assert.ThrowsAsync<ServerUnavailableException>(() => client.GetAccessTokenAsync(CancellationToken.None));
        Assert.NotNull(store.Load()); // erro do servidor nao e motivo para pedir login de novo
    }

    [Fact]
    public async Task TempoEsgotadoNaRenovacaoNaoApagaASessao()
    {
        var (client, store) = Auth(_ => throw new TaskCanceledException("timeout", new TimeoutException()));
        var error = await Assert.ThrowsAsync<ServerUnavailableException>(() => client.GetAccessTokenAsync(CancellationToken.None));
        Assert.Contains("a tempo", error.Message);
        Assert.NotNull(store.Load());
    }

    [Fact]
    public async Task RefreshTokenQueNaoETextoEIgnorado()
    {
        var (client, store) = Auth(_ => Task.FromResult(FakeHandler.Json(HttpStatusCode.OK, "{\"access_token\":\"novo\",\"refresh_token\":123,\"expires_in\":300}")));
        Assert.Equal("novo", await client.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal("ref", store.Load()!.RefreshToken); // mantem o anterior em vez de lancar InvalidOperationException
    }

    [Fact]
    public void MensagensDaVersaoDoRevitComAcentos()
    {
        Assert.Contains("família", FamilyCompat.Note("2028", 2027));
        Assert.Contains("não consegue", FamilyCompat.Note("2028", 2027));
        Assert.Contains("não muda", FamilyCompat.Note("2012", 2027));
    }
}
