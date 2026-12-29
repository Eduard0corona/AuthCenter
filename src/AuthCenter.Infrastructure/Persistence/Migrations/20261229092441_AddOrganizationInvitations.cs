using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthCenter.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrganizationInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The slow step, first: while it lasts events wait to be written, but the accesses, that every
            // request reads and the next step locks, do not.
            migrationBuilder.CreateIndex(
                name: "IX_AuditLogs_OrganizationId_ApplicationCode_CreatedAt",
                table: "AuditLogs",
                columns: new[] { "OrganizationId", "ApplicationCode", "CreatedAt" },
                filter: "[OrganizationId] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "Action", "EntityId" });

            migrationBuilder.AddColumn<DateTime>(
                name: "LastEntryAt",
                table: "UserApplicationAccesses",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrganizationInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ApplicationSystemId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    RoleId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MemberRole = table.Column<int>(type: "int", nullable: true),
                    Email = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    NormalizedEmail = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true),
                    TokenHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    InvitedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AcceptedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AcceptedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationInvitations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrganizationInvitations_ApplicationSystems_ApplicationSystemId",
                        column: x => x.ApplicationSystemId,
                        principalTable: "ApplicationSystems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OrganizationInvitations_AspNetRoles_RoleId",
                        column: x => x.RoleId,
                        principalTable: "AspNetRoles",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_OrganizationInvitations_AspNetUsers_AcceptedByUserId",
                        column: x => x.AcceptedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_OrganizationInvitations_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_AcceptedByUserId",
                table: "OrganizationInvitations",
                column: "AcceptedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_ApplicationSystemId_NormalizedEmail",
                table: "OrganizationInvitations",
                columns: new[] { "ApplicationSystemId", "NormalizedEmail" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_ExpiresAt",
                table: "OrganizationInvitations",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_OrganizationId_CreatedAt",
                table: "OrganizationInvitations",
                columns: new[] { "OrganizationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_RoleId",
                table: "OrganizationInvitations",
                column: "RoleId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_TokenHash",
                table: "OrganizationInvitations",
                column: "TokenHash",
                unique: true);

            // Whoever was invited by an application without passwords has none, and may be in a team: the
            // panel takes the emailed link too, always with its second factor. As AuthCenterSeeder does.
            migrationBuilder.Sql(PanelTakesEmailedLinks(true));
        }

        private static string PanelTakesEmailedLinks(bool allowed) => $"""
            UPDATE settings SET AllowMagicLink = {(allowed ? 1 : 0)}
            FROM ApplicationRegistrationSettings settings
            JOIN ApplicationSystems application ON application.Id = settings.ApplicationSystemId
            WHERE application.Code = 'AUTHCENTER_ORGANIZATIONS';
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PanelTakesEmailedLinks(false));

            migrationBuilder.DropTable(
                name: "OrganizationInvitations");

            migrationBuilder.DropColumn(
                name: "LastEntryAt",
                table: "UserApplicationAccesses");

            migrationBuilder.DropIndex(
                name: "IX_AuditLogs_OrganizationId_ApplicationCode_CreatedAt",
                table: "AuditLogs");
        }
    }
}
