using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Data.Migrations.Postgresql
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
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<double>(
                name: "RatedFailsExpected",
                table: "EFZombieClientStatAggregates",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "RatedMatches",
                table: "EFZombieClientStatAggregates",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "RatedStanding",
                table: "EFZombieClientStatAggregates",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RatedFails",
                table: "EFZombieClientStatAggregates");

            migrationBuilder.DropColumn(
                name: "RatedFailsExpected",
                table: "EFZombieClientStatAggregates");

            migrationBuilder.DropColumn(
                name: "RatedMatches",
                table: "EFZombieClientStatAggregates");

            migrationBuilder.DropColumn(
                name: "RatedStanding",
                table: "EFZombieClientStatAggregates");
        }
    }
}
