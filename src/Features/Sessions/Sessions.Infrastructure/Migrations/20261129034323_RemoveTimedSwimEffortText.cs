using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sessions.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTimedSwimEffortText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Deliberately destructive: the client now sends intensity itself. Stored intensity values are kept; Down cannot bring the text back.
            migrationBuilder.DropColumn(
                name: "effort",
                table: "timed_swims");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "effort",
                table: "timed_swims",
                type: "text",
                nullable: true);
        }
    }
}
