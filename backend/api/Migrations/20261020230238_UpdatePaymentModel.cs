using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api.Migrations
{
    /// <inheritdoc />
    public partial class UpdatePaymentModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM dbo.Payments WHERE [Year] NOT BETWEEN 1 AND 9999 OR [Month] NOT BETWEEN 1 AND 12)
                    THROW 51000, 'Correct invalid legacy payment periods before migrating.', 1;
                IF EXISTS (SELECT 1 FROM dbo.Payments GROUP BY StudentId, [Year], [Month] HAVING COUNT(*) > 1)
                    THROW 51001, 'Reconcile duplicate legacy payments before migrating.', 1;
                """);

            migrationBuilder.DropIndex(
                name: "IX_Payments_StudentId",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "Payments");

            migrationBuilder.AddColumn<DateOnly>(
                name: "DueDate",
                table: "Payments",
                type: "date",
                nullable: false,
                defaultValue: new DateOnly(1, 1, 1));

            migrationBuilder.Sql("""
                UPDATE dbo.Payments SET DueDate = EOMONTH(DATEFROMPARTS([Year], [Month], 1));
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Payments_StudentId_Year_Month",
                table: "Payments",
                columns: new[] { "StudentId", "Year", "Month" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Payments_StudentId_Year_Month",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "DueDate",
                table: "Payments");

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "Payments",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Payments_StudentId",
                table: "Payments",
                column: "StudentId");
        }
    }
}
