using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261218130000_AdminPaymentPushOutbox")]
public sealed class AdminPaymentPushOutbox : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        // Do not resend or fabricate push deliveries for payments that have already settled.
        m.CreateTable(
            name: "admin_payment_pushes",
            columns: table => new
            {
                PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                AdminId = table.Column<Guid>(type: "uuid", nullable: false),
                EnqueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ClaimId = table.Column<Guid>(type: "uuid", nullable: true),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_admin_payment_pushes", p => new { p.PaymentId, p.AdminId });
                table.ForeignKey("FK_admin_payment_pushes_payments_PaymentId", p => p.PaymentId, "payments", "Id",
                    onDelete: ReferentialAction.Cascade);
            });
        m.CreateIndex("IX_admin_payment_pushes_DueAt", "admin_payment_pushes", "DueAt", filter: "\"DueAt\" IS NOT NULL");
        m.CreateIndex("IX_admin_payment_pushes_FinishedAt", "admin_payment_pushes", "FinishedAt", filter: "\"FinishedAt\" IS NOT NULL");
    }

    protected override void Down(MigrationBuilder m) => m.DropTable("admin_payment_pushes");
}
