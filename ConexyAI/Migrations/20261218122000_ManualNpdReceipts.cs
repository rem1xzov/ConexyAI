using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261218122000_ManualNpdReceipts")]
public sealed class ManualNpdReceipts : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        // No backfill: historical orders may already have been receipted and mailed outside ConexyAI.
        m.AddColumn<string>("ReceiptStatus", "payments", type: "character varying(24)", maxLength: 24, nullable: true);
        m.AddColumn<string>("ReceiptEmail", "payments", type: "character varying(254)", maxLength: 254, nullable: true);
        m.AddColumn<string>("ReceiptServiceName", "payments", type: "character varying(192)", maxLength: 192, nullable: true);
        m.AddColumn<string>("ReceiptOfficialUrl", "payments", type: "character varying(256)", maxLength: 256, nullable: true);
        m.AddColumn<Guid>("ReceiptAttempt", "payments", type: "uuid", nullable: true);
        m.AddColumn<Guid>("ReceiptLastAdminId", "payments", type: "uuid", nullable: true);
        m.AddColumn<DateTime>("ReceiptAttemptedAt", "payments", type: "timestamp with time zone", nullable: true);
        m.AddColumn<DateTime>("ReceiptEmailAcceptedAt", "payments", type: "timestamp with time zone", nullable: true);
        m.AddColumn<DateTime>("ReceiptManuallyConfirmedAt", "payments", type: "timestamp with time zone", nullable: true);
        m.CreateIndex("IX_payments_ReceiptOfficialUrl", "payments", "ReceiptOfficialUrl", unique: true,
            filter: "\"ReceiptOfficialUrl\" IS NOT NULL");
        m.CreateIndex("IX_payments_ReceiptStatus_PaidAt", "payments", new[] { "ReceiptStatus", "PaidAt" },
            filter: "\"ReceiptStatus\" IS NOT NULL AND \"PaidAt\" IS NOT NULL");
    }

    protected override void Down(MigrationBuilder m)
    {
        m.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM payments WHERE "ReceiptStatus" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Preserve the receipt ledger and checkout contacts before downgrading';
                END IF;
            END $$;
            """);
        m.DropIndex("IX_payments_ReceiptStatus_PaidAt", "payments");
        m.DropIndex("IX_payments_ReceiptOfficialUrl", "payments");
        foreach (var column in new[] { "ReceiptStatus", "ReceiptEmail", "ReceiptServiceName", "ReceiptOfficialUrl",
            "ReceiptAttempt", "ReceiptLastAdminId", "ReceiptAttemptedAt", "ReceiptEmailAcceptedAt",
            "ReceiptManuallyConfirmedAt" })
            m.DropColumn(column, "payments");
    }
}
