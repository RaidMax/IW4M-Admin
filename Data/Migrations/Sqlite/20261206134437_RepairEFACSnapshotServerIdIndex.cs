using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Data.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class RepairEFACSnapshotServerIdIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Repair the legacy expression index created by
            // AddWeaponReferenceAndServerIdToEFACSnapshot.
            migrationBuilder.Sql(
                @"DROP INDEX IF EXISTS ""IX_EFACSnapshot_ServerId"";");

            migrationBuilder.CreateIndex(
                name: "IX_EFACSnapshot_ServerId",
                table: "EFACSnapshot",
                column: "ServerId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Preserve the corrected index when rolling back.
        }
    }
}
