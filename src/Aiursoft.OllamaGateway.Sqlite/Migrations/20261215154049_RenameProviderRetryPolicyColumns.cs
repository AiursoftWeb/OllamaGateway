using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.OllamaGateway.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class RenameProviderRetryPolicyColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "RetryOn4xxExcept429",
                table: "OllamaProviders",
                newName: "RetryOnOther4xx");

            migrationBuilder.RenameColumn(
                name: "RetryOn429",
                table: "OllamaProviders",
                newName: "RetryOn400And429");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "RetryOnOther4xx",
                table: "OllamaProviders",
                newName: "RetryOn4xxExcept429");

            migrationBuilder.RenameColumn(
                name: "RetryOn400And429",
                table: "OllamaProviders",
                newName: "RetryOn429");
        }
    }
}
