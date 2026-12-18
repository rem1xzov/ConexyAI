using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ConexyAI.Configuration;

// YOOKASSA: добавлено 2026-09-27
public class Payment_config : IEntityTypeConfiguration<PaymentEntity>
{
    public void Configure(EntityTypeBuilder<PaymentEntity> builder)
    {
        builder.ToTable("payments");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.PlanId).IsRequired().HasMaxLength(40);
        builder.Property(x => x.Tier).IsRequired().HasMaxLength(20);
        builder.Property(x => x.Months).IsRequired();
        builder.Property(x => x.AmountRub).IsRequired();
        // TOKEN_TOPUP: добавлено 2026-10-06 — вид покупки и параметры пополнения (для тарифов пусто).
        builder.Property(x => x.Kind).IsRequired().HasMaxLength(20);
        builder.Property(x => x.TokenAmount).IsRequired();
        builder.Property(x => x.Pool).IsRequired(false).HasMaxLength(20);
        builder.Property(x => x.ProviderPaymentId).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(32);
        builder.Property(x => x.IdempotenceKey).IsRequired().HasMaxLength(64);
        builder.Property(x => x.CreatedAt).IsRequired();
        builder.Property(x => x.PaidAt).IsRequired(false);
        builder.Property(x => x.ActivatedAt).IsRequired(false);
        builder.Property(x => x.ReceiptStatus).HasMaxLength(24);
        builder.Property(x => x.ReceiptEmail).HasMaxLength(254);
        builder.Property(x => x.ReceiptServiceName).HasMaxLength(192);
        builder.Property(x => x.ReceiptOfficialUrl).HasMaxLength(256);
        builder.HasIndex(x => x.ReceiptOfficialUrl).IsUnique().HasFilter("\"ReceiptOfficialUrl\" IS NOT NULL");
        builder.HasIndex(x => new { x.ReceiptStatus, x.PaidAt })
            .HasFilter("\"ReceiptStatus\" IS NOT NULL AND \"PaidAt\" IS NOT NULL");

        // Один платёж ЮKassa — одна запись: по этому идентификатору вебхук находит строку.
        builder.HasIndex(x => x.ProviderPaymentId).IsUnique().HasFilter("\"ProviderPaymentId\" <> ''");
        // Статус последнего платежа пользователя читается при поллинге и поддержкой.
        builder.HasIndex(x => x.UserId);
    }
}
