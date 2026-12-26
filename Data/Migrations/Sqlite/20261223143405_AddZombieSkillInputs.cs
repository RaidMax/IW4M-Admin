using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AddZombieSkillInputs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RatedFails",
                table: "EFZombieClientStatAggregates",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<double>(
                name: "RatedFailsExpected",
                table: "EFZombieClientStatAggregates",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "RatedMatches",
                table: "EFZombieClientStatAggregates",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "RatedStanding",
                table: "EFZombieClientStatAggregates",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Not DropColumn: EF rebuilds the table from the previous migration's model, and that one
            // (RepairEFACSnapshotServerIdIndex, made on develop) has no zombie tables.
            foreach (var column in new[] { "RatedFails", "RatedFailsExpected", "RatedMatches", "RatedStanding" })
            {
                migrationBuilder.Sql($"ALTER TABLE \"EFZombieClientStatAggregates\" DROP COLUMN \"{column}\";");
            }
        }
    }
}
