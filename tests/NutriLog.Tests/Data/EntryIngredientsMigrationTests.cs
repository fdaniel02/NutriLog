using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NutriLog.Data;

namespace NutriLog.Tests.Data;

[Collection("Postgres")]
public class EntryIngredientsMigrationTests(PostgresFixture postgres)
{
    const string MigrationBefore = "20261123182949_RecipeGrams";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Existing_recipe_entries_stay_without_ingredients_and_back()
    {
        var factory = new PooledDbContextFactory<AppDbContext>(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString(PostgresFixture.NewDatabaseName())).Options);
        await using var db = await factory.CreateDbContextAsync(Ct);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(MigrationBefore, cancellationToken: Ct);
        var logged = new DateTime(2026, 11, 22, 7, 30, 0, DateTimeKind.Utc);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Recipes" ("Name", "Servings", "CreatedUtc", "UpdatedUtc") VALUES ('Toast', 4, {logged}, {logged});
            INSERT INTO "DiaryEntries" ("Date", "TimeEaten", "RecipeId", "Quantity", "QuantityUnit", "ServingGrams", "CreatedUtc")
            SELECT {new DateOnly(2026, 11, 22)}, {new TimeOnly(8, 0)}, "Id", 1.5, 'Servings', 100, {logged} FROM "Recipes";
            """, Ct);

        await db.Database.MigrateAsync(Ct);

        var entry = await db.DiaryEntries.AsNoTracking().Include(e => e.Ingredients).SingleAsync(Ct);
        Assert.Equal((1.5, (double?)100, null), (entry.Quantity, entry.ServingGrams, entry.RecipeServings));
        Assert.Empty(entry.Ingredients);

        await migrator.MigrateAsync(MigrationBefore, cancellationToken: Ct);

        Assert.Equal(1, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM "DiaryEntries" """).SingleAsync(Ct));
    }
}
