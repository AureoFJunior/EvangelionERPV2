using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EvangelionERPV2.Shared.Migrations
{
    /// <inheritdoc />
    public partial class HardenPdvApprovals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "DiscountApprovalId",
                table: "PdvSale",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsReview",
                table: "PdvSale",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ReviewLines",
                table: "PdvSale",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "Amount",
                table: "PdvOverrideAudit",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "Outcome",
                table: "PdvOverrideAudit",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "PdvCashierDiscountLimitPercent",
                table: "Enterprise",
                type: "decimal(5,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.CreateIndex(
                name: "IX_PdvSale_EnterpriseId_DiscountApprovalId",
                table: "PdvSale",
                columns: new[] { "EnterpriseId", "DiscountApprovalId" },
                unique: true,
                filter: "[DiscountApprovalId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PdvSale_EnterpriseId_DiscountApprovalId",
                table: "PdvSale");

            migrationBuilder.DropColumn(
                name: "DiscountApprovalId",
                table: "PdvSale");

            migrationBuilder.DropColumn(
                name: "NeedsReview",
                table: "PdvSale");

            migrationBuilder.DropColumn(
                name: "ReviewLines",
                table: "PdvSale");

            migrationBuilder.DropColumn(
                name: "Amount",
                table: "PdvOverrideAudit");

            migrationBuilder.DropColumn(
                name: "Outcome",
                table: "PdvOverrideAudit");

            migrationBuilder.DropColumn(
                name: "PdvCashierDiscountLimitPercent",
                table: "Enterprise");
        }
    }
}
