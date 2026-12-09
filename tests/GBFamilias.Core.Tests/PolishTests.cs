using Gestaobim.Familias.Core;
using static GBFamilias.Core.Tests.TestSupport;

namespace GBFamilias.Core.Tests;

/// <summary>Plural das categorias em portugues e contador de filtros (revisao de usabilidade).</summary>
public class CategoryPluralTests
{
    [Theory]
    [InlineData("Pia", "Pias")]
    [InlineData("Mesa", "Mesas")]
    [InlineData("Armário", "Armários")]
    [InlineData("Luminária", "Luminárias")]
    [InlineData("Sofá", "Sofás")]
    [InlineData("Veículo", "Veiculos")]
    [InlineData("Flor", "Flores")]
    [InlineData("Luz", "Luzes")]
    [InlineData("Torre", "Torres")]
    [InlineData("Base", "Bases")]
    [InlineData("Interruptor", "Interruptores")]
    [InlineData("Portão", "Portões")]
    [InlineData("Iluminação", "Iluminações")]
    [InlineData("Pão", "Pães")]
    [InlineData("Mão", "Mãos")]
    [InlineData("Item", "Itens")]
    [InlineData("Jardim", "Jardins")]
    [InlineData("Metal", "Metais")]
    [InlineData("Móvel", "Móveis")]
    [InlineData("Painel", "Painéis")]
    [InlineData("Farol", "Faróis")]
    [InlineData("Gás", "Gases")]
    [InlineData("Mês", "Meses")]
    [InlineData("Louça sanitária", "Louças sanitárias")]
    [InlineData("Porta de correr", "Portas de correr")]
    public void SingularAndPluralShareTheKey(string singular, string plural) =>
        Assert.Equal(CategoryNormalizer.Key(singular), CategoryNormalizer.Key(plural));

    [Theory]
    [InlineData("Gás", "gas")]
    [InlineData("Ônibus", "onibus")]
    [InlineData("Lápis", "lapis")]
    [InlineData("Vírus", "virus")]
    [InlineData("Tênis", "tenis")]
    [InlineData("Pires", "pires")]
    [InlineData("País", "pais")]
    [InlineData("Óculos", "oculos")]
    [InlineData("Vidro fosco", "vidro fosco")]
    [InlineData("Acesso", "acesso")]
    public void WordsEndingInSInTheSingularAreKept(string word, string key) =>
        Assert.Equal(key, CategoryNormalizer.Key(word));

    [Theory]
    [InlineData("Pia", "Piso")]
    [InlineData("Mesa", "Mês")]
    [InlineData("Porta", "Portão")]
    [InlineData("Gás", "Ga")]
    [InlineData("Cobre", "Cobra")]
    [InlineData("Banco", "Bancada")]
    public void DifferentWordsStayApart(string a, string b) =>
        Assert.NotEqual(CategoryNormalizer.Key(a), CategoryNormalizer.Key(b));

    [Theory]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData("Pias", "pia")]
    [InlineData("Mesas", "mesa")]
    [InlineData("Luminárias", "luminaria")]
    public void KeyIsFoldedAndSingular(string? input, string expected) =>
        Assert.Equal(expected, CategoryNormalizer.Key(input));

    [Fact]
    public void PiaAndPiasBecomeOneCategoryInTheTree()
    {
        var index = new LibraryIndex(
        [
            Rec(1, "a", "Pia"), Rec(2, "b", "Pias"), Rec(3, "c", "Pias"), Rec(4, "d", "Gás"), Rec(5, "e", "Mesa"),
        ]);
        var cats = index.Counts(new FilterSpec(), Facet.Category);
        Assert.Equal(3, cats.Count);
        var sinks = cats.Single(c => c.Key == CategoryNormalizer.Key("pia"));
        Assert.Equal(3, sinks.Count);
        Assert.Equal("Pias", sinks.Label); // a forma mais frequente
        Assert.Contains(cats, c => c.Label == "Gás" && c.Count == 1);
    }
}

public class FilterCountTests
{
    [Fact]
    public void EmptySpecHasNoActiveFilters() => Assert.Equal(0, new FilterSpec().ActiveFilterCount);

    [Fact]
    public void CountsEveryCheckedValueButNotTextNorCollection()
    {
        var spec = new FilterSpec { Text = "cadeira", OnlyShas = ["x"] };
        Assert.Equal(0, spec.ActiveFilterCount);

        spec.Categories.Add("mobiliario");
        spec.Subcategories.Add("mobiliario|cadeira");
        spec.Materials.Add("madeira");
        spec.Materials.Add("metal");
        spec.OnlyWithPreview = true;
        spec.Extra = _ => true;
        Assert.Equal(6, spec.ActiveFilterCount);

        spec.Clear();
        Assert.Equal(0, spec.ActiveFilterCount);
    }
}
