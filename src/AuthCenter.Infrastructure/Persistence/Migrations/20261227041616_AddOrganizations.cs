using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthCenter.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrganizations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OrganizationId",
                table: "AuditLogs",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DeactivatedWithOrganization",
                table: "ApplicationSystems",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "OrganizationId",
                table: "ApplicationSystems",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Organizations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    StatusReason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    StatusChangedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AcceptedTermsVersion = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    AcceptedTermsAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Organizations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OrganizationMembers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Role = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationMembers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrganizationMembers_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OrganizationMembers_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuditLogs_OrganizationId_CreatedAt",
                table: "AuditLogs",
                columns: new[] { "OrganizationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ApplicationSystems_OrganizationId",
                table: "ApplicationSystems",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationMembers_OrganizationId_UserId",
                table: "OrganizationMembers",
                columns: new[] { "OrganizationId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationMembers_UserId",
                table: "OrganizationMembers",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Organizations_Status",
                table: "Organizations",
                column: "Status");

            migrationBuilder.AddForeignKey(
                name: "FK_ApplicationSystems_Organizations_OrganizationId",
                table: "ApplicationSystems",
                column: "OrganizationId",
                principalTable: "Organizations",
                principalColumn: "Id");

            // Production does not run the seeder, so an installation that already has its SuperAdmin
            // gets the panel application and the administration permissions here; a new database gets
            // them from the seeder. Same values as AuthCenterSeeder; an application that already has
            // the panel's code is left untouched.
            migrationBuilder.Sql("""
                DECLARE @applicationId uniqueidentifier;
                SELECT TOP (1) @applicationId = Id FROM ApplicationSystems WHERE Code = 'AUTHCENTER';
                DECLARE @superAdminId uniqueidentifier;
                SELECT TOP (1) @superAdminId = Id FROM AspNetRoles WHERE Name = 'AUTHCENTER:SuperAdmin';

                IF @applicationId IS NOT NULL AND @superAdminId IS NOT NULL
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM ApplicationSystems WHERE Code = 'AUTHCENTER_ORGANIZATIONS')
                    BEGIN
                        DECLARE @panelId uniqueidentifier = NEWID();
                        INSERT INTO ApplicationSystems (Id, Code, Name, Description, IsActive, CreatedAt, UpdatedAt)
                        VALUES (@panelId, 'AUTHCENTER_ORGANIZATIONS', 'AuthCenter para empresas',
                                'Self-service panel for organizations', 1, SYSUTCDATETIME(), NULL);

                        -- RegistrationMode 1 is Open.
                        INSERT INTO ApplicationRegistrationSettings
                            (Id, ApplicationSystemId, RegistrationMode, DefaultRoleId,
                             RequireEmailConfirmation, AllowGoogleLogin, AllowMicrosoftLogin,
                             AllowGitHubLogin, AllowAppleLogin, AllowMagicLink, AllowPasswordLogin,
                             RequireMfa, AllowedEmailDomains, CreatedAt, UpdatedAt)
                        VALUES
                            (NEWID(), @panelId, 1, NULL,
                             1, 0, 0, 0, 0, 0, 1,
                             1, NULL, SYSUTCDATETIME(), NULL);

                        INSERT INTO ApplicationBrandingSettings
                            (Id, ApplicationSystemId, DisplayName, PrimaryColor, BackgroundColor,
                             LogoUrl, SupportUrl, PrivacyUrl, TermsUrl, CreatedAt, UpdatedAt)
                        VALUES
                            (NEWID(), @panelId, 'AuthCenter para empresas', '#2563EB', '#F8FAFC',
                             NULL, NULL, NULL, NULL, SYSUTCDATETIME(), NULL);
                    END;

                    DECLARE @permissions TABLE (Code nvarchar(100) NOT NULL, Name nvarchar(200) NOT NULL);
                    INSERT INTO @permissions (Code, Name) VALUES
                        ('AUTHCENTER_ORGANIZATIONS_READ', 'Read organizations'),
                        ('AUTHCENTER_ORGANIZATIONS_WRITE', 'Suspend, reopen and staff organizations');

                    INSERT INTO Permissions (Id, ApplicationSystemId, Code, Name, Description, IsActive, CreatedAt)
                    SELECT NEWID(), @applicationId, p.Code, p.Name, NULL, 1, SYSUTCDATETIME()
                    FROM @permissions p
                    WHERE NOT EXISTS (SELECT 1 FROM Permissions e WHERE e.ApplicationSystemId = @applicationId AND e.Code = p.Code);

                    INSERT INTO RolePermissions (RoleId, PermissionId, CreatedAt)
                    SELECT @superAdminId, granted.Id, SYSUTCDATETIME()
                    FROM Permissions granted
                    JOIN @permissions p ON p.Code = granted.Code
                    WHERE granted.ApplicationSystemId = @applicationId
                      AND NOT EXISTS (SELECT 1 FROM RolePermissions e WHERE e.RoleId = @superAdminId AND e.PermissionId = granted.Id);
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The panel application stays: deleting it would cascade into its users' access.
            migrationBuilder.Sql("""
                DELETE rp FROM RolePermissions rp
                JOIN Permissions p ON p.Id = rp.PermissionId
                JOIN ApplicationSystems a ON a.Id = p.ApplicationSystemId AND a.Code = 'AUTHCENTER'
                WHERE p.Code IN ('AUTHCENTER_ORGANIZATIONS_READ', 'AUTHCENTER_ORGANIZATIONS_WRITE');
                DELETE p FROM Permissions p
                JOIN ApplicationSystems a ON a.Id = p.ApplicationSystemId AND a.Code = 'AUTHCENTER'
                WHERE p.Code IN ('AUTHCENTER_ORGANIZATIONS_READ', 'AUTHCENTER_ORGANIZATIONS_WRITE');
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_ApplicationSystems_Organizations_OrganizationId",
                table: "ApplicationSystems");

            migrationBuilder.DropTable(
                name: "OrganizationMembers");

            migrationBuilder.DropTable(
                name: "Organizations");

            migrationBuilder.DropIndex(
                name: "IX_AuditLogs_OrganizationId_CreatedAt",
                table: "AuditLogs");

            migrationBuilder.DropIndex(
                name: "IX_ApplicationSystems_OrganizationId",
                table: "ApplicationSystems");

            migrationBuilder.DropColumn(
                name: "OrganizationId",
                table: "AuditLogs");

            migrationBuilder.DropColumn(
                name: "DeactivatedWithOrganization",
                table: "ApplicationSystems");

            migrationBuilder.DropColumn(
                name: "OrganizationId",
                table: "ApplicationSystems");
        }
    }
}
