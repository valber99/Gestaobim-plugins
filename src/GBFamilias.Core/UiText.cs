using System;
using System.Globalization;

namespace Gestaobim.Familias.Core;

/// <summary>Em que lista de colecao a janela esta: muda a mensagem quando nao ha resultado.</summary>
public enum ResultsScope
{
    Library,
    Favorites,
    Recents,
    Collection,
}

/// <summary>
/// Textos da interface que dependem de numero ou de contexto. Ficam aqui (sem WPF) para poderem ser testados.
/// Numeros sempre no formato brasileiro (41.762; 2,5 MB), mesmo com o Windows em outro idioma.
/// </summary>
public static class UiText
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>41762 vira "41.762".</summary>
    public static string Number(long value) => value.ToString("N0", PtBr);

    /// <summary>"1 família", "41.762 famílias".</summary>
    public static string Families(long count) => count == 1 ? "1 família" : $"{Number(count)} famílias";

    /// <summary>Contagem da barra de status: o total, ou "120 de 41.762 famílias" quando ha filtro.</summary>
    public static string ResultCount(int shown, int total) =>
        shown == total ? Families(total) : $"{Number(shown)} de {Families(total)}";

    /// <summary>Tamanho legivel: "850 KB", "2,5 MB". Zero ou negativo (desconhecido) vira "".</summary>
    public static string Size(long bytes)
    {
        if (bytes <= 0) return "";
        if (bytes < 1024 * 1024) return $"{Math.Max(1, (long)Math.Round(bytes / 1024.0)).ToString("N0", PtBr)} KB";
        return $"{(bytes / 1048576.0).ToString("0.#", PtBr)} MB";
    }

    /// <summary>Frase do painel de detalhes sobre copias identicas na pasta de origem (null se nao ha).</summary>
    public static string? Copies(int copies) => copies switch
    {
        <= 0 => null,
        1 => "Há 1 cópia idêntica na pasta de origem",
        _ => $"Há {Number(copies)} cópias idênticas na pasta de origem",
    };

    /// <summary>Andamento do download: "Baixando Sofá… 42% (1,2 de 2,9 MB)". Sem o total, so os bytes recebidos.</summary>
    public static string DownloadProgress(string title, long done, long total)
    {
        if (total > 0)
        {
            var percent = Math.Clamp(done * 100 / total, 0, 100);
            return $"Baixando {title}… {percent}% ({(done / 1048576.0).ToString("0.#", PtBr)} de {Size(total)})";
        }
        return done > 0 ? $"Baixando {title}… {Size(done)}" : $"Baixando {title}…";
    }

    /// <summary>
    /// A mensagem no lugar da grade vazia. Diz POR QUE esta vazia e o que fazer, em vez de so "nada encontrado".
    /// </summary>
    /// <param name="scope">A colecao selecionada.</param>
    /// <param name="hasSearchOrFilters">Ha texto, imagem ou algum filtro ligado (alem da colecao).</param>
    /// <param name="searching">A busca por imagem ainda esta em andamento.</param>
    public static string EmptyResults(ResultsScope scope, bool hasSearchOrFilters, bool searching = false)
    {
        if (searching) return "Buscando famílias parecidas com a imagem…";
        if (hasSearchOrFilters)
            return "Nenhuma família encontrada com esta busca e estes filtros.\nTente outras palavras ou clique em “Limpar filtros”.";
        return scope switch
        {
            ResultsScope.Favorites => "Você ainda não tem famílias favoritas.\nClique na estrela (☆) de um cartão para favoritar.",
            ResultsScope.Recents => "Nenhuma família inserida ainda.\nAs famílias que você inserir no projeto aparecem aqui.",
            ResultsScope.Collection => "Esta coleção está vazia.\nSelecione uma família e use “Coleção ▾” no painel de detalhes para adicioná-la.",
            _ => "O catálogo não tem famílias.\nRode de novo o instalador Gestão BIM para reinstalar o catálogo.",
        };
    }
}
