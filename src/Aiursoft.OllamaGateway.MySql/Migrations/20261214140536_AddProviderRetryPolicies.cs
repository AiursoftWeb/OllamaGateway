using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.OllamaGateway.MySql.Migrations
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
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RetryOn4xxExcept429",
                table: "OllamaProviders",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RetryOn5xx",
                table: "OllamaProviders",
                type: "tinyint(1)",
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
