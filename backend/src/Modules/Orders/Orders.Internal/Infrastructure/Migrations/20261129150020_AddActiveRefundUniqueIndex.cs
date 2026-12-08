using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orders.Internal.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddActiveRefundUniqueIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RefundRequests_OrderId",
                schema: "orders",
                table: "RefundRequests");

            migrationBuilder.CreateIndex(
                name: "ix_refunds_active_order_unique",
                schema: "orders",
                table: "RefundRequests",
                column: "OrderId",
                unique: true,
                filter: "\"Status\" IN ('Pending', 'Approved', 'Refunded')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_refunds_active_order_unique",
                schema: "orders",
                table: "RefundRequests");

            migrationBuilder.CreateIndex(
                name: "IX_RefundRequests_OrderId",
                schema: "orders",
                table: "RefundRequests",
                column: "OrderId");
        }
    }
}
