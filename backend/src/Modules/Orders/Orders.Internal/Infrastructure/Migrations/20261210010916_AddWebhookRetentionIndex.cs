using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orders.Internal.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWebhookRetentionIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_webhooklogs_receivedat",
                schema: "orders",
                table: "PaymentWebhookLogs",
                column: "ReceivedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_webhooklogs_receivedat",
                schema: "orders",
                table: "PaymentWebhookLogs");
        }
    }
}
