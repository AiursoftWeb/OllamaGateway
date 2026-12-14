using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.OllamaGateway.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddProviderRetryPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RetryOn429",
                table: "OllamaProviders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RetryOn4xxExcept429",
                table: "OllamaProviders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RetryOn5xx",
                table: "OllamaProviders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RetryOn429",
                table: "OllamaProviders");

            migrationBuilder.DropColumn(
                name: "RetryOn4xxExcept429",
                table: "OllamaProviders");

            migrationBuilder.DropColumn(
                name: "RetryOn5xx",
                table: "OllamaProviders");
        }
    }
}
