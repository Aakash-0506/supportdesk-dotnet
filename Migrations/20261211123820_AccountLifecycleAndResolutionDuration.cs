using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SupportDesk.Migrations
{
    /// <inheritdoc />
    public partial class AccountLifecycleAndResolutionDuration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "Users",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<double>(
                name: "ResolvedDurationSeconds",
                table: "Tickets",
                type: "float",
                nullable: true);
            migrationBuilder.Sql("""
                UPDATE dbo.Tickets
                SET ResolvedDurationSeconds = DATEDIFF_BIG(millisecond, CreatedAt, ResolvedAt) / 1000.0
                WHERE ResolvedAt IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ResolvedDurationSeconds",
                table: "Tickets");
        }
    }
}
