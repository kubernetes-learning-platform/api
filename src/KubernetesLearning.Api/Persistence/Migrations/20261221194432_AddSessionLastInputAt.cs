using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KubernetesLearning.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionLastInputAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_input_at",
                table: "sessions",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_input_at",
                table: "sessions");
        }
    }
}
