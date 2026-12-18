using ConexyAI.DbContext;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ConexyAI.Migrations;

[DbContext(typeof(DbConexy))]
[Migration("20261218121000_AddRegistrationAgeAttestation")]
public sealed class AddRegistrationAgeAttestation : Migration
{
    protected override void Up(MigrationBuilder m)
    {
        foreach (var table in new[] { "users", "email_verification_codes" })
        {
            m.AddColumn<DateTime>("AgeAttestedAt", table, type: "timestamp with time zone", nullable: true);
            m.AddColumn<string>("AgeAttestationVersion", table, type: "character varying(32)", maxLength: 32, nullable: true);
        }

        m.AddColumn<string>("RegistrationPolicyVersion", "email_verification_codes",
            type: "character varying(32)", maxLength: 32, nullable: true);
        m.CreateTable(
            name: "github_signup_tickets",
            columns: t => new
            {
                CodeHash = t.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProtectedProfile = t.Column<string>(type: "text", nullable: false),
                ExpiresAt = t.Column<DateTime>(type: "timestamp with time zone", nullable: false),
            },
            constraints: t => t.PrimaryKey("PK_github_signup_tickets", x => x.CodeHash));
        m.CreateIndex("IX_github_signup_tickets_ExpiresAt", "github_signup_tickets", "ExpiresAt");
    }

    protected override void Down(MigrationBuilder m)
    {
        // Preserve actual registration evidence if rolling an API version back.
        m.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM users WHERE "AgeAttestedAt" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Registration age evidence exists; export and preserve it before downgrading';
                END IF;
            END $$;
            """);
        m.DropTable("github_signup_tickets");
        m.DropColumn("RegistrationPolicyVersion", "email_verification_codes");
        foreach (var table in new[] { "users", "email_verification_codes" })
        {
            m.DropColumn("AgeAttestedAt", table);
            m.DropColumn("AgeAttestationVersion", table);
        }
    }
}
