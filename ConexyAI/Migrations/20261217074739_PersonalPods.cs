using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ConexyAI.Migrations
{
    /// <inheritdoc />
    public partial class PersonalPods : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "BackgroundPaused",
                table: "Pods",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Instructions",
                table: "Pods",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Memory",
                table: "Pods",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "MemoryOff",
                table: "Pods",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "PodGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PodId = table.Column<Guid>(type: "uuid", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Resource = table.Column<string>(type: "text", nullable: false),
                    Account = table.Column<string>(type: "text", nullable: false),
                    Secret = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PodGrants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PodGrants_Pods_PodId",
                        column: x => x.PodId,
                        principalTable: "Pods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PodSchedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PodId = table.Column<Guid>(type: "uuid", nullable: false),
                    Prompt = table.Column<string>(type: "text", nullable: false),
                    Zone = table.Column<string>(type: "text", nullable: false),
                    Next = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Minutes = table.Column<int>(type: "integer", nullable: false),
                    Paused = table.Column<bool>(type: "boolean", nullable: false),
                    GrantId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PodSchedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PodSchedules_Pods_PodId",
                        column: x => x.PodId,
                        principalTable: "Pods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PodWork",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PodId = table.Column<Guid>(type: "uuid", nullable: false),
                    Request = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Prompt = table.Column<string>(type: "text", nullable: false),
                    Answer = table.Column<string>(type: "text", nullable: true),
                    Created = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Due = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Finished = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Thread = table.Column<Guid>(type: "uuid", nullable: true),
                    ScheduleId = table.Column<Guid>(type: "uuid", nullable: true),
                    GrantId = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    Claim = table.Column<Guid>(type: "uuid", nullable: true),
                    Lease = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    Delivery = table.Column<string>(type: "text", nullable: true),
                    FileName = table.Column<string>(type: "text", nullable: true),
                    Mime = table.Column<string>(type: "text", nullable: true),
                    Transcript = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PodWork", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PodWork_Pods_PodId",
                        column: x => x.PodId,
                        principalTable: "Pods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PodBlob",
                columns: table => new
                {
                    PodWorkId = table.Column<Guid>(type: "uuid", nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PodBlob", x => x.PodWorkId);
                    table.ForeignKey(
                        name: "FK_PodBlob_PodWork_PodWorkId",
                        column: x => x.PodWorkId,
                        principalTable: "PodWork",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PodGrants_PodId_Source",
                table: "PodGrants",
                columns: new[] { "PodId", "Source" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PodSchedules_Next",
                table: "PodSchedules",
                column: "Next");

            migrationBuilder.CreateIndex(
                name: "IX_PodSchedules_PodId",
                table: "PodSchedules",
                column: "PodId");

            migrationBuilder.CreateIndex(
                name: "IX_PodWork_Delivery",
                table: "PodWork",
                column: "Delivery");

            migrationBuilder.CreateIndex(
                name: "IX_PodWork_PodId_Request",
                table: "PodWork",
                columns: new[] { "PodId", "Request" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PodWork_State_Due",
                table: "PodWork",
                columns: new[] { "State", "Due" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PodBlob");

            migrationBuilder.DropTable(
                name: "PodGrants");

            migrationBuilder.DropTable(
                name: "PodSchedules");

            migrationBuilder.DropTable(
                name: "PodWork");

            migrationBuilder.DropColumn(
                name: "BackgroundPaused",
                table: "Pods");

            migrationBuilder.DropColumn(
                name: "Instructions",
                table: "Pods");

            migrationBuilder.DropColumn(
                name: "Memory",
                table: "Pods");

            migrationBuilder.DropColumn(
                name: "MemoryOff",
                table: "Pods");
        }
    }
}
