using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VoiceHire.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InterviewerProfile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InterviewerProfiles",
                columns: table => new
                {
                    OrganizationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(60)", maxLength: 60, nullable: true),
                    Skin = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Hair = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    HairColor = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Clothes = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Glasses = table.Column<bool>(type: "bit", nullable: false),
                    Beard = table.Column<bool>(type: "bit", nullable: false),
                    Photo = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
                    PhotoContentType = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: true),
                    PhotoId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    UsePhoto = table.Column<bool>(type: "bit", nullable: false),
                    UpdatedBy = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InterviewerProfiles", x => x.OrganizationId);
                    table.ForeignKey(
                        name: "FK_InterviewerProfiles_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InterviewerProfiles");
        }
    }
}
