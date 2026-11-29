using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ConexyAI.Configuration;

// HANDOFF_PERSIST: добавлено 2026-11-29 — durable store для одноразовых кодов передачи сессии.
public class HandoffCode_config : IEntityTypeConfiguration<HandoffCodeEntity>
{
    public void Configure(EntityTypeBuilder<HandoffCodeEntity> builder)
    {
        builder.ToTable("conexy_handoff_code");

        builder.HasKey(x => x.Id);

        // SHA-256 as lower-case hex: fixed 64 characters. The raw code never reaches the database.
        builder.Property(x => x.CodeHash)
            .HasMaxLength(64)
            .IsRequired();

        // Stored as text like every other enum in this project (statuses/purposes).
        builder.Property(x => x.Kind)
            .HasConversion<string>()
            .HasMaxLength(16)
            .IsRequired();

        builder.Property(x => x.UserId).IsRequired();

        // Encrypted JSON of TokenResponse. Base64 of an AES-GCM blob around a JWT; 4096 is the
        // same bound the device/push token columns use and leaves headroom for longer JWTs.
        builder.Property(x => x.TokenPayload)
            .HasMaxLength(4096)
            .IsRequired(false);

        // 43 characters for the S256 challenge; empty for the visual desktop handoff.
        builder.Property(x => x.Challenge)
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(x => x.Metadata)
            .HasMaxLength(256)
            .IsRequired(false);

        builder.Property(x => x.CreatedAt).IsRequired();
        builder.Property(x => x.ExpiresAt).IsRequired();
        builder.Property(x => x.ConsumedAt).IsRequired(false);

        // The consume path looks a code up by its hash; a collision must be impossible by construction
        // (128-bit CSPRNG) and a duplicate insert must fail instead of overwriting a live code.
        builder.HasIndex(x => x.CodeHash).IsUnique();

        // Cleanup scans "expires_at < now"; user-scoped queries/diagnostics use user_id.
        builder.HasIndex(x => x.ExpiresAt);
        builder.HasIndex(x => x.UserId);

        // Real FK: deleting an account removes any code still pointing at it.
        builder.HasOne<User>()
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
