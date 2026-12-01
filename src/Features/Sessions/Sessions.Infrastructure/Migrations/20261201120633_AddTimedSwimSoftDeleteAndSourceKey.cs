using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sessions.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTimedSwimSoftDeleteAndSourceKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deleted_at",
                table: "timed_swims",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source_key",
                table: "timed_swims",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_timed_swims_owner_id_source_key",
                table: "timed_swims",
                columns: new[] { "owner_id", "source_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_timed_swims_owner_id_source_key",
                table: "timed_swims");

            migrationBuilder.DropColumn(
                name: "deleted_at",
                table: "timed_swims");

            migrationBuilder.DropColumn(
                name: "source_key",
                table: "timed_swims");
        }
    }
}
