using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ConexyAI.Configuration;

public sealed class AdminPaymentPushConfig : IEntityTypeConfiguration<AdminPaymentPushEntity>
{
    public void Configure(EntityTypeBuilder<AdminPaymentPushEntity> builder)
    {
        builder.ToTable("admin_payment_pushes");
        builder.HasKey(p => new { p.PaymentId, p.AdminId });
        builder.Property(p => p.Outcome).HasMaxLength(32);
        builder.HasIndex(p => p.DueAt).HasFilter("\"DueAt\" IS NOT NULL");
        builder.HasIndex(p => p.FinishedAt).HasFilter("\"FinishedAt\" IS NOT NULL");
        builder.HasOne<PaymentEntity>().WithMany().HasForeignKey(p => p.PaymentId).OnDelete(DeleteBehavior.Cascade);
    }
}
