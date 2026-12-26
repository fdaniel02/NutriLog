using Microsoft.EntityFrameworkCore;
using NutriLog.Data;

namespace NutriLog.Tests.Data;

public static class OldSchema
{
    // In SQL, because the model's insert names columns that an older schema doesn't have yet.
    public static async Task<int> AddFoodAsync(AppDbContext db, string name, FoodBasis basis = FoodBasis.Grams)
    {
        var created = new DateTime(2026, 11, 22, 7, 30, 0, DateTimeKind.Utc);
        var ids = await db.Database.SqlQuery<int>($"""
            INSERT INTO "Foods" ("Name", "Source", "Basis", "CreatedUtc", "UpdatedUtc")
            VALUES ({name}, 'Own', {basis.ToString()}, {created}, {created}) RETURNING "Id" AS "Value"
            """).ToListAsync(TestContext.Current.CancellationToken);
        return ids.Single();
    }
}
