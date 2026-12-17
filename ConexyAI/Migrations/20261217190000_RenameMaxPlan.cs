using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261217190000_RenameMaxPlan")]
public partial class RenameMaxPlan : Migration
{
    // Change only live entitlement labels. Keep purchased amounts, provider IDs, quotas,
    // windows, and historical payment snapshots intact, including still-pending invoices.
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE users SET "SubscriptionTier" = 'Max' WHERE "SubscriptionTier" = 'ProMax';
        UPDATE user_usage_counter SET "Tier" = 'Max' WHERE "Tier" = 'ProMax';
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE users SET "SubscriptionTier" = 'ProMax' WHERE "SubscriptionTier" = 'Max';
        UPDATE user_usage_counter SET "Tier" = 'ProMax' WHERE "Tier" = 'Max';
        """);
}
