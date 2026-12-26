using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NutriLog.Migrations
{
    /// <inheritdoc />
    public partial class EntryIngredients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "RecipeServings",
                table: "DiaryEntries",
                type: "double precision",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DiaryEntryIngredients",
                columns: table => new
                {
                    DiaryEntryId = table.Column<int>(type: "integer", nullable: false),
                    FoodId = table.Column<int>(type: "integer", nullable: false),
                    Grams = table.Column<double>(type: "double precision", nullable: true),
                    LoggedGrams = table.Column<double>(type: "double precision", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DiaryEntryIngredients", x => new { x.DiaryEntryId, x.FoodId });
                    table.CheckConstraint("CK_DiaryEntryIngredients_GramsOrLoggedGrams", "\"Grams\" IS NOT NULL OR \"LoggedGrams\" IS NOT NULL");
                    table.CheckConstraint("CK_DiaryEntryIngredients_Positive", "\"Grams\" > 0 AND \"LoggedGrams\" > 0");
                    table.ForeignKey(
                        name: "FK_DiaryEntryIngredients_DiaryEntries_DiaryEntryId",
                        column: x => x.DiaryEntryId,
                        principalTable: "DiaryEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_DiaryEntryIngredients_Foods_FoodId",
                        column: x => x.FoodId,
                        principalTable: "Foods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_DiaryEntries_RecipeServings",
                table: "DiaryEntries",
                sql: "\"RecipeServings\" IS NULL OR (\"RecipeId\" IS NOT NULL AND \"RecipeServings\" > 0)");

            migrationBuilder.CreateIndex(
                name: "IX_DiaryEntryIngredients_FoodId",
                table: "DiaryEntryIngredients",
                column: "FoodId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DiaryEntryIngredients");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DiaryEntries_RecipeServings",
                table: "DiaryEntries");

            migrationBuilder.DropColumn(
                name: "RecipeServings",
                table: "DiaryEntries");
        }
    }
}
