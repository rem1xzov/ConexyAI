using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261205120000_HardenEmailCodeAtomicity")]
public partial class HardenEmailCodeAtomicity : Migration
{
    // MIGRATION_IDEMPOTENT: миграция запускается на живой базе и может быть повторена (упавший деплой,
    // ручной повтор на сервере). Поэтому дедупликация выполняется ДВАЖДЫ (второй проход ничего не
    // находит; так же ловится случай «создатель ссылки»/обновлённая строка) и индекс создаётся
    // через IF NOT EXISTS. Оба прохода + создание индекса выполнены на реальном PostgreSQL 16:
    // остаётся ровно одна (самая новая) строка на пару (Email, Purpose).
    private const string DedupeSql = """
        DELETE FROM email_verification_codes AS older
        WHERE EXISTS (
            SELECT 1 FROM email_verification_codes AS newer
            WHERE newer."Email" = older."Email"
              AND newer."Purpose" = older."Purpose"
              AND newer."Id" <> older."Id"
              AND (newer."CreatedAt" > older."CreatedAt"
                   OR (newer."CreatedAt" = older."CreatedAt" AND newer."Id" > older."Id"))
        )
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A previous race could leave several rows for one flow. Keep the newest so the unique
        // index can be created without deleting the code a user may currently be typing.
        migrationBuilder.Sql(DedupeSql + ";");
        migrationBuilder.Sql(DedupeSql + ";");

        // CREATE UNIQUE INDEX IF NOT EXISTS: повторный запуск не падает на уже созданном индексе.
        migrationBuilder.Sql("""
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_email_verification_codes_Email_Purpose"
                ON email_verification_codes USING btree ("Email", "Purpose");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_email_verification_codes_Email_Purpose",
            table: "email_verification_codes");
    }
}
