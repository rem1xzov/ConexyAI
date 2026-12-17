using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261217220000_ChatGitHubCheckScope")]
public sealed class ChatGitHubCheckScope : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("ChatPrompt", "PodGitHubChecks", "text", nullable: true);
        migrationBuilder.AddColumn<string>("GitHubCheckRepo", "Pods", "text", nullable: true);
        migrationBuilder.AddColumn<string>("GitHubCheckWorkflow", "Pods", "text", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("ChatPrompt", "PodGitHubChecks");
        migrationBuilder.DropColumn("GitHubCheckRepo", "Pods");
        migrationBuilder.DropColumn("GitHubCheckWorkflow", "Pods");
    }
}
