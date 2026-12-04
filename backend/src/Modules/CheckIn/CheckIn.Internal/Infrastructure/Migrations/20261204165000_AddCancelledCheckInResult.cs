using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CheckIn.Internal.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCancelledCheckInResult : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_checkinlogs_result",
                schema: "checkin",
                table: "CheckInLogs");

            migrationBuilder.AddCheckConstraint(
                name: "ck_checkinlogs_result",
                schema: "checkin",
                table: "CheckInLogs",
                sql: "\"Result\" IN ('Valid', 'AlreadyUsed', 'Invalid', 'Cancelled')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_checkinlogs_result",
                schema: "checkin",
                table: "CheckInLogs");

            migrationBuilder.AddCheckConstraint(
                name: "ck_checkinlogs_result",
                schema: "checkin",
                table: "CheckInLogs",
                sql: "\"Result\" IN ('Valid', 'AlreadyUsed', 'Invalid')");
        }
    }
}
