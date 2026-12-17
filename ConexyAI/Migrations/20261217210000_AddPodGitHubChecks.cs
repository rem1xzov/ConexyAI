using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261217210000_AddPodGitHubChecks")]
public sealed class AddPodGitHubChecks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PodGitHubChecks",
            columns: table => new
            {
                PodId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Repo = table.Column<string>(type: "text", nullable: false),
                Workflow = table.Column<string>(type: "text", nullable: false),
                Created = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Due = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Status = table.Column<string>(type: "text", nullable: false),
                RunUrl = table.Column<string>(type: "text", nullable: true),
                Conclusion = table.Column<string>(type: "text", nullable: true),
                FailureDetail = table.Column<string>(type: "text", nullable: true),
                Delivery = table.Column<string>(type: "text", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PodGitHubChecks", x => new { x.PodId, x.Id });
                table.ForeignKey("FK_PodGitHubChecks_Pods_PodId", x => x.PodId, "Pods", "Id",
                    onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex("IX_PodGitHubChecks_Delivery", "PodGitHubChecks", "Delivery");
        migrationBuilder.CreateIndex("IX_PodGitHubChecks_Status_Due", "PodGitHubChecks", new[] { "Status", "Due" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable("PodGitHubChecks");
}
