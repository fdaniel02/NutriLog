using Microsoft.EntityFrameworkCore;
using NutriLog.Data;

namespace NutriLog.Features.Recipes;

public interface IRecipes
{
    // All recipes by name when the query is empty.
    Task<IReadOnlyList<RecipeMatch>> SearchAsync(string? query, CancellationToken cancellationToken = default);
    Task<RecipeDetails?> GetAsync(int recipeId, CancellationToken cancellationToken = default);
    Task<int> CreateAsync(RecipeInput recipe, CancellationToken cancellationToken = default);
    Task<bool> UpdateAsync(int recipeId, RecipeInput recipe, CancellationToken cancellationToken = default);
    Task<RecipeDeleteResult> DeleteAsync(int recipeId, CancellationToken cancellationToken = default);
    Task<int> LogAsync(DateOnly date, TimeOnly timeEaten, int recipeId, RecipeAmount amount, CancellationToken cancellationToken = default);
    Task<RecipeEntryDetails?> GetEntryAsync(int entryId, CancellationToken cancellationToken = default);
    // Keeps the nutrients the entry has, unless the ingredients are given and differ from the entry's.
    Task<bool> UpdateEntryAsync(int entryId, TimeOnly timeEaten, RecipeAmount amount,
        IReadOnlyList<RecipeIngredientInput>? ingredients = null, CancellationToken cancellationToken = default);
}

public sealed class Recipes(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time) : IRecipes
{
    public const int MaxResults = 30;

    public async Task<IReadOnlyList<RecipeMatch>> SearchAsync(string? query, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        IQueryable<Recipe> recipes = db.Recipes;
        foreach (var word in (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pattern = "%" + Escape(word) + "%";
            recipes = recipes.Where(r => EF.Functions.ILike(r.Name, pattern, EscapeCharacter));
        }
        var found = await recipes.OrderBy(r => r.Name).Take(MaxResults).Select(r => r.Id).ToListAsync(cancellationToken);
        var details = await LoadAsync(db, found, cancellationToken);
        return found.Select(id => details[id])
            .Select(r => new RecipeMatch(r.Id, r.Name, r.Servings, r.PerServing[Data.Nutrients.Energy]))
            .ToList();
    }

    // Npgsql sends ILIKE without an escape character unless given one.
    const string EscapeCharacter = @"\";

    static string Escape(string text) => text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    public async Task<RecipeDetails?> GetAsync(int recipeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return (await LoadAsync(db, [recipeId], cancellationToken)).GetValueOrDefault(recipeId);
    }

    public async Task<int> CreateAsync(RecipeInput recipe, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var (name, ingredients) = await ValidateAsync(db, recipe, cancellationToken);
        var now = time.GetUtcNow().UtcDateTime;
        var entity = new Recipe { Name = name, Servings = recipe.Servings, CreatedUtc = now, UpdatedUtc = now };
        entity.Ingredients.AddRange(ingredients);
        db.Recipes.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        return entity.Id;
    }

    public async Task<bool> UpdateAsync(int recipeId, RecipeInput recipe, CancellationToken cancellationToken = default)
    {
        await using var strategyContext = await dbFactory.CreateDbContextAsync(cancellationToken);
        // The pages' DbContext retries on failure, which only works with the whole transaction inside the strategy,
        // on a fresh DbContext per attempt.
        return await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var entity = await db.Recipes.FirstOrDefaultAsync(r => r.Id == recipeId, ct);
            if (entity is null)
                return false;
            var (name, ingredients) = await ValidateAsync(db, recipe, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.RecipeIngredients.Where(i => i.RecipeId == recipeId).ExecuteDeleteAsync(ct);
            entity.Name = name;
            entity.Servings = recipe.Servings;
            entity.UpdatedUtc = time.GetUtcNow().UtcDateTime;
            db.RecipeIngredients.AddRange(ingredients.Select(i => new RecipeIngredient { RecipeId = recipeId, FoodId = i.FoodId, Grams = i.Grams }));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }, cancellationToken);
    }

    public async Task<RecipeDeleteResult> DeleteAsync(int recipeId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (await db.DiaryEntries.AnyAsync(e => e.RecipeId == recipeId, cancellationToken))
            return RecipeDeleteResult.InDiary;
        return await db.Recipes.Where(r => r.Id == recipeId).ExecuteDeleteAsync(cancellationToken) > 0
            ? RecipeDeleteResult.Deleted
            : RecipeDeleteResult.NotFound;
    }

