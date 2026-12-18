using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ConexyAI.Configuration;

public class GitHubSignupTicket_config : IEntityTypeConfiguration<GitHubSignupTicketEntity>
{
    public void Configure(EntityTypeBuilder<GitHubSignupTicketEntity> builder)
    {
        builder.ToTable("github_signup_tickets");
        builder.HasKey(x => x.CodeHash);
        builder.Property(x => x.CodeHash).HasMaxLength(64);
        builder.Property(x => x.ProtectedProfile).IsRequired();
        builder.HasIndex(x => x.ExpiresAt);
    }
}
