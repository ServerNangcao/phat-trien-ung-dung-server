using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orders.Internal.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddIdempotencyKeyToWebhookLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IdempotencyKey",
                schema: "orders",
                table: "PaymentWebhookLogs",
                type: "character varying(500)",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "ix_webhooklogs_idempotency_key",
                schema: "orders",
                table: "PaymentWebhookLogs",
                column: "IdempotencyKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_webhooklogs_idempotency_key",
                schema: "orders",
                table: "PaymentWebhookLogs");

            migrationBuilder.DropColumn(
                name: "IdempotencyKey",
                schema: "orders",
                table: "PaymentWebhookLogs");
        }
    }
}
