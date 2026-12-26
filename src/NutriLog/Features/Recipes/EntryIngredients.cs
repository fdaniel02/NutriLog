using NutriLog.Data;
using NutriLog.Features.Diary;

namespace NutriLog.Features.Recipes;

public sealed class EntryIngredients(RecipeEntryDetails entry)
{
    public List<IngredientInput> Inputs { get; } = InputsOf(entry, i => i.Grams);

    public void Reset()
    {
        Inputs.Clear();
        Inputs.AddRange(InputsOf(entry, i => i.LoggedGrams));
    }

    public bool MissesAmount => Inputs.Any(i => i.Grams is null);

    public IReadOnlyList<RecipeIngredientInput> ToSave() => Inputs.Select(i => new RecipeIngredientInput(i.FoodId, i.Grams!.Value)).ToList();

    // The entry's own while nothing changed: the foods' values may have changed since it was logged.
    public RecipeSnapshot Snapshot => SameAsEntry
        ? entry.Snapshot
        : RecipeSnapshot.Of(Inputs.Where(i => i.Grams is > 0).Select(i => (i.Per100, i.Grams!.Value)).ToList(), entry.RecipeServings);

    public IReadOnlyList<string> Differences
    {
        get
        {
            var logged = entry.Ingredients.Where(i => i.LoggedGrams is not null).ToDictionary(i => i.FoodId);
            var inputs = Inputs.GroupBy(i => i.FoodId).Select(g => (g.First().FoodId, g.First().Name, g.First().Unit, Grams: g.Sum(i => i.Grams ?? 0))).ToList();
            var removed = logged.Values.Where(l => inputs.All(i => i.FoodId != l.FoodId))
                .Select(l => $"Removed: {l.Name} ({Amount(l.LoggedGrams!.Value, UnitOf(l))})");
            var changed = inputs.Where(i => logged.TryGetValue(i.FoodId, out var l) && l.LoggedGrams != i.Grams)
                .Select(i => $"Changed: {i.Name} ({Amount(logged[i.FoodId].LoggedGrams!.Value, i.Unit)} → {Amount(i.Grams, i.Unit)})");
            var added = inputs.Where(i => !logged.ContainsKey(i.FoodId))
                .Select(i => $"Added: {i.Name} ({Amount(i.Grams, i.Unit)})");
            return [.. removed, .. changed, .. added];
        }
    }

    bool SameAsEntry
    {
        get
        {
            var current = entry.Ingredients.Where(i => i.Grams is not null).ToDictionary(i => i.FoodId, i => i.Grams);
            var inputs = Inputs.GroupBy(i => i.FoodId).ToDictionary(g => g.Key, g => g.Sum(i => i.Grams ?? 0));
            return inputs.Count == current.Count && inputs.All(i => current.TryGetValue(i.Key, out var grams) && grams == i.Value);
        }
    }

    static List<IngredientInput> InputsOf(RecipeEntryDetails entry, Func<EntryIngredient, double?> grams) =>
        entry.Ingredients.Where(i => grams(i) is not null)
            .Select(i => new IngredientInput { FoodId = i.FoodId, Name = i.Name, Unit = UnitOf(i), Per100 = i.Per100, Grams = grams(i) })
            .ToList();

    static string UnitOf(EntryIngredient ingredient) => ingredient.Basis == FoodBasis.Millilitres ? "ml" : "g";

    static string Amount(double grams, string unit) => $"{NutrientFormat.Amount(grams)} {unit}";
}
