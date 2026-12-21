using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KubernetesLearning.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionFailureMessage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "failure_message",
                table: "sessions",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "failure_message",
                table: "sessions");
        }
    }
}
