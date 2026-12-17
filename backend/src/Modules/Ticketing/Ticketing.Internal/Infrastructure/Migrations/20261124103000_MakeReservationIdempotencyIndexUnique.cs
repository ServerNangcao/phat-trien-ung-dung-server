using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Ticketing.Internal.Infrastructure;

#nullable disable

namespace Ticketing.Internal.Infrastructure.Migrations;

/// <inheritdoc />
[DbContext(typeof(TicketingDbContext))]
[Migration("20261124103000_MakeReservationIdempotencyIndexUnique")]
public partial class MakeReservationIdempotencyIndexUnique : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Bảo vệ dữ liệu cũ trên DB production: giữ nguyên bản ghi đầu tiên theo CreatedAt,
        // các bản ghi trùng (CustomerId, IdempotencyKey) phía sau đặt IdempotencyKey = NULL.
        migrationBuilder.Sql("""
            WITH ranked AS (
                SELECT "Id",
                       ROW_NUMBER() OVER (
                           PARTITION BY "CustomerId", "IdempotencyKey"
                           ORDER BY "CreatedAt", "Id"
                       ) AS rn
                FROM ticketing."Reservations"
                WHERE "IdempotencyKey" IS NOT NULL
            )
            UPDATE ticketing."Reservations" r
            SET "IdempotencyKey" = NULL
            FROM ranked
            WHERE r."Id" = ranked."Id" AND ranked.rn > 1;
            """);

        migrationBuilder.Sql("DROP INDEX IF EXISTS ticketing.ix_reservations_customer_idempotency;");

        migrationBuilder.CreateIndex(
            name: "ix_reservations_customer_idempotency",
            schema: "ticketing",
            table: "Reservations",
            columns: new[] { "CustomerId", "IdempotencyKey" },
            unique: true,
            filter: "\"IdempotencyKey\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP INDEX IF EXISTS ticketing.ix_reservations_customer_idempotency;");

        migrationBuilder.CreateIndex(
            name: "ix_reservations_customer_idempotency",
            schema: "ticketing",
            table: "Reservations",
            columns: new[] { "CustomerId", "IdempotencyKey" });
    }
}
