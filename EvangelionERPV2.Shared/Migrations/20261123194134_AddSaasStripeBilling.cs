using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EvangelionERPV2.Shared.Migrations
{
    /// <inheritdoc />
    public partial class AddSaasStripeBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SaasStripeCustomerId",
                table: "Enterprise",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SaasStripeLastEventCreatedUtc",
                table: "Enterprise",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SaasStripeSubscriptionId",
                table: "Enterprise",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SaasSubscriptionCancelAtPeriodEnd",
                table: "Enterprise",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SaasSubscriptionInterval",
                table: "Enterprise",
                type: "nvarchar(12)",
                maxLength: 12,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SaasSubscriptionPeriodEndUtc",
                table: "Enterprise",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SaasSubscriptionStatus",
                table: "Enterprise",
                type: "nvarchar(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SaasStripeWebhookEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StripeEventId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    ProcessedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SaasStripeWebhookEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SaasStripeWebhookEvents_StripeEventId",
                table: "SaasStripeWebhookEvents",
                column: "StripeEventId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SaasStripeWebhookEvents");

            migrationBuilder.DropColumn(
                name: "SaasStripeCustomerId",
                table: "Enterprise");

            migrationBuilder.DropColumn(
                name: "SaasStripeLastEventCreatedUtc",
                table: "Enterprise");

            migrationBuilder.DropColumn(
                name: "SaasStripeSubscriptionId",
                table: "Enterprise");

            migrationBuilder.DropColumn(
                name: "SaasSubscriptionCancelAtPeriodEnd",
                table: "Enterprise");

            migrationBuilder.DropColumn(
                name: "SaasSubscriptionInterval",
                table: "Enterprise");

            migrationBuilder.DropColumn(
                name: "SaasSubscriptionPeriodEndUtc",
                table: "Enterprise");

            migrationBuilder.DropColumn(
                name: "SaasSubscriptionStatus",
                table: "Enterprise");
        }
    }
}