    public async Task<int> LogAsync(DateOnly date, TimeOnly timeEaten, int recipeId, RecipeAmount amount, CancellationToken cancellationToken = default)
    {
        Validate(amount);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!(await LoadAsync(db, [recipeId], cancellationToken)).TryGetValue(recipeId, out var recipe))
            throw new ArgumentException($"Recipe {recipeId} doesn't exist.", nameof(recipeId));
        var entry = NewEntry(date, timeEaten, recipe, amount, time.GetUtcNow().UtcDateTime);
        db.DiaryEntries.Add(entry);
        await db.SaveChangesAsync(cancellationToken);
        return entry.Id;
    }

    public async Task<RecipeEntryDetails?> GetEntryAsync(int entryId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var entry = await db.DiaryEntries.AsNoTracking().Include(e => e.Nutrients).Include(e => e.Ingredients).AsSplitQuery()
            .SingleOrDefaultAsync(e => e.Id == entryId && e.RecipeId != null, cancellationToken);
        if (entry is null)
            return null;
        var recipeId = entry.RecipeId!.Value;
        var recipe = (await LoadAsync(db, [recipeId], cancellationToken))[recipeId];
        var (servings, ingredients) = IngredientsOf(entry, recipe);
        var foods = await LoadFoodsAsync(db, ingredients.Select(i => i.FoodId).ToList(), cancellationToken);
        return new RecipeEntryDetails(entry.Id, entry.Date, entry.TimeEaten, recipeId, recipe.Name, AmountOf(entry), SnapshotOf(entry), servings,
            ingredients.Select(i => (Row: i, Food: Ingredient(foods[i.FoodId], 0)))
                .Select(i => new EntryIngredient(i.Row.FoodId, i.Food.Name, i.Food.Basis, i.Food.Per100, i.Row.Grams, i.Row.LoggedGrams))
                .OrderBy(i => i.Name).ToList(),
            entry.RecipeServings is null);
    }

    public async Task<bool> UpdateEntryAsync(int entryId, TimeOnly timeEaten, RecipeAmount amount,
        IReadOnlyList<RecipeIngredientInput>? ingredients = null, CancellationToken cancellationToken = default)
    {
        Validate(amount);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var entry = await db.DiaryEntries.Include(e => e.Nutrients).Include(e => e.Ingredients).AsSplitQuery()
            .SingleOrDefaultAsync(e => e.Id == entryId && e.RecipeId != null, cancellationToken);
        if (entry is null)
            return false;
        entry.TimeEaten = timeEaten;
        Apply(entry, amount);
        if (ingredients is not null)
            await ApplyAsync(db, entry, ingredients, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    static async Task ApplyAsync(AppDbContext db, DiaryEntry entry, IReadOnlyList<RecipeIngredientInput> input, CancellationToken cancellationToken)
    {
        var grams = await ValidateAsync(db, input, cancellationToken);
        var recipeId = entry.RecipeId!.Value;
        var recipe = (await LoadAsync(db, [recipeId], cancellationToken))[recipeId];
        var (servings, current) = IngredientsOf(entry, recipe);
        var before = current.Where(i => i.Grams is not null).ToDictionary(i => i.FoodId, i => i.Grams!.Value);
        // Recalculating would swap the nutrients it was logged with for the foods' values of today.
        if (grams.Count == before.Count && grams.All(g => before.TryGetValue(g.Key, out var b) && b.Equals(g.Value)))
            return;

        var logged = current.Where(i => i.LoggedGrams is not null).ToDictionary(i => i.FoodId, i => i.LoggedGrams!.Value);
        entry.RecipeServings = servings;
        entry.Ingredients.RemoveAll(i => !grams.ContainsKey(i.FoodId) && !logged.ContainsKey(i.FoodId));
        foreach (var foodId in grams.Keys.Union(logged.Keys))
        {
            var row = entry.Ingredients.Find(i => i.FoodId == foodId);
            if (row is null)
            {
                row = new DiaryEntryIngredient { FoodId = foodId };
                entry.Ingredients.Add(row);
            }
            row.Grams = grams.TryGetValue(foodId, out var g) ? g : null;
            row.LoggedGrams = logged.TryGetValue(foodId, out var l) ? l : null;
        }

        var foods = await LoadFoodsAsync(db, grams.Keys, cancellationToken);
        var snapshot = RecipeSnapshot.Of(grams.Select(g => (Ingredient(foods[g.Key], g.Value).Per100, g.Value)).ToList(), servings);
        entry.ServingGrams = snapshot.ServingGrams;
        entry.Nutrients.RemoveAll(n => !snapshot.PerServing.ContainsKey(n.NutrientId));
        foreach (var (nutrientId, value) in snapshot.PerServing)
        {
            var row = entry.Nutrients.Find(n => n.NutrientId == nutrientId);
            if (row is null)
            {
                row = new DiaryEntryNutrient { NutrientId = nutrientId };
                entry.Nutrients.Add(row);
            }
            (row.PerServing, row.Complete) = value;
        }
    }

    static (double Servings, IReadOnlyList<DiaryEntryIngredient> Ingredients) IngredientsOf(DiaryEntry entry, RecipeDetails recipe) =>
        entry.RecipeServings is { } servings
            ? (servings, entry.Ingredients)
            : (recipe.Servings, LoggedIngredients(recipe));

    static List<DiaryEntryIngredient> LoggedIngredients(RecipeDetails recipe) =>
        recipe.Ingredients.Select(i => new DiaryEntryIngredient { FoodId = i.FoodId, Grams = i.Grams, LoggedGrams = i.Grams }).ToList();

    public static RecipeAmount AmountOf(DiaryEntry entry) =>
        new(entry.Quantity, entry.QuantityUnit == QuantityUnit.Grams ? RecipeUnit.Grams : RecipeUnit.Servings);

    public static RecipeSnapshot SnapshotOf(DiaryEntry entry) =>
        new(entry.Nutrients.ToDictionary(n => n.NutrientId, n => (n.PerServing, n.Complete)), entry.ServingGrams!.Value);

    public static DiaryEntry NewEntry(DateOnly date, TimeOnly timeEaten, RecipeDetails recipe, RecipeAmount amount, DateTime createdUtc)
    {
        var snapshot = recipe.Snapshot;
        var entry = new DiaryEntry
        {
            Date = date,
            TimeEaten = timeEaten,
            RecipeId = recipe.Id,
            RecipeServings = recipe.Servings,
            ServingGrams = snapshot.ServingGrams,
            CreatedUtc = createdUtc
        };
        Apply(entry, amount);
        entry.Nutrients.AddRange(snapshot.PerServing.Select(n => new DiaryEntryNutrient { NutrientId = n.Key, PerServing = n.Value.PerServing, Complete = n.Value.Complete }));
        entry.Ingredients.AddRange(LoggedIngredients(recipe));
        return entry;
    }

    static void Apply(DiaryEntry entry, RecipeAmount amount)
    {
        entry.Quantity = amount.Quantity;
        entry.QuantityUnit = amount.Unit == RecipeUnit.Grams ? QuantityUnit.Grams : QuantityUnit.Servings;
    }

    public static async Task<Dictionary<int, RecipeDetails>> LoadAsync(AppDbContext db, IReadOnlyCollection<int> ids, CancellationToken cancellationToken)
    {
        var recipes = await db.Recipes.AsNoTracking().Where(r => ids.Contains(r.Id)).Include(r => r.Ingredients).ToListAsync(cancellationToken);
        var foodIds = recipes.SelectMany(r => r.Ingredients).Select(i => i.FoodId).Distinct().ToList();
        var foods = await LoadFoodsAsync(db, foodIds, cancellationToken);
        return recipes.ToDictionary(r => r.Id, r => new RecipeDetails(r.Id, r.Name, r.Servings,
            r.Ingredients
                .Select(i => Ingredient(foods[i.FoodId], i.Grams))
                .OrderBy(i => i.Name).ToList()));
    }

    static Task<Dictionary<int, Food>> LoadFoodsAsync(AppDbContext db, IReadOnlyCollection<int> ids, CancellationToken cancellationToken) =>
        db.Foods.AsNoTracking().Where(f => ids.Contains(f.Id)).Include(f => f.Nutrients).ToDictionaryAsync(f => f.Id, cancellationToken);

    static RecipeIngredientDetails Ingredient(Food food, double grams) =>
        new(food.Id, food.Name, food.Basis, grams, food.Nutrients.ToDictionary(n => n.NutrientId, n => n.Amount));

    static async Task<(string Name, List<RecipeIngredient> Ingredients)> ValidateAsync(AppDbContext db, RecipeInput recipe, CancellationToken cancellationToken)
    {
        var name = recipe.Name.Trim();
        if (name.Length is 0 or > AppDbContext.MaxNameLength)
            throw new InvalidRecipeException($"The name must be 1 to {AppDbContext.MaxNameLength} characters.");
        if (!double.IsFinite(recipe.Servings) || recipe.Servings <= 0)
            throw new InvalidRecipeException("The number of servings must be more than 0.");
        var grams = await ValidateAsync(db, recipe.Ingredients, cancellationToken);
        return (name, grams.Select(g => new RecipeIngredient { FoodId = g.Key, Grams = g.Value }).ToList());
    }

    // Grams per food. A food listed twice is one ingredient with both amounts; the tables have one row per food.
    static async Task<Dictionary<int, double>> ValidateAsync(
        AppDbContext db, IReadOnlyList<RecipeIngredientInput> ingredients, CancellationToken cancellationToken)
    {
        if (ingredients.Count == 0)
            throw new InvalidRecipeException("Add at least one food.");
        if (ingredients.Any(i => !double.IsFinite(i.Grams) || i.Grams <= 0))
            throw new InvalidRecipeException("Each food needs an amount above 0.");
        var grams = ingredients.GroupBy(i => i.FoodId).ToDictionary(g => g.Key, g => g.Sum(i => i.Grams));
        var ids = grams.Keys.ToList();
        if (await db.Foods.CountAsync(f => ids.Contains(f.Id), cancellationToken) != ids.Count)
            throw new InvalidRecipeException("One of the foods doesn't exist.");
        return grams;
    }

    static void Validate(RecipeAmount amount)
    {
        if (!double.IsFinite(amount.Quantity) || amount.Quantity <= 0)
            throw new ArgumentException("The amount must be more than 0.", nameof(amount));
        if (!Enum.IsDefined(amount.Unit))
            throw new ArgumentException($"Unknown unit {amount.Unit}.", nameof(amount));
    }
}
