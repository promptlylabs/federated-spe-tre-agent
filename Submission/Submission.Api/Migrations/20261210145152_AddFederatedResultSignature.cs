using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Submission.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddFederatedResultSignature : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResultSignature",
                table: "FederatedTasks",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResultSignatureKid",
                table: "FederatedTasks",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResultSignature",
                table: "FederatedTasks");

            migrationBuilder.DropColumn(
                name: "ResultSignatureKid",
                table: "FederatedTasks");
        }
    }
}
