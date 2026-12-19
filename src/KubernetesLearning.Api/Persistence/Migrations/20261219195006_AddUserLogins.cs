using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace KubernetesLearning.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserLogins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "email",
                table: "users",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "user_logins",
                columns: table => new
                {
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    subject = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_logins", x => new { x.provider, x.subject });
                    table.ForeignKey(
                        name: "FK_user_logins_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql(
                """
                INSERT INTO user_logins (provider, subject, user_id, created_at)
                SELECT auth_provider, auth_subject, id, created_at FROM users
                """);

            migrationBuilder.DropIndex(
                name: "IX_users_auth_provider_auth_subject",
                table: "users");

            migrationBuilder.DropColumn(
                name: "auth_provider",
                table: "users");

            migrationBuilder.DropColumn(
                name: "auth_subject",
                table: "users");

            migrationBuilder.CreateIndex(
                name: "IX_users_email",
                table: "users",
                column: "email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_logins_user_id",
                table: "user_logins",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_users_email",
                table: "users");

            migrationBuilder.DropColumn(
                name: "email",
                table: "users");

            migrationBuilder.AddColumn<string>(
                name: "auth_provider",
                table: "users",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "auth_subject",
                table: "users",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql(
                """
                UPDATE users SET auth_provider = first.provider, auth_subject = first.subject
                FROM (SELECT DISTINCT ON (user_id) user_id, provider, subject FROM user_logins ORDER BY user_id, created_at) AS first
                WHERE first.user_id = users.id;
                UPDATE users SET auth_provider = 'none', auth_subject = id::text WHERE auth_provider = '';
                """);

            migrationBuilder.DropTable(
                name: "user_logins");

            migrationBuilder.CreateIndex(
                name: "IX_users_auth_provider_auth_subject",
                table: "users",
                columns: new[] { "auth_provider", "auth_subject" },
                unique: true);
        }
    }
}
