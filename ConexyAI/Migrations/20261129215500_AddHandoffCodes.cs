using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ConexyAI.Migrations
{
    /// <inheritdoc />
    public partial class AddHandoffCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // HANDOFF_PERSIST: одноразовые коды передачи сессии (mobile handoff / визуальный десктоп
            // и DOMAIN_SSO) больше не живут в статических словарях процесса. Сырой код не хранится:
            // в CodeHash лежит SHA-256 (уникальный индекс — основа атомарного consume), а payload
            // мобильного кода — зашифрованный JSON TokenResponse. Строки живут 2 минуты; просроченные
            // удаляются ограниченными пачками при выдаче следующего кода.
            migrationBuilder.CreateTable(
                name: "conexy_handoff_code",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenPayload = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    Challenge = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Metadata = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conexy_handoff_code", x => x.Id);
                    table.ForeignKey(
                        name: "FK_conexy_handoff_code_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Один и тот же код не может быть выдан дважды: вставка с существующим хэшем падает, и
            // сервис выдаёт новый код вместо перезаписи живого.
            migrationBuilder.CreateIndex(
                name: "IX_conexy_handoff_code_CodeHash",
                table: "conexy_handoff_code",
                column: "CodeHash",
                unique: true);

            // Очистка просроченных строк и диагностика по пользователю.
            migrationBuilder.CreateIndex(
                name: "IX_conexy_handoff_code_ExpiresAt",
                table: "conexy_handoff_code",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_conexy_handoff_code_UserId",
                table: "conexy_handoff_code",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "conexy_handoff_code");
        }
    }
}
