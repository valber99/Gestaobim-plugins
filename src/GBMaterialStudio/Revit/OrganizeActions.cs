using Autodesk.Revit.DB;
using Gestaobim.MaterialStudio.Core;

namespace Gestaobim.MaterialStudio.Revit;

public sealed record DeleteResult(IReadOnlyList<string> Deleted, IReadOnlyList<string> Failures, int AssetsDeleted);

public sealed record ConsolidateResult(
    int Repointed, int Repainted, int Deleted, IReadOnlyList<string> Kept, IReadOnlyList<string> Failures)
{
    public string Summary =>
        $"{Deleted} material(is) excluído(s), {Repointed} referência(s) trocada(s), {Repainted} face(s) repintada(s)" +
        (Kept.Count > 0 ? $". {Kept.Count} duplicado(s) continuam em uso e ficaram: {string.Join(", ", Kept.Take(6))}" : "");
}

/// <summary>O que muda o modelo: excluir nao usados, consolidar duplicados. Cada acao e um passo de desfazer.</summary>
public static class OrganizeActions
{
    // ------------------------------------------------------------------ excluir

    /// <summary>Exclui os materiais nao usados e as aparencias sem material, numa transacao e com o guarda de sempre:
    /// o material so sai se o Revit devolver exatamente o elemento pedido.</summary>
    public static DeleteResult DeleteUnused(Document doc, IReadOnlyList<MaterialRow> rows, IReadOnlyList<ElementId> orphanAssets)
    {
        var deleted = new List<string>();
        var failures = new List<string>();
        var assets = 0;

        // A varredura pode ter ficado velha (o modelo muda enquanto a janela esta aberta): antes de abrir a
        // transacao, o proprio Revit diz o que ainda esta sem uso, e so isso entra na exclusao.
        var requested = rows.Select(row => row.Id).Concat(orphanAssets).ToHashSet();
        ISet<ElementId> stillUnused;
        try
        {
            stillUnused = requested.Count == 0 ? new HashSet<ElementId>() : doc.GetUnusedElements(requested);
        }
        catch (Exception error)
        {
            // Sem a reconferencia nao da para saber o que ficou sem uso: excluir a lista velha apagaria material que o
            // usuario voltou a usar. Nada sai e a janela pede uma varredura nova.
            failures.Add($"Não foi possível reconferir o que está sem uso ({error.Message}): nada foi excluído. Clique em Atualizar e tente de novo.");
            return new DeleteResult([], failures, 0);
        }

        using var transaction = new Transaction(doc, "Excluir materiais não usados");
        transaction.Start();
        try
        {
            foreach (var row in rows)
            {
                if (!stillUnused.Contains(row.Id))
                {
                    failures.Add($"{row.Name}: passou a ser usado depois da varredura e ficou");
                    continue;
                }

                using var step = new SubTransaction(doc);
                step.Start();
                try
                {
                    if (doc.GetElement(row.Id) is null)
                    {
                        step.RollBack();
                        continue;
                    }
                    var removed = doc.Delete(row.Id);
                    if (removed.Count == 1)
                    {
                        step.Commit();
                        deleted.Add(row.Name);
                    }
                    else
                    {
                        step.RollBack();
                        failures.Add($"{row.Name}: o Revit devolveu {removed.Count} elementos");
                    }
                }
                catch (Exception error)
                {
                    step.RollBack();
                    failures.Add($"{row.Name}: {error.Message}");
                }
            }

            foreach (var id in orphanAssets)
            {
                if (!stillUnused.Contains(id)) continue;
                using var step = new SubTransaction(doc);
                step.Start();
                try
                {
                    var element = doc.GetElement(id);
                    if (element is null)
                    {
                        step.RollBack();
                        continue;
                    }
                    var removed = doc.Delete(id);
                    if (removed.Count == 1)
                    {
                        step.Commit();
                        assets++;
                    }
                    else
                    {
                        step.RollBack();
                        failures.Add($"{element.Name}: o Revit devolveu {removed.Count} elementos");
                    }
                }
                catch (Exception error)
                {
                    step.RollBack();
                    failures.Add($"aparência {id.Value}: {error.Message}");
                }
            }

            transaction.Commit();
        }
        catch (Exception)
        {
            transaction.RollBack();
            throw;
        }

        return new DeleteResult(deleted, failures, assets);
    }

