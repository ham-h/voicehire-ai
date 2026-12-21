using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VoiceHire.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InterviewMode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "InterviewSessions",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "Voice");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Mode",
                table: "InterviewSessions");
        }
    }
}
