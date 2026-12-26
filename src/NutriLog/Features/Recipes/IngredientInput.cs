namespace NutriLog.Features.Recipes;

public sealed class IngredientInput
{
    public required int FoodId { get; init; }
    public required string Name { get; init; }
    public required string Unit { get; init; }
    public required IReadOnlyDictionary<string, double> Per100 { get; init; }
    public double? Grams { get; set; }
}
