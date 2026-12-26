using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NutriLog.Data;

namespace NutriLog.Tests.Data;

[Collection("Postgres")]
public class StarredFoodsMigrationTests(PostgresFixture postgres)
{
    const string MigrationBefore = "20261226102540_EntryIngredients";

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Existing_foods_start_without_a_star_and_back()
    {
        var factory = new PooledDbContextFactory<AppDbContext>(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString(PostgresFixture.NewDatabaseName())).Options);
        await using var db = await factory.CreateDbContextAsync(Ct);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(MigrationBefore, cancellationToken: Ct);
        await OldSchema.AddFoodAsync(db, "Bread");

        await db.Database.MigrateAsync(Ct);

        Assert.False((await db.Foods.AsNoTracking().SingleAsync(Ct)).Starred);

        await migrator.MigrateAsync(MigrationBefore, cancellationToken: Ct);

        Assert.Equal(1, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM "Foods" """).SingleAsync(Ct));
    }
}
