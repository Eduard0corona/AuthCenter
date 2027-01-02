using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuthCenter.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrganizationSignOn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FormerOrganizationDomain",
                table: "UserApplicationAccesses",
                type: "nvarchar(253)",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OrganizationId",
                table: "RefreshTokens",
                type: "uniqueidentifier",
                nullable: true);

            // As the entity: an application admits the people of its organization until it is told not to.
            migrationBuilder.AddColumn<bool>(
                name: "AdmitsOrganizationPeople",
                table: "ApplicationRegistrationSettings",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "OrganizationSignOnConnections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IsLive = table.Column<bool>(type: "bit", nullable: false),
                    Protocol = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Issuer = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ClientId = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    ProtectedClientSecret = table.Column<string>(type: "nvarchar(4000)", maxLength: 4000, nullable: true),
                    SamlSingleSignOnUrl = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    SamlSigningCertificatePem = table.Column<string>(type: "nvarchar(max)", maxLength: 10000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    TestedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    TestedEmail = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSignOnConnections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrganizationSignOnConnections_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OrganizationSignOns",
                columns: table => new
                {
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    IsRequired = table.Column<bool>(type: "bit", nullable: false),
                    CountsAsSecondFactor = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ActivatedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSignOns", x => x.OrganizationId);
                    table.ForeignKey(
                        name: "FK_OrganizationSignOns_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSignOnConnections_OrganizationId_IsLive",
                table: "OrganizationSignOnConnections",
                columns: new[] { "OrganizationId", "IsLive" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrganizationSignOnConnections");

            migrationBuilder.DropTable(
                name: "OrganizationSignOns");

            migrationBuilder.DropColumn(
                name: "FormerOrganizationDomain",
                table: "UserApplicationAccesses");

            migrationBuilder.DropColumn(
                name: "OrganizationId",
                table: "RefreshTokens");

            migrationBuilder.DropColumn(
                name: "AdmitsOrganizationPeople",
                table: "ApplicationRegistrationSettings");
        }
    }
}
