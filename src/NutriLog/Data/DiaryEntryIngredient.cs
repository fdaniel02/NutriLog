namespace NutriLog.Data;

public class DiaryEntryIngredient
{
    public int DiaryEntryId { get; init; }
    public int FoodId { get; init; }
    // Null when the food was taken out of the entry.
    public double? Grams { get; set; }
    // In the recipe when the entry was logged; null when the food was added to the entry afterwards.
    public double? LoggedGrams { get; set; }
}
