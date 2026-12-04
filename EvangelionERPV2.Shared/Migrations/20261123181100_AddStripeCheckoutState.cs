using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EvangelionERPV2.Shared.Migrations
{
    /// <inheritdoc />
    public partial class AddStripeCheckoutState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsDeleting",
                table: "StorefrontPaymentProfile",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "StripeCheckoutSessionId",
                table: "StorefrontCheckout",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripePaymentIntentId",
                table: "StorefrontCheckout",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripePaymentStatus",
                table: "StorefrontCheckout",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StorefrontPaymentRefund",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CheckoutId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EnterpriseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StripeRefundId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    AmountMinor = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StorefrontPaymentRefund", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StorefrontPaymentTransfer",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CheckoutId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EnterpriseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StripeTransferId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    StripeConnectedAccountId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    AmountMinor = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StorefrontPaymentTransfer", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StorefrontStripeWebhookEvent",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    StripeEventId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    StripeCheckoutSessionId = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    Type = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ProcessedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StorefrontStripeWebhookEvent", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StorefrontPaymentRefund_CheckoutId_EnterpriseId",
                table: "StorefrontPaymentRefund",
                columns: new[] { "CheckoutId", "EnterpriseId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StorefrontPaymentTransfer_CheckoutId_EnterpriseId",
                table: "StorefrontPaymentTransfer",
                columns: new[] { "CheckoutId", "EnterpriseId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StorefrontStripeWebhookEvent_StripeEventId",
                table: "StorefrontStripeWebhookEvent",
                column: "StripeEventId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StorefrontPaymentRefund");

            migrationBuilder.DropTable(
                name: "StorefrontPaymentTransfer");

            migrationBuilder.DropTable(
                name: "StorefrontStripeWebhookEvent");

            migrationBuilder.DropColumn(
                name: "IsDeleting",
                table: "StorefrontPaymentProfile");

            migrationBuilder.DropColumn(
                name: "StripeCheckoutSessionId",
                table: "StorefrontCheckout");

            migrationBuilder.DropColumn(
                name: "StripePaymentIntentId",
                table: "StorefrontCheckout");

            migrationBuilder.DropColumn(
                name: "StripePaymentStatus",
                table: "StorefrontCheckout");

        }
    }
}