    // ------------------------------------------------------------------ consolidar

    /// <summary>
    /// Troca todas as referencias dos duplicados pelo principal (camadas de tipo composto, parametros, categoria e
    /// faces pintadas), pergunta ao Revit o que ficou sem uso e exclui so isso. Tudo em um passo de desfazer: se o
    /// material ainda estiver em uso depois da troca, ele fica e a janela diz o nome.
    /// </summary>
    public static ConsolidateResult Consolidate(
        Document doc, IReadOnlyList<DuplicateGroup> groups, IReadOnlyDictionary<long, MaterialRow> rows)
    {
        var map = new Dictionary<long, long>();
        foreach (var group in groups)
            foreach (var duplicate in group.Duplicates)
                map[duplicate.Key] = group.Primary.Key;

        if (map.Count == 0) return new ConsolidateResult(0, 0, 0, [], []);

        var failures = new List<string>();
        var repainted = 0;
        var deleted = new List<string>();
        var kept = new List<string>();
        var repointed = 0;
        ISet<ElementId> unused;

        using var undo = new TransactionGroup(doc, "Consolidar materiais duplicados");
        undo.Start();
        try
        {
            using (var transaction = new Transaction(doc, "Trocar referências pelo material principal"))
            {
                transaction.Start();
                repainted = Repaint(doc, map, rows, failures);
                repointed += RepointCategories(doc, map);
                repointed += RepointCompoundStructures(doc, map, failures);
                repointed += RepointParameters(doc, map);
                transaction.Commit();
            }

            var duplicates = map.Keys.Select(key => new ElementId(key)).ToHashSet();
            try
            {
                unused = doc.GetUnusedElements(duplicates);
            }
            catch (Exception error)
            {
                unused = new HashSet<ElementId>();
                failures.Add($"Não foi possível conferir o que ficou em uso: {error.Message}");
            }

            if (unused.Count > 0)
            {
                using var transaction = new Transaction(doc, "Excluir os duplicados sem uso");
                transaction.Start();
                foreach (var id in unused)
                {
                    var name = rows.TryGetValue(id.Value, out var row) ? row.Name : id.Value.ToString();
                    using var step = new SubTransaction(doc);
                    step.Start();
                    try
                    {
                        var removed = doc.Delete(id);
                        if (removed.Count == 1)
                        {
                            step.Commit();
                            deleted.Add(name);
                        }
                        else
                        {
                            step.RollBack();
                            failures.Add($"{name}: o Revit devolveu {removed.Count} elementos");
                        }
                    }
                    catch (Exception error)
                    {
                        step.RollBack();
                        failures.Add($"{name}: {error.Message}");
                    }
                }
                transaction.Commit();
            }

            undo.Assimilate();
        }
        catch (Exception)
        {
            undo.RollBack();
            throw;
        }

        foreach (var key in map.Keys)
            if (!unused.Any(id => id.Value == key))
                kept.Add(rows.TryGetValue(key, out var row) ? row.Name : key.ToString());

        return new ConsolidateResult(repointed, repainted, deleted.Count, kept, failures);
    }

    // ------------------------------------------------------------------ trocas

    private static int RepointCategories(Document doc, IReadOnlyDictionary<long, long> map)
    {
        var count = 0;
        foreach (Category category in doc.Settings.Categories)
        {
            foreach (var current in new[] { category }.Concat(category.SubCategories.Cast<Category>()))
            {
                try
                {
                    var material = current.Material;
                    if (material is null || !map.TryGetValue(material.Id.Value, out var to)) continue;
                    if (doc.GetElement(new ElementId(to)) is not Material replacement) continue;
                    current.Material = replacement;
                    count++;
                }
                catch (Exception)
                {
                    // Categoria que nao aceita troca de material.
                }
            }
        }
        return count;
    }

