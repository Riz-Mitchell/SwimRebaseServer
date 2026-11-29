using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sessions.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SimplifyTimedSwimResistances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Deliberately destructive: gear of a removed kind is deleted and its swim kept. Must run while only the old kinds
            // exist, and before the app reads a kind it no longer has. Down cannot bring these rows or any note back.
            migrationBuilder.Sql("DELETE FROM timed_swim_resistances WHERE kind NOT IN ('Sponges', 'Parachute', 'DragSuit');");

            migrationBuilder.DropColumn(
                name: "length_cm",
                table: "timed_swim_resistances");

            migrationBuilder.DropColumn(
                name: "note",
                table: "timed_swim_resistances");

            migrationBuilder.DropColumn(
                name: "tension_level",
                table: "timed_swim_resistances");

            migrationBuilder.DropColumn(
                name: "weight_kg",
                table: "timed_swim_resistances");

            migrationBuilder.AddColumn<decimal>(
                name: "weight",
                table: "timed_swim_resistances",
                type: "numeric(8,2)",
                precision: 8,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "weight_unit",
                table: "timed_swim_resistances",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "parachute_sizes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    normalized_name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    width_cm = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: false),
                    height_cm = table.Column<decimal>(type: "numeric(8,2)", precision: 8, scale: 2, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_parachute_sizes", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_parachute_sizes_owner_id_normalized_name",
                table: "parachute_sizes",
                columns: new[] { "owner_id", "normalized_name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "parachute_sizes");

            migrationBuilder.DropColumn(
                name: "weight_unit",
                table: "timed_swim_resistances");

            migrationBuilder.DropColumn(
                name: "weight",
                table: "timed_swim_resistances");

            migrationBuilder.AddColumn<decimal>(
                name: "weight_kg",
                table: "timed_swim_resistances",
                type: "numeric(8,2)",
                precision: 8,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "length_cm",
                table: "timed_swim_resistances",
                type: "numeric(8,2)",
                precision: 8,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "note",
                table: "timed_swim_resistances",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "tension_level",
                table: "timed_swim_resistances",
                type: "integer",
                nullable: true);
        }
    }
}
