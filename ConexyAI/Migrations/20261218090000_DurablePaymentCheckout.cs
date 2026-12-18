using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261218090000_DurablePaymentCheckout")]
public sealed class DurablePaymentCheckout : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        m.AddColumn<string>("CheckoutRequestJson", "payments", type: "text", nullable: true);
        m.DropIndex("IX_payments_ProviderPaymentId", "payments");
        m.CreateIndex("IX_payments_ProviderPaymentId", "payments", "ProviderPaymentId",
            unique: true, filter: "\"ProviderPaymentId\" <> ''");
    }

    protected override void Down(MigrationBuilder m)
    {
        // Never discard pending customer orders to force a downgrade. Operators must first reconcile them.
        m.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM payments WHERE "ProviderPaymentId" = '' AND "CheckoutRequestJson" IS NOT NULL)
                   OR (SELECT COUNT(*) FROM payments WHERE "ProviderPaymentId" = '') > 1 THEN
                    RAISE EXCEPTION 'Reconcile unlinked payment checkouts before downgrading';
                END IF;
            END $$;
            """);
        m.DropIndex("IX_payments_ProviderPaymentId", "payments");
        m.CreateIndex("IX_payments_ProviderPaymentId", "payments", "ProviderPaymentId", unique: true);
        m.DropColumn("CheckoutRequestJson", "payments");
    }
}