    private static int RepointCompoundStructures(
        Document doc, IReadOnlyDictionary<long, long> map, List<string> failures)
    {
        var count = 0;
        foreach (var element in new FilteredElementCollector(doc).WhereElementIsElementType())
        {
            if (element is not HostObjAttributes attributes) continue;
            CompoundStructure? structure;
            try { structure = attributes.GetCompoundStructure(); }
            catch (Exception) { continue; }
            if (structure is null) continue;

            var changed = 0;
            for (var i = 0; i < structure.LayerCount; i++)
            {
                var id = structure.GetMaterialId(i);
                if (!ElementIds.IsValid(id) || !map.TryGetValue(id.Value, out var to)) continue;
                structure.SetMaterialId(i, new ElementId(to));
                changed++;
            }
            if (changed == 0) continue;
            try
            {
                attributes.SetCompoundStructure(structure);
                count += changed;   // so conta a camada trocada depois que o tipo aceitou a estrutura
            }
            catch (Exception error)
            {
                failures.Add($"{attributes.Name}: camadas não trocadas ({error.Message})");
            }
        }
        return count;
    }

    private static int RepointParameters(Document doc, IReadOnlyDictionary<long, long> map)
    {
        var count = 0;
        var collectors = new[]
        {
            new FilteredElementCollector(doc).WhereElementIsElementType(),
            new FilteredElementCollector(doc).WhereElementIsNotElementType(),
        };
        foreach (var collector in collectors)
        {
            foreach (var element in collector)
            {
                // Mesmo cuidado da varredura (OrganizerScan.ReferencedByParameters): internos sem categoria ficam de fora e so os
                // parametros das propriedades sao lidos; ler o tipo de um parametro interno derrubou o Revit.
                if (element is PropertySetElement or AppearanceAssetElement or Material) continue;
                if (element is not ElementType && !OrganizerScan.MayUseMaterials(element)) continue;
                IList<Parameter> parameters;
                try { parameters = element.GetOrderedParameters(); }
                catch (Exception) { continue; }
                foreach (var parameter in parameters)
                {
                    try
                    {
                        if (parameter.StorageType != StorageType.ElementId || parameter.IsReadOnly) continue;
                        if (!map.TryGetValue(parameter.AsElementId().Value, out var to)) continue;
                        parameter.Set(new ElementId(to));
                        count++;
                    }
                    catch (Exception)
                    {
                        // Parametro que nao aceita o valor.
                    }
                }
            }
        }
        return count;
    }

    // ------------------------------------------------------------------ pintura

    private static int Repaint(
        Document doc, IReadOnlyDictionary<long, long> map, IReadOnlyDictionary<long, MaterialRow> rows, List<string> failures)
    {
        var painted = 0;
        foreach (var (from, to) in map)
        {
            if (!rows.TryGetValue(from, out var row) || row.PaintedIn.Count == 0) continue;
            var source = new ElementId(from);
            var target = new ElementId(to);
            foreach (var elementId in row.PaintedIn)
            {
                var element = doc.GetElement(new ElementId(elementId));
                if (element is null) continue;
                painted += RepaintElement(doc, element, source, target, failures);
            }
        }
        return painted;
    }

    private static int RepaintElement(Document doc, Element element, ElementId from, ElementId to, List<string> failures)
    {
        var count = 0;
        try
        {
            var options = new Options
            {
                ComputeReferences = true,
                DetailLevel = ViewDetailLevel.Fine,
                IncludeNonVisibleObjects = false,
            };
            var geometry = element.get_Geometry(options);
            if (geometry is null) return 0;
            foreach (var face in Faces(geometry, 0))
            {
                try
                {
                    if (face.MaterialElementId != from) continue;
                    doc.Paint(element.Id, face, to);
                    count++;
                }
                catch (Exception error)
                {
                    failures.Add($"pintura em {element.Id.Value}: {error.Message}");
                }
            }
        }
        catch (Exception error)
        {
            failures.Add($"geometria de {element.Id.Value}: {error.Message}");
        }
        return count;
    }

    private static IEnumerable<Face> Faces(GeometryElement geometry, int depth)
    {
        if (depth > 4) yield break;
        foreach (var item in geometry)
        {
            switch (item)
            {
                case Face face:
                    yield return face;
                    break;
                case GeometryInstance instance:
                    var inner = instance.GetInstanceGeometry();
                    if (inner is not null)
                        foreach (var face in Faces(inner, depth + 1)) yield return face;
                    break;
                case GeometryElement group:
                    foreach (var face in Faces(group, depth + 1)) yield return face;
                    break;
            }
        }
    }
}